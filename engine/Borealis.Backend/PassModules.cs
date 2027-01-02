using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Shaders;
using Borealis.Slang;
using Borealis.ShaderRuntime;

namespace Borealis.Backend;

/// <summary>
/// Loads compiled pass modules. Source compilation is available only when explicitly enabled for authoring.
/// </summary>
public sealed partial class PassModules : IShaderModules
{
	readonly Device gpu;
	readonly Borealis.Content.ContentFiles content;
	readonly ShaderLibrary shaders;
	PrecompiledShaderModules precompiled;
	PrecompiledShaderModules Precompiled => precompiled ?? System.Threading.LazyInitializer.EnsureInitialized( ref precompiled, () => new( VertexWaves ) );
	// Cache modules, including misses, with the source timestamp, included header timestamps, and shader-file generation.
	readonly Dictionary<string, (DateTime Time, long Checked, long Generation, (string Path, DateTime Time, long Length)[] Includes, PassModule Module)> modules = new( StringComparer.OrdinalIgnoreCase );

	// Cache source paths per compiled path. A file change invalidates a cached miss.
	readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Path, long Guessed)> slangPaths = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Notifies the compiler on the first lookup after a shader file change, invalidating cached include lookups.
	/// </summary>
	long FilesGeneration
	{
		get
		{
			var generation = (shaders?.FilesGeneration ?? 0) + SlangOutput.ExtractedGeneration;
			if ( System.Threading.Interlocked.Exchange( ref seenGeneration, generation ) != generation ) SlangCompiler.SourceChanged();
			return generation;
		}
	}

	long seenGeneration;

	string SlangPathOf( string compiledPath )
	{
		var generation = FilesGeneration;
		if ( slangPaths.TryGetValue( compiledPath, out var known ) && (known.Guessed < 0 || known.Guessed == generation) ) return known.Path;

		var name = compiledPath;
		if ( name.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) name = name[..^2];
		var path = Path.GetFullPath( ShaderFormat.ModuleSourceBeside( name ) ?? Path.ChangeExtension( name, ".shader" ) );

		// Standalone compiled shaders carry the source used to rebuild their modules.
		if ( !File.Exists( path ) )
		{
			var older = Path.ChangeExtension( path, ".slang" );
			var alone = ShaderFormat.IsSlangCompiledFile( SlangOutput.PathOf( path ) ) ? path : File.Exists( SlangOutput.PathOf( older ) ) ? older : null;
			if ( alone is not null ) path = CompiledAlone.SourceFor( alone, Path.GetDirectoryName( Core ), Error ) ?? path;
		}

		slangPaths[compiledPath] = (path, File.Exists( path ) ? -1 : generation);
		return path;
	}
	readonly Dictionary<string, (ModuleStage Stage, IReadOnlyList<SpecializationSlot> Slots, (int Resource, Annotations Annotations)[] FeatureSamplers)> stages = new( StringComparer.Ordinal );

	// The stage key covers module text. Track include timestamps and sizes separately to detect changes to
	// dependencies.
	readonly Dictionary<string, (long Generation, (string Path, DateTime Time, long Length)[] Files, long Build)> stageSources = new( StringComparer.Ordinal );

	long stageBuilds;

	/// <summary>
	/// Checks dependencies once per shader-file generation and discards changed stages and their feature samplers. The
	/// caller holds the stages lock.
	/// </summary>
	bool StageSourcesChanged( string key, long generation )
	{
		if ( UseOffline || !stageSources.TryGetValue( key, out var known ) || known.Generation == generation ) return false;
		foreach ( var (path, time, length) in known.Files )
		{
			var info = new FileInfo( path );
			if ( info.Exists && info.LastWriteTimeUtc == time && info.Length == length ) continue;

			stageSources.Remove( key );
			stages.Remove( key );
			featured.Keys.Where( k => k.StartsWith( key + "|", StringComparison.Ordinal ) ).ToList().ForEach( k => featured.Remove( k ) );
			return true;
		}

		stageSources[key] = known with { Generation = generation };
		return false;
	}

	static (string Path, DateTime Time, long Length)[] Stamps( IEnumerable<string> files )
		=> files.Select( f => new FileInfo( f ) ).Where( f => f.Exists ).Select( f => (f.FullName, f.LastWriteTimeUtc, f.Length) ).ToArray();

	/// <summary>Stages whose samplers a material's features choose (<see cref="WithFeatureSamplers"/>), by stage key and those features' values.</summary>
	readonly Dictionary<string, ModuleStage> featured = new( StringComparer.Ordinal );
	readonly HashSet<string> reported = new( StringComparer.Ordinal );
	// Stages that didn't compile, with the shader files' generation their compile started in: a file written since (the
	// .slang or .slangh one imported or included and didn't find) makes them compile again when next asked for
	readonly Dictionary<string, (ShaderCompileException Error, long Generation)> failed = new( StringComparer.Ordinal );

	/// <summary>Why the stage at <paramref name="key"/> didn't compile, if it didn't since the last shader file write; under the stages lock.</summary>
	ShaderCompileException Failure( string key )
	{
		if ( !failed.TryGetValue( key, out var known ) ) return null;
		if ( known.Generation == FilesGeneration ) return known.Error;
		failed.Remove( key );
		return null;
	}
	readonly Dictionary<string, Task<CompiledPassStage>> running = new( StringComparer.Ordinal );

	// The shader files' generation each running stage started in
	readonly Dictionary<string, long> runningSince = new( StringComparer.Ordinal );
	SlangCompiler compiler;

	internal PassModules( BackendDevice device ) : this( device.Gpu, device.Content, device.Shaders )
	{
		// Scene materials share this cache with the engine's passes.
		ConvertedMaterial.ReadsFolder ??= () => KeepDerivedReads ? Path.Combine( DerivedFolder, "materials" ) : null;
	}

	/// <summary>Compile drawing shaders without constructing a scene renderer.</summary>
	public PassModules( Device gpu, Borealis.Content.ContentFiles content, ShaderLibrary shaders )
	{
		this.gpu = gpu;
		this.content = content;
		this.shaders = shaders;

	}

	/// <summary>Defined (1) for vertex stages on devices without wave operations there (<see cref="DeviceCapabilities.VertexWaveOps"/>).</summary>
	internal const string NoVertexWaves = "BOREALIS_NO_VERTEX_WAVES";

	/// <summary>Whether vertex stages may use wave operations: the device's (<see cref="DeviceCapabilities.VertexWaveOps"/>) unless set, for tests.</summary>
	internal bool VertexWaves
	{
		get => vertexWaves ?? gpu?.Capabilities.VertexWaveOps ?? true;
		set => vertexWaves = value;
	}

	bool? vertexWaves;

	/// <summary>Reports each distinct compiler error text once per module path. Defaults to standard error.</summary>
	public Action<string> Error { get; set; } = message => Console.Error.WriteLine( $"Borealis.Vulkan: {message}" );

	/// <summary>Stages compiled (or read from the cache) so far.</summary>
	public int StagesCompiled { get; private set; }

	/// <summary>
	/// Allows draws to use available compiled programs while module stages compile. In an unseen scope, even a
	/// module-only draw can skip while its stages compile.
	/// </summary>
	public bool CompileInBackground { get; set; } = SurfaceShaders.CompileInBackgroundByDefault;

	/// <summary>Variants asked for while their stages compiled in the background, for reports and tests.</summary>
	public int PendingAsks => pendingAsks;

	/// <summary>Pass stage compiles finished on worker threads so far (succeeded or failed).</summary>
	public int Completed => System.Threading.Volatile.Read( ref completed );

	int pendingAsks;
	int completed;

	int unseen;

	/// <summary>
	/// Mark what's recorded until the scope is disposed as drawn unseen (a loading scene's view behind the loading screen): a
	/// variant whose stages are still compiling starts them on the compile threads and draws nothing meanwhile, a module-only
	/// shader's too, rather than waiting for them. Borealis's own passes are still waited for (<see cref="Compile(ShaderFile, ShaderMode, ReadOnlySpan{int}, Func{string, int?}, Func{string, int?}, bool, bool, bool)"/>).
	/// </summary>
	public UnseenScope Unseen()
	{
		System.Threading.Interlocked.Increment( ref unseen );
		return new UnseenScope( this );
	}

	// Draws on this thread that must happen (WaitHere): their variants' stages are waited for, unseen or not
	[System.ThreadStatic] static int waitingHere;

	/// <summary>
	/// Wait for the stages of the variants asked for on this thread until the scope is disposed, whether drawn unseen or
	/// compiling in the background: for a draw that must happen (<c>GpuContext.DrawFullscreenWaiting</c>, the copy a
	/// multisampled output is made from), which would otherwise be skipped while they compile.
	/// </summary>
	public static WaitScope WaitHere()
	{
		waitingHere++;
		return default;
	}

	/// <summary>Ends <see cref="WaitHere"/>.</summary>
	public readonly struct WaitScope : IDisposable
	{
		/// <summary>Ends the scope.</summary>
		public void Dispose() => waitingHere--;
	}

	int waitingAll;

	/// <summary>
	/// Wait for the stages of any variants asked for on any thread (including parallel recording workers) until the scope is
	/// disposed: for one-shot renders (<c>RenderToBitmap</c>) that must draw with their real shaders rather than skipping.
	/// </summary>
	public WaitAllScope WaitAll()
	{
		System.Threading.Interlocked.Increment( ref waitingAll );
		return new WaitAllScope( this );
	}

	/// <summary>Ends <see cref="WaitAll"/>.</summary>
	public readonly struct WaitAllScope( PassModules owner ) : IDisposable
	{
		/// <summary>Ends the scope.</summary>
		public void Dispose() => System.Threading.Interlocked.Decrement( ref owner.waitingAll );
	}

	/// <summary>Ends <see cref="Unseen"/>.</summary>
	public readonly struct UnseenScope( PassModules modules ) : IDisposable
	{
		/// <summary>Ends the scope.</summary>
		public void Dispose() => System.Threading.Interlocked.Decrement( ref modules.unseen );
	}

	/// <summary>
	/// Outstanding shader work including replay of stages from previous runs.
	/// </summary>
	public int Compiling => CountCompiling( includeReplay: true );

	internal int CountCompiling( bool includeReplay )
	{
		lock ( stages )
		{
			// A draw promotes an existing task to urgent even if it started as a background guess.
			var background = includeReplay ? mountOnly : priorities;
			var count = running.Values.Count( t => !t.IsCompleted && !(background.TryGetValue( t, out var p ) && !p.Urgent) );
			return count + System.Threading.Volatile.Read( ref mounting ) + (includeReplay && prewarming is { IsCompleted: false } ? 1 : 0);
		}
	}

	/// <summary>
	/// Where compiled stages are kept between runs; <c>game/.source2/borealispasses</c> beside the engine's own caches unless
	/// set before the first compile.
	/// </summary>
	public string CacheFolder { get; set; }

	/// <summary>
	/// Load cooked shader files. Only a package mount behind the loading screen may convert pre-Borealis Source 2 shaders. Set false for
	/// source authoring or compiler tests (<c>-no-offline-shaders</c>). Missing and corrupt current data never compile implicitly.
	/// </summary>
	public bool UseOffline { get; set; } = !Environment.GetCommandLineArgs().Any( a => a.Equals( "-no-offline-shaders", StringComparison.OrdinalIgnoreCase ) );

	/// <summary>
	/// Told of each Slang compile here at run time, which the build's offline compile didn't cover (hotload, game code's
	/// shaders, package shaders), one line each with why and how long (<see cref="RuntimeShaderCompiles"/>). The console's
	/// output unless set.
	/// </summary>
	public Action<string> Info { get; set; } = message => Console.WriteLine( message );

	/// <summary>The engine's core content folder: the one with <c>shaders/sbox/pass.slangh</c>.</summary>
	string Core => core ??= content.Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) ) ?? content.Roots.FirstOrDefault()
		?? throw new InvalidOperationException( "No content folder to find the engine's shaders in" );

	string core;

	SlangCompiler Compiler( PassModule module = null )
	{
		if ( UseOffline && (module is null || !IsEmbedded( module.Path )) ) throw new InvalidOperationException( "Only outdated shaders may compile their embedded source. Rebuild current shader content with ShaderCompiler." );
		lock ( reported )
		{
			if ( compiler is not null ) return compiler;
			var game = Path.GetDirectoryName( Core );
			CompileZones.Install();
			RuntimeShaderCompiles.AddEngineFolder( Path.Combine( Core, "shaders" ) );
			RuntimeShaderCompiles.AddEngineFolder( Path.Combine( game, "addons" ) );
			// Without an editor that knows the game's projects, a device's mounted content is the game's: its shaders include each other's headers by their content path
			if ( SlangCompiler.ContentRoots.Count == 0 ) SlangCompiler.ContentRoots = content.Roots.Where( r => !File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) ).ToList();
			return compiler = new SlangCompiler( EngineFolders.NativeIn( game ), [Path.Combine( Core, "shaders" )] )
			{
				// Package stages have their own ABI-keyed cache. Never fall through to an authoring cache from a different ABI.
				CacheFolder = UseOffline ? null : CacheFolder ?? Path.Combine( game, ".source2", "borealispasses" ),
				UseOffline = false,
				// A module made from a package shader's embedded source never has a _c: told as such
				Compiled = compile => RuntimeShaderCompiles.Record( compile.Cause == RuntimeCompileCause.NoCompiled && IsEmbedded( compile.Path ) ? compile with { Cause = RuntimeCompileCause.EmbeddedSource } : compile, Info ),
				Warning = message => Info?.Invoke( $"Borealis.Vulkan: {message}" ),
				// Slang's uniformity check is a diagnostic and changes no code: off, unless asked for package shaders' modules
				ValidateUniformity = CheckEmbeddedUniformity,
				Unvalidated = CheckEmbeddedUniformity ? path => !IsEmbedded( path ) : null,
			};
		}
	}

	/// <summary>Reads core cooked shaders on a worker before the first draw; reads source modules only in authoring mode.</summary>
	public System.Threading.Tasks.Task Warm()
	{
		var core = Core;
		return System.Threading.Tasks.Task.Run( () =>
		{
			using var zone = Zones.PassModulesRead.Start();
			if ( UseOffline )
			{
				var folder = Path.Combine( core, "shaders" );
				if ( Directory.Exists( folder ) ) foreach ( var file in Directory.EnumerateFiles( folder, "*.shader_c", SearchOption.AllDirectories ) )
				{
					try
					{
						// Startup only reads current records. Package loading handles pre-Borealis Source 2 shaders.
						if ( PrecompiledShaderArchive.IsCompiled( file ) ) Precompiled.Describe( file );
					}
					catch ( Exception error ) when ( error is IOException or InvalidDataException or ShaderVersionException or UnauthorizedAccessException )
					{
						Info?.Invoke( $"Skipping shader warmup for '{file}': {error.Message}" );
					}
				}
				return;
			}
			foreach ( var file in WarmSources( core ) )
			{
				ModuleBeside( Path.ChangeExtension( file, ".shader_c" ) );

			}
		} );
	}

	/// <summary>The core Slang shaders <see cref="Warm"/> reads: every <c>.shader</c> under its shaders that's Slang by content.</summary>
	internal static IEnumerable<string> WarmSources( string core ) => ShaderFormat.SlangSources( Path.Combine( core, "shaders" ), SearchOption.AllDirectories );

	/// <summary>
	/// The authoring module beside a shader's source, or null in cooked mode. Its file is looked at again at most once a
	/// second and read again when it changed.
	/// </summary>
	public PassModule ModuleOf( ShaderFile shader )
	{
		if ( archivedModules.TryGetValue( shader, out var archived ) ) return archived;
		if ( shader.Outdated is not null ) return EmbeddedModule( shader );
		return UseOffline ? null : ModuleBeside( shader.Name );
	}

	static bool IncludesUnchanged( (string Path, DateTime Time, long Length)[] includes )
	{
		if ( includes is null ) return true;
		foreach ( var (file, time, length) in includes )
		{
			var info = new FileInfo( file );
			if ( !info.Exists || info.LastWriteTimeUtc != time || info.Length != length ) return false;
		}

		return true;
	}

	/// <summary>The pass module of a compiled file's path (the Slang <c>x.shader</c> for <c>x.shader_c</c>), or null.</summary>
	PassModule ModuleBeside( string compiledPath )
	{
		var path = SlangPathOf( compiledPath );
		// Capture the generation after SlangPathOf so files extracted by SlangOutput.SourceOf invalidate cached modules.
		var generation = FilesGeneration;
		var now = Environment.TickCount64;
		(DateTime Time, long Checked, long Generation, (string Path, DateTime Time, long Length)[] Includes, PassModule Module) cached;
		bool hasCached;
		lock ( modules )
		{
			hasCached = modules.TryGetValue( path, out cached );
			if ( hasCached && now - cached.Checked < 1000 && cached.Generation == generation ) return cached.Module;
		}

		var info = new FileInfo( path );
		if ( !info.Exists )
		{
			lock ( modules ) modules[path] = (default, now, generation, null, null);
			return null;
		}

		// Unchanged by its own time and (when shader files or extracted archives changed) its includes' times; a file that
		// was no module is read again once a shader file was written whatever its time says
		if ( hasCached && cached.Time == info.LastWriteTimeUtc && (cached.Module is not null || cached.Generation == generation) && (cached.Generation == generation || IncludesUnchanged( cached.Includes )) )
		{
			lock ( modules )
			{
				if ( modules.TryGetValue( path, out var current ) && ReferenceEquals( current.Module, cached.Module ) )
					modules[path] = current with { Checked = now, Generation = generation };
			}

			return cached.Module;
		}

		// Read outside the lock so a worker preloading one module cannot stall other lookups.
		string text;
		try
		{
			text = ShaderFormat.ModuleText( info.FullName, File.ReadAllText( path ) );
		}
		catch ( ShaderCompileException e )
		{
			bool first;
			lock ( reported ) first = reported.Add( $"{path}|{e.Errors}" );
			if ( first ) Error?.Invoke( $"{Path.GetFileName( path )}: {e.Errors}" );
			text = "";
		}

		var module = ShaderDeclaration.KindOf( text ) == ShaderModuleKind.Pass ? Kept( PassModule.FromText( info.FullName, text, IncludeFolders() ) ) : null;
		ReportNotes( Path.GetFileName( path ), text );
		module?.ReadDerived();
		var includes = module is null ? null : Stamps( module.StageSources() );
		lock ( modules ) modules[path] = (info.LastWriteTimeUtc, now, generation, includes, module);
		return module;
	}

	/// <inheritdoc/>
	public ShaderFile Describe( string compiledPath )
	{
		if ( UseOffline )
			return DescribePrecompiled( compiledPath );
		if ( ModuleBeside( compiledPath ) is not { } module ) return null;
		return DescribeModule( module, compiledPath );
	}

	/// <inheritdoc/>
	public ShaderFile Describe( string name, byte[] compiled )
	{
		try
		{
			return Precompiled.Describe( name, compiled );
		}
		catch ( ShaderVersionException e )
		{
			throw new InvalidDataException( e.Message, e );
		}
	}

	/// <inheritdoc/>
	public void Invalidate( string compiledPath )
	{
		if ( string.IsNullOrEmpty( compiledPath ) ) return;
		var full = Path.GetFullPath( compiledPath );
		precompiled?.Invalidate( full );
		slangPaths.TryRemove( compiledPath, out _ );
		slangPaths.TryRemove( full, out _ );
		var source = full.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ? full[..^2] : full;
		lock ( modules )
		{
			modules.Remove( full );
			modules.Remove( source );
		}
	}

	readonly ConditionalWeakTable<ShaderFile, PassModule> archivedModules = new();
	readonly ConditionalWeakTable<PassModule, ShaderFile> archivedShaders = new();

	bool UsesRuntimeTables( ShaderFile shader ) =>
		(shader is not null && precompiled?.Has( shader ) == true)
		|| (UseOffline && shader?.Outdated is null && (shader is null || !archivedModules.TryGetValue( shader, out _ )));

	ShaderFile DescribePrecompiled( string compiledPath )
	{
		if ( PrecompiledShaderArchive.IsCompiled( compiledPath ) )
		{
			try
			{
				return GameShaderArchives.Load( compiledPath, path => Precompiled.Describe( path, compiledPath ),
					() => Path.GetDirectoryName( Core ), pass: module => archivedShaders.GetValue( module, m =>
					{
						var shader = DescribeModule( m, compiledPath );
						archivedModules.Add( shader, m );
						return shader;
					} ) );
			}
			catch ( PackageShaderException e )
			{
				Error?.Invoke( e.Message );
				return null;
			}
		}
		if ( !File.Exists( compiledPath ) && compiledPath.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) && File.Exists( compiledPath[..^2] ) )
			throw new InvalidDataException( $"Precompiled shader '{compiledPath}' is missing. Rebuild the shader with ShaderCompiler; runtime shader compilation is disabled." );
		return null;
	}

	static ShaderFile DescribeModule( PassModule module, string compiledPath )
	{
		var features = module.Features.Select( ( f, i ) => new ShaderCombo { Name = f.Name, Min = f.Min, Max = f.Max, FeatureIndex = i, Strings = [] } ).ToArray();
		ShaderCombo Combo( PassCombo c, bool isStatic ) => new()
		{
			Name = c.Name,
			Min = c.Min,
			Max = c.Max,
			// Static combos that follow a feature take its value; the rest are the mode's (S_MODE_*) or the system's
			FeatureIndex = c.Feature is null ? -1 : module.Features.ToList().FindIndex( f => f.Name == c.Feature ),
			Source = isStatic && c.Feature is null && !c.Name.StartsWith( "S_MODE_", StringComparison.Ordinal ) ? 1 : 0,
			Strings = [],
		};

		// The GPU-driven form's combo is the module's own: only CompileGpuDriven sets it. A mode's combo no mode sets (an
		// include's S_MODE_DEPTH in a shader without a Depth mode) is always 0, and vfx leaves it out
		var modes = ResolvedModes( module );
		bool Settable( PassCombo c ) => module.Settable( c.Name );
		var programs = new List<(ShaderProgramType, ShaderCombo[], ShaderCombo[])>();
		foreach ( var (kind, type) in new[] { (StageKind.Vertex, ShaderProgramType.Vertex), (StageKind.Pixel, ShaderProgramType.Pixel), (StageKind.Compute, ShaderProgramType.Compute) } )
		{
			if ( !Describes( module, kind ) ) continue;
			var combos = module.Combos( kind );
			programs.Add( (type, combos.Where( c => c.Static && Settable( c ) ).Select( c => Combo( c, true ) ).ToArray(), combos.Where( c => !c.Static && c.Name != PassModule.GpuDrivenCombo ).Select( c => Combo( c, false ) ).ToArray()) );
		}

		// Its BoolAttribute declarations (ReadsSunShadowsOffSurfaces), which compiled combos would otherwise carry
		return ShaderFile.FromModule( compiledPath, modes, features, programs, () =>
		{
			var declared = new Dictionary<string, bool>( StringComparer.OrdinalIgnoreCase );
			foreach ( var (name, kind, value) in MaterialInputs.ReadAttributes( module, new Dictionary<string, int>() ) )
			{
				if ( kind == "Bool" && value is [var first, ..] ) declared.TryAdd( name, first != 0 );
			}

			return declared;
		} );
	}

	/// <inheritdoc/>
	public bool Skips( string compiledPath ) => Skip.Count > 0 && Skip.Contains( Path.GetFileName( compiledPath ).Split( '.' )[0] );

	/// <inheritdoc/>
	public ShaderFile DescribeStandalone( string compiledPath ) =>
		Skips( compiledPath ) ? null : UseOffline ? DescribePrecompiled( compiledPath ) : ModuleBeside( compiledPath ) is { Standalone: true } ? Describe( compiledPath ) : null;

	/// <inheritdoc/>
	public IReadOnlyCollection<string> BindingNames( ShaderFile shader ) => UsesRuntimeTables( shader ) ? Precompiled.BindingNames( shader ) : ModuleOf( shader )?.BindingNames() ?? [];

	/// <inheritdoc/>
	public bool HasGpuDriven( ShaderFile shader ) => !Skipped( shader ) && (UsesRuntimeTables( shader ) ? Precompiled.HasGpuDriven( shader ) : ModuleOf( shader ) is { } module && module.HasGpuDriven( StageKind.Vertex ));

	/// <inheritdoc/>
	public bool GpuDrivenReadsDrawIds( ShaderFile shader ) => UsesRuntimeTables( shader ) ? Precompiled.GpuDrivenReadsDrawIds( shader ) : ModuleOf( shader ) is { } module
		&& (bool)readsDrawIds.GetValue( module, static m => m.GeneratesGpuDriven && EmbeddedGpuDriven.ReadsDrawIds( m.Text ) );

	readonly ConditionalWeakTable<PassModule, object> readsDrawIds = new();

	/// <inheritdoc/>
	public ModuleProgram CompileGpuDriven( ShaderFile shader, ShaderMode mode, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos, Func<string, int?> attributes ) =>
		Compile( shader, mode, features, dynamicCombos, attributes, gpuDriven: true );

	/// <summary>
	/// A module's modes, from the <c>// MODES:</c> lines its <c>.shader</c>'s MODES block became (<c>Depth( S_MODE_DEPTH );</c>
	/// sets that combo, <c>ToolsWireframe( "tools_wireframe.shader" );</c> names a fallback); <c>Default</c> without any.
	/// </summary>
	internal static IReadOnlyList<ShaderMode> Modes( string text ) =>
		Modes( System.Text.RegularExpressions.Regex.Matches( text, @"^[ \t]*//[ \t]*MODES:[ \t]*(?<name>\w+)[ \t]*\((?<args>[^)]*)\)", System.Text.RegularExpressions.RegexOptions.Multiline )
			.Select( m => (m.Groups["name"].Value, m.Groups["args"].Value.Split( ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries )) ).ToList() );

	static IReadOnlyList<ShaderMode> ResolvedModes( PassModule module )
	{
		var modes = module.Standalone ? Modes( module.Modes ) : Modes( module.Text );

		// A mode that names no combo sets its own where the module has one (Depth sets S_MODE_DEPTH), as vfx does
		var statics = new[] { StageKind.Vertex, StageKind.Pixel, StageKind.Compute }.SelectMany( k => module.Combos( k ) ).Where( c => c.Static ).Select( c => c.Name ).ToHashSet( StringComparer.Ordinal );
		return [.. modes.Select( m => m.Settings.Length == 0 && string.IsNullOrEmpty( m.Fallback ) && statics.Contains( $"S_MODE_{m.Name.ToUpperInvariant()}" )
			? new ShaderMode { Name = m.Name, Fallback = "", Settings = [($"S_MODE_{m.Name.ToUpperInvariant()}", 1)] }
			: m )];
	}

	/// <summary>
	/// Modes from their names and arguments (a standalone module's <c>Mode( ... )</c> declarations): a combo name sets that
	/// combo (<c>S_MODE_DEPTH</c>), a quoted name is a fallback shader; <c>Default</c> without any.
	/// </summary>
	internal static IReadOnlyList<ShaderMode> Modes( IReadOnlyList<(string Name, string[] Arguments)> declared )
	{
		var modes = new List<ShaderMode>();
		foreach ( var (name, arguments) in declared )
		{
			var fallback = "";
			var settings = new List<(string, int)>();
			foreach ( var argument in arguments )
			{
				if ( argument.StartsWith( '"' ) ) fallback = argument.Trim( '"' );
				else settings.Add( (argument, 1) );
			}

			modes.Add( new ShaderMode { Name = name, Fallback = fallback, Settings = [.. settings] } );
		}

		return modes.Count > 0 ? modes : [new ShaderMode { Name = "Default", Fallback = "", Settings = [] }];
	}

	readonly ConditionalWeakTable<ShaderFile, System.Runtime.CompilerServices.StrongBox<PassModule>> embedded = new();

	/// <summary>
	/// Whether a shader an older engine compiled (<see cref="ShaderFile.Outdated"/>, a package's) draws from a module made
	/// from the source embedded in it (on), prepared during package loading. It draws the error shader when the module doesn't
	/// compile, or with this off (<c>-no-embedded-modules</c>, for comparisons).
	/// </summary>
	public bool FromEmbeddedSource { get; set; } = !Environment.GetCommandLineArgs().Any( a => a.Equals( "-no-embedded-modules", StringComparison.OrdinalIgnoreCase ) );

	/// <summary>
	/// Where modules made from shaders' embedded source are written, by name and contents, for the compiler to read and
	/// for looking at; <c>game/.source2/borealisembedded</c> unless set before the first.
	/// </summary>
	public string EmbeddedFolder { get; set; }

	/// <summary>
	/// Whether modules made from package shaders' embedded source compile with Slang's uniformity check
	/// (<see cref="SlangCompiler.ValidateUniformity"/>; off, as every other compile). For measuring what the check costs at
	/// load (<c>borealislab -package-load-check</c>); set before the first compile.
	/// </summary>
	public bool CheckEmbeddedUniformity { get; set; }

	/// <summary>
	/// Returns the cached module built from the shader's embedded source or its stand-in. Returns null if conversion
	/// cannot produce a module. <see cref="ReportOf"/> retains the conversion findings.
	/// </summary>
	PassModule EmbeddedModule( ShaderFile shader )
	{
		if ( shader?.Outdated is null || !FromEmbeddedSource ) return null;
		if ( embedded.TryGetValue( shader, out var known ) ) return known.Value;
		var folders = IncludeFolders();
		var (file, report) = Conversion( shader, !UseOffline && StandIns, folders );
		bool first;
		lock ( reported ) first = reported.Add( shader.Outdated );
		if ( first ) Info?.Invoke( $"Borealis.Vulkan: {shader.Outdated}. This package needs converted SPIR-V." );
		Tell( report );
		fileReports.AddOrUpdate( shader, report );
		if ( report.Module is null ) return null;
		return embedded.GetValue( shader, _ => new( MakeEmbedded( file, report, folders, shader.PackageIdentity ) ) ).Value;
	}

	/// <summary>
	/// Reports shader conversion results for the runtime and shader corpus. When enabled, a stand-in can supply
	/// missing embedded source.
	/// </summary>
	public static (string FileName, ConversionReport Report) Conversion( ShaderFile shader, bool standIns, IReadOnlyList<string> includeFolders )
	{
		var name = Path.GetFileName( shader.Name ?? "" );
		var embeddedSource = shader.EmbeddedSource;
		var source = embeddedSource ?? (standIns ? StandInSource( shader ) : null);
		var kind = embeddedSource is not null ? ConversionSource.Embedded : source is not null ? ConversionSource.StandIn : ConversionSource.None;
		var problem = shader.EmbeddedSourceProblem;
		if ( source is null )
			return (null, ConversionReport.Of( name, kind, null, includeFolders, problem, standIns ? "it has no embedded source, and no pixel stage for a stand-in" : "it has no embedded source" ));
		if ( PassConverter.RefuseEmbedded( source ) is { } refused ) return (null, ConversionReport.Of( name, kind, null, includeFolders, problem, refused ));

		var (file, text) = EmbeddedModuleFile( shader, source, includeFolders );
		return (file, ConversionReport.Of( name, kind, text, includeFolders, problem ));
	}

	readonly ConditionalWeakTable<PassModule, ConversionReport> reports = new();

	// Each file's own report: files with the same module text (two stand-ins) can differ in why their source wasn't used
	readonly ConditionalWeakTable<ShaderFile, ConversionReport> fileReports = new();

	/// <summary>
	/// What converting an outdated shader found (<see cref="Conversion"/>), as its module was made; null for a shader that
	/// isn't outdated, or with <see cref="FromEmbeddedSource"/> off.
	/// </summary>
	public ConversionReport ReportOf( ShaderFile shader )
	{
		if ( shader?.Outdated is null || !FromEmbeddedSource ) return null;
		EmbeddedModule( shader );
		if ( fileReports.TryGetValue( shader, out var report ) ) return report;
		return Conversion( shader, StandIns, IncludeFolders() ).Report;
	}

	/// <summary>
	/// A conversion's findings, each told once per shader: a damaged embedded source as an error (the package's file is
	/// broken, and draws a stand-in), the rest (notes, includes not found, why there's no module) as information.
	/// </summary>
	void Tell( ConversionReport report )
	{
		foreach ( var finding in report.Findings() )
		{
			bool first;
			lock ( reported ) first = reported.Add( $"{report.Shader}|{finding}" );
			if ( !first ) continue;
			if ( finding == report.SourceProblem ) Error?.Invoke( $"{report.Shader}: {finding}{(report.Source == ConversionSource.StandIn ? ", so it draws a stand-in" : "")}" );
			else Info?.Invoke( $"Borealis.Vulkan: {report.Shader}: {finding}" );
		}
	}

	/// <summary>
	/// Whether an outdated shader with no embedded source draws with a stand-in (<see cref="StandInSource"/>) rather than the
	/// error shader; off with <c>-no-shader-standins</c>, for comparisons.
	/// </summary>
	public bool StandIns { get; set; } = !Environment.GetCommandLineArgs().Any( a => a.Equals( "-no-shader-standins", StringComparison.OrdinalIgnoreCase ) );

	/// <summary>
	/// Chooses a stand-in for a shader without embedded source. Textured material shaders use a lit material with their
	/// colour texture. Other pixel shaders and projected decals draw nothing. Compute-only shaders have no stand-in.
	/// </summary>
	public static IReadOnlyDictionary<string, string> StandInSource( ShaderFile shader )
	{
		if ( shader?[ShaderProgramType.Pixel] is not { } pixel ) return null;
		var inputs = shader[ShaderProgramType.Vertex]?.InputSignatures.SelectMany( s => s ) ?? [];
		var material = (shader.Features?.StaticCombos.Length ?? 0) > 0 || inputs.Any( e => (e.D3DSemantic ?? "").Contains( "NORMAL", StringComparison.OrdinalIgnoreCase ) || (e.Semantic ?? "").Contains( "Normal", StringComparison.OrdinalIgnoreCase ) );

		var textures = pixel.Variables.Where( v => v.Type == VariableType.Texture2D && v.Source == VariableSource.Material && v.Name.StartsWith( "g_t", StringComparison.Ordinal ) ).Select( v => v.Name ).Distinct().ToList();
		var color = textures.FirstOrDefault( t => t == "g_tColor" )
			?? textures.FirstOrDefault( t => System.Text.RegularExpressions.Regex.IsMatch( t, "color|colour|albedo|diffuse|base|main", System.Text.RegularExpressions.RegexOptions.IgnoreCase ) )
			?? textures.FirstOrDefault();
		// Decal headers do not distinguish projected decals from other materials. Drawing a decal's box opaque would cover
		// the scene.
		var decal = Path.GetFileName( shader.Name ?? "" ).Contains( "decal", StringComparison.OrdinalIgnoreCase );
		return PassConverter.StandIn( material && color is not null && !decal, color );
	}

	/// <summary>
	/// Builds the module text and content-hashed file name used by both <see cref="EmbeddedFolder"/> and
	/// <see cref="CompileEmbeddedOfflineAsync"/>.
	/// </summary>
	public static (string FileName, string Text) EmbeddedModuleFile( ShaderFile shader, IReadOnlyDictionary<string, string> source, IReadOnlyList<string> includeFolders = null )
	{
		// A package's file is name.hash.shader_c
		var stem = System.Text.RegularExpressions.Regex.Replace( Path.GetFileName( shader.Name ).Split( '.' )[0], "[^a-zA-Z0-9_]", "_" );
		var features = (shader.Features?.StaticCombos ?? []).Select( c => (c.Name, c.Min, c.Max) );
		var text = PassConverter.FromEmbedded( WithFeatureVariables( shader, source ), features, stem, Found( includeFolders ) );
		var hash = CompileCache.Hash( text )[..16].ToLowerInvariant();
		return ($"{stem}.{hash}.shader", text);
	}

	/// <summary>
	/// Writes the module from an outdated shader's embedded source and compiles its supported stage combinations beside
	/// it. Returns null and logs the reason if the shader cannot supply a module.
	/// </summary>
	public static async Task<OfflineResult?> CompileEmbeddedOfflineAsync( string compiledFile, string folder, SlangCompiler compiler, Action<string> log = null )
	{
		ShaderFile shader;
		try
		{
			shader = global::Borealis.Source2.Shaders.Source2ShaderReader.LoadOutdated( compiledFile );
		}
		catch ( Exception e ) when ( e is InvalidDataException or IOException or EndOfStreamException )
		{
			log?.Invoke( $"{Path.GetFileName( compiledFile )}: unreadable, {e.Message}" );
			return null;
		}

		if ( shader.Outdated is null || shader.EmbeddedSource is not { } source || PassConverter.RefuseEmbedded( source ) is not null )
		{
			log?.Invoke( $"{Path.GetFileName( compiledFile )}: no module to compile{(shader.Outdated is null ? " (not outdated)" : "")}" );
			return null;
		}

		var (name, text) = EmbeddedModuleFile( shader, source, [.. SlangCompiler.ContentFolders( SlangCompiler.ContentRoots )] );
		Directory.CreateDirectory( folder );
		var path = Path.Combine( folder, name );
		if ( !File.Exists( path ) ) File.WriteAllText( path, text );
		// Include vertex variants for devices without vertex wave operations.
		return await OfflineShaders.CompileArchive( compiler, path, Path.Combine( folder, Path.GetFileName( compiledFile ) ), folder, log ).ConfigureAwait( false );
	}

	/// <summary>Whether an include is in one of <paramref name="folders"/>; null (nothing is) without any.</summary>
	internal static Func<string, bool> Found( IReadOnlyList<string> folders ) =>
		folders is not { Count: > 0 } ? null : include => folders.Any( f => File.Exists( Path.Combine( f, include ) ) );

	/// <summary>Returns the compiler's include folders in search order, starting with core shaders.</summary>
	internal IReadOnlyList<string> IncludeFolders()
	{
		var roots = SlangCompiler.ContentRoots.Count > 0 ? SlangCompiler.ContentRoots : content.Roots;
		return [Path.Combine( Core, "shaders" ), .. SlangCompiler.ContentFolders( roots )];
	}

	PassModule MakeEmbedded( string name, ConversionReport report, IReadOnlyList<string> folders, string identity )
	{
		var text = report.Module;
		var folder = EmbeddedFolder ?? Path.Combine( Path.GetDirectoryName( Core ), ".source2", "borealisembedded" );
		var path = Path.Combine( folder, name );

		try
		{
			Directory.CreateDirectory( folder );
			if ( !File.Exists( path ) ) File.WriteAllText( path, text );
		}
		catch ( IOException )
		{
			// Another process is writing the same module
		}
		catch ( UnauthorizedAccessException )
		{
		}

		lock ( embeddedPaths )
		{
			embeddedPaths.Add( Path.GetFullPath( path ) );
			if ( embeddedModules.TryGetValue( path, out var weak ) && weak.TryGetTarget( out var known ) && known.Text == text && known.PackageIdentity == identity ) return known;
		}

		var module = Kept( UseOffline ? PassModule.FromArchive( path, text, folders, null ) : PassModule.FromText( path, text, folders ) );
		module.PackageIdentity = identity;
		reports.AddOrUpdate( module, report );
		lock ( embeddedPaths ) embeddedModules[path] = new( module );
		return module;
	}

	readonly HashSet<string> embeddedPaths = new( StringComparer.OrdinalIgnoreCase );

	// Share a parsed module between mount compilation and draws of the same package shader.
	readonly Dictionary<string, WeakReference<PassModule>> embeddedModules = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// What converting an older shader left out or stubbed (<see cref="PassConverter.Notes"/>: a dropped geometry stage), said
	/// once per shader and note.
	/// </summary>
	void ReportNotes( string name, string module )
	{
		foreach ( var note in PassConverter.Notes( module ) )
		{
			bool first;
			lock ( reported ) first = reported.Add( $"{name}|{note}" );
			if ( first ) Info?.Invoke( $"Borealis.Vulkan: {name}: {note}" );
		}
	}

	/// <summary>Whether the module at <paramref name="path"/> was made from a shader's embedded source (<see cref="MakeEmbedded"/>).</summary>
	bool IsEmbedded( string path )
	{
		lock ( embeddedPaths ) return embeddedPaths.Contains( Path.GetFullPath( path ) );
	}

	/// <summary>
	/// A module made here, keeping what's read from its preprocessed lines beside the compiled stages
	/// (<see cref="PassModule.DerivedCacheFolder"/>).
	/// </summary>
	PassModule Kept( PassModule module )
	{
		if ( KeepDerivedReads ) module.DerivedCacheFolder = DerivedFolder;
		return module;
	}

	/// <summary>Where modules made here keep what's read from their preprocessed lines (<see cref="PassModule.DerivedCacheFolder"/>).</summary>
	string DerivedFolder => Path.Combine( CacheFolder ?? Path.Combine( Path.GetDirectoryName( Core ), ".source2", "borealispasses" ), "derived" );

	/// <summary>Whether modules keep their reads between runs; off with <c>-no-derived-reads</c>, for comparisons.</summary>
	public static bool KeepDerivedReads { get; set; } = !Environment.GetCommandLineArgs().Any( a => a.Equals( "-no-derived-reads", StringComparison.OrdinalIgnoreCase ) );

	/// <inheritdoc/>
	public bool Has( ShaderFile shader ) => !Skipped( shader ) && (UsesRuntimeTables( shader ) ? Precompiled.Has( shader ) : ModuleOf( shader ) is not null);

	/// <inheritdoc/>
	/// <remarks>
	/// A module whose active sources include the engine's model vertex and pixel shading (<c>common/vertex.hlsl</c> +
	/// <c>common/pixel.hlsl</c> or <c>sbox/vertex.slangh</c> + <c>sbox/pixel.slangh</c>): standard mesh materials and mounted
	/// shaders like <c>vertexlitgeneric</c>, not terrain (its own vertex input), sky or post-processing.
	/// </remarks>
	public bool CoveredByStandardSurface( ShaderFile shader ) => UsesRuntimeTables( shader ) ? Precompiled.CoveredByStandardSurface( shader ) : ModuleOf( shader ) is { UsesStandardSurface: true };

	/// <summary>Dynamic combos supplied by cooked generic uniforms, for warming shared pipeline stand-ins.</summary>
	internal IReadOnlyCollection<string> GenericRuntimeCombos( ShaderFile shader ) => archivedModules.TryGetValue( shader, out var module )
		? Kinds.SelectMany( k => module.Generic( k )?.Runtime ?? [] ).Distinct().ToArray()
		: Precompiled.GenericRuntimeCombos( shader );

	/// <summary>
	/// Shaders drawn from their <c>.shader_c</c> although they have a module, by file name without extension, for finding
	/// which module a difference comes from: <c>-no-slang-pass a,b</c> on the command line, or set here.
	/// </summary>
	public HashSet<string> Skip { get; } = new( (Environment.GetCommandLineArgs().SkipWhile( a => !a.Equals( "-no-slang-pass", StringComparison.OrdinalIgnoreCase ) ).Skip( 1 ).FirstOrDefault() ?? "")
		.Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ), StringComparer.OrdinalIgnoreCase );

	readonly HashSet<string> used = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>The modules variants were asked of so far, by file name.</summary>
	public IReadOnlyCollection<string> Used
	{
		get
		{
			lock ( used ) return [.. used];
		}
	}

	/// <summary>Print a line the first time each module draws (<c>-log-slang-passes</c>), to see which a run used.</summary>
	public static bool LogUse { get; set; } = Environment.GetCommandLineArgs().Any( a => a.Equals( "-log-slang-passes", StringComparison.OrdinalIgnoreCase ) );

	bool Skipped( ShaderFile shader ) => Skip.Count > 0 && Skip.Contains( Path.GetFileName( shader.Name ).Split( '.' )[0] );

	/// <summary>
	/// Whether a module's description has a program for the stage: one its combos' extremes find, or one only some values
	/// have where the module isn't of the other kind (a compute stage beside found vertex or pixel ones, or the reverse, is a
	/// definition in an include, not what the module is).
	/// </summary>
	static bool Describes( PassModule module, StageKind kind )
	{
		if ( module.Found( kind ) ) return true;
		if ( !module.Has( kind ) ) return false;
		return kind == StageKind.Compute ? !module.Found( StageKind.Vertex ) && !module.Found( StageKind.Pixel ) : !module.Found( StageKind.Compute );
	}

	/// <inheritdoc/>
	public ModuleProgram Compile( ShaderFile shader, ShaderMode mode, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos, Func<string, int?> attributes ) =>
		Compile( shader, mode, features, dynamicCombos, attributes, gpuDriven: false );

	/// <inheritdoc/>
	public ModuleProgram CompileGeneric( ShaderFile shader, ShaderMode mode, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos, Func<string, int?> attributes, bool wait = false ) =>
		Compile( shader, mode, features, dynamicCombos, attributes, gpuDriven: false, generic: true, waitGeneric: wait );

	ModuleProgram Compile( ShaderFile shader, ShaderMode mode, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos, Func<string, int?> attributes, bool gpuDriven, bool generic = false, bool waitGeneric = false )
	{
		if ( UsesRuntimeTables( shader ) ) return generic ? Precompiled.CompileGeneric( shader, mode, features, dynamicCombos, attributes, waitGeneric ) : gpuDriven
			? Precompiled.CompileGpuDriven( shader, mode, features, dynamicCombos, attributes )
			: Precompiled.Compile( shader, mode, features, dynamicCombos, attributes );
		var module = ModuleOf( shader );
		if ( module is null ) return null;
		var anyGeneric = false;

		var featureValues = FeatureValues( module, shader, features );
		var settings = Settings( mode );

		// Its GPU-driven form needs one for the vertex stage; compute and mesh pipelines have none. A compute or mesh entry only
		// some values have counts where these values have it
		bool HasFor( StageKind kind ) => module.Found( kind ) || (module.Has( kind ) && module.Has( kind, StageValues( module, kind, settings, featureValues, dynamicCombos ) ));
		if ( gpuDriven && (!module.HasGpuDriven( StageKind.Vertex ) || HasFor( StageKind.Compute ) || HasFor( StageKind.Mesh )) ) return null;

		// The GPU-driven form sets its define; a CPU-driven variant never does
		var asked = dynamicCombos;
		if ( module.HasGpuDriven( StageKind.Vertex ) || module.HasGpuDriven( StageKind.Pixel ) )
			dynamicCombos = name => name == PassModule.GpuDrivenCombo ? (gpuDriven ? 1 : 0) : asked?.Invoke( name );
		lock ( used )
		{
			if ( used.Add( Path.GetFileNameWithoutExtension( module.Path ) ) && LogUse ) Console.WriteLine( $"Borealis.Vulkan: {Path.GetFileName( module.Path )} draws {Path.GetFileName( shader.Name )}" );
		}

		var waiting = false;
		var samplerKey = "";
		ModuleStage Stage( StageKind kind, out Dictionary<string, int> values, bool start = false )
		{
			values = null;
			var stageModule = module;
			if ( !module.MayHave( kind ) ) return null;
			// A GPU-driven form where the stage's condition doesn't hold for the values asked (a skinned draw's) is none at all,
			// even where other rules would take those values back
			if ( gpuDriven && module.HasGpuDriven( kind ) && !module.GpuDrivenAllows( kind, AskedValues( module, kind, settings, featureValues, dynamicCombos ) ) ) throw new NoGpuDrivenForm();
			values = StageValues( module, kind, settings, featureValues, dynamicCombos );
			if ( gpuDriven && module.HasGpuDriven( kind ) && !module.Allows( kind, values ) ) throw new NoGpuDrivenForm();

			// No entry point with these values (a depth pass without a pixel shader): a stage with no code, for the render states
			if ( !module.Has( kind, values ) ) return kind == StageKind.Pixel ? new ModuleStage { Type = ShaderProgramType.Pixel, Name = $"{Path.GetFileName( module.Path )} pixel (none)" } : null;

			// Some devices lack vertex-stage wave operations. Their vertex variants must compile with the fallback define.
			if ( kind == StageKind.Vertex && !VertexWaves ) values[NoVertexWaves] = 1;

			// The generic form compiles without the combos it reads at run time; the values stay whole for its render states
			var compileValues = values;
			if ( generic && module.Generic( kind ) is { } form )
			{
				stageModule = form.Module;
				compileValues = new Dictionary<string, int>( values, StringComparer.Ordinal );
				foreach ( var combo in form.Runtime ) compileValues.Remove( combo );
				anyGeneric = true;
			}

			if ( start )
			{
				waiting |= Start( stageModule, kind, compileValues ) is { IsCompleted: false };
				return null;
			}

			var stage = Compiled( shader, stageModule, kind, compileValues, attributes, featureValues, out var featureKey, out var build );
			if ( featureKey is not null ) samplerKey += $"{kind}:{featureKey}|";
			// Which compile of the stage: one made again after an include changed is a variant of its own
			if ( build != 0 ) samplerKey += $"{kind}#{build}|";
			return stage;
		}

		try
		{
			// Every stage it needs compiles at once, on the compile threads; then each is waited for in turn, or, in the
			// background, none is: the shader's programs draw until they're done. Drawn unseen, nothing draws meanwhile
			foreach ( var kind in Kinds ) Stage( kind, out _, start: true );

			// A generic form only where a stage reads a combo at run time: otherwise it's the variant itself
			if ( generic && !anyGeneric ) return null;
			if ( waiting && UseOffline ) return ModuleProgram.Pending;
			if ( generic && waiting && !waitGeneric ) return ModuleProgram.Pending;
			if ( waiting && !generic && !Borealis( module ) && waitingHere == 0 && System.Threading.Volatile.Read( ref waitingAll ) == 0 && (System.Threading.Volatile.Read( ref unseen ) > 0 || (CompileInBackground && (!shader.ModuleOnly || (!module.MayHave( StageKind.Compute ) && (RedrawnEveryFrame.Active || module.UsesStandardSurface))))) )
			{
				System.Threading.Interlocked.Increment( ref pendingAsks );
				return ModuleProgram.Pending;
			}
			var vertex = Stage( StageKind.Vertex, out var vertexValues );
			if ( vertex?.Spirv is not null && module.Expansion( vertexValues ) is { } expansion )
				vertex = Copy( vertex, expansion: PrimitiveExpansion.Parse( expansion.From, expansion.Vertices, expansion.Topology ) );
			var pixel = Stage( StageKind.Pixel, out var pixelValues );
			var compute = Stage( StageKind.Compute, out _ );
			var task = Stage( StageKind.Task, out _ );
			var mesh = Stage( StageKind.Mesh, out _ );
			if ( pixel is not null )
			{
				var all = new Dictionary<string, int>( pixelValues );
				foreach ( var (name, value) in featureValues ) all[name] = value;
				pixel = Copy( pixel, renderStates: Literals( module.RenderStates( all ) ) );
			}

			return new ModuleProgram
			{
				Vertex = vertex,
				Pixel = pixel,
				Compute = compute,
				Task = task,
				Mesh = mesh,
				Key = $"{module.Text.GetHashCode()}|{(gpuDriven ? "gpudriven|" : generic ? "generic|" : "")}{vertex?.Name}|{pixel?.Name}|{compute?.Name}|{task?.Name}|{mesh?.Name}|{Key( pixel?.RenderStates )}|{Key( vertex )}{Key( pixel )}{Key( compute )}{Key( task )}{Key( mesh )}{samplerKey}",
			};
		}
		catch ( NoGpuDrivenForm )
		{
			return null;
		}
		catch ( ShaderCompileException e )
		{
			// Older archives may contain only the specific CPU stages.
			if ( module.Archive is not null && (generic || gpuDriven) ) return null;
			bool first;
			lock ( reported ) first = reported.Add( $"{module.Path}|{e.Errors}" );
			if ( generic )
			{
				if ( first ) Info?.Invoke( $"Borealis.Vulkan: {Path.GetFileName( shader.Name )} has no stand-in: its generic form doesn't compile: {e.Errors}" );
				return null;
			}

			// One made from a package's embedded source says why its draws stay CPU-driven (what it can't express), as information
			if ( first && gpuDriven && module.GeneratesGpuDriven ) Info?.Invoke( $"Borealis.Vulkan: {Path.GetFileName( shader.Name )} draws CPU-driven: its GPU-driven form doesn't compile: {e.Errors}" );
			else if ( first && gpuDriven ) Error?.Invoke( $"{Path.GetFileName( module.Path )}'s GPU-driven form doesn't compile, so {Path.GetFileName( shader.Name )}'s GPU-driven draws stay CPU-driven: {e.Errors}" );
			else if ( first ) Error?.Invoke( $"{Path.GetFileName( module.Path )} doesn't compile, so {Path.GetFileName( shader.Name )} {(shader.Outdated is null ? "draws from its compiled programs" : "draws the error shader")}: {e.Errors}" );
			return null;
		}
	}

	/// <summary>Thrown out of a stage's lookup when its GPU-driven form's condition doesn't hold for the values asked.</summary>
	sealed class NoGpuDrivenForm : Exception;

	/// <inheritdoc/>
	public IReadOnlyList<(int State, ShaderVariable Variable)> PixelRenderStates( ShaderFile shader, ShaderMode mode, ReadOnlySpan<int> features )
	{
		if ( UsesRuntimeTables( shader ) ) return Precompiled.PixelRenderStates( shader, mode, features );
		var module = ModuleOf( shader );
		if ( module is null ) return null;
		if ( !module.MayHave( StageKind.Pixel ) ) return [];

		var featureValues = FeatureValues( module, shader, features );
		var values = StageValues( module, StageKind.Pixel, Settings( mode ), featureValues, null );
		foreach ( var (name, value) in featureValues ) values[name] = value;
		return Literals( module.RenderStates( values ) );
	}

	/// <summary>A module's features by name, for static combos that follow them and render states that read them.</summary>
	static Dictionary<string, int> FeatureValues( PassModule module, ShaderFile shader, ReadOnlySpan<int> features )
	{
		var values = new Dictionary<string, int>( StringComparer.Ordinal );
		foreach ( var feature in module.Features )
		{
			var index = shader.FeatureIndex( feature.Name );
			values[feature.Name] = index >= 0 && index < features.Length ? features[index] : feature.Min;
		}

		return values;
	}

	/// <summary>The combo values a mode sets (<c>S_MODE_*</c>).</summary>
	static Dictionary<string, int> Settings( ShaderMode mode )
	{
		var settings = new Dictionary<string, int>( StringComparer.Ordinal );
		foreach ( var (combo, value) in mode.Settings ?? [] ) settings[combo] = value;
		return settings;
	}

	/// <summary>A stage's combo values: the mode's settings, static combos from features, dynamic ones as asked.</summary>
	static Dictionary<string, int> StageValues( PassModule module, StageKind kind, Dictionary<string, int> settings, Dictionary<string, int> featureValues, Func<string, int?> dynamicCombos )
	{
		var values = AskedValues( module, kind, settings, featureValues, dynamicCombos );

		// Static combos the rules forbid together (tools_wireframe's Allow1( S_MODE_DEPTH, S_TRANSLUCENT ) in Depth mode) weren't
		// compiled by vfx: the features' combos go back to their first values, the last first, until the rules allow them, as
		// a compiled program's lookup takes the features back (ShaderLibrary.Allowed). A translucent material's depth pass is
		// then an opaque one, which writes depth
		if ( !module.AllowsStatic( kind, values ) )
		{
			var combos = module.Combos( kind );
			for ( int i = combos.Count - 1; i >= 0 && !module.AllowsStatic( kind, values ); i-- )
			{
				var combo = combos[i];
				if ( combo.Static && combo.Feature is not null && !settings.ContainsKey( combo.Name ) ) values[combo.Name] = combo.Min;
			}
		}

		// Combo values the rules forbid weren't compiled by vfx: those draw the first dynamic combo, as a compiled program's lookup does.
		// The GPU-driven form's define stays: whether it's allowed is its own rule's, checked by the caller
		if ( !module.Allows( kind, values ) )
		{
			foreach ( var combo in module.Combos( kind ) )
			{
				if ( !combo.Static && !settings.ContainsKey( combo.Name ) && combo.Name != PassModule.GpuDrivenCombo ) values[combo.Name] = combo.Min;
			}
		}

		return values;
	}

	/// <summary>A stage's combo values as asked, before its rules: the mode's settings, static combos from features, dynamic ones.</summary>
	static Dictionary<string, int> AskedValues( PassModule module, StageKind kind, Dictionary<string, int> settings, Dictionary<string, int> featureValues, Func<string, int?> dynamicCombos )
	{
		var values = new Dictionary<string, int>( settings, StringComparer.Ordinal );
		foreach ( var combo in module.Combos( kind ) )
		{
			int value;
			if ( settings.TryGetValue( combo.Name, out var set ) ) value = set;
			else if ( combo.Static ) value = combo.Feature is not null && featureValues.TryGetValue( combo.Feature, out var f ) ? f : combo.Min;
			else value = dynamicCombos?.Invoke( combo.Name ) ?? combo.Min;
			values[combo.Name] = Math.Clamp( value, combo.Min, combo.Max );
		}

		return values;
	}

	static string Key( IReadOnlyList<(int State, ShaderVariable Variable)> states ) => states is null ? "" : string.Join( ',', states.Select( s => $"{s.State}={s.Variable.FloatDefault[0]}" ) );

	static string Key( ModuleStage stage ) => stage is null ? "|" : string.Join( ',', stage.Constants.Select( c => $"{c.Id}={c.Value}" ) ) + "|";

	static readonly StageKind[] Kinds = [StageKind.Vertex, StageKind.Pixel, StageKind.Compute, StageKind.Task, StageKind.Mesh];

	/// <summary>
	/// Borealis's own passes (<c>borealis_*</c>: GPU-driven culling, ids, shadow tiles): waited for even in the background,
	/// since the draws that follow read exactly what they write, and their compiled programs may be older than the module.
	/// </summary>
	static bool Borealis( PassModule module ) => Path.GetFileName( module.Path ).StartsWith( "borealis_", StringComparison.OrdinalIgnoreCase );

	static string StageKey( PassModule module, StageKind kind, Dictionary<string, int> values )
	{
		// Made once per module, stage and distinct values: each draw's variant asks with values made again
		var known = stageKeys.GetValue( module, static _ => new() );
		var valuesKey = module.KeyOf( values );
		return known.TryGetValue( (kind, valuesKey), out var key ) ? key : known.GetOrAdd( (kind, valuesKey), $"{module.Path}|{module.Text.GetHashCode()}|{kind}|{valuesKey}" );
	}

	static readonly ConditionalWeakTable<PassModule, System.Collections.Concurrent.ConcurrentDictionary<(StageKind, string), string>> stageKeys = new();

	/// <summary>
	/// Start compiling a stage on the compile threads unless it's compiled, failed or compiling; its task. A draw's ask
	/// (<paramref name="asked"/>) is kept for the next run's <see cref="Prewarm"/>, and moves the stage ahead of every
	/// background compile (<paramref name="priority"/>: a mount's or a prewarm's) when one is already queued for it.
	/// </summary>
	internal Task<CompiledPassStage> Start( PassModule module, StageKind kind, Dictionary<string, int> values, bool asked = true, CompilePriority priority = null, bool forMount = false, Func<bool> loading = null )
	{
		var key = StageKey( module, kind, values );
		if ( asked && !UseOffline ) Remember( key, module, kind, values );
		var generation = FilesGeneration;
		lock ( stages )
		{
			if ( forMount && UseOffline && loading?.Invoke() == true )
			{
				// A draw before mount may have reported a cache miss. It must not poison the next load.
				failed.Remove( key );
				if ( running.TryGetValue( key, out var previous ) && previous.IsFaulted ) running.Remove( key );
			}
			if ( stages.ContainsKey( key ) || Failure( key ) is not null ) return null;
			if ( running.TryGetValue( key, out var known ) )
			{
				// One that failed before a shader file was written (a stage started beside another that failed first, never
				// waited for) compiles again rather than giving its old failure
				if ( !(known.IsFaulted && runningSince.GetValueOrDefault( key ) != generation) )
				{
					if ( asked && priorities.TryGetValue( known, out var queued ) ) queued.Urgent = true;
					return known;
				}

				running.Remove( key );
				runningSince.Remove( key );
			}
		}

		// Reserve the stage before starting disk or compiler work outside the lock so mounts and draws share a task.
		var reserved = new TaskCompletionSource<CompiledPassStage>( TaskCreationOptions.RunContinuationsAsynchronously );
		lock ( stages )
		{
			if ( stages.ContainsKey( key ) || failed.ContainsKey( key ) ) return null;
			if ( running.TryGetValue( key, out var raced ) && !(raced.IsFaulted && runningSince.GetValueOrDefault( key ) != generation) )
			{
				if ( asked && priorities.TryGetValue( raced, out var queued ) ) queued.Urgent = true;
				return raced;
			}

			running[key] = reserved.Task;
			runningSince[key] = generation;
			if ( priority is not null ) priorities.AddOrUpdate( reserved.Task, priority );

			// Mark mount work when reserving the stage so concurrent loads count it correctly.
			if ( forMount && priority is { Urgent: false } ) mountOnly.AddOrUpdate( reserved.Task, priority );
		}

		System.Threading.Interlocked.Increment( ref compilesStarted );
		try
		{
			void Forward( Task<CompiledPassStage> t, TaskCompletionSource<CompiledPassStage> to )
			{
				System.Threading.Interlocked.Increment( ref completed );
				if ( t.IsFaulted ) to.TrySetException( t.Exception.InnerExceptions );
				else if ( t.IsCanceled ) to.TrySetCanceled();
				else to.TrySetResult( t.Result );
			}

			// Complete cache hits immediately so a draw can use the stage in this call.
			var compile = UseOffline ? PackageStage( module, kind, values, priority, forMount, loading )
				: Compiler( module ).CompilePassAsync( module, kind, values, priority );
			if ( compile.IsCompleted ) Forward( compile, reserved );
			else compile.ContinueWith( t => Forward( t, reserved ), TaskScheduler.Default );
		}
		catch ( Exception e )
		{
			reserved.TrySetException( e );
		}

		return reserved.Task;
	}

	// Only the mount can start a compiler job. Draws, including unseen and one-shot draws, are cache-only.
	async Task<CompiledPassStage> PackageStage( PassModule module, StageKind kind, Dictionary<string, int> values, CompilePriority priority, bool forMount, Func<bool> loading )
	{
		if ( module.Archive is not null )
		{
			try
			{
				return GameShaderArchives.ReadStage( module, kind, values )
					?? throw new ShaderCompileException( module.Path, $"Missing archived {kind} stage ({module.KeyOf( values )})." );
			}
			catch ( Exception e ) when ( e is InvalidDataException or IOException )
			{
				// Lazy reads happen during draws. Cache a bad entry like any other failed stage.
				throw new ShaderCompileException( module.Path, e.Message );
			}
		}

		var folder = CacheFolder ?? Path.Combine( Path.GetDirectoryName( Core ), ".source2", "borealispasses" );
		if ( LegacyShaderCache.Load( folder, module, kind, values, out var key ) is { } cached )
		{
			if ( SlangCompiler.GpuDrivenGlobalsError( module, kind, values, cached.Stage ) is { } error ) throw error;
			return cached;
		}
		if ( !forMount || loading?.Invoke() != true )
			throw new ShaderCompileException( module.Path, $"No prepared {kind} SPIR-V for GPU ABI {ShaderFile.AbiVersion} ({module.KeyOf( values )}). Package conversion is only allowed on the loading screen." );
		var compiled = await Compiler( module ).CompilePassAsync( module, kind, values, priority ).ConfigureAwait( false );
		LegacyShaderCache.Save( folder, key, compiled );
		return compiled;
	}

	int compilesStarted;

	/// <summary>Stage compiles started here (<see cref="Start"/>), for tests.</summary>
	internal int CompilesStarted => System.Threading.Volatile.Read( ref compilesStarted );

	/// <summary>
	/// Queues a stage within a tracked package mount. Map stages take priority over other mount work.
	/// </summary>
	internal Task<CompiledPassStage> StartForMount( PassModule module, StageKind kind, Dictionary<string, int> values, bool leads = false, Func<bool> loading = null )
	{
		return Start( module, kind, values, asked: false, priority: leads ? CompilePriority.Leading() : CompilePriority.Background(), forMount: true, loading: loading );
	}

	// Mount compiles no draw has asked for yet (their priority still background)
	readonly ConditionalWeakTable<Task<CompiledPassStage>, CompilePriority> mountOnly = new();

	// A background compile's priority, by its task, for a draw that comes to want it to raise
	readonly ConditionalWeakTable<Task<CompiledPassStage>, CompilePriority> priorities = new();

	ModuleStage Compiled( ShaderFile shader, PassModule module, StageKind kind, Dictionary<string, int> values, Func<string, int?> attributes, Dictionary<string, int> featureValues, out string featureKey, out long build )
	{
		featureKey = null;
		build = 0;
		var key = StageKey( module, kind, values );
		var generation = FilesGeneration;
		(ModuleStage Stage, IReadOnlyList<SpecializationSlot> Slots, (int Resource, Annotations Annotations)[] FeatureSamplers) entry;
		ShaderCompileException failure;
		lock ( stages )
		{
			// An include rewritten since it compiled: compiled again
			if ( stages.TryGetValue( key, out entry ) && StageSourcesChanged( key, generation ) ) entry = default;
			failure = Failure( key );
			if ( entry.Stage is not null && stageSources.TryGetValue( key, out var sources ) ) build = sources.Build;
		}

		// Not compiled again each time it's asked for: a changed module is another key, and a shader file written is a retry
		if ( failure is not null ) throw failure;
		if ( entry.Stage is null )
		{
			var task = Start( module, kind, values );
			CompiledPassStage compiled = null;
			try
			{
				if ( task is not null )
				{
					using ( Zones.PassCompile.Start() ) compiled = task.GetAwaiter().GetResult();
				}
			}
			catch ( ShaderCompileException e )
			{
				lock ( stages )
				{
					failed[key] = (e, generation);
					running.Remove( key );
					runningSince.Remove( key );
				}

				throw;
			}

			lock ( stages )
			{
				running.Remove( key );
				runningSince.Remove( key );
				if ( compiled is null )
				{
					// Another caller recorded it meanwhile
					if ( Failure( key ) is { } recorded ) throw recorded;
					entry = stages[key];
				}
				else if ( stages.TryGetValue( key, out var made ) )
				{
					entry = made;
				}
				else
				{
					var described = Describe( shader, kind, compiled, key, values.GetValueOrDefault( PassModule.GpuDrivenCombo ) == 1, values, out var featureSamplers );
					entry = (described, compiled.Stage.Specializations, featureSamplers);
					stages[key] = entry;
					stageSources[key] = (generation, Stamps( compiled.Dependencies ), ++stageBuilds);
					StagesCompiled++;
				}

				build = stageSources.TryGetValue( key, out var sources ) ? sources.Build : 0;
			}
		}

		// Samplers a material's features choose (Material.CommonInputs.hlsl's TextureFiltering) are the material's
		var stage = entry.Stage;
		if ( entry.FeatureSamplers.Length > 0 ) stage = WithFeatureSamplers( key, entry.Stage, entry.FeatureSamplers, values, featureValues, out featureKey );

		// Specialization constants (SpecializedConstant() globals) take their attributes' values, as for compiled programs
		if ( entry.Slots.Count == 0 || attributes is null ) return stage;
		var constants = entry.Slots.Select( s => attributes( s.Attribute ) is int value
			? new SpecializationConstant( (uint)s.Id, (uint)value )
			: new SpecializationConstant( (uint)s.Id, (uint)(int)(s.Annotations?.Default is { Length: > 0 } d ? d[0] : 0) ) ).ToArray();
		return Copy( stage, constants: constants );
	}

	/// <summary>
	/// A stage with the samplers whose annotations read features (<c>Filter( F_TEXTURE_FILTERING == 0 ? ANISOTROPIC : ... )</c>)
	/// made with these features' values, as vfx evaluates a material's annotations; one per stage and set of values.
	/// </summary>
	ModuleStage WithFeatureSamplers( string key, ModuleStage stage, (int Resource, Annotations Annotations)[] samplers, Dictionary<string, int> values, Dictionary<string, int> featureValues, out string featureKey )
	{
		featureKey = string.Join( ';', featureValues.OrderBy( v => v.Key, StringComparer.Ordinal ).Select( v => $"{v.Key}={v.Value}" ) );
		var full = $"{key}|{featureKey}";
		lock ( stages )
		{
			if ( featured.TryGetValue( full, out var known ) ) return known;
		}

		int? Value( string name ) => values.TryGetValue( name, out var combo ) ? combo : featureValues.TryGetValue( name, out var feature ) ? feature : null;
		var resources = stage.Resources.ToArray();
		foreach ( var (index, annotations) in samplers ) resources[index] = resources[index] with { Sampler = BackendContext.SurfaceSampler( annotations, Value ) };
		var made = Copy( stage, resources: resources );
		lock ( stages ) return featured.TryAdd( full, made ) ? made : featured[full];
	}

	/// <summary>A module's render states as the literal variables a stage carries.</summary>
	static List<(int State, ShaderVariable Variable)> Literals( IReadOnlyList<(string State, string Value)> states )
	{
		var literals = new List<(int, ShaderVariable)>();
		foreach ( var (state, value) in states )
		{
			if ( RenderStateNames.TryParse( state, value, out var id, out var variable ) ) literals.Add( (id, variable) );
		}

		return literals;
	}

	static ModuleStage Copy( ModuleStage stage, SpecializationConstant[] constants = null, IReadOnlyList<(int, ShaderVariable)> renderStates = null, PrimitiveExpansion? expansion = null, IReadOnlyList<ModuleResource> resources = null, string name = null ) => new()
	{
		Expansion = expansion ?? stage.Expansion,
		Type = stage.Type,
		Name = name ?? stage.Name,
		Spirv = stage.Spirv,
		AttributeMap = stage.AttributeMap,
		ThreadGroupSize = stage.ThreadGroupSize,
		Constants = constants ?? stage.Constants,
		GenericConstants = stage.GenericConstants,
		Resources = resources ?? stage.Resources,
		Globals = stage.Globals,
		GlobalMembers = stage.GlobalMembers,
		ConstantBuffers = stage.ConstantBuffers,
		RenderStates = renderStates ?? stage.RenderStates,
		GpuDriven = stage.GpuDriven,
		RecordTextures = stage.RecordTextures,
	};

	/// <summary>A compiled stage as a shader file's tables would say it: each binding's variable, the <c>$Globals</c> members' sources.</summary>
	static ModuleStage Describe( ShaderFile shader, StageKind kind, CompiledPassStage compiled, string key, bool gpuDriven, Dictionary<string, int> values, out (int Resource, Annotations Annotations)[] featureSamplers )
	{
		var stage = compiled.Stage;
		var resources = new List<ModuleResource>();
		var chosen = new List<(int, Annotations)>();
		int? Value( string name ) => values.TryGetValue( name, out var value ) ? value : null;
		var buffers = new List<ConstantBufferLayout>();
		(int, int, int) globals = (-1, -1, 0);
		var recordTextures = new List<(ShaderVariable, int)>();
		foreach ( var b in stage.Bindings )
		{
			if ( b.Set >= ShaderAbi.BindlessSet ) continue;

			// A generated GPU-driven form's material textures are slots in its material record, at their words past the register
			if ( gpuDriven && b.Kind == BindingKind.Texture && b.Binding >= EmbeddedGpuDriven.TextureRegister )
			{
				recordTextures.Add( (Variable( b, TextureType( b.Shape ), RegisterType.Texture ), (b.Binding - EmbeddedGpuDriven.TextureRegister) * 4) );
				continue;
			}
			switch ( b.Kind )
			{
				case BindingKind.Globals:
					globals = (b.Set, b.Binding, stage.Globals?.Size ?? 0);
					continue;
				case BindingKind.Sampler:
					// One whose annotations are conditional is made again with each material's features
					if ( Conditional( b.Annotations ) ) chosen.Add( (resources.Count, b.Annotations) );
					resources.Add( new ModuleResource( b.Set, b.Binding, Variable( b, VariableType.SamplerState, RegisterType.SamplerState ), BackendContext.SurfaceSampler( b.Annotations, Value ) ) );
					continue;
				case BindingKind.ConstantBuffer:
					buffers.Add( new ConstantBufferLayout { Name = b.Name, Size = b.Size, Members = [] } );
					resources.Add( new ModuleResource( b.Set, b.Binding, Variable( b, VariableType.ConstantBuffer, RegisterType.ConstantBuffer ) ) );
					continue;
				case BindingKind.Buffer:
				case BindingKind.MaterialRecords:
					// An append buffer's counter (X.counter, SlangCompiler.AppendBuffers) names no variable but its buffer's
					if ( b.Variable.EndsWith( CounterSuffix, StringComparison.Ordinal ) )
					{
						resources.Add( new ModuleResource( b.Set, b.Binding, null, CounterOf: b.Variable[..^CounterSuffix.Length] ) );
						continue;
					}

					resources.Add( new ModuleResource( b.Set, b.Binding, b.Variable.Length == 0 ? null : Variable( b, VariableType.StructuredBuffer, RegisterType.Uav ) ) );
					continue;
				case BindingKind.StorageTexture:
					resources.Add( new ModuleResource( b.Set, b.Binding, Variable( b, VariableType.RWTexture2D, RegisterType.Uav ) ) );
					continue;
				default:
					resources.Add( new ModuleResource( b.Set, b.Binding, Variable( b, TextureType( b.Shape ), RegisterType.Texture ) ) );
					continue;
			}
		}

		// Its material record's constants: the CPU-driven layout, which no binding of its own has (EmbeddedGpuDriven.Describe)
		if ( gpuDriven && globals.Item1 < 0 && stage.Globals is { Size: > 0 } record ) globals = (record.Set, record.Binding, record.Size);

		var members = new List<(ShaderVariable, int)>();
		var featureProgram = kind switch
		{
			StageKind.Vertex or StageKind.Mesh => ShaderProgramType.Vertex,
			StageKind.Pixel => ShaderProgramType.Pixel,
			StageKind.Compute => ShaderProgramType.Compute,
			_ => (ShaderProgramType?)null
		};
		var featureVariables = (shader.Outdated is not null && featureProgram is { } program ? FeatureVariables( shader, program ) : [])
			.ToDictionary( v => v.Name, StringComparer.Ordinal );
		foreach ( var member in stage.Globals?.Members ?? [] )
		{
			var a = member.Annotations;
			var source = a?.Attribute is not null ? VariableSource.Attribute : VariableSource.Material;
			var sourceIndex = -1;
			switch ( a?.Source?.Trim() )
			{
				case "Viewport": source = VariableSource.Viewport; break;
				case "InvViewportSize": source = VariableSource.InvViewportSize; break;
				case "TextureDim": source = VariableSource.TextureDimensions; break;
				case "InvTextureDim": source = VariableSource.InvTextureDimensions; break;
				case "TextureDimLog2": source = VariableSource.TextureDimensionsLog2; break;
				case "ShadingComplexity": source = VariableSource.ShadingComplexity; break;
				case "ShaderIdColor" or "ShaderIDColor": source = VariableSource.ShaderIdColor; break;
			}
			if ( a?.Attribute is null && a?.Source is null && a?.SourceArg is null
				&& member.Components == 1 && member.Kind != ScalarKind.UInt
				&& featureVariables.TryGetValue( member.Name, out var feature ) && feature.Type == Type( member ) )
			{
				source = feature.Source;
				sourceIndex = feature.SourceIndex;
			}

			// A texture-derived value names its texture by the texture's index in the stage's variables (its named resources first)
			if ( a?.SourceArg is { } argument )
				sourceIndex = resources.Where( r => r.Variable is not null ).ToList().FindIndex( r => r.Variable.Name == argument.Trim() );

			var defaults = a?.Default ?? [];
			members.Add( (new ShaderVariable
			{
				Name = member.Name,
				Attribute = a?.Attribute ?? "",
				Source = source,
				SourceIndex = sourceIndex,
				Type = Type( member ),
				Register = member.Kind == ScalarKind.Float ? RegisterType.Float4 : member.Kind == ScalarKind.Bool ? RegisterType.Bool : RegisterType.Int4,
				IntDefault = [.. Enumerable.Range( 0, 4 ).Select( i => i < defaults.Length ? (int)MathF.Round( defaults[i] ) : 0 )],
				FloatDefault = [.. Enumerable.Range( 0, 4 ).Select( i => i < defaults.Length ? defaults[i] : 0f )],
			}, member.Offset) );
		}

		// Vertex inputs' semantics as a compiled program's attribute map: usage << 4 | index, by location
		byte[] map = [];
		if ( kind == StageKind.Vertex && stage.Inputs.Count > 0 )
		{
			map = new byte[stage.Inputs.Max( i => i.Location ) + 1];
			foreach ( var input in stage.Inputs )
			{
				var usage = Array.IndexOf( Usages, input.Semantic );
				map[input.Location] = (byte)((Math.Max( usage, 0 ) << 4) | (input.SemanticIndex & 15));
			}
		}

		featureSamplers = [.. chosen];
		return new ModuleStage
		{
			Type = kind switch { StageKind.Vertex => ShaderProgramType.Vertex, StageKind.Compute => ShaderProgramType.Compute, StageKind.Task => ShaderProgramType.Task, StageKind.Mesh => ShaderProgramType.Mesh, _ => ShaderProgramType.Pixel },
			Name = $"{Path.GetFileName( shader.Name )} {stage.Entry} ({key.GetHashCode():x8})",
			Spirv = stage.Spirv,
			AttributeMap = map,
			ThreadGroupSize = compiled.ThreadGroupSize,
			Constants = [.. stage.Specializations.Select( s => new SpecializationConstant( (uint)s.Id, (uint)(int)(s.Annotations?.Default is { Length: > 0 } d ? d[0] : 0) ) )],
			GenericConstants = stage.HasGenericForm ? [.. stage.Specializations.Select( s => new SpecializationConstant( (uint)(s.Id + CompiledStage.BakedSwitchOffset), 0 ) )] : null,
			Resources = resources,
			Globals = globals,
			GlobalMembers = [.. members],
			ConstantBuffers = buffers,
			GpuDriven = gpuDriven,
			RecordTextures = [.. recordTextures],
		};
	}

	static VariableType TextureType( TextureShape shape ) => shape switch
	{
		TextureShape.Cube => VariableType.TextureCube,
		TextureShape.CubeArray => VariableType.TextureCubeArray,
		TextureShape.Texture3D => VariableType.Texture3D,
		TextureShape.Texture2DArray => VariableType.Texture2DArray,
		_ => VariableType.Texture2D,
	};

	/// <summary>Whether a sampler's state depends on values (a conditional in its filter or address modes).</summary>
	static bool Conditional( Annotations a ) => a is not null && ((a.Filter?.Contains( '?' ) ?? false) || (a.AddressU?.Contains( '?' ) ?? false) || (a.AddressV?.Contains( '?' ) ?? false) || (a.AddressW?.Contains( '?' ) ?? false));

	/// <summary>Usages in <c>SemanticUsageVulkan_t</c> order.</summary>
	static readonly string[] Usages = ["POSITION", "BLENDWEIGHT", "BLENDINDICES", "NORMAL", "PSIZE", "TEXCOORD", "TANGENT", "BINORMAL", "POSITIONT", "COLOR"];

	const string CounterSuffix = ".counter";

	static ShaderVariable Variable( ShaderBinding b, VariableType type, RegisterType register ) => new()
	{
		Name = b.Variable,
		Attribute = b.Annotations?.Attribute ?? "",
		Source = b.Annotations?.Attribute is not null ? VariableSource.Attribute : VariableSource.Material,
		Type = type,
		Register = register,
		RenderStateId = register == RegisterType.Texture && (b.Annotations?.SrgbRead ?? false) ? 1 : 0,
		IntDefault = [0, 0, 0, 0],
		FloatDefault = [0, 0, 0, 0],
	};

	static VariableType Type( GlobalMember member )
	{
		var components = Math.Clamp( member.Components, 1, 16 );
		if ( components > 4 ) return components == 9 ? VariableType.Matrix3x3 : components == 12 ? VariableType.Matrix3x4 : VariableType.Matrix4x4;
		var first = member.Kind switch { ScalarKind.Float => VariableType.Float, ScalarKind.Bool => VariableType.Bool, _ => VariableType.Int };
		return first + (components - 1);
	}
}
