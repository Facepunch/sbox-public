using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Borealis.ShaderRuntime;
using System.Threading;
using System.Threading.Tasks;
using Borealis.Content;
using Borealis.Slang;
using Borealis.Slang.Native;

namespace Borealis.Backend;

/// <summary>
/// Builds <c>.shader_c</c> files for engine Slang shaders, addon assets and surfaces converted from core VFX
/// shaders. The runtime consumes the cooked data without loading the compiler.
/// </summary>
public static class OfflineShaders
{
	// Raise when cooking metadata changes without changing the binary format.
	internal const int CookVersion = 3;
	static readonly string[] VertexDefines = [PassModules.NoVertexWaves];

	/// <summary>
	/// Compiles missing or stale shaders under <paramref name="game"/> in parallel. Reports progress and errors to
	/// <paramref name="log"/> and returns the number of failed sources.
	/// </summary>
	public static int CompileAll( string game, Action<string> log, bool rebuild = false, IReadOnlyCollection<string> only = null )
	{
		var clock = Stopwatch.StartNew();
		var shaders = Path.Combine( game, "core", "shaders" );
		if ( !File.Exists( Path.Combine( shaders, "sbox", "surface.slang" ) ) )
		{
			log?.Invoke( $"No Slang surface library in {shaders}" );
			return 1;
		}

		SlangCompiler.CompileThreads = Environment.ProcessorCount;
		if ( UpdateRecords( game, log ) != 0 ) return 1;
		var sources = Sources( game, log );
		// Only the sources named (by file name, without extension), when any are
		if ( only is { Count: > 0 } ) sources = sources.Where( s => only.Contains( Path.GetFileNameWithoutExtension( s.Source ), StringComparer.OrdinalIgnoreCase ) ).ToList();
		RemoveStaleCompiles( sources.Select( s => Path.GetDirectoryName( s.Output ?? s.Source ) ), log );
		var compiler = new SlangCompiler( EngineFolders.NativeIn( game ), [shaders] )
		{
			CacheFolder = Path.Combine( game, ".source2", "borealisoffline" ),
			UseOffline = false,
			Warning = log,
			ValidateUniformity = ValidateUniformity,
			Rebuild = rebuild,
			JobTimes = rebuild ? ( what, t ) => log?.Invoke( $"job {what}: {Ms( t.Ticks ):F0} ms (slang {Ms( t.Phases[(int)CompilePhase.Slang] ):F0})" ) : null
		};
		// Each source's compile-thread time, by phase
		SlangCompiler.Profile = phase => SlangWorkers.Current is { } tally ? new PhaseTimer( tally, phase ) : null;
		static double Ms( long ticks ) => Stopwatch.GetElapsedTime( 0, ticks ).TotalMilliseconds;
		var results = Task.WhenAll( sources.Select( s => Task.Run( async () =>
		{
			var spent = new SlangWorkers.Tally();
			SlangWorkers.Spent.Value = spent;
			var result = await CompileArchive( compiler, s.Source, s.Output, shaders, log ).ConfigureAwait( false );
			if ( result is OfflineResult.Compiled or OfflineResult.Failed )
			{
				var p = spent.Phases;
				log?.Invoke( $"{Path.GetRelativePath( game, s.Source ).Replace( '\\', '/' )}: {result}, {spent.Jobs} compiles, {Ms( spent.Ticks ):F0} ms compiling"
					+ $" (slang {Ms( p[(int)CompilePhase.Slang] ):F0}, describe {Ms( p[(int)CompilePhase.Describe] ):F0},"
					+ $" preprocess {Ms( p[(int)CompilePhase.Preprocess] ):F0}, session {Ms( p[(int)CompilePhase.Session] ):F0}, cache save {Ms( p[(int)CompilePhase.CacheSave] ):F0})" );
			}
			return result;
		} ) ) ).GetAwaiter().GetResult();
		SlangCompiler.Profile = null;

		var failed = results.Count( r => r == OfflineResult.Failed );
		log?.Invoke( $"Slang offline: {results.Count( r => r == OfflineResult.Compiled )} compiled, {results.Count( r => r == OfflineResult.UpToDate )} up to date, {failed} failed, {results.Count( r => r == OfflineResult.Skipped )} not shaders, in {clock.Elapsed.TotalSeconds:F0} s" );
		return failed;
	}

	/// <summary>Adds a phase's time to the compile thread's <see cref="SlangWorkers.Tally"/>.</summary>
	sealed class PhaseTimer( SlangWorkers.Tally tally, CompilePhase phase ) : IDisposable
	{
		readonly long started = Stopwatch.GetTimestamp();

		public void Dispose()
		{
			var ticks = Stopwatch.GetTimestamp() - started;
			for ( var t = tally; t is not null; t = t.Parent ) Interlocked.Add( ref t.Phases[(int)phase], ticks );
		}
	}

	static readonly Dictionary<string, SlangCompiler> gameCompilers = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Whether offline compiles run Slang's uniformity check (<see cref="SlangCompiler.ValidateUniformity"/>), telling what it
	/// finds as warnings: off unless asked (<c>ShaderCompiler -slang -validate-uniformity</c>). Set before the first compile.
	/// </summary>
	public static bool ValidateUniformity { get; set; }

	/// <summary>Told the compiler's warnings (<see cref="SlangCompiler.Warning"/>: a deprecated API level's) for a game project's Slang; the editor's console.</summary>
	public static Action<string> GameWarning { get; set; }

	/// <summary>
	/// Creates a compiler with the runtime's core shader search path. Returns null if the game folder lacks the surface
	/// library.
	/// </summary>
	static SlangCompiler GameCompiler( string game )
	{
		var shaders = Path.Combine( game, "core", "shaders" );
		if ( !File.Exists( Path.Combine( shaders, "sbox", "surface.slang" ) ) ) return null;
		lock ( gameCompilers )
		{
			if ( gameCompilers.TryGetValue( game, out var known ) ) return known;
			return gameCompilers[game] = new SlangCompiler( EngineFolders.NativeIn( game ), [shaders] ) { CacheFolder = Path.Combine( game, ".source2", "borealisoffline" ), UseOffline = false, Warning = message => GameWarning?.Invoke( message ), ValidateUniformity = ValidateUniformity };
		}
	}

	/// <summary>
	/// Compiles a project's surface, raw module or pass module to <c>.shader_c</c> beside its source. Skips current
	/// outputs and import-only modules. Reports errors to <paramref name="log"/>.
	/// </summary>
	public static Task<OfflineResult> CompileGameShaderAsync( string game, string source, Action<string> log )
	{
		if ( GameCompiler( game ) is not { } compiler )
		{
			log?.Invoke( $"No Slang surface library in {Path.Combine( game, "core", "shaders" )}" );
			return Task.FromResult( OfflineResult.Failed );
		}

		return CompileArchive( compiler, source, null, Path.Combine( game, "core", "shaders" ), log );
	}

	internal static bool RestrictClientCompiles
	{
		get => SlangWorkers.RestrictClientCompiles;
		set => SlangWorkers.RestrictClientCompiles = value;
	}

	// Shader.CompileAsync and Shader.CompileFileAsync share this scope. It ends before
	// the caller loads the result, so rendering cannot inherit permission to compile.
	internal static async Task<OfflineResult> CompileForGameCodeAsync( string game, string source, Action<string> log )
	{
		SlangWorkers.Client.Value = new( FromGameCode: true );
		return await CompileGameShaderAsync( game, source, log ).ConfigureAwait( false );
	}

	/// <summary>The complete shader set used by the desktop drawing tier.</summary>
	public static IReadOnlyList<string> DrawingShaders { get; } = Array.AsReadOnly( new[]
	{
		"ui/ui_basic.shader", "ui/ui_cssbox.shader", "ui/ui_cssbox_batched.shader", "ui/ui_text.shader",
		"ui/ui_backdropfilter.shader", "ui/ui_filter.shader", "ui/ui_borderwrap.shader", "ui/ui_dropshadow.shader",
		"passes/frame/downsample_cs.shader", "passes/frame/text_gpufont_cs.shader"
	} );

	static string ArchiveCache( SlangCompiler compiler, string published )
	{
		var cacheFolder = compiler.CacheFolder ?? throw new InvalidOperationException( "Offline shader builds require a cache folder." );
		var cacheKey = Convert.ToHexString( SHA256.HashData( Encoding.UTF8.GetBytes( Path.GetFullPath( published ).Replace( '\\', '/' ) ) ) );
		return Path.Combine( cacheFolder, "archives", cacheKey + ".slangcache" );
	}

	/// <summary>Update generated headers once before inventory. Converted shaders retain the original source's output path.</summary>
	public static IEnumerable<(string Source, string Module)> ContentSources( string game )
	{
		if ( UpdateRecords( game, Console.WriteLine ) != 0 ) throw new InvalidDataException( "Shader record generation failed." );
		var sources = Sources( game, Console.WriteLine );
		RemoveStaleCompiles( sources.Select( s => Path.GetDirectoryName( s.Output ?? s.Source ) ), Console.WriteLine );
		return sources.Select( s => (s.Output is null ? s.Source : s.Output[..^2], s.Source) );
	}

	/// <summary>Shared by shader jobs running in one content worker.</summary>
	public sealed class ContentCompiler
	{
		readonly SlangCompiler compiler;
		readonly string shaders;

		/// <summary>Identity of the compiler, optimizer and cooked runtime format.</summary>
		public uint Fingerprint { get; }

		/// <summary>Use the same stage and archive caches as the standalone cooker.</summary>
		public ContentCompiler( string game, bool rebuild )
		{
			// A headless content worker can use the same parallelism as CompileAll.
			SlangCompiler.CompileThreads = Environment.ProcessorCount;
			var native = EngineFolders.NativeIn( game );
			shaders = Path.Combine( game, "core", "shaders" );
			compiler = new SlangCompiler( native, [shaders] ) { CacheFolder = Path.Combine( game, ".source2", "borealisoffline" ), UseOffline = false, Rebuild = rebuild, ValidateUniformity = ValidateUniformity };
			var identity = $"{SlangCompiler.OfflineIdentity( native, VertexDefines )}:{PrecompiledShaderArchive.Version}:{Borealis.Shaders.ShaderFile.AbiVersion}:{CookVersion}";
			Fingerprint = BitConverter.ToUInt32( SHA256.HashData( Encoding.UTF8.GetBytes( identity ) ) );
		}

		/// <summary>Cook into the job's staging tree and report the transitive inputs of the cached stages.</summary>
		public async Task<string[]> Compile( string source, string module, string output, Action<string> log )
		{
			Directory.CreateDirectory( Path.GetDirectoryName( output ) );
			var published = SlangOutput.PathOf( source );
			var result = await CompileArchive( compiler, module, output, shaders, log, published ).ConfigureAwait( false );
			if ( result is not (OfflineResult.Compiled or OfflineResult.UpToDate) ) return null;
			var cache = SlangOutput.At( ArchiveCache( compiler, published ) );
			var paths = compiler.Paths( module );
			return cache.DependencyNames.Select( paths.Resolve ).Append( module ).Append( source ).Distinct( StringComparer.OrdinalIgnoreCase ).ToArray();
		}
	}

	/// <summary>Cook one runtime artifact; compiler records and freshness information stay in the build cache.</summary>
	internal static async Task<OfflineResult> CompileArchive( SlangCompiler compiler, string source, string output, string shaderFolder, Action<string> log, string published = null )
	{
		// The asset system and project scan can spell the same file differently. Both the cache key
		// and the name stored in the runtime archive depend on the output path.
		if ( output is null )
		{
			source = SlangCompiler.OnDiskCasing( Path.GetFullPath( source ) );
			output = SlangOutput.PathOf( source );
		}
		published ??= output;
		var cache = ArchiveCache( compiler, published );
		Directory.CreateDirectory( Path.GetDirectoryName( cache ) );
		var result = await compiler.CompileCacheAsync( source, cache, log, VertexDefines ).ConfigureAwait( false );
		if ( result is not (OfflineResult.Compiled or OfflineResult.UpToDate) ) return result;
		var stamp = cache + ".runtime";
		var input = $"{PrecompiledShaderArchive.Version}:{Borealis.Shaders.ShaderFile.AbiVersion}:{CookVersion}:{Digest( cache )}";
		if ( result == OfflineResult.UpToDate && File.Exists( published ) && File.Exists( stamp )
			&& File.ReadAllText( stamp ) == $"{input}:{Digest( published )}" )
		{
			if ( published != output ) File.Copy( published, output );
			return result;
		}
		try
		{
			var cached = SlangOutput.At( cache ) ?? throw new InvalidDataException( "Shader build cache is missing." );
			var sources = new ShaderSourceBundle { ApiLevel = cached.ApiLevel, Files = cached.Sources };
			var declaration = ShaderDeclaration.Parse( ShaderFormat.ModuleText( source, File.ReadAllText( source ) ) );
			if ( declaration.Kind == ShaderModuleKind.Pass )
			{
				var module = PassModule.Read( Path.GetFullPath( source ), compiler.IncludeFolders );
				await PassModules.ExportPrecompiled( source, output, sources, module,
					( stage, kind, values ) => compiler.CompilePassAsync( stage, kind, values ) ).ConfigureAwait( false );
			}
			else
			{
				var compiled = declaration.Kind == ShaderModuleKind.Raw
					? await compiler.CompileRawAsync( source ).ConfigureAwait( false )
					: await compiler.OfflineSurfaces.CompileSurfaceAsync( source ).ConfigureAwait( false );
				var surface = SurfaceShaders.ExportPrecompiled( compiled, source, compiler.IncludeFolders );
				WriteAtomic( output, PrecompiledShaderArchive.Write( new RuntimeShader { Name = Path.GetFileName( output ), Surface = surface }, sources ) );
			}
			WriteAtomic( stamp, Encoding.UTF8.GetBytes( $"{input}:{Digest( output )}" ) );
			log?.Invoke( $"{Path.GetFileName( source )}: cooked runtime shader" );
			return OfflineResult.Compiled;
		}
		catch ( Exception e )
		{
			log?.Invoke( $"{source}: runtime shader export failed: {e}" );
			return OfflineResult.Failed;
		}
	}

	static string Digest( string path )
	{
		using var stream = File.OpenRead( path );
		return Convert.ToHexString( SHA256.HashData( stream ) );
	}

	internal static void WriteAtomic( string path, byte[] data )
	{
		Directory.CreateDirectory( Path.GetDirectoryName( Path.GetFullPath( path ) ) );
		var temporary = path + "." + Guid.NewGuid().ToString( "N" ) + ".tmp";
		try
		{
			File.WriteAllBytes( temporary, data );
			File.Move( temporary, path, overwrite: true );
		}
		finally
		{
			if ( File.Exists( temporary ) ) File.Delete( temporary );
		}
	}

	/// <summary>Checks that every desktop drawing shader is a readable cooked runtime shader.</summary>
	public static int VerifyDrawingShaders( string game, Action<string> log )
	{
		var failed = 0;
		foreach ( var shader in DrawingShaders )
		{
			try
			{
				var path = Path.Combine( game, "core", "shaders", shader + "_c" );
				var archive = ShaderRuntime.PrecompiledShaderArchive.Load( path );
				if ( archive.Programs.Length == 0 || archive.Programs.Any( p => p.Variants.Length == 0 ) )
					throw new InvalidDataException( "No executable variants" );
			}
			catch ( Exception e )
			{
				failed++;
				log?.Invoke( $"{shader}: {e.Message}. Run SboxBuild build-shaders before publishing the launcher." );
			}
		}
		return failed;
	}

	/// <summary>Removes stale <c>.slang_c</c> outputs beside shaders that compile to <c>.shader_c</c>.</summary>
	static void RemoveStaleCompiles( IEnumerable<string> folders, Action<string> log )
	{
		var removed = 0;
		foreach ( var folder in folders.Where( f => f is not null ).Distinct( StringComparer.OrdinalIgnoreCase ).Where( Directory.Exists ) )
		{
			foreach ( var file in Directory.EnumerateFiles( folder, "*.slang" + SlangOutput.Suffix ) )
			{
				if ( !ShaderFormat.IsStaleSlangCompile( file ) ) continue;
				try
				{
					File.Delete( file );
					removed++;
				}
				catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
				{
					log?.Invoke( $"{file}: stale compile not removed ({e.Message})" );
				}
			}
		}

		if ( removed > 0 ) log?.Invoke( $"Slang offline: removed {removed} .slang_c left from before shaders were .shader files" );
	}

	/// <summary>
	/// <see cref="CompileGameShaderAsync"/> for every <c>.shader</c> (Slang or VFX) under a game project's folder <paramref name="folder"/>
	/// (its assets), up to <paramref name="maxConcurrentSources"/> at a time. Returns how many didn't fully compile. <paramref name="finished"/> is told each shader
	/// that compiled or failed, with what its compile logged: <paramref name="log"/> has every shader's lines interleaved.
	/// </summary>
	public static async Task<int> CompileGameShadersAsync( string game, string folder, Action<string> log, int maxConcurrentSources,
		Action<string, OfflineResult, IReadOnlyList<string>> finished = null, CancellationToken cancel = default )
	{
		if ( !Directory.Exists( folder ) ) return 0;
		var sources = ModuleSources( folder ).Where( f => !IsHidden( folder, f ) ).ToList();
		RemoveStaleCompiles( sources.Select( Path.GetDirectoryName ), log );
		var failed = 0;
		using var gate = new SemaphoreSlim( maxConcurrentSources, maxConcurrentSources );
		await Task.WhenAll( sources.Select( async s =>
		{
			await gate.WaitAsync( cancel ).ConfigureAwait( false );
			try
			{
				var lines = new List<string>();
				var result = await CompileGameShaderAsync( game, s, line =>
				{
					lock ( lines ) lines.Add( line );
					log?.Invoke( line );
				} ).ConfigureAwait( false );
				if ( result == OfflineResult.Failed ) Interlocked.Increment( ref failed );
				if ( result is not (OfflineResult.Compiled or OfflineResult.Failed) ) return;
				log?.Invoke( $"{Path.GetRelativePath( folder, s ).Replace( '\\', '/' )}: {result}" );
				finished?.Invoke( s, result, lines );
			}
			finally
			{
				gate.Release();
			}
		} ) ).ConfigureAwait( false );

		return failed;
	}

	static readonly Dictionary<string, Described> descriptions = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// The cache key tracks source and compiler changes. Failed reflections also track the shader folder because a
	/// missing include can appear later.
	/// </summary>
	sealed record Described( string Key, IReadOnlyList<string> Dependencies, string Fingerprint, string Folder, string Description )
	{
		/// <summary>Its text is no surface or raw module (a pass module, a module others import): nothing to describe while it's unchanged.</summary>
		public bool None { get; init; }
	}

	/// <summary>
	/// Reflects project surfaces and raw modules for generated material classes. Cached descriptions are reused while
	/// the source and its dependencies are current.
	/// </summary>
	public static List<(string Path, string Description)> DescribeGameSurfaces( string game, string folder )
	{
		var described = new List<(string, string)>();
		if ( !Directory.Exists( folder ) || GameCompiler( game ) is not { } compiler ) return described;
		string folderFingerprint = null;
		foreach ( var source in ModuleSources( folder ).Where( f => !IsHidden( folder, f ) ).Order( StringComparer.Ordinal ) )
		{
			var relative = Path.GetRelativePath( folder, source ).Replace( '\\', '/' );
			string text;
			try
			{
				text = File.ReadAllText( source );
			}
			catch ( IOException )
			{
				continue;
			}

			var key = $"{SlangCompiler.Version}|{CompileCache.Hash( text )}";
			Described known;
			lock ( descriptions ) known = descriptions.GetValueOrDefault( source );
			if ( known is { None: true } && known.Key == key ) continue;
			if ( known is not null && known.Key == key && known.Fingerprint == SlangCompiler.DependencyFingerprint( known.Dependencies )
				&& (known.Description is not null || known.Folder == (folderFingerprint ??= ShaderFilesFingerprint( folder ))) )
			{
				if ( known.Description is not null ) described.Add( (relative, known.Description) );
				continue;
			}

			var declaration = ShaderDeclaration.Parse( text );
			if ( declaration is not { Kind: not ShaderModuleKind.Pass, HasMaterial: true } )
			{
				lock ( descriptions ) descriptions[source] = new Described( key, [], null, null, null ) { None = true };
				continue;
			}

			string description = null;
			IReadOnlyList<string> dependencies = [source];
			try
			{
				// Reflect the same source revision used for the cache key.
				var reflector = declaration.Kind == ShaderModuleKind.Raw ? compiler : compiler.OfflineSurfaces;
				var shader = reflector.ReflectAsync( source, declaration ).GetAwaiter().GetResult();
				dependencies = shader.Dependencies.Count > 0 ? shader.Dependencies : dependencies;
				if ( shader.Material is not null ) description = MaterialClassWriter.Describe( shader, Path.ChangeExtension( relative, ".shader" ) );
			}
			catch ( ShaderCompileException e )
			{
				if ( e.Dependencies.Count > 0 ) dependencies = e.Dependencies;
			}

			var kept = new Described( key, dependencies, SlangCompiler.DependencyFingerprint( dependencies ), description is null ? folderFingerprint ??= ShaderFilesFingerprint( folder ) : null, description );
			lock ( descriptions ) descriptions[source] = kept;
			if ( description is not null ) described.Add( (relative, description) );
		}

		return described;
	}

	/// <summary>The shader files under a project's folder (<c>.slang</c>, <c>.slangh</c>, <c>.hlsl</c>, <c>.shader</c>, <c>.fxc</c>) by name, time and size, as one hash.</summary>
	static string ShaderFilesFingerprint( string folder )
	{
		var text = new System.Text.StringBuilder();
		foreach ( var file in Directory.EnumerateFiles( folder, "*", SearchOption.AllDirectories ).Where( f => ShaderFileExtensions.Contains( Path.GetExtension( f ) ) && !IsHidden( folder, f ) ).Order( StringComparer.OrdinalIgnoreCase ) )
		{
			var info = new FileInfo( file );
			text.Append( file ).Append( '|' ).Append( info.LastWriteTimeUtc.Ticks ).Append( '|' ).Append( info.Length ).Append( '\n' );
		}

		return CompileCache.Hash( text.ToString() );
	}

	static readonly HashSet<string> ShaderFileExtensions = new( StringComparer.OrdinalIgnoreCase ) { ".slang", ".slangh", ".hlsl", ".shader", ".fxc" };

	/// <summary>A file in a dot folder (<c>.source2</c>, <c>.vs</c>) or an <c>obj</c> folder under <paramref name="folder"/>: not the project's.</summary>
	static bool IsHidden( string folder, string file ) =>
		Path.GetRelativePath( folder, file ).Split( Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar ).SkipLast( 1 ).Any( d => d.StartsWith( '.' ) || d.Equals( "obj", StringComparison.OrdinalIgnoreCase ) );

	/// <summary>
	/// Enumerates Slang and VFX shader sources recursively. VFX shaders compile through
	/// <see cref="ShaderFormat.ModuleText"/>.
	/// </summary>
	internal static IEnumerable<string> ModuleSources( string folder ) => ShaderFormat.ModuleSources( folder, SearchOption.AllDirectories );

	/// <summary>
	/// Lists core and addon shaders and their offline output paths. Converted core surfaces write to the core shader
	/// folder.
	/// </summary>
	static List<(string Source, string Output)> Sources( string game, Action<string> log )
	{
		var shaders = Path.Combine( game, "core", "shaders" );
		var roots = ContentFiles.FindGame().Roots;
		var library = Path.Combine( shaders, "sbox" ) + Path.DirectorySeparatorChar;
		var sources = roots.Select( r => Path.Combine( r, "shaders" ) ).Prepend( shaders ).Distinct( StringComparer.OrdinalIgnoreCase ).Where( Directory.Exists )
			.SelectMany( ModuleSources )
			.Where( f => !Path.GetFullPath( f ).StartsWith( library, StringComparison.OrdinalIgnoreCase ) )
			.Concat( AddonSources( game ) )
			.Select( Path.GetFullPath )
			.Distinct( StringComparer.OrdinalIgnoreCase )
			.Select( f => (Source: f, Output: (string)null) )
			.ToList();

		var converted = Path.Combine( game, ".source2", "borealisoffline", "converted" );
		foreach ( var file in SurfaceShaders.DefaultSurfaceFiles( shaders, roots, converted, log ) )
		{
			if ( Path.GetFullPath( file ).StartsWith( Path.GetFullPath( converted ), StringComparison.OrdinalIgnoreCase ) )
				sources.Add( (file, SlangOutput.PathOf( Path.Combine( shaders, Path.GetFileName( file ) ) )) );
		}

		return sources;
	}

	/// <summary>Enumerates project shaders under the game addons' asset folders.</summary>
	static IEnumerable<string> AddonSources( string game )
	{
		var addons = Path.Combine( game, "addons" );
		if ( !Directory.Exists( addons ) ) return [];
		return Directory.EnumerateDirectories( addons ).Select( a => Path.Combine( a, "Assets" ) ).Where( Directory.Exists )
			.SelectMany( a => ModuleSources( a ).Where( f => !IsHidden( a, f ) ) );
	}

	record struct DumpCombo( ulong Static, ulong Dynamic, string Name, string Spirv );
	record class DumpProgram( string Shader, string Stage, List<DumpCombo> Combos );

	/// <summary>
	/// Compiles stale sources and writes SPIR-V modules and per-stage JSON for <c>SboxBuild shader-stats</c>.
	/// Returns the total failures from compilation and dumping, counting each failed pass module stage combination.
	/// </summary>
	public static int DumpSurfaces( string game, string folder, IReadOnlyCollection<string> only, Action<string> log )
	{
		var failed = CompileAll( game, log );
		var shaders = Path.Combine( game, "core", "shaders" );
		var spirvFolder = Path.Combine( folder, "spirv" );
		var programFolder = Path.Combine( folder, "programs" );
		Directory.CreateDirectory( spirvFolder );
		Directory.CreateDirectory( programFolder );

		var wanted = only.Select( Path.GetFullPath ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		var compiler = new SlangCompiler( EngineFolders.NativeIn( game ), [shaders] ) { CacheFolder = Path.Combine( game, ".source2", "borealisoffline" ) };
		foreach ( var (source, output) in Sources( game, log ) )
		{
			// The converted surfaces are named as the core shader their offline compile sits beside
			var path = output is null ? Path.GetFullPath( source ) : Path.Combine( shaders, Path.GetFileName( source ) );
			if ( wanted.Count > 0 && !wanted.Contains( path ) ) continue;

			var text = File.ReadAllText( source );
			var name = Path.GetRelativePath( game, path ).Replace( '\\', '/' );
			var kind = ShaderDeclaration.KindOf( text );
			if ( kind == ShaderModuleKind.Pass )
			{
				failed += DumpPassModule( compiler, source, shaders, name, spirvFolder, programFolder, log );
				continue;
			}

			if ( kind != ShaderModuleKind.Surface ) continue;

			CompiledShader shader;
			try
			{
				shader = compiler.OfflineSurfaces.CompileSurface( source );
			}
			catch ( ShaderCompileException e )
			{
				failed++;
				log?.Invoke( $"{Path.GetFileName( source )}: {e.Errors}" );
				continue;
			}

			foreach ( var (stage, of) in new (string, Func<CompiledPass, CompiledStage>)[] { ("VS", p => p.Vertex), ("PS", p => p.Pixel) } )
			{
				var program = new DumpProgram( name, stage, [] );
				foreach ( var pass in shader.Passes.Values.OrderBy( p => p.Name != ShaderPasses.Forward ) )
				{
					if ( of( pass )?.Spirv is not { } spirv ) continue;
					program.Combos.Add( new DumpCombo( (ulong)program.Combos.Count, 0, pass.Name, WriteSpirv( spirvFolder, spirv ) ) );
				}

				WriteProgram( programFolder, program );
			}
		}

		return failed;
	}

	/// <summary>
	/// A standalone pass module's vertex, pixel and compute stages, every combination its offline compile makes, each named by the
	/// combos that differ from their minimum. Returns how many failed.
	/// </summary>
	static int DumpPassModule( SlangCompiler compiler, string source, string shaders, string name, string spirvFolder, string programFolder, Action<string> log )
	{
		var failed = 0;
		var module = PassModule.Read( source, [shaders] );
		foreach ( var (stage, kind) in new[] { ("VS", StageKind.Vertex), ("PS", StageKind.Pixel), ("CS", StageKind.Compute) } )
		{
			var program = new DumpProgram( name, stage, [] );
			foreach ( var values in SlangCompiler.OfflineCombinations( module, kind ) )
			{
				CompiledPassStage compiled;
				try
				{
					compiled = compiler.CompilePass( module, kind, values );
				}
				catch ( ShaderCompileException e )
				{
					failed++;
					log?.Invoke( $"{Path.GetFileName( source )} {stage}: {e.Errors}" );
					continue;
				}

				if ( compiled.Stage?.Spirv is not { } spirv ) continue;
				var combo = string.Join( ' ', module.Combos( kind ).Where( c => values[c.Name] != c.Min ).Select( c => $"{c.Name}={values[c.Name]}" ) );
				program.Combos.Add( new DumpCombo( (ulong)program.Combos.Count, 0, combo.Length == 0 ? "default" : combo, WriteSpirv( spirvFolder, spirv ) ) );
			}

			WriteProgram( programFolder, program );
		}

		return failed;
	}

	static string WriteSpirv( string folder, byte[] spirv )
	{
		var hash = Convert.ToHexString( System.Security.Cryptography.SHA256.HashData( spirv ), 0, 16 ).ToLowerInvariant();
		var file = Path.Combine( folder, hash + ".spv" );
		if ( !File.Exists( file ) ) File.WriteAllBytes( file, spirv );
		return hash;
	}

	static void WriteProgram( string folder, DumpProgram program )
	{
		if ( program.Combos.Count == 0 ) return;
		File.WriteAllText( Path.Combine( folder, program.Shader.Replace( '/', '_' ).Replace( ':', '_' ) + "." + program.Stage + ".json" ), System.Text.Json.JsonSerializer.Serialize( program ) );
	}

	/// <summary>
	/// Regenerates stale HLSL record definitions and their C# counterparts when running from a source tree. Returns
	/// zero on success.
	/// </summary>
	public static int UpdateRecords( string game, Action<string> log )
	{
		var shaders = Path.Combine( game, "core", "shaders" );
		try
		{
			var definitions = new SlangCompiler( EngineFolders.NativeIn( game ), [shaders] ).ReflectRecords();
			foreach ( var file in RecordWriter.Update( definitions, Path.Combine( game, "..", "engine" ), shaders ) )
				log?.Invoke( $"Records: wrote {Path.GetFullPath( file )}" );
			return 0;
		}
		catch ( ShaderCompileException e )
		{
			log?.Invoke( $"Records: {e.Message}" );
			return 1;
		}
	}
}
