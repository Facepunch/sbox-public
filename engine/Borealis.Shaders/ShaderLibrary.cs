using Borealis.Content;
using Borealis.Vulkan;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Borealis.Shaders;

/// <summary>
/// Loads compiled shaders and selects variants on a <see cref="Device"/>. The thread-safe cache shares one module
/// per SPIR-V byte array instance and one binding layout per distinct set.
/// </summary>
public sealed class ShaderLibrary : IDisposable
{
	readonly Device gpu;
	readonly IShaderReader reader;

	ShaderFile ReadCompiled( byte[] data, string name, bool allowOutdated = false )
		=> reader?.Read( data, name, allowOutdated ) ?? throw new NotSupportedException( $"No shader content reader is installed for {name}." );

	ShaderFile ReadCompiledFile( string path, bool allowOutdated = false ) => ReadCompiled( File.ReadAllBytes( path ), path, allowOutdated );
	readonly record struct LookedIn( (int Lists, long Sources) Files, long Written );

	// Mount-dependent hits expire when the search paths or files change. A direct root hit survives mount changes
	// because roots have priority, but a write requires checking its file stamp.
	readonly record struct Found( ShaderFile Shader, bool MountDependent, LookedIn In, int Roots = 0, string File = null, long Stamp = 0, long RetryAt = long.MaxValue )
	{
		public bool IsCurrent( LookedIn now, int roots ) => (RetryAt == long.MaxValue || Environment.TickCount64 < RetryAt)
			&& (MountDependent ? In == now : Roots == roots && (In.Written == now.Written || File is null || StampOf( File ) == Stamp));
	}

	// Bound retries when mounts or files keep changing during a load.
	const int MaxLookAgain = 3;

	// Transient results may have missed a higher-priority file because a mount read failed.
	readonly record struct Look( ShaderFile Shader, bool MountDependent, string File = null, long Stamp = 0, bool Transient = false );

	const long TransientMissMilliseconds = 1000;

	/// <summary>
	/// Stamp both the compiled file and the sibling <c>.shader</c> that may describe its module. Returns -1 if neither exists.
	/// </summary>
	static long StampOf( string file )
	{
		var compiled = FileStamp( file );
		var source = file.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ? FileStamp( file[..^2] ) : -1;
		return compiled == -1 && source == -1 ? -1 : HashCode.Combine( compiled, source ) & long.MaxValue;
	}

	static long FileStamp( string file )
	{
		try
		{
			var info = new FileInfo( file );
			return info.Exists ? info.LastWriteTimeUtc.Ticks ^ (info.Length << 1) : -1;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException )
		{
			return -1;
		}
	}

	readonly Dictionary<string, Found> files = new( StringComparer.OrdinalIgnoreCase );

	// Concurrent requests for the same path and version share one load.
	readonly Dictionary<string, (LookedIn Version, Lazy<Look> Load)> loading = new( StringComparer.OrdinalIgnoreCase );

	// Cache misses until search paths or shader files change. Transient misses also expire at RetryAt (Environment.TickCount64).
	readonly Dictionary<string, (LookedIn In, long RetryAt)> missing = new( StringComparer.OrdinalIgnoreCase );
	long written;

	/// <summary>
	/// Report a created, changed or renamed file from any thread. Shader source writes advance <see cref="FilesGeneration"/>.
	/// </summary>
	public void FileWritten( string path )
	{
		if ( IsShaderSource( path ) ) System.Threading.Interlocked.Increment( ref written );
	}

	/// <summary>
	/// Version of the shader files. Retry cached misses when this changes.
	/// </summary>
	public long FilesGeneration => System.Threading.Interlocked.Read( ref written );

	/// <summary>
	/// Whether a file is a shader's or one a shader is made from: a <c>.shader</c> or its compile (<c>.shader_c</c>), a Slang
	/// module, header or compile (<c>.slang</c>, <c>.slangh</c>, <c>.slang_c</c>), or an HLSL include (<c>.hlsl</c>,
	/// <c>.fxc</c>). One list, for what a write of one makes looked for again and what a mount's source folder is laid out with.
	/// </summary>
	internal static bool IsShaderSource( string path )
	{
		if ( path is null ) return false;
		var extension = Path.GetExtension( path.AsSpan() );
		foreach ( var known in (ReadOnlySpan<string>)[".shader", ".shader_c", ".slang", ".slangh", ".slang_c", ".hlsl", ".fxc"] )
		{
			if ( extension.Equals( known, StringComparison.OrdinalIgnoreCase ) ) return true;
		}

		return false;
	}
	readonly Dictionary<byte[], ShaderHandle> modules = new( ReferenceEqualityComparer.Instance );

	// Modules with outputs left out (ModuleWithoutOutputs), by SPIR-V, then the locations left out
	readonly Dictionary<byte[], Dictionary<uint, ShaderHandle>> fittedModules = new( ReferenceEqualityComparer.Instance );
	readonly ConditionalWeakTable<byte[], SpirvReflection> reflections = new();
	readonly Dictionary<string, BindingLayoutHandle> layouts = new();

	/// <summary>Where shaders are found.</summary>
	public ContentFiles Files { get; }

	/// <summary>The device modules and layouts are made on.</summary>
	public Device Gpu => gpu;

	/// <summary>Load shaders from <paramref name="files"/> onto <paramref name="gpu"/>, with an optional content-format reader.</summary>
	public ShaderLibrary( Device gpu, ContentFiles files, IShaderReader reader = null )
	{
		this.gpu = gpu;
		Files = files;
		this.reader = reader;
		if ( gpu.PartManifestEnabled && gpu.PipelineCachePath is { } cache ) moduleManifest = new ShaderModuleManifest( Path.Combine( Path.GetDirectoryName( cache ) ?? ".", "shader-modules.txt" ) );
	}

	// Replay recorded modules before the device builds the pipeline parts that use them.
	readonly ShaderModuleManifest moduleManifest;
	readonly List<Task> modulesAhead = new();

	/// <summary>Save a changed module manifest beside the pipeline cache. Returns true on a write.</summary>
	public bool SaveModuleManifest() => moduleManifest?.Save() ?? false;

	/// <summary>What the module manifest held and did, for reports: lines read, modules made ahead, lines dropped, modules recorded.</summary>
	public (int Loaded, int Made, int Dropped, int Recorded) ModuleManifest => moduleManifest is { } m ? (m.Loaded, m.Made, m.Dropped, m.Recorded) : default;

	/// <summary>Record a module on first use for preloading on the next run.</summary>
	internal void Remember( ShaderProgram program, ulong staticCombo, ulong dynamicCombo )
	{
		if ( moduleManifest is { } m && program.Shader?.Name is { Length: > 0 } file ) m.Use( file, new ShaderModuleManifest.Entry( program.Type, staticCombo, dynamicCombo ) );
	}

	/// <summary>Preload recorded modules for this compiled file on a worker.</summary>
	void MakeRecordedModules( ShaderFile shader )
	{
		if ( shader is null || moduleManifest?.Take( shader.Name ) is not { } entries ) return;
		var task = Task.Run( () =>
		{
			foreach ( var entry in entries )
			{
				try
				{
					var program = shader[entry.Type];
					var bytecode = program?.LoadCombo( entry.Static ).Dynamic( entry.Dynamic )?.Shader;
					if ( bytecode is null )
					{
						moduleManifest.Drop( shader.Name, entry );
						continue;
					}

					Module( bytecode, $"{shader.Name} {entry.Type}" );
					System.Threading.Interlocked.Increment( ref moduleManifest.Made );
				}
				catch ( Exception e ) when ( e is KeyNotFoundException or InvalidDataException or IndexOutOfRangeException )
				{
					moduleManifest.Drop( shader.Name, entry );
				}
				catch ( Exception e ) when ( e is GpuException or ArgumentException or ObjectDisposedException )
				{
					// Disposal can race the worker.
					return;
				}
			}
		} );

		lock ( modulesAhead )
		{
			modulesAhead.RemoveAll( t => t.IsCompleted );
			modulesAhead.Add( task );
		}
	}

	/// <summary>
	/// A shader by path (<c>shaders/complex.shader</c>, with or without <c>_c</c>) or by bare name (<c>downsample_spd</c>),
	/// or null if there's no compiled file for it. Threads asking for one at once share one load.
	/// </summary>
	public ShaderFile Load( string path )
		=> Load( path, out _ );

	/// <summary>Load a shader and report whether a change to the mounted files may change the result.</summary>
	public ShaderFile Load( string path, out bool mountDependent ) => Load( path, out mountDependent, out _ );

	/// <summary>
	/// Like <see cref="Load(string, out bool)"/>, with <paramref name="retry"/> set after a transient mount read failure.
	/// </summary>
	internal ShaderFile Load( string path, out bool mountDependent, out bool retry )
	{
		var key = path.Replace( '\\', '/' );
		if ( key.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) key = key[..^2];

		key = ShaderAliases.ResolveMoved( key );
		retry = false;
		for ( var attempt = 0; ; attempt++ )
		{
			Lazy<Look> load;
			// Capture the version before searching so concurrent changes invalidate the result.
			var version = new LookedIn( Files.Version, FilesGeneration );
			var roots = Files.Roots.Count;
			lock ( files )
			{
				var has = files.TryGetValue( key, out var cached );
				if ( has && (added.ContainsKey( key ) || cached.IsCurrent( version, roots )) )
				{
					// The stamp still matches. Cache the version to avoid another file check until the next write.
					if ( cached.In != version && !added.ContainsKey( key ) ) files[key] = cached with { In = version };
					mountDependent = cached.MountDependent;
					retry = cached.RetryAt != long.MaxValue;
					return cached.Shader;
				}

				if ( missing.TryGetValue( key, out var miss ) && miss.In == version && Environment.TickCount64 < miss.RetryAt )
				{
					mountDependent = true;
					retry = miss.RetryAt != long.MaxValue;
					return null;
				}

				// Only join a load from this version. Reuse the previous shader if its file stamp still matches.
				var before = has ? cached : default;
				if ( loading.TryGetValue( key, out var inFlight ) && inFlight.Version == version ) load = inFlight.Load;
				else loading[key] = (version, load = new( () => LoadUncached( key, before ) ));
			}

			try
			{
				var look = load.Value;
				var (shader, dependent) = (look.Shader, look.MountDependent);
				var found = new Found( shader, dependent, version, roots, look.File, look.Stamp );
				var again = false;
				lock ( files )
				{
					// Recheck under the publishing lock. A concurrent addition or newer valid result takes precedence.
					var live = new LookedIn( Files.Version, FilesGeneration );
					var liveRoots = Files.Roots.Count;
					var current = shader is null ? live == version : found.IsCurrent( live, liveRoots );
					if ( files.TryGetValue( key, out var cached ) && (added.ContainsKey( key ) || cached.IsCurrent( live, liveRoots )) )
					{
						(shader, dependent) = (cached.Shader, cached.MountDependent);
						look = look with { Transient = cached.RetryAt != long.MaxValue };
					}
					else if ( !current ) again = attempt < MaxLookAgain;

					// A failed mount read can hide a higher-priority shader even when the lookup succeeds.
					else if ( look.Transient && attempt < MaxLookAgain ) again = true;
					else if ( shader is not null )
					{
						files[key] = look.Transient ? found with { RetryAt = Environment.TickCount64 + TransientMissMilliseconds } : found;
						missing.Remove( key );
					}
					else
					{
						files.Remove( key );
						missing[key] = (version, look.Transient ? Environment.TickCount64 + TransientMissMilliseconds : long.MaxValue);
					}
				}

				if ( again ) continue;
				MakeRecordedModules( shader );
				mountDependent = dependent;
				retry = look.Transient;
				return shader;
			}
			finally
			{
				lock ( files )
				{
					if ( loading.TryGetValue( key, out var inFlight ) && inFlight.Load == load ) loading.Remove( key );
				}
			}
		}
	}

	readonly Dictionary<string, byte[]> added = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Replace the shader at <paramref name="path"/>. Returns false if its compiled hash is unchanged.
	/// </summary>
	public bool Add( string path, byte[] compiled )
	{
		ArgumentNullException.ThrowIfNull( compiled );
		var key = path.Replace( '\\', '/' ).TrimStart( '/' );
		if ( key.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) key = key[..^2];
		key = ShaderAliases.ResolveMoved( key );
		var hash = System.Security.Cryptography.SHA256.HashData( compiled );
		lock ( files )
		{
			if ( added.TryGetValue( key, out var known ) && known.AsSpan().SequenceEqual( hash ) ) return false;
		}

		ShaderFile shader;
		if ( CompiledShaderFormat.IsSlang( compiled ) )
		{
			if ( Modules is null ) throw new NotSupportedException( $"No Slang shader module provider is installed for {key}." );
			System.Threading.Interlocked.Increment( ref written );
			InvalidateModuleFiles( key );
			shader = Modules.Describe( key, compiled );
		}
		else
		{
			shader = ReadCompiled( compiled, key );
		}

		lock ( files )
		{
			if ( shader is not null ) files[key] = new Found( shader, false, default );
			else files.Remove( key );
			added[key] = hash;
			missing.Remove( key );
		}

		return true;
	}

	void InvalidateModuleFiles( string key )
	{
		if ( Modules is not { } modules ) return;
		var bare = !key.Contains( '/' ) && !key.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase );
		var shaderPath = bare ? $"shaders/{key}.shader" : key;
		if ( Files.Find( key, out _ ) is { } found ) modules.Invalidate( found );
		if ( bare && Files.Find( shaderPath, out _ ) is { } bareFound ) modules.Invalidate( bareFound );
		if ( Files.FindSource( shaderPath + "_c" ) is { } compiledSource ) modules.Invalidate( compiledSource );
		if ( Files.FindSource( shaderPath ) is { } source ) modules.Invalidate( source );
	}

	Look LoadUncached( string key, Found before )
	{
		var failures = Files.ResolveFailures;
		var look = LookUp( key, before );
		return Files.ResolveFailures != failures ? look with { Transient = true } : look;
	}

	Look LookUp( string key, Found before )
	{
		bool Same( string file, long stamp ) => before.Shader is not null && stamp != -1 && stamp == before.Stamp && string.Equals( file, before.File, StringComparison.OrdinalIgnoreCase );

		var bare = !key.Contains( '/' ) && !key.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase );
		var shaderPath = bare ? $"shaders/{key}.shader" : key;

		// Module lookups combine the name with each root directly, so a name that climbs out of them finds nothing.
		if ( !ContentFiles.IsContainedName( shaderPath.Replace( '\\', '/' ).TrimStart( '/' ) ) ) return new( null, false );

		// A root module takes precedence over stale VFX binaries, including copies in mounted packages.
		var moduleOnly = Modules is { } m && !m.Skips( shaderPath + "_c" ) && Leftover( shaderPath );
		string full = null;

		// A later mount can shadow a bare name resolved through the secondary shaders/ path.
		var fromRoot = false;
		if ( !moduleOnly )
		{
			full = Files.Find( key, out fromRoot );
			if ( full is null && bare ) full = Files.Find( shaderPath );

			// Package files have hashed paths, so check the module policy for the resolved file too.
			if ( full is not null && Modules is not null && !Modules.Skips( full ) && Leftover( shaderPath ) ) full = null;
		}

		if ( full is not null )
		{
			// Stamp before reading so concurrent rewrites invalidate the cached shader.
			var stamp = StampOf( full );
			if ( Same( full, stamp ) ) return new( before.Shader, !fromRoot, full, stamp );

			// Compiled Slang modules can also use the .shader_c extension.
			ShaderFile shader;
			if ( IsSlangCompiled( full ) ) shader = Modules?.Describe( full );

			// A standalone module can sit beside a binary intended for the Source 2 renderer.
			else shader = (!CompiledFirst ? Modules?.DescribeStandalone( full ) : null) ?? LoadCompiled( full );
			return new( shader, shader is null || !fromRoot, full, stamp );
		}

		// A module found without a compiled file can be shadowed by a later mount unless the shader is module-only.
		if ( Modules is not { } modules ) return new( null, true );
		foreach ( var root in Files.Roots )
		{
			var compiled = Path.GetFullPath( Path.Combine( root, shaderPath.TrimStart( '/' ) + "_c" ) );
			var stamp = StampOf( compiled );
			if ( Same( compiled, stamp ) ) return new( before.Shader, !moduleOnly, compiled, stamp );
			if ( modules.Describe( compiled ) is { } described ) return new( described, !moduleOnly, compiled, stamp );
		}

		if ( shaderPath.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase )
			&& Files.FindSource( shaderPath ) is { } source
			&& !Files.Roots.Any( r => source.StartsWith( r, StringComparison.OrdinalIgnoreCase ) ) )
		{
			var described = Path.ChangeExtension( source, ".shader_c" );
			var stamp = StampOf( described );
			if ( Same( described, stamp ) ) return new( before.Shader, true, described, stamp );
			if ( modules.Describe( described ) is { } game ) return new( game, true, described, stamp );
		}

		return new( null, true );
	}

	/// <summary>
	/// A source module or standalone Slang binary in a root supersedes the VFX binary. Check both the shader name and its alias target.
	/// </summary>
	bool Leftover( string shader )
	{
		var relative = shader.Replace( '\\', '/' ).TrimStart( '/' );
		if ( relative.EndsWith( ".shader_c", StringComparison.OrdinalIgnoreCase ) ) relative = relative[..^2];
		if ( !relative.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase ) ) return false;
		var standsFor = ShaderAliases.Resolve( relative );
		// Also accept standalone .slang_c files.
		var older = standsFor[..^".shader".Length] + ".slang_c";
		var module = false;
		foreach ( var root in Files.Roots )
		{
			module |= File.Exists( Path.Combine( root, relative ) ) || File.Exists( Path.Combine( root, standsFor ) ) || File.Exists( Path.Combine( root, older ) ) || IsSlangCompiled( Path.Combine( root, standsFor + "_c" ) );
		}

		return module;
	}

	/// <summary>
	/// Whether the compiled file at a path is a Slang compile (<c>SLGC</c>) rather than a vfx resource, by its content: one that
	/// starts <c>SLGC</c>, as <c>ShaderFormat.IsSlangCompiled</c> tells it (the device sets <c>ShaderFormat.IsSlangCompiledFile</c>).
	/// </summary>
	public Func<string, bool> IsSlangCompiled { get; set; } = StartsSlgc;

	/// <summary>Whether the file at <paramref name="path"/> starts <c>SLGC</c> (a Slang compile); false when it can't be read.</summary>
	static bool StartsSlgc( string path )
	{
		try
		{
			using var stream = File.OpenRead( path );
			Span<byte> start = stackalloc byte[4];
			return stream.Read( start ) == 4 && CompiledShaderFormat.IsSlang( start );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			return false;
		}
	}

	/// <summary>
	/// Told once for each shader that won't load (one an older engine compiled that nothing recompiles, or whose recompile
	/// failed), with why: its materials draw the error shader, as native's do.
	/// </summary>
	public Action<string> Unloaded { get; set; }

	readonly HashSet<string> unloaded = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// What a material whose shader won't load draws with, as native's material system draws it: the error shader, in its one
	/// mode (it stands in for every mode). Null without one.
	/// </summary>
	ShaderVariant ErrorVariant( Func<string, int?> dynamicCombos, Func<string, int?> attributes, ShaderFile requested = null )
	{
		if ( Load( ErrorShader ) is not { Outdated: null } error || error.Modes.Count == 0 || ReferenceEquals( requested, error ) ) return null;
		return Variant( error, error.Modes[0].Name, [], dynamicCombos, attributes );
	}

	/// <summary>The shader native's material system falls back to.</summary>
	public const string ErrorShader = "shaders/error.shader";

	ShaderFile NotLoaded( string path, string why )
	{
		bool first;
		lock ( unloaded ) first = unloaded.Add( path );
		if ( first ) Unloaded?.Invoke( $"{path} won't load, so its materials draw the error shader: {why}" );
		return null;
	}

	ShaderFile LoadCompiled( string path )
	{
		try
		{
			return ReadCompiledFile( path );
		}
		catch ( ShaderOutdatedException outdated )
		{
			// Its stages from a module made from the source embedded in it, compiled here: nothing recompiles the file
			if ( Modules is { } modules )
			{
				ShaderFile old = null;
				try
				{
					old = ReadCompiledFile( path, allowOutdated: true );
				}
				catch ( InvalidDataException )
				{
				}

				if ( old is not null && modules.Has( old ) ) return old;
			}

			return NotLoaded( path, $"{outdated.Message}, and its embedded source makes no module here" );
		}
	}

	/// <summary>
	/// A GPU-driven variant's material textures are texture variables at this register plus their word in the material
	/// record (<c>BOREALIS_GPU_DRIVEN_TEXTURE_REGISTER</c>, <c>src/vfx/vfx_vulkan/borealis_gpu_driven.h</c>).
	/// </summary>
	public const int GpuDrivenTextureRegister = 1024;

	// Each shader's GPU-driven file; none, with the generation it wasn't found in (FilesGeneration)
	readonly Dictionary<ShaderFile, (ShaderFile Variant, long Generation)> gpuDriven = new( ReferenceEqualityComparer.Instance );

	/// <summary>
	/// A shader's GPU-driven variant: its module's GPU-driven form (<see cref="IShaderModules.HasGpuDriven"/>) for a shader with
	/// only a module, else <c>name.gpudriven.shader_c</c> beside its <c>.shader_c</c> (an older engine's compile), loaded once;
	/// null when there's none, and its draws are CPU-driven (a package's shader). Same modes, features and combos as the shader.
	/// </summary>
	public ShaderFile GpuDriven( ShaderFile shader )
	{
		if ( shader is null ) return null;

		// A shader with only a module has its GPU-driven form there, if any (a .gpudriven.shader_c beside it is Source 2's
		// compile's, unread like its .shader_c); so does an outdated one, from the module made from its embedded source
		if ( shader.ModuleOnly || shader.Outdated is not null ) return Modules?.HasGpuDriven( shader ) == true ? shader : null;

		var generation = FilesGeneration;
		lock ( gpuDriven )
		{
			if ( gpuDriven.TryGetValue( shader, out var cached ) && (cached.Variant is not null || cached.Generation == generation) ) return cached.Variant;
		}

		ShaderFile variant = null;
		const string suffix = ".shader_c";
		if ( shader.Name.EndsWith( suffix, StringComparison.OrdinalIgnoreCase ) )
		{
			var path = shader.Name[..^suffix.Length] + ".gpudriven" + suffix;
			try
			{
				if ( File.Exists( path ) ) variant = ReadCompiledFile( path );
			}
			catch ( Exception e ) when ( e is ShaderOutdatedException or InvalidDataException )
			{
				// Use CPU-driven draws if the optional variant is outdated or invalid.
			}
		}

		lock ( gpuDriven ) gpuDriven[shader] = (variant, generation);
		MakeRecordedModules( variant );
		return variant;
	}

	const int MaxFallbackFeatures = 64;

	/// <summary>
	/// Map features to the fallback shader by name. Features missing from <paramref name="shader"/> take the value zero.
	/// </summary>
	static void FallbackFeatures( ShaderFile shader, ReadOnlySpan<int> features, ShaderFile fallback, Span<int> carried )
	{
		carried.Clear();
		var names = fallback.Features?.StaticCombos;
		for ( int i = 0; i < carried.Length; i++ )
		{
			var index = shader.FeatureIndex( names[i].Name );
			if ( index >= 0 && index < features.Length ) carried[i] = features[index];
		}
	}

	int ResolveFallbacks( ref ShaderFile shader, ref ShaderMode drawMode, string mode, ReadOnlySpan<int> features, Span<int> carried )
		=> ResolveFallbacks( loadFallback ??= Load, ref shader, ref drawMode, mode, features, carried );

	Func<string, ShaderFile> loadFallback;

	/// <summary>
	/// Follow a mode's fallbacks (<c>Depth( "depth_only.shader" )</c>, whose own mode may fall back again) from
	/// <paramref name="shader"/> to the shader that draws <paramref name="mode"/>, carrying the material's features over at
	/// each hop (<see cref="FallbackFeatures"/>) into <paramref name="carried"/>: how many it holds, or -1 when a fallback
	/// doesn't load, has no such mode, or leads back to a shader already passed (a cycle draws nothing rather than recursing).
	/// </summary>
	internal static int ResolveFallbacks( Func<string, ShaderFile> load, ref ShaderFile shader, ref ShaderMode drawMode, string mode, ReadOnlySpan<int> features, Span<int> carried )
	{
		var first = shader;
		HashSet<ShaderFile> visited = null;
		Span<int> mapped = stackalloc int[MaxFallbackFeatures];
		var count = 0;
		while ( !string.IsNullOrEmpty( drawMode.Fallback ) )
		{
			var fallback = load( drawMode.Fallback.Contains( '/' ) ? drawMode.Fallback : $"shaders/{drawMode.Fallback}" );
			if ( fallback is null || ReferenceEquals( fallback, first ) || fallback.Mode( mode ) is not { } nextMode ) return -1;
			if ( !ReferenceEquals( shader, first ) )
			{
				visited ??= new( ReferenceEqualityComparer.Instance ) { shader };
				if ( !visited.Add( fallback ) ) return -1;
			}

			count = Math.Min( fallback.Features?.StaticCombos.Length ?? 0, MaxFallbackFeatures );
			FallbackFeatures( shader, features, fallback, mapped[..count] );
			mapped[..count].CopyTo( carried );
			features = carried[..count];
			shader = fallback;
			drawMode = nextMode;
		}

		return count;
	}

	/// <summary>
	/// The variant of <paramref name="shader"/> that draws <paramref name="mode"/> for a material with these feature
	/// values (by feature index; see <see cref="ShaderFile.FeatureIndex"/>), with dynamic combos from
	/// <paramref name="dynamicCombos"/> and specialization attributes from <paramref name="attributes"/>. Null when the
	/// shader has no such mode. Throws if the combo was never compiled. With <paramref name="gpuDriven"/>, from the
	/// shader's GPU-driven file (a mode's fallback shader's too); null when there's none.
	/// </summary>
	public ShaderVariant Variant( ShaderFile shader, string mode, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos = null, Func<string, int?> attributes = null, bool gpuDriven = false )
		=> Variant( shader, mode, features, dynamicCombos, attributes, gpuDriven, out _ );

	/// <summary>
	/// <see cref="Variant(ShaderFile, string, ReadOnlySpan{int}, Func{string, int?}, Func{string, int?}, bool)"/>, saying
	/// with <paramref name="pending"/> that the shader's module is still compiling (<see cref="ModuleProgram.Pending"/>):
	/// the variant is then its compiled programs', or null when it has none, and isn't the one to keep.
	/// </summary>
	public ShaderVariant Variant( ShaderFile shader, string mode, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos, Func<string, int?> attributes, bool gpuDriven, out bool pending )
	{
		pending = false;
		var requested = shader;
		var drawMode = shader.Mode( mode );
		if ( drawMode is null ) return null;
		scoped Span<int> carried = default;
		scoped ReadOnlySpan<int> selectedFeatures = features;
		if ( !string.IsNullOrEmpty( drawMode.Fallback ) )
		{
			carried = stackalloc int[MaxFallbackFeatures];
			var count = ResolveFallbacks( ref shader, ref drawMode, mode, features, carried );
			if ( count < 0 ) return null;
			selectedFeatures = carried[..count];
		}

		// Use compiled programs while a module is pending if their bindings are compatible.
		if ( !gpuDriven && Modules is { } modules && (!CompiledFirst || shader.ModuleOnly) && modules.Has( shader ) && modules.Compile( shader, drawMode, selectedFeatures, dynamicCombos, attributes ) is { } compiled )
		{
			if ( !ReferenceEquals( compiled, ModuleProgram.Pending ) ) return ModuleVariant( shader, drawMode, compiled );
			pending = true;
			if ( shader.Outdated is not null || shader.ModuleOnly ) return null;
		}

		// Outdated programs use incompatible bindings. Their embedded source must supply the module.
		if ( shader.Outdated is not null && !gpuDriven )
		{
			NotLoaded( shader.Name, $"{shader.Outdated}, and no compatible shader variant is ready" );
			return ErrorVariant( dynamicCombos, attributes, requested );
		}

		if ( shader.ModuleOnly || shader.Outdated is not null )
		{
			if ( !gpuDriven || Modules is not { } own || (CompiledFirst && !shader.ModuleOnly) || !own.HasGpuDriven( shader ) ) return null;
			var form = own.CompileGpuDriven( shader, drawMode, selectedFeatures, dynamicCombos, attributes );
			if ( ReferenceEquals( form, ModuleProgram.Pending ) )
			{
				pending = true;
				return null;
			}

			return form is null ? null : ModuleVariant( shader, drawMode, form );
		}

		if ( gpuDriven )
		{
			shader = GpuDriven( shader );
			if ( shader is null ) return null;
			drawMode = shader.Mode( mode );
			if ( drawMode is null ) return null;
		}

		// Without a geometry stage the compiled programs would draw unexpanded primitives.
		if ( shader[ShaderProgramType.Geometry] is not null && !GeometryPrograms ) return null;

		ShaderStage Stage( ShaderProgramType type, ReadOnlySpan<int> features )
		{
			var program = shader[type];
			if ( program is null ) return null;

			var (combo, dynamic) = Combos( shader, drawMode, program, features, dynamicCombos );
			return new ShaderStage( this, type, program, combo, dynamic, attributes, features );
		}

		var vertex = Stage( ShaderProgramType.Vertex, selectedFeatures );
		var pixel = Stage( ShaderProgramType.Pixel, selectedFeatures );
		var compute = Stage( ShaderProgramType.Compute, selectedFeatures );

		// GPU-driven materials always share variants so their draws can share a multi-draw.
		if ( !ShareVariants && !gpuDriven ) return new ShaderVariant( this, shader, drawMode, vertex, pixel, compute );
		var key = new VariantKey( drawMode, vertex?.Dynamic, pixel?.Dynamic, compute?.Dynamic, ConstantsKey( vertex, pixel, compute ) );
		lock ( variants )
		{
			if ( variants.TryGetValue( key, out var shared ) ) return shared;
			var variant = new ShaderVariant( this, shader, drawMode, vertex, pixel, compute );
			variants[key] = variant;
			return variant;
		}
	}

	/// <summary>
	/// A stand-in for <see cref="Variant(ShaderFile, string, ReadOnlySpan{int}, Func{string, int?}, Func{string, int?}, bool, out bool)"/>'s
	/// variant while it or its pipeline is made: the same stages in their generic form (<see cref="IShaderModules.CompileGeneric"/>),
	/// which read the dynamic combos they can from <c>$Globals</c>, with the render states of these values. Its stages are
	/// shared by every value of those combos, so their pipeline parts are made once for all of them. Null when the shader has
	/// no module or no generic form; with <paramref name="pending"/>, not yet: its stages are compiling.
	/// </summary>
	public ShaderVariant GenericVariant( ShaderFile shader, string mode, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos, Func<string, int?> attributes, out bool pending, bool wait = false )
	{
		pending = false;
		if ( Modules is not { } modules || shader.Outdated is not null ) return null;
		var drawMode = shader.Mode( mode );
		if ( drawMode is null ) return null;
		scoped Span<int> carried = default;
		scoped ReadOnlySpan<int> selectedFeatures = features;
		if ( !string.IsNullOrEmpty( drawMode.Fallback ) )
		{
			carried = stackalloc int[MaxFallbackFeatures];
			var count = ResolveFallbacks( ref shader, ref drawMode, mode, features, carried );
			if ( count < 0 ) return null;
			selectedFeatures = carried[..count];
		}

		if ( (CompiledFirst && !shader.ModuleOnly) || !modules.Has( shader ) ) return null;
		var compiled = modules.CompileGeneric( shader, drawMode, selectedFeatures, dynamicCombos, attributes, wait );
		if ( ReferenceEquals( compiled, ModuleProgram.Pending ) )
		{
			pending = true;
			return null;
		}

		return compiled is null ? null : ModuleVariant( shader, drawMode, compiled );
	}

	/// <summary>
	/// Make <paramref name="shader"/>'s stand-in (<see cref="GenericVariant"/>) for <paramref name="mode"/> with these dynamic
	/// combos (null: each at its first value), waiting for its stages to compile: on a worker, ahead of its draws. Null when
	/// it has none.
	/// </summary>
	public ShaderVariant MakeStandIn( ShaderFile shader, string mode, Func<string, int?> dynamicCombos = null ) => GenericVariant( shader, mode, [], dynamicCombos ?? (static _ => null), static _ => null, out _, wait: true );

	/// <summary>
	/// Mark the stand-ins and first dynamic variants as precompiled so draws can request them immediately.
	/// </summary>
	public void MadeAhead( ShaderFile shader ) => madeAhead.TryAdd( shader, 0 );

	/// <summary>Whether <paramref name="shader"/>'s stand-ins and first variants were made ahead (<see cref="MadeAhead(ShaderFile)"/>).</summary>
	public bool IsMadeAhead( ShaderFile shader ) => madeAhead.ContainsKey( shader );

	readonly System.Collections.Concurrent.ConcurrentDictionary<ShaderFile, byte> madeAhead = new();

	/// <summary>
	/// A static and dynamic combo of one of <paramref name="shader"/>'s programs for a mode and feature values; with
	/// <paramref name="statesOnly"/>, without their shaders (<see cref="ShaderProgram.LoadComboStates"/>). Throws if the
	/// static combo was never compiled.
	/// </summary>
	static (StaticCombo Static, DynamicCombo Dynamic) Combos( ShaderFile shader, ShaderMode drawMode, ShaderProgram program, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos, bool statesOnly = false )
	{
		var staticId = shader.StaticComboId( program, drawMode, features );
		if ( !program.HasCombo( staticId ) ) staticId = Allowed( shader, drawMode, program, features, staticId );
		if ( !program.HasCombo( staticId ) ) throw new InvalidDataException( $"{shader.Name}: {program.Type} static combo {staticId} for mode {drawMode.Name} wasn't compiled (skipped by its rules)" );
		var combo = statesOnly ? program.LoadComboStates( staticId ) : program.LoadCombo( staticId );

		var dynamicId = ShaderFile.DynamicComboId( program, dynamicCombos, features );
		var dynamic = combo.Dynamic( dynamicId ) ?? combo.Dynamic( 0 ) ?? throw new InvalidDataException( $"{shader.Name}: {program.Type} has no dynamic combo {dynamicId}" );
		return (combo, dynamic);
	}

	/// <summary>
	/// Try disabling active feature combos in reverse order until the compiler rules allow the combination.
	/// </summary>
	static ulong Allowed( ShaderFile shader, ShaderMode drawMode, ShaderProgram program, ReadOnlySpan<int> features, ulong id )
	{
		var values = features.ToArray();
		var combos = program.StaticCombos;
		for ( int c = combos.Length - 1; c >= 0; c-- )
		{
			var feature = combos[c].FeatureIndex;
			if ( combos[c].Source != 0 || feature < 0 || feature >= values.Length || values[feature] == 0 ) continue;
			values[feature] = 0;
			var allowed = shader.StaticComboId( program, drawMode, values );
			if ( program.HasCombo( allowed ) ) return allowed;
		}

		return id;
	}

	/// <summary>
	/// The render state of <see cref="Variant(ShaderFile, string, ReadOnlySpan{int}, Func{string, int?}, Func{string, int?}, bool)"/>'s
	/// variant for <paramref name="mode"/> with these feature values and no dynamic combos set (<see cref="ShaderVariant.State"/>),
	/// read without making it: no shaders read (the shared modules they reference stay compressed), no shader modules,
	/// layouts or reflection, and no module compile where the shader's module gives its render states
	/// (<see cref="IShaderModules.PixelRenderStates"/>). Null when the shader has no such mode. Throws as the variant does
	/// when the combo was never compiled.
	/// </summary>
	public ShaderPipelineState PixelState( ShaderFile shader, string mode, ReadOnlySpan<int> features ) => PixelState( shader, mode, features, out _ );

	/// <summary>
	/// <see cref="PixelState(ShaderFile, string, ReadOnlySpan{int})"/>, saying with <paramref name="pending"/> that the shader
	/// is still compiling in the background: null then, and asked again later.
	/// </summary>
	public ShaderPipelineState PixelState( ShaderFile shader, string mode, ReadOnlySpan<int> features, out bool pending )
	{
		pending = false;
		var drawMode = shader.Mode( mode );
		if ( drawMode is null ) return null;
		scoped Span<int> carried = default;
		scoped ReadOnlySpan<int> selectedFeatures = features;
		if ( !string.IsNullOrEmpty( drawMode.Fallback ) )
		{
			carried = stackalloc int[MaxFallbackFeatures];
			var count = ResolveFallbacks( ref shader, ref drawMode, mode, features, carried );
			if ( count < 0 ) return null;
			selectedFeatures = carried[..count];
		}

		if ( Modules is { } modules && (!CompiledFirst || shader.ModuleOnly) && modules.Has( shader ) )
		{
			if ( modules.PixelRenderStates( shader, drawMode, selectedFeatures ) is { } states ) return ShaderPipelineState.Resolve( null, states, null );
			return Variant( shader, mode, selectedFeatures )?.State;
		}

		if ( shader.Outdated is not null ) return ErrorVariant( null, null )?.State;
		if ( shader.ModuleOnly ) return null;

		var program = shader[ShaderProgramType.Pixel];
		if ( program is null ) return ShaderPipelineState.Resolve( null );
		var (combo, dynamic) = Combos( shader, drawMode, program, selectedFeatures, null, statesOnly: true );
		return ShaderStage.PixelState( program, combo, dynamic, selectedFeatures );
	}

	/// <summary>
	/// Whether <see cref="PixelState(ShaderFile, string, ReadOnlySpan{int})"/>'s state needs a stencil
	/// (<see cref="ShaderPipelineState.NeedsStencil"/>). Throws as it does.
	/// </summary>
	public bool NeedsStencil( ShaderFile shader, string mode, ReadOnlySpan<int> features ) => NeedsStencil( shader, mode, features, out _ );

	/// <summary>
	/// <see cref="NeedsStencil(ShaderFile, string, ReadOnlySpan{int})"/>, false with <paramref name="pending"/> while the shader
	/// recompiles in the background: the answer isn't known yet.
	/// </summary>
	public bool NeedsStencil( ShaderFile shader, string mode, ReadOnlySpan<int> features, out bool pending ) => PixelState( shader, mode, features, out pending )?.NeedsStencil == true;

	/// <summary>
	/// Where shaders that have source modules are compiled from (pass modules: docs/reference/borealis-slang-materials.md);
	/// null draws every shader from its compiled programs.
	/// </summary>
	public IShaderModules Modules { get; set; }

	/// <summary>
	/// Draw every shader that has compiled programs from them, not from its module (comparisons against the compiled route):
	/// a shader only a module describes still draws from it, having nothing else.
	/// </summary>
	public bool CompiledFirst { get; set; }

	/// <summary>
	/// Whether a shader with a geometry stage gives variants from its programs (their vertex and pixel stages, without it),
	/// for comparing them with its module's; off, it draws only from its module.
	/// </summary>
	public bool GeometryPrograms { get; set; }

	/// <summary>Called when a new pass-module <see cref="ShaderVariant"/> is published.</summary>
	public Action<ShaderVariant> ModuleVariantCreated { get; set; }

	readonly Dictionary<string, ShaderVariant> moduleVariants = new( StringComparer.Ordinal );

	ShaderVariant ModuleVariant( ShaderFile shader, ShaderMode mode, ModuleProgram program )
	{
		var key = $"{shader.Name}|{mode.Name}|{program.Key}";
		lock ( moduleVariants )
		{
			if ( moduleVariants.TryGetValue( key, out var known ) ) return known;
		}

		ShaderStage Stage( ModuleStage stage ) => stage is null ? null : new ShaderStage( this, shader, stage );
		var variant = new ShaderVariant( this, shader, mode, Stage( program.Vertex ), Stage( program.Pixel ), Stage( program.Compute ), fromModule: true, task: Stage( program.Task ), mesh: Stage( program.Mesh ) );
		bool added;
		lock ( moduleVariants )
		{
			added = moduleVariants.TryAdd( key, variant );
			if ( !added ) variant = moduleVariants[key];
		}

		if ( added ) ModuleVariantCreated?.Invoke( variant );
		return variant;
	}

	readonly record struct VariantKey( ShaderMode Mode, DynamicCombo Vertex, DynamicCombo Pixel, DynamicCombo Compute, string Constants );

	readonly Dictionary<VariantKey, ShaderVariant> variants = new();

	/// <summary>Whether materials that resolve to the same variant share it (on); off, each asks for its own. For comparisons.</summary>
	public bool ShareVariants { get; set; } = true;

	/// <summary>Variants made: one per distinct mode, combos and specialization constants, however many materials draw it.</summary>
	public int VariantCount
	{
		get
		{
			lock ( variants ) return variants.Count;
		}
	}

	static string ConstantsKey( ShaderStage vertex, ShaderStage pixel, ShaderStage compute )
	{
		var key = new System.Text.StringBuilder();
		foreach ( var stage in (ReadOnlySpan<ShaderStage>)[vertex, pixel, compute] )
		{
			key.Append( '|' );
			if ( stage is null ) continue;
			foreach ( var constant in stage.Constants ) key.Append( constant.Id ).Append( '=' ).Append( constant.Value ).Append( ',' );
			key.Append( stage.ExpressionStates );
		}

		return key.ToString();
	}

	/// <summary>The device module for a shader's SPIR-V, made once per distinct module.</summary>
	internal ShaderHandle Module( ShaderBytecode bytecode, string name )
	{
		var spirv = bytecode.Shared.Spirv;
		lock ( modules )
		{
			if ( modules.TryGetValue( spirv, out var module ) ) return module;
			module = gpu.CreateImmutableShader( spirv, name );
			modules[spirv] = module;
			return module;
		}
	}

	/// <summary>
	/// A stage's module without its outputs at <paramref name="locations"/> (a bit per location; <see cref="SpirvReflection.WithoutOutputs"/>),
	/// made once per module and locations: for a pipeline whose targets don't take them. The stage's own module where it
	/// has none there or they can't be left out.
	/// </summary>
	public ShaderHandle ModuleWithoutOutputs( ShaderStage stage, uint locations, bool coverage = false )
	{
		if ( stage?.Bytecode?.Shared.Spirv is not { } spirv || locations == 0 && !coverage ) return stage?.Module ?? default;
		lock ( modules )
		{
			if ( !fittedModules.TryGetValue( spirv, out var fitted ) ) fittedModules[spirv] = fitted = new();

			// None made: the stage's own. Location 0 is never left out: bit 0 keys one writing its coverage
			var key = locations | (coverage ? 1u : 0u);
			if ( !fitted.TryGetValue( key, out var module ) )
			{
				var changed = coverage ? SpirvReflection.CoverageForKills( spirv ) : null;
				if ( locations != 0 ) changed = SpirvReflection.WithoutOutputs( changed ?? spirv, locations ) ?? changed;
				module = changed is null ? default : gpu.CreateImmutableShader( changed, $"{stage}{(locations != 0 ? $" without outputs {locations:x}" : "")}{(coverage ? " writing coverage" : "")}" );
				fitted[key] = module;
			}

			return module.IsValid ? module : stage.Module;
		}
	}

	/// <summary>A shader's reflection, made once per distinct module.</summary>
	internal SpirvReflection Reflect( ShaderBytecode bytecode ) => reflections.GetValue( bytecode.Shared.Spirv, spirv => SpirvReflection.Read( spirv ) );

	/// <summary>A binding layout for these slots, shared by every variant that has the same set.</summary>
	internal BindingLayoutHandle Layout( List<BindingSlot> slots )
	{
		var key = string.Join( ';', slots.ConvertAll( s => $"{s.Binding},{(int)s.Type},{(int)s.Stages},{s.Count}" ) );
		lock ( layouts )
		{
			if ( layouts.TryGetValue( key, out var layout ) ) return layout;
			layout = gpu.CreateBindingLayout( [.. slots] );
			layouts[key] = layout;
			return layout;
		}
	}

	/// <summary>Destroy every module and layout made here.</summary>
	public void Dispose()
	{
		Task[] ahead;
		lock ( modulesAhead ) ahead = [.. modulesAhead];
		Task.WaitAll( ahead );
		SaveModuleManifest();
		lock ( modules )
		{
			foreach ( var module in modules.Values ) gpu.Destroy( module );
			modules.Clear();
			foreach ( var fitted in fittedModules.Values )
			{
				foreach ( var (_, module) in fitted )
				{
					if ( module.IsValid ) gpu.Destroy( module );
				}
			}

			fittedModules.Clear();
		}

		lock ( layouts )
		{
			foreach ( var layout in layouts.Values ) gpu.Destroy( layout );
			layouts.Clear();
		}
	}
}
