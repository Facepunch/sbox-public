using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Shaders;
using Borealis.Slang;
using Borealis.ShaderRuntime;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SurfaceManifestRequest = Borealis.Backend.SurfacePipelineManifest.Request;

namespace Borealis.Backend;

/// <summary>
/// Loads cooked surface and raw shaders on first use and owns their device modules, layouts, pipelines and material records.
/// </summary>
public sealed partial class SurfaceShaders : IDisposable
{
	readonly BackendDevice device;
	readonly Dictionary<string, SurfaceProgram> programs = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, Task<SurfaceProgram>> compiling = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, CompiledShader> layouts = new( StringComparer.OrdinalIgnoreCase );
	readonly List<string> folders = new();
	SlangCompiler compiler;
	readonly Dictionary<string, List<string>> changedWhileCompiling = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, CompilePriority> priorities = new( StringComparer.OrdinalIgnoreCase );
	bool disposed;

	internal SurfaceShaders( BackendDevice device )
	{
		this.device = device;
		Records = new SurfaceRecords( device.Gpu );
		if ( !BackendDevice.HasSwitch( "-no-pipeline-manifest" ) ) Manifest = new SurfacePipelineManifest( SurfacePipelineManifest.PathBeside( device.Gpu.PipelineCachePath ) );
	}

	/// <summary>
	/// The surface pipelines draws made, kept beside the device's pipeline cache and made again on workers as each program
	/// compiles (<see cref="SurfacePipelineManifest"/>); null without a pipeline cache file or with <c>-no-pipeline-manifest</c>.
	/// </summary>
	internal SurfacePipelineManifest Manifest { get; }

	/// <summary>
	/// Prepares pipeline parts for observed material passes once their specialization values are known. Disable with
	/// <c>-no-prepare-parts</c>.
	/// </summary>
	public bool PrepareParts { get; set; } = !BackendDevice.HasSwitch( "-no-prepare-parts" );

	/// <summary>Last specialization values observed by draws. These global settings are shared across programs.</summary>
	internal IReadOnlyDictionary<string, int> SpecializationValues => specializationValues;

	readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> specializationValues = new( StringComparer.Ordinal );

	/// <summary>
	/// A draw looked a specialization constant up (<see cref="SpecializationValues"/>): the first has every program compiled
	/// so far guess its parts, on a worker.
	/// </summary>
	internal void SpecializationLookedUp( string attribute, int value )
	{
		if ( specializationValues.TryGetValue( attribute, out var known ) && known == value ) return;
		specializationValues[attribute] = value;

		SurfaceProgram[] all;
		lock ( programs )
		{
			if ( valuesLookedUp || disposed ) return;
			valuesLookedUp = true;
			all = [.. programs.Values.Where( p => p is not null )];
		}

		if ( PrepareParts ) _ = Task.Run( () =>
		{
			foreach ( var program in all ) program.PrepareParts();
		} );
	}

	/// <summary>Whether a draw has looked the specialization values up yet: guesses wait for the first (<see cref="SpecializationLookedUp"/>).</summary>
	internal bool ValuesLookedUp
	{
		get
		{
			lock ( programs ) return valuesLookedUp;
		}
	}

	bool valuesLookedUp;

	// The passes each shader's materials draw with (SurfacePassNotes), by program key: noted as materials load (under the programs lock)
	readonly Dictionary<string, uint> notes = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Records the passes to prepare for a material and draw kind. Once the program compiles, a worker prepares newly
	/// observed passes.
	/// </summary>
	internal void NoteMaterial( string file, SurfaceRenderState state, SurfaceDrawKinds kinds )
	{
		if ( file is null ) return;
		var noted = SurfacePassNotes.Of( state, kinds );
		file = Key( file );
		SurfaceProgram program;
		lock ( programs )
		{
			var known = notes.GetValueOrDefault( file );
			if ( (known | noted) == known ) return;
			notes[file] = known | noted;

			if ( !programs.TryGetValue( file, out program ) || program is null ) return;
		}

		if ( PrepareParts ) _ = Task.Run( program.PrepareParts );
	}

	/// <summary>
	/// Records the pass family and draw kind when creating a pipeline. Prepare parts on a worker because the caller
	/// holds the program lock.
	/// </summary>
	internal void NoteDrawn( SurfaceProgram program, SurfaceRenderState state, SurfaceDrawKinds kind )
	{
		if ( program.SourceFile is not { } file ) return;
		var noted = SurfacePassNotes.Of( state, kind );
		file = Key( file );
		lock ( programs )
		{
			var known = notes.GetValueOrDefault( file );
			if ( disposed || (known | noted) == known ) return;
			notes[file] = known | noted;
		}

		_ = Task.Run( program.PrepareParts );
	}

	/// <summary>The passes the materials of a program's file have noted so far (<see cref="NoteMaterial"/>); every pass for a program of no file.</summary>
	internal uint Notes( string file )
	{
		if ( file is null ) return SurfacePassNotes.All;
		lock ( programs ) return notes.GetValueOrDefault( Key( file ) );
	}

	/// <summary>Folders searched for shaders by file name, in order.</summary>
	public IReadOnlyList<string> Folders => folders;

	/// <summary>Search <paramref name="folder"/> for shaders too.</summary>
	public void AddFolder( string folder )
	{
		folder = Path.GetFullPath( folder );
		lock ( programs ) folders.Add( folder );
		Watch( folder );
	}

	/// <summary>
	/// Draw <c>.vmat</c> materials of the <c>.shader</c> <paramref name="shader"/> (<c>shaders/blendable.shader</c>) with the
	/// surface in <paramref name="file"/> (<c>blendable.shader</c>) instead, from materials loaded after this. Each field
	/// takes the material's value of its <c>[Source]</c>, or of its name with a vfx prefix (<c>g_tColorA</c> for
	/// <c>ColorA</c>); the shader's defaults where the material sets none.
	/// </summary>
	public void Convert( string shader, string file )
	{
		lock ( programs ) conversions[ShaderKey( shader )] = file;
	}

	/// <summary>
	/// Whether <paramref name="shader"/> is a core shader with a surface of its own (standard, complex for it, skin), whether or
	/// not <see cref="ConvertShaders"/> is on: by its whole path (<c>shaders/skin.shader</c>), so a package's
	/// <c>shaders/mygame/skin.shader</c> is its own.
	/// </summary>
	internal static bool IsCoreSurface( string shader ) => !string.IsNullOrEmpty( shader ) && CoreName( shader ) is not null;

	/// <summary>Core surfaces read baked lightmaps except skin and eye shaders, which receive baked lighting from probes.</summary>
	internal static bool ReadsLightmaps( string shader ) => !string.IsNullOrEmpty( shader ) && CoreName( shader ) is { } name && name is not ("skin" or "eyeball" or "citizen_eye");

	/// <summary>The surface standing in for <paramref name="shader"/>, or null.</summary>
	internal string ConversionFor( string shader )
	{
		if ( shader is null ) return null;
		lock ( programs )
		{
			if ( conversions.TryGetValue( ShaderKey( shader ), out var file ) ) return file;
		}

		if ( ConvertShaders && CoreName( shader ) is { } core && !NotConvertedByDefault.Contains( core ) ) return DefaultSurface( core, DefaultSurfaces[core] );
		if ( GameSurface( shader ) is { } game ) return game;
		return null;
	}

	readonly Dictionary<string, string> gameSurfaces = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Looks up a game's Slang surface or raw module by resource path, keeping it beside its offline compile. Pass
	/// modules use <see cref="PassModules"/>.
	/// </summary>
	string GameSurface( string shader )
	{
		var name = ShaderPath( shader );
		// Core shader routing respects the per-shader conversion switches.
		if ( CoreName( name ) is not null ) return null;

		// A package's surface shipped compiled alone (its Slang .shader_c, no .shader) is kept by the source path its mount
		// compiles it under (Mount), and declared by the module its compile embeds
		var content = device.Content;
		string path;
		var compiledAlone = false;
		if ( content.FindSource( name ) is { } found ) path = Path.GetFullPath( found );
		else if ( content.FindSource( name + SlangOutput.Suffix ) is { } compiled ) (path, compiledAlone) = (Path.GetFullPath( compiled )[..^SlangOutput.Suffix.Length], true);
		else return null;

		lock ( gameSurfaces )
		{
			// Kept by the file found, a surface or not: a pass module's materials ask again on every load
			if ( gameSurfaces.TryGetValue( path, out var known ) ) return known;
		}

		string surface = null;
		try
		{
			if ( UseOffline )
			{
				var output = PrecompiledSurfaceShaders.PathOf( path );
				if ( !File.Exists( output ) ) throw new InvalidDataException( $"{shader}: compiled shader is missing. Rebuild its shader_c." );
				if ( PrecompiledShaderArchive.IsCompiled( output ) && LoadSurfaceArchive( output )?.Material is not null ) surface = path;
			}
			else
			{
				var text = !compiledAlone ? File.ReadAllText( path )
					: ShaderFormat.IsSlangCompiledFile( SlangOutput.PathOf( path ) ) && SlangOutput.At( SlangOutput.PathOf( path ) ) is { Sources: [var module, ..] } ? module.Text : null;
				if ( text is not null && !ShaderFormat.IsVfxSource( text ) && ShaderDeclaration.Parse( text ) is { Kind: not ShaderModuleKind.Pass, HasMaterial: true } ) surface = path;
			}
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or InvalidDataException )
		{
			if ( UseOffline ) Error?.Invoke( $"{shader}: {e.Message}" );
			lock ( gameSurfaces ) gameSurfaces[path] = null;
			return null;
		}

		if ( surface is not null ) Watch( Path.GetDirectoryName( surface ) );
		lock ( gameSurfaces ) gameSurfaces[path] = surface;
		return surface;
	}

	/// <summary>
	/// Default surface mappings. Named surfaces are resolved from core shaders or content roots. A null entry requests
	/// conversion of the core VFX source.
	/// </summary>
	static readonly Dictionary<string, string> DefaultSurfaces = new( StringComparer.OrdinalIgnoreCase )
	{
		["standard"] = "standard.shader",
		["blendable"] = "blendable.shader",
		["vertex_color"] = "vertex_color.shader",
		["static_overlay"] = "static_overlay.shader",
		["glass"] = "glass.shader",
		["foliage"] = "foliage.shader",
		["fur"] = "fur.shader",
		["skin"] = "skin.shader",
		["eyeball"] = "eyeball_surface.shader",
		["citizen_eye"] = "citizen_eye.shader",
		["terrain_preview"] = "terrain_preview.shader",
		["water_simple"] = "water_simple.shader",
		["terrain"] = "terrain_surface.shader",
		["water"] = "water_surface.shader",
	};

	/// <summary>
	/// Core shaders (by name, <c>eyeball</c>) whose materials load as their <c>.shader</c> even with <see cref="ConvertShaders"/>
	/// on, for comparing one surface against its shader while the others stay surfaces. Read as materials load. Starts with
	/// the names in <c>BOREALIS_SHADER_ROUTE</c> (<c>terrain,water</c>), so a game run can compare them too.
	/// </summary>
	public static HashSet<string> NotConvertedByDefault { get; } = new( (Environment.GetEnvironmentVariable( "BOREALIS_SHADER_ROUTE" ) ?? "").Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ), StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Specialise pipelines for each material's features (<see cref="Borealis.Slang.MaterialLayout.Features"/>), built in the background
	/// while the unspecialised pipeline draws: the default. Read by each device as it's made (<see cref="SpecializeFeatures"/>).
	/// </summary>
	public static bool SpecializeByDefault { get; set; } = true;

	/// <summary>Whether this device specialises surface pipelines for their materials' features; from <see cref="SpecializeByDefault"/>.</summary>
	public bool SpecializeFeatures { get; set; } = SpecializeByDefault;

	/// <summary>
	/// Builds specialized pipelines on a worker while the unspecialized pipeline draws. Disable for deterministic
	/// captures or tests.
	/// </summary>
	public bool SpecializeInBackground { get; set; } = true;

	/// <summary>
	/// Uses a pass's generic pipeline while its specialized pipeline builds. Generic stages read specialization values
	/// from uniforms. Disable with <c>-no-generic-surfaces</c>.
	/// </summary>
	public bool GenericDraws { get; set; } = !BackendDevice.HasSwitch( "-no-generic-surfaces" );

	/// <summary>
	/// Draw with the generic pipeline wherever it's ready, even where the specialised one is made, as if it weren't: for tests,
	/// and its cost (<c>-force-generic-surfaces</c>).
	/// </summary>
	internal bool ForceGeneric { get; set; } = BackendDevice.HasSwitch( "-force-generic-surfaces" );

	internal int genericMade;
	internal long genericDraws, genericFrames, lastGenericFrame = -1;

	/// <summary>Generic pipelines linked, draws (or GPU-driven runs) that drew with one, and the frames that had any.</summary>
	public (int Pipelines, long Draws, long Frames) Generic => (Volatile.Read( ref genericMade ), Interlocked.Read( ref genericDraws ), Interlocked.Read( ref genericFrames ));

	internal long genericNotTried, genericNone, genericNotReady;

	/// <summary>
	/// Counts unavailable specialized draws by fallback outcome. A generic draw can be disabled, lack a generic stage
	/// or still be waiting for its parts.
	/// </summary>
	public (long NotTried, long NoGenericForm, long NotReady) GenericMisses => (Interlocked.Read( ref genericNotTried ), Interlocked.Read( ref genericNone ), Interlocked.Read( ref genericNotReady ));

	/// <summary>A draw drew with a generic pipeline in frame <paramref name="frame"/>.</summary>
	internal void CountGeneric( long frame )
	{
		Interlocked.Increment( ref genericDraws );
		if ( Interlocked.Exchange( ref lastGenericFrame, frame ) != frame ) Interlocked.Increment( ref genericFrames );
	}

	/// <summary>
	/// Prefer Wave32 for opaque surface Forward on supported AMD hardware. The game exposes
	/// <c>r_borealis_forward_wave32</c>; the standalone Lab accepts <c>-no-forward-wave32</c>.
	/// </summary>
	public static bool ForwardWave32
	{
		get => forwardWave32;
		set => forwardWave32 = value;
	}

	static volatile bool forwardWave32 = !BackendDevice.HasSwitch( "-no-forward-wave32" );

	/// <summary>
	/// Whether the last colour pipeline made drew into a normals target too: generic parts queued before any draw
	/// (<see cref="SurfaceProgram.PrepareParts"/>) are made for that, since it changes a pixel stage's outputs.
	/// </summary>
	internal bool ForwardNormals { get; set; } = true;

	/// <summary>
	/// Limits concurrent specialization and gives priority to pipelines blocking draws. The unspecialized pipeline can
	/// draw while specialization waits.
	/// </summary>
	internal System.Threading.SemaphoreSlim SpecializeSlots { get; } = new( Math.Max( Environment.ProcessorCount / 4, 1 ) );

	/// <summary>Whether specialised pipelines wait to start (<see cref="SpecializeSlots"/>); null: while a pipeline a draw asked for is pending. For tests.</summary>
	internal Func<bool> SpecializeHeld { get; set; }

	internal bool HoldsSpecializing => SpecializeHeld?.Invoke() ?? device.Gpu.DeferredPipelines.Pending > 0;

	/// <summary>Controls whether new devices load core materials using their default surface mappings.</summary>
	public static bool ConvertByDefault { get; set; } = true;

	/// <summary>
	/// Whether this device loads the core shaders' materials as the surfaces standing in for them; from
	/// <see cref="ConvertByDefault"/>. Shaders given with <see cref="Convert"/> convert either way.
	/// </summary>
	public bool ConvertShaders { get; set; } = ConvertByDefault;

	readonly Dictionary<string, string> defaultPaths = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>A default surface's path: beside its .shader in the core shaders, or the converter's output in the cache.</summary>
	string DefaultSurface( string key, string surface )
	{
		lock ( defaultPaths )
		{
			if ( defaultPaths.TryGetValue( key, out var known ) ) return known;
			string path = null;
			try
			{
				path = UseOffline
					? new[] { CoreShaders() }.Concat( device.Content.Roots.Select( r => Path.Combine( r, "shaders" ) ) ).Select( f => Path.Combine( f, surface ?? key + ".shader" ) ).FirstOrDefault( f => File.Exists( PrecompiledSurfaceShaders.PathOf( f ) ) )
					: DefaultSurfaceFile( key, surface, CoreShaders(), device.Content.Roots, Path.Combine( Compiler().CacheFolder, "converted" ), Error );
				if ( UseOffline && path is null )
				{
					Watch( CoreShaders() );
					Error?.Invoke( $"{surface ?? key + ".shader"}: compiled surface is missing. Rebuild its shader_c." );
				}
				if ( path is not null ) Watch( Path.GetDirectoryName( path ) );
			}
			catch ( InvalidOperationException e )
			{
				Error?.Invoke( $"{key}.shader: {e.Message}" );
			}

			return defaultPaths[key] = path;
		}
	}

	/// <summary>
	/// Resolves a named surface in the core shaders or content roots. For a null mapping, writes the converted core
	/// shader to <paramref name="converted"/> if its contents changed.
	/// </summary>
	internal static string DefaultSurfaceFile( string key, string surface, string shaders, IEnumerable<string> roots, string converted, Action<string> error )
	{
		if ( surface is not null ) return new[] { shaders }.Concat( roots.Select( r => Path.Combine( r, "shaders" ) ) ).Select( f => Path.Combine( f, surface ) ).FirstOrDefault( File.Exists );
		if ( !File.Exists( Path.Combine( shaders, key + ".shader" ) ) ) return null;

		var result = ShaderConverter.Convert( File.ReadAllText( Path.Combine( shaders, key + ".shader" ) ), key, include => LegacyShaders.ReadInclude( include, [shaders] ) );
		if ( result.Source is null )
		{
			error?.Invoke( $"{key}.shader: not converted ({string.Join( "; ", result.Notes )})" );
			return null;
		}

		Directory.CreateDirectory( converted );
		var path = Path.Combine( converted, key + ".shader" );
		var text = result.Source.Replace( "\n", "\r\n" );
		if ( !File.Exists( path ) || File.ReadAllText( path ) != text ) File.WriteAllText( path, text );
		return path;
	}

	/// <summary>
	/// Every surface the core shaders' materials are drawn with by default, the converted ones written to
	/// <paramref name="converted"/>: what the build compiles offline (<see cref="OfflineShaders"/>).
	/// </summary>
	internal static List<string> DefaultSurfaceFiles( string shaders, IEnumerable<string> roots, string converted, Action<string> error ) =>
		DefaultSurfaces.Select( s => DefaultSurfaceFile( s.Key, s.Value, shaders, roots, converted, error ) ).Where( p => p is not null ).Distinct( StringComparer.OrdinalIgnoreCase ).ToList();

	/// <summary>
	/// A material of the surface in <paramref name="file"/> filled the way a converted <c>.vmat</c> is (see
	/// <see cref="Convert"/>): <paramref name="textures"/> (compiled texture paths) and <paramref name="values"/> by the
	/// <c>.shader</c>'s variable names. Null when the surface doesn't compile.
	/// </summary>
	public GpuMaterial CreateMaterial( string file, IReadOnlyDictionary<string, string> textures, IReadOnlyDictionary<string, float[]> values, string name = null )
	{
		if ( Compile( file ) is not { } compiled ) return null;
		var material = new Borealis.Source2.Materials.MaterialFile
		{
			Name = name ?? file,
			Shader = file,
			Ints = new Dictionary<string, int>(),
			Floats = new Dictionary<string, float>(),
			Vectors = values?.ToDictionary( v => v.Key, v => v.Value ) ?? new Dictionary<string, float[]>(),
			Textures = textures?.ToDictionary( t => t.Key, t => t.Value ) ?? new Dictionary<string, string>(),
			IntAttributes = new Dictionary<string, int>(),
			ShaderVersion = 1,
		};

		return ConvertedMaterial.Create( compiled, material, name ?? file, texture => device.LoadTexture( texture ) );
	}

	/// <summary>Whether any shader has a surface standing in for it.</summary>
	internal bool HasConversions
	{
		get
		{
			if ( ConvertShaders ) return true;
			lock ( programs ) return conversions.Count > 0;
		}
	}

	/// <summary>Materials loaded as the surface standing in for their shader.</summary>
	public int ConvertedMaterials => convertedMaterials;

	int convertedMaterials;
	readonly List<string> convertedPaths = new();

	/// <summary>Which materials of a converted shader load as the surface, by path; null for all. For comparisons.</summary>
	public Func<string, bool> ConvertMaterial { get; set; }

	/// <summary>The paths of the materials loaded as surfaces, in load order, for reports.</summary>
	public IReadOnlyList<string> ConvertedPaths
	{
		get
		{
			lock ( convertedPaths ) return convertedPaths.ToArray();
		}
	}

	internal void CountConverted( string path )
	{
		System.Threading.Interlocked.Increment( ref convertedMaterials );
		lock ( convertedPaths ) convertedPaths.Add( path );
	}

	/// <summary>Surface batches the GPU-driven path has taken, added up over every frame, for reports.</summary>
	public long GpuDrivenBatches => System.Threading.Interlocked.Read( ref gpuDrivenBatches );

	long gpuDrivenBatches;

	internal void CountGpuDriven() => System.Threading.Interlocked.Increment( ref gpuDrivenBatches );

	/// <summary>
	/// A shader as the resource path its materials name it by (<c>shaders/rock.shader</c>), whichever way it's written: a bare
	/// name (<c>rock</c>) is under <c>shaders/</c>, and <c>.shader_c</c>, <c>.vfx</c> or no extension are <c>.shader</c>.
	/// </summary>
	internal static string ShaderPath( string shader )
	{
		var path = shader.Replace( '\\', '/' ).TrimStart( '/' );
		if ( path.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) path = path[..^2];
		if ( !path.Contains( '/' ) ) path = "shaders/" + path;
		return path.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase ) ? path : Path.ChangeExtension( path, ".shader" );
	}

	/// <summary>Normalizes the shader path and resolves aliases for conversion lookups.</summary>
	static string ShaderKey( string shader ) => ShaderAliases.Resolve( ShaderPath( shader ) ).ToLowerInvariant();

	/// <summary>
	/// The core shader <paramref name="shader"/> is (<c>standard</c> for <c>shaders/complex.shader</c>), by its whole path: a
	/// core shader's is <c>shaders/name.shader</c>, and one in a folder of its own (a package's <c>shaders/mygame/water.shader</c>)
	/// is never one, whatever its name. Null for any other.
	/// </summary>
	static string CoreName( string shader )
	{
		var key = ShaderKey( shader );
		const string folder = "shaders/";
		if ( !key.StartsWith( folder, StringComparison.Ordinal ) || key.IndexOf( '/', folder.Length ) >= 0 ) return null;
		var name = key[folder.Length..^".shader".Length];
		return DefaultSurfaces.ContainsKey( name ) ? name : null;
	}

	readonly Dictionary<string, string> conversions = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Called with a shader's compile errors; the material then draws nothing.</summary>
	public Action<string> Error { get; set; } = message => Console.Error.WriteLine( message );

	/// <summary>
	/// Controls background compilation for new devices. While a surface compiles, materials can draw with their
	/// fallback shader. The game enables this unless <c>-wait-for-shaders</c> is set.
	/// </summary>
	public static bool CompileInBackgroundByDefault { get; set; }

	/// <summary>Whether this device's draws wait for a surface to compile; from <see cref="CompileInBackgroundByDefault"/>.</summary>
	public bool CompileInBackground { get; set; } = CompileInBackgroundByDefault;

	/// <summary>Raised each time a program compiled in the background is ready, so what passed over its materials looks again.</summary>
	public int ReadyVersion => System.Threading.Volatile.Read( ref readyVersion );

	int readyVersion;

	/// <summary>Number of surface compiles in progress.</summary>
	public int Compiling
	{
		get
		{
			lock ( programs ) return compiling.Count;
		}
	}

	/// <summary>
	/// Wait until no surface is compiling (one that starts meanwhile too), for tests and captures that need every material
	/// drawn as its surface; false if <paramref name="timeout"/> passed first.
	/// </summary>
	public bool WaitForCompiles( TimeSpan timeout )
	{
		var clock = System.Diagnostics.Stopwatch.StartNew();
		while ( true )
		{
			Task[] running;
			lock ( programs ) running = [.. compiling.Values];
			if ( running.Length == 0 ) return true;
			var left = timeout - clock.Elapsed;
			if ( left <= TimeSpan.Zero || !Task.WaitAll( running, left ) ) return false;
		}
	}

	/// <summary>
	/// Start compiling, in the background, every surface the core shaders' materials are drawn with by default
	/// (<see cref="ConvertShaders"/>), so a map's first draws find them ready or nearly so. Does nothing when the surfaces are
	/// compiled where first drawn instead.
	/// </summary>
	public void Warm()
	{
		if ( !ConvertShaders || !CompileInBackground ) return;
		var paths = new List<string>();
		foreach ( var (key, surface) in DefaultSurfaces )
		{
			if ( NotConvertedByDefault.Contains( key ) || DefaultSurface( key, surface ) is not { } found ) continue;
			var path = Key( found );
			paths.Add( path );
			lock ( programs )
			{
				if ( !programs.ContainsKey( path ) && !compiling.ContainsKey( path ) ) compiling[path] = Start( path, background: true );
			}
		}

		// Reflect material modules on the worker before a draw needs their feature rules.
		warmedPaths = paths;
		WarmingModules = Task.Run( () =>
		{
			foreach ( var path in paths )
			{
				if ( UseOffline ) LoadSurfaceArchive( path );
				else ConvertedMaterial.WarmModule( path );
			}
		} );
	}

	/// <summary>The default surfaces' modules being read by <see cref="Warm"/>, for tests.</summary>
	internal Task WarmingModules { get; private set; }

	List<string> warmedPaths;

	/// <summary>Mark completed default programs at disconnect. A menu draw clears the mark.</summary>
	public void MarkWarmedPrograms()
	{
		if ( warmedPaths is null ) return;
		lock ( programs )
		{
			foreach ( var file in warmedPaths )
				if ( programs.GetValueOrDefault( file ) is { } program ) program.UnusedSinceClose = true;
		}
	}

	/// <summary>Retire default programs the menu hasn't used since the close, just as we retire a hotloaded program.</summary>
	public void ReleaseUnusedPrograms()
	{
		if ( warmedPaths is null ) return;
		lock ( programs )
		{
			foreach ( var file in warmedPaths )
			{
				if ( programs.GetValueOrDefault( file ) is not { UnusedSinceClose: true } program ) continue;
				programs.Remove( file );
				layouts.Remove( file );
				program.Stale = true;
				retired.Add( program );
				Manifest?.Rearm( file );
			}
		}
	}

	/// <summary>
	/// CPU-driven draws can read the record offset per pixel from the vertex stage or use a uniform offset per draw.
	/// GPU-driven draws always use per-pixel offsets because one batch can contain several materials.
	/// </summary>
	public bool MaterialOffsetPerPixel { get; set; }

	/// <summary>The records every surface material's fields are in.</summary>
	internal SurfaceRecords Records { get; }

	/// <summary>The engine's Slang and core shaders, beside the content's <c>core</c> folder.</summary>
	SlangCompiler Compiler()
	{
		lock ( folders )
		{
			if ( compiler is not null ) return compiler;
			var shaders = CoreShaders();
			var game = Path.GetDirectoryName( Path.GetDirectoryName( shaders ) );
			Watch( shaders );
			CompileZones.Install();
			var cache = CacheFolder ?? Path.Combine( game, ".source2", "borealissurfaces" );
			RuntimeShaderCompiles.AddEngineFolder( shaders );
			RuntimeShaderCompiles.AddEngineFolder( Path.Combine( game, "addons" ) );
			// The core shaders converted to surfaces (DefaultSurface): build-shaders compiles them into the core shaders
			RuntimeShaderCompiles.AddEngineFolder( Path.Combine( cache, "converted" ) );
			return compiler = new SlangCompiler( EngineFolders.NativeIn( game ), [shaders] )
			{
				CacheFolder = cache,
				UseOffline = UseOffline,
				Compiled = compile => RuntimeShaderCompiles.Record( compile, Info ),
				Warning = message => Info?.Invoke( $"Borealis.Vulkan: {message}" ),
			};
		}
	}

	/// <summary>The engine's core shaders: in the content root with the surface library (a map's own package comes first in its content).</summary>
	string CoreShaders()
	{
		var core = device.Content.Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "surface.slang" ) ) ) ?? device.Content.Roots.FirstOrDefault()
			?? throw new InvalidOperationException( "No content folder to find the engine's shaders in" );
		return Path.Combine( core, "shaders" );
	}

	/// <summary>
	/// Where compiled surfaces are kept between runs; <c>game/.source2/borealissurfaces</c> beside the engine's own caches
	/// unless set before the first compile.
	/// </summary>
	public string CacheFolder { get; set; }

	/// <summary>
	/// Load compiled surfaces without running Slang. Disable explicitly for shader authoring and compiler tests.
	/// </summary>
	public bool UseOffline { get; set; } = !Environment.GetCommandLineArgs().Any( a => a.Equals( "-no-offline-shaders", StringComparison.OrdinalIgnoreCase ) );

	/// <summary>
	/// Told of each Slang compile here at run time, which the build's offline compile didn't cover (hotload, game code's
	/// shaders, package shaders), one line each with why and how long (<see cref="RuntimeShaderCompiles"/>). The console's
	/// output unless set.
	/// </summary>
	public Action<string> Info { get; set; } = message => Console.WriteLine( message );

	readonly List<FileSystemWatcher> watchers = new();
	readonly List<SurfaceProgram> retired = new();

	/// <summary>
	/// Invalidates programs when a source dependency changes. The previous program remains available during
	/// recompilation and retires after <see cref="RetireFrames"/> frames without a compile in flight.
	/// </summary>
	void Watch( string folder )
	{
		if ( !Directory.Exists( folder ) ) return;
		lock ( watchers )
		{
			if ( watchers.Exists( w => string.Equals( w.Path, folder, StringComparison.OrdinalIgnoreCase ) ) ) return;
			var watcher = new FileSystemWatcher( folder ) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
			watcher.Changed += ( _, e ) => Changed( e.FullPath );
			watcher.Created += ( _, e ) => Changed( e.FullPath );
			watcher.Renamed += ( _, e ) => Changed( e.FullPath );
			watcher.EnableRaisingEvents = true;
			watchers.Add( watcher );
		}
	}

	/// <summary>Programs compiled again after a source change, for reports and tests.</summary>
	public int Hotloads => hotloads;

	int hotloads;

	/// <summary>A file changed on disk (what the watchers call): the programs that read it are dropped.</summary>
	internal void Changed( string path )
	{
		path = Path.GetFullPath( path );
		if ( !UseOffline ) SlangCompiler.SourceChanged();
		if ( path.EndsWith( ".shader_c", StringComparison.OrdinalIgnoreCase ) )
		{
			lock ( gameSurfaces ) gameSurfaces.Clear();
			lock ( defaultPaths ) defaultPaths.Clear();
		}
		lock ( programs )
		{
			// Before publishing a completed program, check its dependencies against paths changed during compilation.
			foreach ( var changes in changedWhileCompiling.Values ) changes.Add( path );
			foreach ( var (file, layout) in layouts.ToArray() )
			{
				if ( layout is null || layout.Dependencies.Contains( path, StringComparer.OrdinalIgnoreCase ) ) layouts.Remove( file );
			}

			foreach ( var (file, program) in programs.ToArray() )
			{
				if ( program is null )
				{
					programs.Remove( file );
					continue;
				}

				if ( !program.Compiled.Dependencies.Contains( path, StringComparer.OrdinalIgnoreCase ) ) continue;
				programs.Remove( file );
				program.Stale = true;
				program.QuietSince = 0;
				retired.Add( program );
				hotloads++;
			}
		}
	}

	/// <summary>
	/// Invalidates cached surface discovery, layouts and programs matching a relative or full shader path after an
	/// offline recompile notifies the running device.
	/// </summary>
	internal void Invalidate( string shaderPath )
	{
		var name = ShaderPath( shaderPath );
		var suffix = "/" + name;
		var paths = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		if ( device.Content.Find( name, out _ ) is { } foundCompiled ) paths.Add( Path.GetFullPath( foundCompiled ) );
		if ( device.Content.FindSource( name ) is { } foundSource ) paths.Add( Path.GetFullPath( foundSource ) );
		if ( device.Content.FindSource( name + SlangOutput.Suffix ) is { } foundAlone ) paths.Add( Path.GetFullPath( foundAlone ) );
		if ( ConversionFor( name ) is { } converted )
		{
			var full = Path.GetFullPath( converted );
			paths.Add( full );
			paths.Add( PrecompiledSurfaceShaders.PathOf( full ) );
		}

		if ( !UseOffline ) SlangCompiler.SourceChanged();
		lock ( gameSurfaces ) gameSurfaces.Clear();
		if ( CoreName( name ) is not null )
		{
			lock ( defaultPaths ) defaultPaths.Clear();
		}

		bool MatchesKey( string key )
		{
			if ( paths.Contains( key ) ) return true;
			var normalized = key.Replace( '\\', '/' );
			if ( normalized.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) normalized = normalized[..^2];
			return normalized.Equals( name, StringComparison.OrdinalIgnoreCase ) || normalized.EndsWith( suffix, StringComparison.OrdinalIgnoreCase );
		}

		bool MatchesCompiled( CompiledShader compiled ) =>
			compiled is null || compiled.Dependencies.Any( d => paths.Contains( d ) || MatchesKey( d ) );

		lock ( programs )
		{
			foreach ( var p in paths )
			{
				foreach ( var changes in changedWhileCompiling.Values ) changes.Add( p );
			}

			foreach ( var (file, layout) in layouts.ToArray() )
			{
				if ( MatchesKey( file ) || MatchesCompiled( layout ) ) layouts.Remove( file );
			}

			foreach ( var (file, program) in programs.ToArray() )
			{
				if ( program is null )
				{
					programs.Remove( file );
					continue;
				}

				if ( !MatchesKey( file ) && !MatchesCompiled( program.Compiled ) ) continue;
				programs.Remove( file );
				program.Stale = true;
				program.QuietSince = 0;
				retired.Add( program );
				hotloads++;
			}
		}
	}

	/// <summary>
	/// A package's shader folder: searched like <see cref="AddFolder"/>, watched for changes, and every surface and raw
	/// module in it loaded now on a worker, so its materials' first draws find them ready. Runtime loading requires a cooked
	/// <c>.shader_c</c>; explicit source authoring mode compiles sources instead.
	/// Errors go to <see cref="Error"/>, naming <paramref name="package"/> when given.
	/// </summary>
	public System.Threading.Tasks.Task Mount( string folder, string package = null )
	{
		folder = Path.GetFullPath( folder );
		if ( package is not null )
		{
			lock ( programs ) packages[folder] = package;
		}

		AddFolder( folder );
		Watch( folder );
		var files = MountFiles( folder, UseOffline, LoadSurfaceArchive );
		Task<SurfaceProgram>[] started;
		lock ( programs )
		{
			// Use full paths so nested shaders and identical names from different packages resolve independently.
			started = files.Select( Key ).Where( f => !programs.ContainsKey( f ) ).Select( f => compiling.TryGetValue( f, out var running ) ? running : compiling[f] = Start( f, background: true ) ).ToArray();
		}

		return Task.WhenAll( started );
	}

	/// <summary>
	/// Lists surface and raw resources for mounting. Runtime mode reads cooked metadata; authoring mode enumerates sources.
	/// </summary>
	internal static string[] MountFiles( string folder, bool compiledOnly = false, Func<string, CompiledShader> read = null )
	{
		if ( compiledOnly ) return Directory.EnumerateFiles( folder, "*.shader_c", SearchOption.AllDirectories )
			.Where( PrecompiledShaderArchive.IsCompiled ).Where( f => (read ?? PrecompiledSurfaceShaders.Load)( f ) is not null ).Select( f => f[..^2] ).ToArray();
		var sources = ShaderFormat.SlangSources( folder ).Where( f => !IsPassModule( ReadText( f ) ) );
		var alone = ShaderFormat.CompiledAlone( folder ).Where( f => !IsPassModule( SlangOutput.At( f ) is { Sources: [var module, ..] } ? module.Text : null ) );
		return sources.Concat( alone.Select( f => f[..^SlangOutput.Suffix.Length] ) ).ToArray();
	}

	static bool IsPassModule( string text ) => text is not null && ShaderDeclaration.KindOf( text ) == ShaderModuleKind.Pass;

	static string ReadText( string file )
	{
		try
		{
			return File.ReadAllText( file );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			return null;
		}
	}

	/// <summary>Compile a shader by file name (or path) and keep it, waiting for it; null, after reporting, when it doesn't compile.</summary>
	public CompiledShader Compile( string file ) => Program( file )?.Compiled;

	/// <summary>
	/// A shader's name and material layout (no passes), for loading its materials: its program's when it's compiled, else
	/// reflected alone (from the cache when it's there) while the program compiles in the background. Null, after
	/// reporting, when it doesn't reflect. Waits for the program instead when surfaces compile where first drawn.
	/// </summary>
	internal CompiledShader Layout( string file )
	{
		if ( !CompileInBackground ) return Compile( file );
		file = Key( file );
		lock ( programs )
		{
			if ( programs.TryGetValue( file, out var known ) ) return known?.Compiled;
			if ( layouts.TryGetValue( file, out var layout ) ) return layout;
		}

		var path = Find( file );
		if ( path is null ) return Compile( file );

		CompiledShader reflected = null;
		try
		{
			using ( Zones.SurfaceCompile.Start() ) reflected = UseOffline ? LoadCompiled( path ) : Compiler().ReflectAsync( path ).GetAwaiter().GetResult();
		}
		catch ( ShaderCompileException e )
		{
			Error?.Invoke( $"{file}: {e.Errors}" );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or InvalidDataException )
		{
			Error?.Invoke( $"{file}: {e.Message}" );
		}

		lock ( programs )
		{
			layouts[file] = reflected;
			if ( reflected is not null && !programs.ContainsKey( file ) && !compiling.ContainsKey( file ) ) compiling[file] = Start( file, background: false );
			Hurry( file );
		}

		return reflected;
	}

	/// <summary>
	/// A material's program, compiled on first use; null when it can't draw, and while it compiles in the background (the
	/// material then draws as the <c>.shader</c> it stands in for, or waits for it: <see cref="WaitForProgram"/>).
	/// </summary>
	internal SurfaceProgram For( SurfaceMaterial material )
	{
		var known = material.Program;
		if ( known is { Stale: false } && ReferenceEquals( known.Device, device ) )
		{
			if ( known.UnusedSinceClose ) known.UnusedSinceClose = false;
			return known;
		}

		// Materials outside a model first record their passes on draw, including while the program is compiling.
		if ( known is null && !material.PassesNoted )
		{
			material.PassesNoted = true;
			NoteMaterial( material.Shader, material.RenderState, SurfaceDrawKinds.Static | SurfaceDrawKinds.Dynamic );
		}

		var program = CompileInBackground ? Ready( material.Shader ) : Program( material.Shader );

		// One a hotload dropped draws on while its source compiles again, until BeginFrame lets it go
		if ( program is null ) return known is { Released: false } && ReferenceEquals( known.Device, device ) && IsCompiling( material.Shader ) ? known : null;
		if ( program.LayoutHash != material.LayoutHash || program.Compiled.Material.Size != material.RecordSize )
		{
			var type = material.GetType();
			bool report;
			lock ( program.Mismatched ) report = program.Mismatched.Add( type );
			if ( report ) Error?.Invoke( $"{material.Shader}: {type.Name} was generated for another layout of {program.Compiled.Material.Type}; regenerate it" );
			return null;
		}

		material.Program = program;
		program.UnusedSinceClose = false;
		return program;
	}

	/// <summary>
	/// A shader's file: <paramref name="file"/> itself when it's a path, else the first of <see cref="Folders"/> that has it.
	/// Runtime mode resolves its cooked resource directly. Source authoring mode may recover older embedded source.
	/// </summary>
	string Find( string file )
	{
		if ( UseOffline )
		{
			string[] roots;
			lock ( programs ) roots = folders.ToArray();
			return (Path.IsPathRooted( file ) ? new[] { file } : new[] { file }.Concat( roots.Select( f => Path.Combine( f, file ) ) ))
				.FirstOrDefault( f => File.Exists( PrecompiledSurfaceShaders.PathOf( f ) ) );
		}
		if ( File.Exists( file ) ) return file;
		string[] searched;
		lock ( programs ) searched = folders.ToArray();
		var candidates = Path.IsPathRooted( file ) ? new[] { file } : searched.Select( f => Path.Combine( f, file ) ).ToArray();
		if ( candidates.FirstOrDefault( File.Exists ) is { } found ) return found;

		var alone = candidates.FirstOrDefault( c => File.Exists( SlangOutput.PathOf( c ) ) );
		if ( alone is null ) return null;
		string package;
		lock ( programs ) package = packages.GetValueOrDefault( Path.GetDirectoryName( Path.GetFullPath( alone ) ) );
		return CompiledAlone.SourceFor( alone, Path.GetDirectoryName( Path.GetDirectoryName( CoreShaders() ) ), Error, package );
	}

	/// <summary>Whether a shader has only its compiled file (<c>.slang_c</c>) where <see cref="Find"/> looks.</summary>
	bool CompiledOnly( string file )
	{
		string[] searched;
		lock ( programs ) searched = folders.ToArray();
		return (Path.IsPathRooted( file ) ? new[] { file } : searched.Select( f => Path.Combine( f, file ) )).Any( c => File.Exists( SlangOutput.PathOf( c ) ) );
	}

	/// <summary>The package each mounted folder is (<see cref="Mount"/>), for naming it in messages.</summary>
	readonly Dictionary<string, string> packages = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Programs are kept by full path, or by file name for one found in <see cref="Folders"/>.</summary>
	static string Key( string file ) => Path.IsPathRooted( file ) ? Path.GetFullPath( file ) : file;

	bool IsCompiling( string file )
	{
		lock ( programs ) return compiling.ContainsKey( Key( file ) );
	}

	/// <summary>
	/// For a material with nothing to draw as while its program compiles in the background (no <c>.shader</c> it stands in
	/// for): wait for the compile, hurried, so the draw draws. False when it isn't compiling.
	/// </summary>
	internal bool WaitForProgram( SurfaceMaterial material )
	{
		if ( !CompileInBackground || !IsCompiling( material.Shader ) ) return false;
		Interlocked.Increment( ref programWaits );
		Program( material.Shader );
		return true;
	}

	long programWaits;

	/// <summary>Draws that waited for their surface's program to compile (<see cref="WaitForProgram"/>).</summary>
	public long ProgramWaits => Interlocked.Read( ref programWaits );

	SurfaceProgram Program( string file )
	{
		file = Key( file );
		Task<SurfaceProgram> task;
		lock ( programs )
		{
			if ( programs.TryGetValue( file, out var known ) ) return known;
			if ( !compiling.TryGetValue( file, out task ) ) compiling[file] = task = Start( file, background: false );
			Hurry( file );
		}

		using ( Zones.SurfaceCompile.Start() ) return task.GetAwaiter().GetResult();
	}

	SurfaceProgram Ready( string file )
	{
		file = Key( file );
		lock ( programs )
		{
			if ( programs.TryGetValue( file, out var known ) ) return known;
			if ( !compiling.ContainsKey( file ) ) compiling[file] = Start( file, background: false );
			Hurry( file );
			return null;
		}
	}

	/// <summary>Promote a background compile when a draw starts waiting for it. The caller holds the programs lock.</summary>
	void Hurry( string file )
	{
		if ( priorities.TryGetValue( file, out var priority ) ) priority.Urgent = true;
	}

	/// <summary>Starts a compile under the programs lock. Publish its result only if its dependencies stay current.</summary>
	Task<SurfaceProgram> Start( string file, bool background )
	{
		changedWhileCompiling[file] = new List<string>();
		var priority = priorities[file] = background ? CompilePriority.Background() : new CompilePriority { Urgent = true };
		return Task.Run( async () =>
		{
			SurfaceProgram program = null;
			try
			{
				var path = Find( file );
				if ( path is null )
				{
					if ( UseOffline ) Error?.Invoke( $"{file}: compiled shader is missing from {string.Join( ", ", folders )}. Rebuild its shader_c." );
					else if ( !CompiledOnly( file ) ) Error?.Invoke( $"{file}: no such shader in {string.Join( ", ", folders )}" );
				}
				else
				{
					CompiledShader compiled;
					if ( UseOffline ) compiled = LoadCompiled( path );
					else
					{
						var raw = ShaderDeclaration.KindOf( File.ReadAllText( path ) ) == ShaderModuleKind.Raw;
						var compiler = Compiler();
						compiled = await (raw ? compiler.CompileRawAsync( path, priority ) : compiler.CompileSurfaceAsync( path, priority )).ConfigureAwait( false );
					}
					program = new SurfaceProgram( device, compiled ) { SourceFile = file };
					if ( Manifest?.Take( file, program ) is { Count: > 0 } requests ) program.Prewarm( requests );
					if ( compiled.GpuDrivenError is { } gpuDrivenError ) Error?.Invoke( $"{file}: no GPU-driven passes, its draws go the CPU-driven way: {gpuDrivenError}" );
				}
			}
			catch ( ShaderCompileException e )
			{
				Error?.Invoke( $"{file}: {e.Errors}" );
			}
			catch ( Exception e )
			{
				Error?.Invoke( $"{file}: {e.Message}" );
			}
			finally
			{
				lock ( programs )
				{
					compiling.Remove( file );
					priorities.Remove( file );
					var changes = changedWhileCompiling.Remove( file, out var changed ) ? changed : [];

					var stale = program is null ? changes.Count > 0 : changes.Exists( c => program.Compiled.Dependencies.Contains( c, StringComparer.OrdinalIgnoreCase ) );
					if ( disposed || stale )
					{
						if ( program is not null ) retired.Add( program );
						program = null;
					}
					else
					{
						programs[file] = program;
					}
				}
			}

			// Publish the program before scheduling its accumulated passes so later material loads can add to them. Include
			// the default static pass before streamed materials arrive, then queue remaining passes' generic parts in the background.
			if ( program is not null && PrepareParts )
			{
				if ( program.Compiled.Tier == ShaderTier.Surface ) NoteMaterial( file, program.Compiled.Material.States().Resolve( new byte[program.Compiled.Material.Size] ), SurfaceDrawKinds.Static | SurfaceDrawKinds.StaticLightmapped );
				program.PrepareParts();
				program.QueueProgramFallbackParts();
			}
			System.Threading.Interlocked.Increment( ref readyVersion );
			return program;
		} );
	}

	CompiledShader LoadSurfaceArchive( string path ) => GameShaderArchives.Surface( path, () => Path.GetDirectoryName( Path.GetDirectoryName( CoreShaders() ) ) );

	CompiledShader LoadCompiled( string path ) => LoadSurfaceArchive( path )
		?? throw new InvalidDataException( $"{path}: the compiled shader has no surface or raw program. Rebuild its shader_c." );

	/// <summary>Frames a dropped program's file goes without a compile running before the program goes.</summary>
	internal const int RetireFrames = 3;

	long frame;
	readonly List<Task> releasing = new();

	/// <summary>
	/// The start of a device frame, before anything records: programs a hotload dropped (or that a change made stale as they
	/// compiled) go once their file has had no compile running for <see cref="RetireFrames"/> frames, so no draw takes them
	/// up again (<see cref="For"/>) and no frame still recording has them; their pipelines' builders finish first, on a worker.
	/// </summary>
	internal void BeginFrame()
	{
		List<SurfaceProgram> going = null;
		lock ( programs )
		{
			frame++;
			for ( int i = retired.Count - 1; i >= 0; i-- )
			{
				var program = retired[i];
				if ( program.SourceFile is { } file && compiling.ContainsKey( Key( file ) ) )
				{
					program.QuietSince = 0;
					continue;
				}

				if ( program.QuietSince == 0 ) program.QuietSince = frame;
				if ( frame - program.QuietSince < RetireFrames ) continue;
				program.Released = true;
				retired.RemoveAt( i );
				(going ??= new()).Add( program );
			}
		}

		if ( going is not null ) Release( going );
	}

	// Keep the captured release list off the per-frame path.
	void Release( List<SurfaceProgram> going )
	{
		var task = Task.Run( () =>
		{
			foreach ( var program in going ) program.Dispose();
		} );
		lock ( releasing )
		{
			releasing.RemoveAll( t => t.IsCompleted );
			releasing.Add( task );
		}
	}

	/// <summary>Programs dropped and not yet gone (<see cref="BeginFrame"/>), for tests.</summary>
	internal int Retired
	{
		get
		{
			lock ( programs ) return retired.Count;
		}
	}

	/// <summary>Wait for the programs <see cref="BeginFrame"/> let go to be destroyed, for tests.</summary>
	internal void WaitForReleased()
	{
		Task[] running;
		lock ( releasing ) running = [.. releasing];
		Task.WaitAll( running );
	}

	/// <summary>Waits for in-flight compiles before releasing device resources.</summary>
	public void Dispose()
	{
		lock ( watchers )
		{
			foreach ( var watcher in watchers ) watcher.Dispose();
			watchers.Clear();
		}

		Task[] running;
		lock ( programs )
		{
			disposed = true;
			running = [.. compiling.Values];
		}

		try
		{
			Task.WaitAll( running );
		}
		catch ( AggregateException )
		{
		}

		WaitForReleased();

		lock ( programs )
		{
			foreach ( var program in programs.Values ) program?.Dispose();
			foreach ( var program in retired ) program.Dispose();
			programs.Clear();
			retired.Clear();
		}

		Manifest?.Save();
		Records.Dispose();
	}
}

/// <summary>Owns a compiled surface's pass modules, binding layouts and pipelines.</summary>
internal sealed class SurfaceProgram : IDisposable
{
	readonly BackendDevice device;
	readonly Dictionary<string, PassObjects> passes = new();
	// Record struct keys avoid boxing nested tuple elements during hashing and equality.
	readonly record struct PipelineKey( PassObjects Pass, VertexLayout Layout, Format Color, Format Depth, int Samples, ulong Constants, bool Ids, bool OpaqueFade, SurfaceRenderState State, bool DepthEqual, ulong Features, bool Normals, OverlayStencil Stencil, bool FragmentWave32, bool Generic = false );
	readonly record struct ImmediateKey( PassObjects Pass, VertexLayout Layout, Format Color, Format Depth, int Samples, SpecializationConstant[] VertexConstants, SpecializationConstant[] PixelConstants, SurfaceRenderState State, PrimitiveTopology Topology, bool Ids, bool OpaqueFade, ToolsPass Tools, OverlayStencil Stencil, bool FragmentWave32, bool Redrawn );
	readonly record struct ToolsKey( PassObjects Pass, VertexLayout Layout, Format Color, Format Depth, int Samples, ulong Constants, bool OpaqueFade, SurfaceRenderState State, bool DepthEqual, bool Normals, ToolsPass Tools, OverlayStencil Stencil );

	readonly ConcurrentDictionary<PipelineKey, PipelineHandle> pipelines = new();

	// Generic pipelines asked for and not linked yet (LinkGeneric), under the pipelines' lock: what to link once their parts
	// are made; null for one that never links at once
	readonly record struct PendingLink( GraphicsPipelineInfo? Info, bool Predicted );
	readonly Dictionary<PipelineKey, PendingLink> unlinked = new();
	readonly Dictionary<ImmediateKey, PendingLink> unlinkedImmediate = new();

	/// <summary>The pipelines draws asked this program for, for tests.</summary>
	internal int PipelineCount => pipelines.Count;

	readonly HashSet<PipelineKey> building = new();
	readonly Dictionary<ulong, SurfaceFeatures> features = new();
	readonly List<System.Threading.Tasks.Task> builds = new();
	bool disposed;

	/// <summary>Material classes already reported as generated for another layout.</summary>
	public readonly HashSet<Type> Mismatched = new();

	public CompiledShader Compiled { get; }
	public uint LayoutHash { get; }

	/// <summary>Manifest source path, or null for programs created without a file.</summary>
	public string SourceFile { get; init; }

	/// <summary>Pipelines being made ahead from the manifest (<see cref="Prewarm"/>), by key, and whether a worker has started each.</summary>
	readonly Dictionary<PipelineKey, Prewarming> prewarming = new();

	sealed class Prewarming
	{
		public volatile bool Started;
		public System.Threading.Tasks.Task Task;
	}

	/// <summary>Pipelines made ahead from the manifest, for reports and the tests.</summary>
	public int Prewarmed;

	public sealed class PassObjects
	{
		public CompiledPass Pass;
		public ShaderHandle Vertex, Pixel;
		public BindingLayoutHandle[] Sets;
		internal bool SupportsForwardWave32;

		// Shared by passes that use the same pixel stage. Null for vertex-only passes.
		internal PixelForms Forms;

		/// <summary>Whether the vertex stage reads its instance's index (<see cref="SpirvReflection.ReadsInstanceIndex"/>), read once.</summary>
		internal bool ReadsInstanceIndex => readsInstanceIndex ??= Pass.Vertex?.Spirv is not { } spirv || SpirvReflection.Read( spirv ).ReadsInstanceIndex;

		bool? readsInstanceIndex;

		/// <summary>
		/// Whether the vertex stage reads its draw's vertex or instance id (<see cref="SpirvReflection.ReadsDrawIds"/>, a surface's
		/// <c>VertexStageInput.VertexId</c> or <c>InstanceId</c>), read once: GPU-driven, they're the draw's only where a draw is one
		/// command (<c>GpuDrivenBatch.DrawIds</c>).
		/// </summary>
		internal bool ReadsDrawIds => readsDrawIds ??= Pass.Vertex?.Spirv is { } spirv && SpirvReflection.Read( spirv ).ReadsDrawIds;

		bool? readsDrawIds;
	}

	/// <summary>The device it's made on.</summary>
	public BackendDevice Device => device;

	/// <summary>Dropped by a hotload: its materials look their program up again.</summary>
	public bool Stale
	{
		get => System.Threading.Volatile.Read( ref stale );
		set
		{
			System.Threading.Volatile.Write( ref stale, value );
			GpuMaterial.DepthOnlyMayHaveChanged(); // Its materials' depth-only answer reads it
		}
	}

	bool stale;

	// Its passes' vertex and pixel modules, one per stage however many passes share it: its own, destroyed with it
	readonly Dictionary<CompiledStage, ShaderHandle> modules = new( ReferenceEqualityComparer.Instance );

	/// <summary>
	/// A pixel stage's outputs and its modules without some of them, made from its SPIR-V alone: one per stage, shared by every
	/// pass that has it (a pass, its <c>Lightmapped</c> and <c>Skinned</c> forms), locked by <see cref="Modules"/>.
	/// </summary>
	internal sealed class PixelForms
	{
		public IReadOnlyList<SpirvInput> Outputs;
		public readonly Dictionary<uint, ShaderHandle> Modules = new();
	}

	// Per pixel stage, like its modules: its own, destroyed with it
	readonly Dictionary<CompiledStage, PixelForms> pixelForms = new( ReferenceEqualityComparer.Instance );

	/// <summary>Disposed, or about to be (<see cref="SurfaceShaders.BeginFrame"/>): no draw may take it up again.</summary>
	public bool Released
	{
		get => System.Threading.Volatile.Read( ref released );
		set => System.Threading.Volatile.Write( ref released, value );
	}

	bool released;

	/// <summary>Dropped: the frame since which its file has had no compile running, or 0 (<see cref="SurfaceShaders.BeginFrame"/>, under its programs lock).</summary>
	internal long QuietSince;
	internal volatile bool UnusedSinceClose;

	public SurfaceProgram( BackendDevice device, CompiledShader compiled )
	{
		this.device = device;
		Compiled = compiled;
		LayoutHash = compiled.Material.Hash();
		PlacesVertices = compiled.Hooks.HasFlag( SurfaceHooks.VertexStage );
		Displaces = PlacesVertices || compiled.Hooks.HasFlag( SurfaceHooks.Displaces );

		ShaderHandle Module( CompiledStage stage )
		{
			if ( stage is null ) return default;
			if ( !modules.TryGetValue( stage, out var module ) ) modules[stage] = module = device.Gpu.CreateImmutableShader( stage.Spirv, $"{compiled.Name} {stage.Entry}" );
			return module;
		}

		var forwardWave32 = device.Gpu.Adapter.VendorId == 0x1002 && device.Gpu.Capabilities.FragmentWave32;
		foreach ( var (name, pass) in compiled.Passes )
		{
			var sets = new BindingLayoutHandle[ShaderAbi.BindlessSet];
			foreach ( var (stage, flags) in new[] { (pass.Vertex, ShaderStages.Vertex), (pass.Pixel, ShaderStages.Fragment) } )
			{
				if ( stage is null ) continue;
				var bySet = stage.Bindings.Where( b => b.Set < ShaderAbi.BindlessSet ).GroupBy( b => b.Set );
				foreach ( var group in bySet )
				{
					// Layouts describe slots, not resource names. Sharing the same handle also lets the command list
					// reuse descriptor sets across passes with the same layout and binding values.
					var slots = group.OrderBy( b => b.Binding ).Select( b => new BindingSlot( b.Binding, Type( b ), flags, Math.Max( b.Count, 1 ) ) ).ToList();
					sets[group.Key] = device.MaterialCache.Layout( slots );
				}
			}

			var objects = passes[name] = new PassObjects { Pass = pass, Vertex = Module( pass.Vertex ), Pixel = Module( pass.Pixel ), Sets = sets };
			objects.SupportsForwardWave32 = forwardWave32 && WritesNormals( objects );

			if ( pass.Pixel is null ) continue;
			if ( pixelForms.TryGetValue( pass.Pixel, out objects.Forms ) ) continue;

			objects.Forms = pixelForms[pass.Pixel] = new PixelForms();
			WithoutOutputsAhead( objects );
		}
	}

	/// <summary>
	/// Build the location-zero-only pixel module on the compile thread for views without a normals target. Other output
	/// combinations are created on demand.
	/// </summary>
	void WithoutOutputsAhead( PassObjects pass )
	{
		if ( !pass.Pixel.IsValid || pass.Pass.Pixel?.Spirv is not { } spirv ) return;
		pass.Forms.Outputs = SpirvReflection.Read( spirv ).Outputs;
		var past = 0u;
		foreach ( var output in pass.Forms.Outputs )
		{
			if ( output.Location is >= 1 and < 32 ) past |= 1u << output.Location;
		}

		if ( past == 0 ) return;
		pass.Forms.Modules[past] = SpirvReflection.WithoutOutputs( spirv, past ) is { } changed ? device.Gpu.CreateImmutableShader( changed, $"{Compiled.Name} {pass.Pass.Pixel.Entry} without outputs {past:x}" ) : default;
	}

	static BindingType Type( ShaderBinding binding ) => binding.Kind switch
	{
		BindingKind.ConstantBuffer or BindingKind.Globals => BindingType.UniformBuffer,
		BindingKind.Buffer or BindingKind.MaterialRecords => BindingType.StorageBuffer,
		BindingKind.Sampler => BindingType.Sampler,
		BindingKind.StorageTexture => BindingType.StorageTexture,
		_ => BindingType.SampledTexture,
	};

	/// <summary>A pass by name, or null.</summary>
	public PassObjects Pass( string name ) => passes.TryGetValue( name, out var pass ) ? pass : null;

	/// <summary>
	/// What pipelines for <paramref name="material"/> are specialised for: its feature values, the same object for every
	/// material with the same values. Null when the shader has no features or the device doesn't specialise.
	/// </summary>
	public SurfaceFeatures Features( SurfaceMaterial material )
	{
		if ( !device.Surfaces.SpecializeFeatures ) return null;
		var fields = Compiled.Material.Features;
		if ( fields.Count == 0 ) return null;

		// Kept on the material until a field its features read changes: buckets ask for every batch
		var version = material.StateVersion;
		if ( material.Specialization is { } cached && cached.Version == version && ReferenceEquals( cached.Program, this ) ) return cached.Features;

		var (key, values) = material.Features( fields );
		SurfaceFeatures found;
		lock ( features )
		{
			if ( !features.TryGetValue( key, out found ) )
			{
				var constants = new SpecializationConstant[values.Length + 1];
				constants[0] = new SpecializationConstant( Borealis.Slang.MaterialLayout.SpecializedId, 1 );
				for ( int i = 0; i < values.Length; i++ ) constants[i + 1] = new SpecializationConstant( (uint)(Borealis.Slang.MaterialLayout.FirstFeatureId + i), (uint)values[i] );
				features[key] = found = new SurfaceFeatures( key, constants );
			}
		}

		material.Specialization = new SurfaceMaterial.SpecializedFor( version, this, found );
		return found;
	}

	/// <summary>
	/// What pipelines are specialised for with these feature values (as <see cref="Features"/> gives them), as the pipeline
	/// manifest kept them; null when the device doesn't specialise or the shader has another number of features now.
	/// </summary>
	internal SurfaceFeatures FeaturesOf( int[] values )
	{
		if ( !device.Surfaces.SpecializeFeatures || values is null || Compiled.Material.Features.Count != values.Length || values.Length == 0 ) return null;
		var key = SurfaceMaterial.FeatureKey( values );
		lock ( features )
		{
			if ( features.TryGetValue( key, out var found ) ) return found;
			var constants = new SpecializationConstant[values.Length + 1];
			constants[0] = new SpecializationConstant( Borealis.Slang.MaterialLayout.SpecializedId, 1 );
			for ( int i = 0; i < values.Length; i++ ) constants[i + 1] = new SpecializationConstant( (uint)(Borealis.Slang.MaterialLayout.FirstFeatureId + i), (uint)values[i] );
			return features[key] = new SurfaceFeatures( key, constants );
		}
	}

	/// <summary>Specialised pipelines made so far, and being made, for reports.</summary>
	public (int Made, int Building) Specialized
	{
		get
		{
			lock ( pipelines )
			{
				var made = 0;
				foreach ( var (key, _) in pipelines )
					if ( key.Features != 0 ) made++;
				return (made, building.Count);
			}
		}
	}

	readonly PassObjects[] gpuDrivenPasses = new PassObjects[32];
	readonly bool[] gpuDrivenLooked = new bool[32];

	/// <summary>
	/// A GPU-driven pass (<c>[Depth|Forward][AlphaTest|Translucent]GpuDriven[Lightmapped|Skinned]</c>), found once; null when
	/// there's none. <paramref name="translucent"/> is the colour pass of blended materials (S_TRANSLUCENT);
	/// <paramref name="vertexCache"/> draws skinned vertices from the vertex cache, and has no fallback.
	/// </summary>
	public PassObjects GpuDrivenPass( bool noColor, bool alphaTest, bool lightmapped, bool translucent = false, bool vertexCache = false )
	{
		if ( PlacesVertices && !StageSurfacesGpuDriven ) return null;
		translucent &= !noColor;
		var index = (vertexCache ? 16 : 0) | (translucent ? 8 : 0) | (noColor ? 4 : 0) | (alphaTest && !translucent ? 2 : 0) | (lightmapped && !vertexCache ? 1 : 0);
		if ( System.Threading.Volatile.Read( ref gpuDrivenLooked[index] ) ) return gpuDrivenPasses[index];

		var name = (noColor ? (alphaTest ? ShaderPasses.DepthAlphaTest : ShaderPasses.Depth) : translucent ? ShaderPasses.Forward + "Translucent" : (alphaTest ? ShaderPasses.Forward + "AlphaTest" : ShaderPasses.Forward)) + ShaderPasses.GpuDriven;
		var found = vertexCache ? Pass( name + ShaderPasses.Skinned ) : (lightmapped ? Pass( name + ShaderPasses.Lightmapped ) : null) ?? Pass( name );
		gpuDrivenPasses[index] = found;
		System.Threading.Volatile.Write( ref gpuDrivenLooked[index], true );
		return found;
	}

	/// <summary>
	/// Whether its vertex stage moves vertices (a <c>Displace</c> hook, or a <c>Vertex</c> hook that changes positions) or is
	/// its own (<c>BuildVertex</c>): when not, its positions alone place them.
	/// </summary>
	public bool Displaces { get; }

	/// <summary>
	/// Whether surfaces that own their vertex stage draw GPU-driven (the default); off, for comparisons, their draws go the
	/// CPU-driven way.
	/// </summary>
	internal static bool StageSurfacesGpuDriven = true;

	/// <summary>
	/// Whether its vertex stage is its own (a <c>BuildVertex</c> hook), which places vertices from what they hold: their
	/// positions needn't be where they draw (a water surface's clipmap cells).
	/// </summary>
	public bool PlacesVertices { get; }

	/// <summary>
	/// Returns a pipeline for the pass, vertex layout, targets and material state, keyed by
	/// <paramref name="constantsKey"/> and the draw options. Streams 0, 1 and 2 carry vertices, instance ids and
	/// default attributes.
	/// The id prepass uses target 0 for sample coverage and target 1 for ids. After a depth prepass, colour draws
	/// disable depth writes. Unbiased alpha-tested draws can test equal and reuse the prepass coverage. The optional
	/// normals target follows colour. Tools passes supply their own pixel stage, and draws awaiting specialization can
	/// use the unspecialized pipeline.
	/// </summary>
	public PipelineHandle Pipeline( PassObjects pass, VertexLayout layout, Format color, Format depth, int samples, SpecializationConstant[] vertexConstants, SpecializationConstant[] pixelConstants, ulong constantsKey, SurfaceRenderState state, bool ids = false, bool opaqueFade = false, bool depthEqual = false, SurfaceFeatures specialized = null, bool normals = false, ToolsPass tools = ToolsPass.None, OverlayStencil stencil = OverlayStencil.None, bool generic = false )
	{
		// Only a pixel stage reads the features; a generic pipeline reads them from the record
		if ( !pass.Pixel.IsValid || generic ) specialized = null;
		normals &= color != Format.Unknown && !ids;
		if ( !depth.HasStencil() ) stencil = OverlayStencil.None;

		// An ids pipeline is keyed by the ids target's format it draws into (VisibilityView.IdsFormat)
		if ( ids && !BackendDevice.IsIdsFormat( color ) ) color = Format.R32Uint;
		tools = ids || color == Format.Unknown ? ToolsPass.None : ToolsViewStage.ReadyPass( device.Shaders, tools );
		if ( tools != ToolsPass.None ) return ToolsPipeline( pass, layout, color, depth, samples, vertexConstants, constantsKey, state, opaqueFade, depthEqual, normals, tools, stencil );
		var wave32 = WantsForwardWave32( pass, color, ids, state );
		var key = new PipelineKey( pass, layout, color, depth, samples, constantsKey, ids, opaqueFade, state, depthEqual, specialized?.Key ?? 0, normals, stencil, wave32, generic );

		// Most draws hit a published pipeline. Keep misses and prewarming serialized without blocking those readers.
		if ( pipelines.TryGetValue( key, out var pipeline ) )
		{
			if ( device.WaitsForSurfacePipelines && !device.Gpu.IsReady( pipeline ) ) device.Gpu.WaitForPipeline( pipeline );
			return pipeline;
		}

		// A draw can request a prewarming pipeline without waiting. The worker discards its copy if the draw publishes
		// first.
		lock ( pipelines )
		{
			if ( pipelines.TryGetValue( key, out pipeline ) ) return pipeline;
			return MakePipeline( key, pass, layout, color, depth, samples, vertexConstants, pixelConstants, constantsKey, state, ids, opaqueFade, depthEqual, specialized, normals );
		}
	}

	readonly Dictionary<ImmediateKey, PipelineHandle> immediatePipelines = new();

	/// <summary>
	/// Returns the surface pipeline for an engine draw with the supplied layout and topology. Stream 1 carries instance
	/// ids and stream 2 supplies default attributes. Recurring draws can skip while the pipeline builds on a worker.
	/// </summary>
	public PipelineHandle ImmediatePipeline( PassObjects pass, VertexLayout layout, Format color, Format depth, int samples, SpecializationConstant[] vertexConstants, SpecializationConstant[] pixelConstants, SurfaceRenderState state, PrimitiveTopology topology, bool ids, bool opaqueFade, ToolsPass tools, OverlayStencil stencil, bool redrawn = false, bool generic = false )
	{
		tools = color == Format.Unknown ? ToolsPass.None : ToolsViewStage.ReadyPass( device.Shaders, tools );
		if ( !depth.HasStencil() ) stencil = OverlayStencil.None;
		var wave32 = tools == ToolsPass.None && WantsForwardWave32( pass, color, false, state );
		var key = new ImmediateKey( pass, layout, color, depth, samples, vertexConstants, pixelConstants, state, topology, ids, opaqueFade, tools, stencil, wave32, redrawn );
		lock ( pipelines )
		{
			if ( immediatePipelines.TryGetValue( key, out var made ) ) return made;
			if ( generic && disposed ) return default;
			var info = Info( pass, layout, color, depth, samples, vertexConstants, pixelConstants, state, false, opaqueFade, false, false, stencil, generic );
			info = info with { MadeOnBuilders = redrawn, Topology = topology, FragmentWave32 = wave32 };
			if ( !ids ) info.VertexBuffers[1] = new VertexBufferLayout( 0, VertexStepRate.Instance );
			if ( tools != ToolsPass.None ) ToolsViewStage.Apply( device.Shaders, ref info, tools, ToolsViews.ShaderColor( Compiled.Name ) );

			if ( generic )
			{
				// Capture only on a generic miss, not on every pipeline lookup.
				var fallback = info;
				return LinkGeneric( immediatePipelines, unlinkedImmediate, key, () => fallback with { MadeOnBuilders = false, Name = $"{fallback.Name} generic" } );
			}

			using ( Zones.PipelineCreate.Start() ) made = device.Gpu.CreateGraphicsPipeline( info );
			immediatePipelines[key] = made;
			if ( redrawn && tools == ToolsPass.None ) AheadImmediateGeneric( key, pass, layout, color, depth, samples, vertexConstants, pixelConstants, state, topology, ids, opaqueFade, stencil );
			return made;
		}
	}

	/// <summary>A redrawn engine draw's generic pipeline, asked for ahead (<see cref="AheadGeneric"/>). Under the pipelines' lock.</summary>
	void AheadImmediateGeneric( ImmediateKey key, PassObjects pass, VertexLayout layout, Format color, Format depth, int samples, SpecializationConstant[] vertexConstants, SpecializationConstant[] pixelConstants, SurfaceRenderState state, PrimitiveTopology topology, bool ids, bool opaqueFade, OverlayStencil stencil )
	{
		if ( !device.Surfaces.GenericDraws || disposed ) return;
		var vertexSlots = pass.Pass.Vertex.Specializations.Count > 0;
		var pixelSlots = pass.Pixel.IsValid && pass.Pass.Pixel.Specializations.Count > 0;
		if ( !vertexSlots && !pixelSlots ) return;

		var perPixel = device.Surfaces.MaterialOffsetPerPixel;
		var skybox = vertexConstants?.Any( c => c.Id == BackendContext.SkyboxId && c.Value != 0 ) == true || pixelConstants?.Any( c => c.Id == BackendContext.SkyboxId && c.Value != 0 ) == true;
		var vertex = vertexSlots ? BackendContext.GenericConstants( pass.Pass.Vertex, perPixel, opaqueFade, skybox ) : vertexConstants;
		var pixel = pixelSlots ? BackendContext.GenericConstants( pass.Pass.Pixel, perPixel, opaqueFade, skybox ) : pixelConstants;
		if ( vertex is null || pixelSlots && pixel is null ) return;
		var generic = key with { VertexConstants = vertex, PixelConstants = pixel };
		if ( immediatePipelines.ContainsKey( generic ) ) return;

		LinkGeneric( immediatePipelines, unlinkedImmediate, generic, () =>
		{
			var info = Info( pass, layout, color, depth, samples, vertex, pixel, state, false, opaqueFade, false, false, stencil, generic: true );
			info = info with { MadeOnBuilders = false, Topology = topology, FragmentWave32 = key.FragmentWave32, Name = $"{info.Name} generic" };
			if ( !ids ) info.VertexBuffers[1] = new VertexBufferLayout( 0, VertexStepRate.Instance );
			return info;
		} );
	}

	readonly Dictionary<ToolsKey, PipelineHandle> toolsPipelines = new();

	PipelineHandle ToolsPipeline( PassObjects pass, VertexLayout layout, Format color, Format depth, int samples, SpecializationConstant[] vertexConstants, ulong constantsKey, SurfaceRenderState state, bool opaqueFade, bool depthEqual, bool normals, ToolsPass tools, OverlayStencil stencil )
	{
		var key = new ToolsKey( pass, layout, color, depth, samples, constantsKey, opaqueFade, state, depthEqual, normals, tools, stencil );
		lock ( pipelines )
		{
			if ( toolsPipelines.TryGetValue( key, out var made ) ) return made;
			var info = Info( pass, layout, color, depth, samples, vertexConstants, null, state, false, opaqueFade, depthEqual, normals, stencil );
			ToolsViewStage.Apply( device.Shaders, ref info, tools, ToolsViews.ShaderColor( Compiled.Name ) );
			using ( Zones.PipelineCreate.Start() ) made = device.Gpu.CreateGraphicsPipeline( info );
			return toolsPipelines[key] = made;
		}
	}

	/// <summary>
	/// Queues the generic fallbacks' parts for newly observed material passes at once (<see cref="QueueFallbackParts"/>),
	/// then, once a draw has looked the specialization values up, their specialised parts as guesses from the last values.
	/// Manifest entries take precedence over guesses, and draws share work already in progress.
	/// </summary>
	public void PrepareParts()
	{
		if ( !device.Gpu.Capabilities.PipelineLibraries ) return;
		var wanted = device.Surfaces.Notes( SourceFile );
		QueueFallbackParts( wanted );
		if ( wanted == 0 || !device.Surfaces.ValuesLookedUp ) return;
		lock ( pipelines )
		{
			var fresh = wanted & ~guessedNotes;
			if ( disposed || fresh == 0 || passes.Values.Any( p => device.Gpu.PartsRecorded( p.Vertex ) || device.Gpu.PartsRecorded( p.Pixel ) ) ) return;
			guessedNotes |= fresh;
			var chosen = SurfacePassNotes.Resolve( fresh, this, device.GpuDriven );
			if ( chosen.Count == 0 ) return;

			var fragments = GuessesFragmentParts;
			builds.RemoveAll( b => b.IsCompleted );
			builds.Add( System.Threading.Tasks.Task.Run( () =>
			{
				foreach ( var (pass, _) in chosen )
				{
					if ( System.Threading.Volatile.Read( ref disposed ) ) return;
					if ( pass.Pass.Vertex is null || !pass.Vertex.IsValid ) continue;
					var perPixel = pass.Pass.Name.Contains( ShaderPasses.GpuDriven, StringComparison.Ordinal ) || device.Surfaces.MaterialOffsetPerPixel;
					var pixel = pass.Pixel.IsValid;
					var parts = (device.Gpu.PartsRecorded( pass.Vertex ) ? PipelineParts.None : PipelineParts.PreRasterization)
						| (pixel && fragments && !device.Gpu.PartsRecorded( pass.Pixel ) ? PipelineParts.FragmentShader : PipelineParts.None);
					if ( parts == PipelineParts.None ) continue;
					var info = new GraphicsPipelineInfo
					{
						VertexShader = pass.Vertex,
						VertexEntry = pass.Pass.Vertex.Entry,
						VertexConstants = BackendContext.LikelySurfaceConstants( pass.Pass.Vertex, perPixel, device.Surfaces.SpecializationValues ),
						FragmentShader = pixel ? pass.Pixel : default,
						FragmentEntry = pixel ? pass.Pass.Pixel.Entry : null,
						FragmentConstants = pixel ? BackendContext.LikelySurfaceConstants( pass.Pass.Pixel, perPixel, device.Surfaces.SpecializationValues ) : null,
						FragmentWave32 = pass.SupportsForwardWave32 && SurfaceShaders.ForwardWave32,
						Sets = pass.Sets,
						Name = $"{Compiled.Name} {pass.Pass.Name}",
					};

					try
					{
						// GPU-driven passes first (most of what a map draws), then skinned ones, then the rest, across programs
						var order = pass.Pass.Name.Contains( ShaderPasses.GpuDriven, StringComparison.Ordinal ) ? 0 : pass.Pass.Name.Contains( ShaderPasses.Skinned, StringComparison.Ordinal ) ? 1 : 2;
						device.Gpu.QueuePipelineParts( info, parts, speculative: true, order );
					}
					catch ( Exception e ) when ( e is GpuException or ArgumentException or InvalidOperationException )
					{
						// Made again by the draw that needs it, which reports it
					}
				}
			} ) );
		}
	}

	/// <summary>
	/// During loading, feature-specialized pipelines use their own fragment parts. Only their pre-rasterization parts
	/// can use an unspecialized guess.
	/// </summary>
	internal bool GuessesFragmentParts => !(device.Loading && device.Surfaces.SpecializeFeatures && Compiled.Material.Features.Count > 0);

	// The passes (SurfacePassNotes) PrepareParts has queued guesses and fallback parts for, under the pipelines' lock
	uint guessedNotes, fallbackNotes;

	/// <summary>
	/// Queue the parts of newly noted passes' generic pipelines on the builders, ahead of any draw, so a draw whose
	/// specialised pipeline isn't made links the generic one at once (<see cref="LinkGeneric"/>) rather than waiting.
	/// Made as the first draws ask for them: unfaded, not the skybox, the view's normals target as last drawn.
	/// </summary>
	void QueueFallbackParts( uint wanted )
	{
		if ( !device.Surfaces.GenericDraws ) return;
		List<(PassObjects Pass, SurfacePassFamilies Family)> chosen;
		lock ( pipelines )
		{
			var fresh = wanted & ~fallbackNotes;
			if ( disposed || fresh == 0 ) return;
			fallbackNotes |= fresh;
			chosen = SurfacePassNotes.Resolve( fresh, this, device.GpuDriven );
		}

		foreach ( var (pass, family) in chosen )
		{
			QueueFallbackForPass( pass, family, noted: true );
		}
	}

	/// <summary>
	/// Queue generic shader parts for every pass of this program on load, in the background (below noted fallbacks and
	/// without holding the loading screen), so un-noted passes also fast-link on first draw.
	/// </summary>
	internal void QueueProgramFallbackParts()
	{
		if ( !device.Gpu.Capabilities.PipelineLibraries || !device.Surfaces.GenericDraws ) return;
		List<(PassObjects Pass, SurfacePassFamilies Family)> all;
		lock ( pipelines )
		{
			if ( disposed ) return;
			all = new List<(PassObjects, SurfacePassFamilies)>( passes.Count );
			foreach ( var pass in passes.Values ) all.Add( (pass, FamilyOfPass( pass.Pass.Name )) );
		}

		foreach ( var (pass, family) in all ) QueueFallbackForPass( pass, family, noted: false );
	}

	static SurfacePassFamilies FamilyOfPass( string name )
	{
		if ( name.StartsWith( ShaderPasses.Depth, StringComparison.Ordinal ) )
			return name.Contains( "AlphaTest", StringComparison.Ordinal ) ? SurfacePassFamilies.DepthAlphaTest : SurfacePassFamilies.Depth;
		if ( name.Contains( "Translucent", StringComparison.Ordinal ) ) return SurfacePassFamilies.ForwardTranslucent;
		if ( name.Contains( "AlphaTest", StringComparison.Ordinal ) ) return SurfacePassFamilies.ForwardAlphaTest;
		return SurfacePassFamilies.Forward;
	}

	void QueueFallbackForPass( PassObjects pass, SurfacePassFamilies family, bool noted )
	{
		var withNormals = device.Surfaces.ForwardNormals;
		if ( FallbackInfo( pass, family, withNormals ) is { } info )
		{
			try
			{
				if ( noted ) device.Gpu.QueueFallbackParts( info, predicted: true );
				else if ( device.Gpu.FastLinks( info ) ) device.Gpu.QueuePipelineParts( info, PipelineParts.PreRasterization | PipelineParts.FragmentShader, speculative: false, order: 500 );
			}
			catch ( Exception e ) when ( e is GpuException or ArgumentException or InvalidOperationException )
			{
				// Made again by the draw that needs it, which reports it
			}
		}

		// Also queue the other normals-target output form in the background (e.g. cube captures or views without a normals target)
		var color = family is SurfacePassFamilies.Forward or SurfacePassFamilies.ForwardAlphaTest;
		if ( color && WritesNormals( pass ) && pass.Forms.Modules.Count > 0 && FallbackInfo( pass, family, !withNormals ) is { } alt && device.Gpu.FastLinks( alt ) )
		{
			try
			{
				device.Gpu.QueuePipelineParts( alt, PipelineParts.FragmentShader, speculative: false, order: 500 );
			}
			catch ( Exception e ) when ( e is GpuException or ArgumentException or InvalidOperationException )
			{
			}
		}
	}

	/// <summary>
	/// The shader stages of a pass's generic pipeline as a draw of <paramref name="family"/> asks for it (<see cref="Info"/>),
	/// enough for its parts; null when it has none.
	/// </summary>
	GraphicsPipelineInfo? FallbackInfo( PassObjects pass, SurfacePassFamilies family, bool? withNormals = null )
	{
		if ( pass.Pass.Vertex is null || !pass.Vertex.IsValid ) return null;
		var pixelStage = pass.Pixel.IsValid ? pass.Pass.Pixel : null;
		var hasSlots = pass.Pass.Vertex.Specializations.Count > 0 || (pixelStage is not null && pixelStage.Specializations.Count > 0);

		var perPixel = pass.Pass.Name.Contains( ShaderPasses.GpuDriven, StringComparison.Ordinal ) || device.Surfaces.MaterialOffsetPerPixel;
		var vertex = BackendContext.GenericConstants( pass.Pass.Vertex, perPixel, false, false );
		var pixel = pixelStage is null ? null : BackendContext.GenericConstants( pixelStage, perPixel, false, false );
		if ( vertex is null || pixelStage is not null && pixel is null ) return null;

		var color = family is SurfacePassFamilies.Forward or SurfacePassFamilies.ForwardAlphaTest or SurfacePassFamilies.ForwardTranslucent;
		var translucent = family == SurfacePassFamilies.ForwardTranslucent;
		var info = new GraphicsPipelineInfo
		{
			VertexShader = pass.Vertex,
			VertexEntry = pass.Pass.Vertex.Entry,
			VertexConstants = vertex,
			FragmentShader = pixelStage is null ? default : pass.Pixel,
			FragmentEntry = pixelStage?.Entry,
			FragmentConstants = pixel,
			FragmentWave32 = color && !translucent && pass.SupportsForwardWave32 && SurfaceShaders.ForwardWave32,
			ColorFormats = color ? [Format.RGBA16Float] : [],
			Sets = pass.Sets,
			Name = hasSlots ? $"{Compiled.Name} {pass.Pass.Name} generic" : $"{Compiled.Name} {pass.Pass.Name}",
		};

		if ( color && (withNormals ?? device.Surfaces.ForwardNormals) ) BackendDevice.AddNormalsTarget( ref info, pixelStage is not null && !translucent && WritesNormals( pass ) );
		FitOutputs( ref info, pass, generic: hasSlots );
		return info;
	}

	/// <summary>Replays manifest requests for the program on workers. Drops requests that fail to build.</summary>
	public void Prewarm( IReadOnlyList<SurfacePipelineManifest.Request> requests )
	{
		lock ( pipelines )
		{
			if ( disposed ) return;
			foreach ( var request in requests )
			{
				var r = request;
				var normals = r.Normals && r.Color != Format.Unknown && !r.Ids;
				var wave32 = WantsForwardWave32( r.Pass, r.Color, r.Ids, r.State );
				var specialized = r.Features is { } values && r.Pass.Pixel.IsValid ? FeaturesOf( values ) : null;
				if ( r.Features is not null && specialized is null ) continue;
				var key = new PipelineKey( r.Pass, r.Layout, r.Color, r.Depth, r.Samples, r.ConstantsKey, r.Ids, r.OpaqueFade, r.State, r.DepthEqual, specialized?.Key ?? 0ul, normals, r.Stencil, wave32 );
				if ( pipelines.ContainsKey( key ) || building.Contains( key ) ) continue;

				// Schedule whole or specialized pipelines behind pipelines that draws are waiting for.
				if ( specialized is not null || !device.Gpu.Capabilities.PipelineLibraries )
				{
					var pixel = specialized is null ? r.PixelConstants : [.. r.PixelConstants ?? [], .. specialized.Constants];
					var warm = Info( r.Pass, r.Layout, r.Color, r.Depth, r.Samples, r.VertexConstants, pixel, r.State, r.Ids, r.OpaqueFade, r.DepthEqual, normals, r.Stencil );
					device.Gpu.WarmGraphicsPipeline( warm with { FragmentWave32 = wave32 } );
					Prewarmed++;
					continue;
				}

				if ( !building.Add( key ) ) continue;

				var ahead = new Prewarming();
				prewarming[key] = ahead;
				builds.RemoveAll( b => b.IsCompleted );
				builds.Add( ahead.Task = System.Threading.Tasks.Task.Run( () => MakeAhead( key, r, normals, ahead ) ) );
			}
		}
	}

	void MakeAhead( PipelineKey key, SurfaceManifestRequest r, bool normals, Prewarming ahead )
	{
		lock ( pipelines )
		{
			if ( disposed || pipelines.ContainsKey( key ) )
			{
				building.Remove( key );
				prewarming.Remove( key );
				return;
			}

			ahead.Started = true;
		}

		var made = default( PipelineHandle );
		try
		{
			using ( Zones.PipelineCreate.Start() )
			{
				var info = Info( r.Pass, r.Layout, r.Color, r.Depth, r.Samples, r.VertexConstants, r.PixelConstants, r.State, r.Ids, r.OpaqueFade, r.DepthEqual, normals, r.Stencil );
				made = device.Gpu.CreateGraphicsPipeline( info with { MadeOnBuilders = false, FragmentWave32 = key.FragmentWave32 } );
			}
		}
		catch ( Exception e ) when ( e is GpuException or InvalidOperationException or ArgumentException )
		{
			device.Surfaces.Manifest?.Drop( r, SourceFile );
		}

		lock ( pipelines )
		{
			building.Remove( key );
			prewarming.Remove( key );
			if ( !made.IsValid ) return;
			if ( disposed || pipelines.ContainsKey( key ) ) device.Gpu.Destroy( made );
			else
			{
				pipelines[key] = made;
				AheadGeneric( key, r.Pass, r.Layout, r.VertexConstants, r.PixelConstants, r.State, r.Ids, r.OpaqueFade, r.DepthEqual, normals, predicted: true );
				Interlocked.Increment( ref Prewarmed );
			}
		}
	}

	// Keep the worker closure off cache hits. The caller holds the pipelines lock.
	PipelineHandle MakePipeline( PipelineKey key, PassObjects pass, VertexLayout layout, Format color, Format depth, int samples, SpecializationConstant[] vertexConstants, SpecializationConstant[] pixelConstants, ulong constantsKey, SurfaceRenderState state, bool ids, bool opaqueFade, bool depthEqual, SurfaceFeatures specialized, bool normals )
	{
		if ( key.Generic ) return GenericPipeline( key, pass, layout, vertexConstants, pixelConstants, state, ids, opaqueFade, depthEqual, normals );
		if ( color != Format.Unknown && !ids ) device.Surfaces.ForwardNormals = normals;
		AheadGeneric( key, pass, layout, vertexConstants, pixelConstants, state, ids, opaqueFade, depthEqual, normals );
		if ( specialized is null && device.Surfaces.PrepareParts && device.Gpu.Capabilities.PipelineLibraries ) device.Surfaces.NoteDrawn( this, state, SurfacePassNotes.KindOf( pass.Pass.Name ) );

		PipelineHandle pipeline;
		{
			if ( specialized is not null )
			{
				var info = Info( pass, layout, color, depth, samples, vertexConstants, [.. pixelConstants ?? [], .. specialized.Constants], state, ids, opaqueFade, depthEqual, normals, key.Stencil );
				info = info with { FragmentWave32 = key.FragmentWave32 };
				if ( !device.Surfaces.SpecializeInBackground )
				{
					if ( BackendDevice.DumpSurfaceShaders is { } dumpNow ) Dump( dumpNow, pass, info.FragmentConstants, specialized );
					return pipelines[key] = device.Gpu.CreateGraphicsPipeline( info );
				}

				// During loading, build the specialized pipeline directly to avoid compiling a temporary fallback.
				if ( device.Loading && !building.Contains( key ) )
				{
					RecordSpecialized( key, pass, layout, vertexConstants, pixelConstants, constantsKey, state, ids, opaqueFade, depthEqual, specialized, normals );
					using ( Zones.PipelineCreate.Start() ) return pipelines[key] = device.Gpu.CreateGraphicsPipeline( info );
				}

				var unspecialized = Pipeline( pass, layout, color, depth, samples, vertexConstants, pixelConstants, constantsKey, state, ids, opaqueFade, depthEqual, normals: normals, stencil: key.Stencil );
				if ( !disposed && building.Add( key ) )
				{
					RecordSpecialized( key, pass, layout, vertexConstants, pixelConstants, constantsKey, state, ids, opaqueFade, depthEqual, specialized, normals );
					builds.RemoveAll( b => b.IsCompleted );
					// Start on a worker even when a specialization slot is free, so compilation cannot run inline under the pipelines
					// lock.
					builds.Add( Task.Run( () => Specialize( key, pass, info, specialized ) ) );
				}

				return unspecialized;
			}

			using ( Zones.PipelineCreate.Start() )
			{
				var info = Info( pass, layout, color, depth, samples, vertexConstants, pixelConstants, state, ids, opaqueFade, depthEqual, normals, key.Stencil );
				pipeline = device.Gpu.CreateGraphicsPipeline( info with { FragmentWave32 = key.FragmentWave32 } );
			}
			pipelines[key] = pipeline;

			device.Surfaces.Manifest?.Record( SourceFile, new SurfaceManifestRequest( pass, layout, color, depth, samples, vertexConstants, pixelConstants, constantsKey, state, ids, opaqueFade, depthEqual, normals, key.Stencil ) );
			return pipeline;
		}
	}

	/// <summary>A generic pipeline (<see cref="LinkGeneric"/>), left out of the manifest. Under the pipelines' lock.</summary>
	PipelineHandle GenericPipeline( PipelineKey key, PassObjects pass, VertexLayout layout, SpecializationConstant[] vertexConstants, SpecializationConstant[] pixelConstants, SurfaceRenderState state, bool ids, bool opaqueFade, bool depthEqual, bool normals, bool predicted = false )
	{
		if ( disposed ) return default;
		return LinkGeneric( pipelines, unlinked, key, () =>
		{
			var info = Info( pass, layout, key.Color, key.Depth, key.Samples, vertexConstants, pixelConstants, state, ids, opaqueFade, depthEqual, normals, key.Stencil, generic: true );
			return info with { FragmentWave32 = key.FragmentWave32, MadeOnBuilders = false, Name = $"{info.Name} generic" };
		}, predicted );
	}

	/// <summary>
	/// A generic pipeline, only ever linked at once from its parts (<see cref="Device.LinksAtOnce"/>), never compiled whole:
	/// none until its parts are made, which <see cref="PrepareParts"/> queues as the program's materials load (and this, if
	/// nothing did). None ever for one that can't fast-link. Under the pipelines' lock.
	/// </summary>
	PipelineHandle LinkGeneric<TKey>( IDictionary<TKey, PipelineHandle> made, Dictionary<TKey, PendingLink> waiting, TKey key, Func<GraphicsPipelineInfo> describe, bool predicted = false )
	{
		var first = !waiting.TryGetValue( key, out var pending );
		if ( first )
		{
			var described = describe();
			waiting[key] = pending = new PendingLink( device.Gpu.FastLinks( described ) ? described : null, predicted );
		}

		if ( pending.Info is not { } ready ) return default;
		if ( !device.Gpu.LinksAtOnce( ready ) )
		{
			// The first draw promotes replay work even when a builder already owns the parts.
			if ( first || pending.Predicted && !predicted )
			{
				if ( !first ) waiting[key] = pending with { Predicted = false };
				device.Gpu.QueueFallbackParts( ready, predicted );
			}
			return default;
		}
		waiting.Remove( key );
		PipelineHandle pipeline;
		using ( Zones.PipelineCreate.Start() ) pipeline = device.Gpu.CreateGraphicsPipeline( ready );
		Interlocked.Increment( ref device.Surfaces.genericMade );
		return made[key] = pipeline;
	}

	/// <summary>
	/// Links (or queues the parts of) the generic fallback shared across specialization values when the pass supports it.
	/// The caller holds the pipelines lock.
	/// </summary>
	void AheadGeneric( PipelineKey key, PassObjects pass, VertexLayout layout, SpecializationConstant[] vertexConstants, SpecializationConstant[] pixelConstants, SurfaceRenderState state, bool ids, bool opaqueFade, bool depthEqual, bool normals, bool predicted = false )
	{
		if ( !device.Surfaces.GenericDraws || disposed ) return;
		var pixelStage = pass.Pixel.IsValid ? pass.Pass.Pixel : null;
		if ( pass.Pass.Vertex.Specializations.Count == 0 && (pixelStage is null || pixelStage.Specializations.Count == 0) ) return;

		var perPixel = Has( vertexConstants, BackendContext.MaterialOffsetPerPixelId );
		var skybox = Has( vertexConstants, BackendContext.SkyboxId ) || Has( pixelConstants, BackendContext.SkyboxId );
		var vertex = BackendContext.GenericConstants( pass.Pass.Vertex, perPixel, opaqueFade, skybox );
		var pixel = pixelStage is null ? null : BackendContext.GenericConstants( pixelStage, perPixel, opaqueFade, skybox );
		if ( vertex is null || pixelStage is not null && pixel is null ) return;

		var generic = key with { Constants = BackendContext.GenericKey( perPixel, opaqueFade, skybox ), Features = 0, Generic = true };
		if ( !pipelines.ContainsKey( generic ) ) GenericPipeline( generic, pass, layout, vertex, pixel, state, ids, opaqueFade, depthEqual, normals, predicted );

		static bool Has( SpecializationConstant[] constants, uint id )
		{
			foreach ( var c in constants ?? [] )
			{
				if ( c.Id == id ) return c.Value != 0;
			}

			return false;
		}
	}

	// A specialised pipeline asked for (never per frame: a miss), kept for the next run to make ahead with its feature values
	void RecordSpecialized( PipelineKey key, PassObjects pass, VertexLayout layout, SpecializationConstant[] vertexConstants, SpecializationConstant[] pixelConstants, ulong constantsKey, SurfaceRenderState state, bool ids, bool opaqueFade, bool depthEqual, SurfaceFeatures specialized, bool normals )
		=> device.Surfaces.Manifest?.Record( SourceFile, new SurfaceManifestRequest( pass, layout, key.Color, key.Depth, key.Samples, vertexConstants, pixelConstants, constantsKey, state, ids, opaqueFade, depthEqual, normals, key.Stencil, specialized.Values() ) );

	// Hold the specialization slot while waiting for draw-blocking pipelines.
	async Task Specialize( PipelineKey key, PassObjects pass, GraphicsPipelineInfo info, SurfaceFeatures specialized )
	{
		var slots = device.Surfaces.SpecializeSlots;
		await slots.WaitAsync().ConfigureAwait( false );
		PipelineHandle made;
		try
		{
			while ( device.Surfaces.HoldsSpecializing && !System.Threading.Volatile.Read( ref disposed ) ) await Task.Delay( 20 ).ConfigureAwait( false );
			if ( System.Threading.Volatile.Read( ref disposed ) ) return;
			if ( BackendDevice.DumpSurfaceShaders is { } dump ) Dump( dump, pass, info.FragmentConstants, specialized );
			made = device.Gpu.CreateGraphicsPipeline( info with { MadeOnBuilders = false } );
		}
		finally
		{
			slots.Release();
		}

		// One that failed stays building: the unspecialised one draws on
		lock ( pipelines )
		{
			building.Remove( key );
			if ( disposed ) device.Gpu.Destroy( made );
			else pipelines[key] = made;
		}
	}

	void Dump( string folder, PassObjects pass, SpecializationConstant[] constants, SurfaceFeatures specialized )
	{
		var name = Path.Combine( folder, $"{Compiled.Name}_{pass.Pass.Name}_{specialized.Key:x16}" );
		if ( File.Exists( name + ".spv" ) || BackendDevice.Specialized( pass.Pass.Pixel.Spirv, constants ) is not { } spirv ) return;
		Directory.CreateDirectory( folder );
		File.WriteAllBytes( name + ".spv", spirv );
		var fields = Compiled.Material.Features;
		File.WriteAllText( name + ".txt", string.Join( ' ', specialized.Constants.Skip( 1 ).Select( ( c, i ) => $"{fields[i].Name}={c.Value}" ) ) );
	}

	/// <summary>
	/// Whether a pass's pixel stage writes the opaque pass's normals and roughness (<c>ForwardOutput</c>): a surface's
	/// opaque forward entries, which the engine generates. A raw module's entries are its author's, and write none.
	/// </summary>
	public bool WritesNormals( PassObjects pass ) => Compiled.Tier == ShaderTier.Surface
		&& pass.Pass.Pixel?.Entry is "ForwardPs" or "ForwardAlphaTestPs" or "ForwardPsGpuDriven" or "ForwardAlphaTestPsGpuDriven";

	/// <summary>Whether a surface's render state biases its depth in its colour passes (<c>[DepthBias]</c>).</summary>
	internal static bool HasDepthBias( SurfaceRenderState state ) => state.DepthBias != 0 || state.SlopeDepthBias != 0;

	/// <summary>
	/// Set a colour draw's depth bias to its surface's own (<see cref="HasDepthBias"/>), which its pipeline enables; one
	/// without leaves the list's values alone, as its pipeline doesn't use them.
	/// </summary>
	internal static void ColorDepthBias( CommandList list, SurfaceRenderState state )
	{
		if ( HasDepthBias( state ) ) list.SetDepthBias( state.DepthBias, state.SlopeDepthBias );
	}

	static bool WantsForwardWave32( PassObjects pass, Format color, bool ids, in SurfaceRenderState state ) =>
		pass.SupportsForwardWave32 && SurfaceShaders.ForwardWave32 && color != Format.Unknown && !ids && !state.DrawsTranslucent;

	internal GraphicsPipelineInfo Info( PassObjects pass, VertexLayout layout, Format color, Format depth, int samples, SpecializationConstant[] vertexConstants, SpecializationConstant[] pixelConstants, SurfaceRenderState state, bool ids, bool opaqueFade, bool depthEqual, bool normals, OverlayStencil stencil = OverlayStencil.None, bool generic = false )
	{
		// A vertex-cache draw reads its vertex ids from streams 2 and 3, as floats, and the default stream from 4, as
		// BackendDevice.Pipeline maps CPU-driven variants
		var vertexCache = layout.VertexCache;
		var attributes = VertexAttributes( layout, pass.Pass.Vertex.Inputs );

		var depthOnly = color == Format.Unknown && !ids;
		var pixel = pass.Pixel.IsValid;
		var info = new GraphicsPipelineInfo
		{
			VertexShader = pass.Vertex,
			VertexEntry = pass.Pass.Vertex.Entry,
			VertexConstants = vertexConstants,
			FragmentConstants = pixel ? pixelConstants : null,
			FragmentShader = pixel ? pass.Pixel : default,
			FragmentEntry = pixel ? pass.Pass.Pixel.Entry : null,
			Sets = pass.Sets,
			VertexBuffers = vertexCache
				? [new( layout.Stride ), new( 4, VertexStepRate.Instance ), new( 4 ), new( 4 ), new( 0 )]
				: [new( layout.Stride ), new( 4, VertexStepRate.Instance ), new( 0 )],
			Attributes = attributes,
			Topology = PrimitiveTopology.TriangleList,
			CullMode = state.TwoSided ? CullMode.None : CullMode.Back,
			FrontFace = FrontFace.CounterClockwise,
			// Into depth alone, the view's bias (a shadow map's); with colour, the material's own (DepthBias)
			DepthBias = depthOnly || ids || state.HasDepthBias,
			DepthTest = depth != Format.Unknown,
			DepthWrite = depth != Format.Unknown,
			DepthCompare = CompareFunction.GreaterEqual,
			Blend = ids ? [BackendDevice.IdsScratchBlend, BlendState.Opaque] : [BlendState.Opaque],

			// Multisampled alpha-tested and non-blended fading surfaces use alpha to coverage.
			AlphaToCoverage = samples > 1 && !state.DrawsTranslucent && (opaqueFade || pass.Pass.Name.Contains( "AlphaTest", StringComparison.Ordinal )),
			ColorFormats = ids ? [Format.R8Unorm, BackendDevice.IsIdsFormat( color ) ? color : Format.R32Uint] : depthOnly ? [] : [color],
			DepthFormat = depth,
			Samples = samples,
			Name = $"{Compiled.Name} {pass.Pass.Name}",

			MadeOnBuilders = !device.WaitsForSurfacePipelines,
		};

		if ( !depthOnly && !ids )
		{
			info.Blend = [Blend( state.Blend )];
			info.DepthTest = depth != Format.Unknown && state.DepthTest;
			info.DepthWrite = depth != Format.Unknown && state.DepthWrite;

			// The pipeline enables the material's depth bias. The command list supplies its values at draw time.
			info.DepthBias = depth != Format.Unknown && HasDepthBias( state );

			// Alpha-tested passes with the same vertex positions as their prepass can test equal and reuse its sample
			// coverage. Opaque passes and biased cutouts need greater-or-equal because their prepass depth can differ.
			if ( depthEqual )
			{
				info.DepthWrite = false;
				if ( state.AlphaTest && !HasDepthBias( state ) )
				{
					info.DepthCompare = CompareFunction.Equal;
					info.AlphaToCoverage = false;
				}
			}

			// The opaque pass's normals: written by an opaque surface (its pixel stage's output switched on), kept otherwise
			if ( normals ) BackendDevice.AddNormalsTarget( ref info, pixel && !state.DrawsTranslucent && WritesNormals( pass ) );
		}

		BackendDevice.ApplyOverlayStencil( ref info, stencil );
		FitOutputs( ref info, pass, generic );
		return info;
	}

	/// <summary>
	/// Leave out of a pipeline's pixel stage the outputs its colour targets don't take, at a location with no target or one
	/// of the other numeric type, as <c>BackendDevice.FitOutputs</c> does for compiled variants: a forward pass's normals
	/// output at target 1 where the pass has no normals target. Location 0 stays (alpha to coverage reads its alpha). A
	/// <paramref name="generic"/> pipeline's stage, where one that kills is never fast-linked (<see cref="Device.NeverFastLinks"/>),
	/// writes its coverage instead (<see cref="SpirvReflection.CoverageForKills"/>), so it links at once from its parts.
	/// </summary>
	void FitOutputs( ref GraphicsPipelineInfo info, PassObjects pass, bool generic = false )
	{
		if ( !info.FragmentShader.IsValid || info.FragmentShader != pass.Pixel || pass.Pass.Pixel?.Spirv is not { } spirv ) return;
		var coverage = generic && device.Gpu.NeverFastLinks( info.FragmentShader );

		var colors = info.ColorFormats ?? [];
		lock ( pass.Forms.Modules )
		{
			pass.Forms.Outputs ??= SpirvReflection.Read( spirv ).Outputs;
			var unused = 0u;
			foreach ( var output in pass.Forms.Outputs )
			{
				if ( output.Location is < 1 or >= 32 ) continue;
				var fits = output.Location < colors.Length && colors[output.Location] != Format.Unknown && colors[output.Location].IsInteger() == (output.Kind != SpirvScalar.Float);
				if ( !fits ) unused |= 1u << output.Location;
			}

			if ( unused == 0 && !coverage ) return;

			// None made (an output reached other than by whole loads and stores, a kill this can't rewrite): the stage's own
			var key = unused | (coverage ? 1u : 0u);
			if ( !pass.Forms.Modules.TryGetValue( key, out var module ) )
			{
				var changed = coverage ? SpirvReflection.CoverageForKills( spirv ) : null;
				if ( unused != 0 ) changed = SpirvReflection.WithoutOutputs( changed ?? spirv, unused ) ?? changed;
				var name = $"{Compiled.Name} {pass.Pass.Pixel.Entry}{(unused != 0 ? $" without outputs {unused:x}" : "")}{(coverage ? " writing coverage" : "")}";
				pass.Forms.Modules[key] = module = changed is null ? default : device.Gpu.CreateImmutableShader( changed, name );
			}

			if ( module.IsValid ) info.FragmentShader = module;
		}
	}

	/// <summary>Maps surface blend modes to colour and alpha blend factors, including premultiplied alpha for glass.</summary>
	internal static BlendState Blend( SurfaceBlend blend )
	{
		var (source, destination) = blend switch
		{
			SurfaceBlend.Alpha => (BlendFactor.SourceAlpha, BlendFactor.OneMinusSourceAlpha),
			SurfaceBlend.Premultiplied => (BlendFactor.One, BlendFactor.OneMinusSourceAlpha),
			SurfaceBlend.Additive => (BlendFactor.SourceAlpha, BlendFactor.One),
			SurfaceBlend.Multiply => (BlendFactor.Zero, BlendFactor.SourceColor),
			SurfaceBlend.Mod2x => (BlendFactor.DestinationColor, BlendFactor.SourceColor),
			SurfaceBlend.ModulateAdd => (BlendFactor.DestinationColor, BlendFactor.One),
			_ => (BlendFactor.One, BlendFactor.Zero),
		};

		if ( blend == SurfaceBlend.Opaque ) return BlendState.Opaque;
		var premultiplied = blend == SurfaceBlend.Premultiplied;
		return new BlendState
		{
			Enable = true,
			SourceColor = source,
			DestinationColor = destination,
			SourceAlpha = premultiplied ? BlendFactor.One : BlendFactor.SourceAlpha,
			DestinationAlpha = premultiplied ? BlendFactor.OneMinusSourceAlpha : BlendFactor.One,
		};
	}

	internal static VertexAttribute[] VertexAttributes( VertexLayout layout, IReadOnlyList<VertexInputSlot> inputs )
	{
		int defaults = layout.VertexCache ? 4 : 2;
		var attributes = new VertexAttribute[inputs.Count];
		for ( int i = 0; i < inputs.Count; i++ )
		{
			var slot = inputs[i];
			var presence = slot.PresenceSemantic;
			var semantic = Semantic( presence ?? slot.Semantic );
			var index = slot.SemanticIndex;
			var field = layout.Find( semantic, index );
			bool cacheId = layout.VertexCache && semantic == VertexSemantic.TexCoord && index is 14 or 15;
			if ( presence is not null )
			{
				// The stride-zero default stream holds (0, 0, 0, 1). Select a scalar without adding a mesh stream.
				attributes[i] = new( slot.Location, defaults, VertexFormat.Float, field.HasValue || cacheId ? ShaderDefaults.OneDefaultOffset : 0 );
				continue;
			}

			var kind = slot.Kind == ScalarKind.Float ? SpirvScalar.Float : slot.Kind == ScalarKind.Int ? SpirvScalar.Int : SpirvScalar.UInt;
			if ( semantic == VertexSemantic.TexCoord && index == 13 )
				attributes[i] = new( slot.Location, 1, VertexFormat.UInt, 0 );
			else if ( cacheId )
				attributes[i] = new( slot.Location, index == 14 ? 2 : 3, VertexFormat.Float, 0 );
			else if ( field is { } stream && stream.Format.IsInteger() == (kind != SpirvScalar.Float) )
				attributes[i] = new( slot.Location, 0, stream.Format, stream.Offset );
			else
				attributes[i] = ShaderDefaults.DefaultAttribute( new( slot.Location, semantic, index, kind, slot.Components ), defaults );
		}
		return attributes;
	}

	internal static VertexSemantic Semantic( string name ) => name switch
	{
		"POSITION" => VertexSemantic.Position,
		"BLENDWEIGHT" => VertexSemantic.BlendWeight,
		"BLENDINDICES" => VertexSemantic.BlendIndices,
		"NORMAL" => VertexSemantic.Normal,
		"PSIZE" => VertexSemantic.PointSize,
		"POSITIONT" => VertexSemantic.PositionT,
		"TANGENT" => VertexSemantic.Tangent,
		"BINORMAL" => VertexSemantic.Binormal,
		"COLOR" => VertexSemantic.Color,
		_ => VertexSemantic.TexCoord,
	};

	public void Dispose()
	{
		// Pipelines still being made finish first: the device they're made on may go next
		System.Threading.Tasks.Task[] running;
		lock ( pipelines )
		{
			if ( disposed ) return;
			disposed = true;
			running = builds.ToArray();
		}

		try
		{
			System.Threading.Tasks.Task.WaitAll( running );
		}
		catch ( AggregateException e )
		{
			device.Surfaces.Error?.Invoke( $"{Compiled.Name}: {e.Flatten().Message}" );
			throw;
		}
		finally
		{
			DestroyResources();
		}
	}

	void DestroyResources()
	{
		lock ( pipelines )
		{
			foreach ( var (_, pipeline) in pipelines ) device.Gpu.Destroy( pipeline );
			foreach ( var pipeline in toolsPipelines.Values ) device.Gpu.Destroy( pipeline );
			foreach ( var pipeline in immediatePipelines.Values ) device.Gpu.Destroy( pipeline );
			pipelines.Clear();
			toolsPipelines.Clear();
			immediatePipelines.Clear();
		}

		// Each pixel stage's once, however many passes share it; a pass without a pixel stage makes none
		foreach ( var forms in pixelForms.Values )
		{
			lock ( forms.Modules )
			{
				foreach ( var module in forms.Modules.Values.Where( m => m.IsValid ) ) device.Gpu.Destroy( module );
				forms.Modules.Clear();
			}
		}

		foreach ( var module in modules.Values ) device.Gpu.Destroy( module );
		modules.Clear();
	}
}

/// <summary>
/// Feature values surface pipelines are specialised for (<see cref="SurfaceProgram.Features"/>): a key, and the
/// specialization constants that say so and carry the values.
/// </summary>
internal sealed class SurfaceFeatures( ulong key, SpecializationConstant[] constants )
{
	/// <summary>Tells value sets apart; never 0.</summary>
	public ulong Key { get; } = key;

	/// <summary>The specialised flag and each feature's value.</summary>
	public SpecializationConstant[] Constants { get; } = constants;

	/// <summary>Each feature's value, as the pipeline manifest keeps them (a new array).</summary>
	public int[] Values() => [.. Constants.Skip( 1 ).Select( c => (int)c.Value )];
}

/// <summary>
/// Stores material records in <c>g_SurfaceMaterials</c>. Changed records append at new offsets so frames in flight
/// retain their data. <see cref="BeginFrame"/> can reclaim idle records by starting a smaller buffer.
/// </summary>
internal sealed class SurfaceRecords( Device gpu ) : IDisposable
{
	/// <summary>
	/// A material's record. Its version, offset and generation are written under the records' lock between two moves of
	/// <see cref="Sequence"/> (odd while they're being written), so a draw reads them without the lock (<see cref="TryCurrent"/>).
	/// </summary>
	internal sealed class Written
	{
		/// <summary>An owner token identifies the store without keeping it alive through a material.</summary>
		public object Owner;
		public int Sequence;
		public int Version;
		public uint Offset;
		public int Generation;
		public int Bytes;
		public long Frame;

		/// <summary>Store generation at creation. A restart invalidates offsets from previous buffers.</summary>
		public int Restart;

		public void Set( int version, uint offset, int generation )
		{
			Volatile.Write( ref Sequence, Sequence + 1 );
			Interlocked.MemoryBarrier();
			Version = version;
			Offset = offset;
			Generation = generation;
			Volatile.Write( ref Sequence, Sequence + 1 );
		}
	}

	/// <summary>The buffer the records are in and its generation, replaced whole when the records move (<see cref="Grow"/>, a restart).</summary>
	sealed class Place( BufferHandle buffer, int generation )
	{
		public readonly BufferHandle Buffer = buffer;
		public readonly int Generation = generation;
	}

	Place place = new( default, 0 );

	/// <summary>What this store's records name as their owner (<see cref="Written.Owner"/>).</summary>
	readonly object identity = new();

	/// <summary>
	/// Draws find a material's current record without the lock (on: the default), or take the lock for every draw (off), for
	/// the benchmark's comparison.
	/// </summary>
	internal static bool LockFreeReads { get; set; } = true;

	/// <summary>
	/// Returns a current record when it can be read consistently without a lock. Overlapping writes fall back to the
	/// locked lookup.
	/// </summary>
	bool TryCurrent( SurfaceMaterial material, out uint offset, out BufferHandle holder )
	{
		offset = 0;
		holder = default;
		if ( Volatile.Read( ref material.RecordSlot ) is not Written known || known.Owner != identity ) return false;
		var now = Volatile.Read( ref place );
		var before = Volatile.Read( ref known.Sequence );
		if ( (before & 1) != 0 ) return false;
		var version = known.Version;
		offset = known.Offset;
		var generation = known.Generation;
		Interlocked.MemoryBarrier();
		if ( Volatile.Read( ref known.Sequence ) != before || version != material.Version || generation != now.Generation ) return false;
		known.Frame = Volatile.Read( ref frame );
		holder = now.Buffer;
		return true;
	}

	readonly Dictionary<SurfaceMaterial, Written> written = new( ReferenceEqualityComparer.Instance );
	readonly GrowingTable table = new( gpu, "Borealis surface material records", MinimumSize );
	long used, frame;

	/// <summary>Frames a record goes undrawn before it counts as unused.</summary>
	internal const int IdleFrames = 600;

	/// <summary>Frames a buffer the records moved out of is kept: draws recorded into it before then may not be submitted yet.</summary>
	internal const int RetireFrames = 3;

	const long MinimumSize = 64 * 1024;

	/// <summary>The buffer, valid once a record is written.</summary>
	public BufferHandle Buffer
	{
		get
		{
			lock ( written ) return table.Buffer;
		}
	}

	/// <summary>Returns the current record offset, writing the record if its material changed.</summary>
	public uint Offset( SurfaceMaterial material ) => Offset( material, out _ );

	/// <summary>
	/// Where <paramref name="material"/>'s current record is, written now if it changed, and the buffer that holds it: the one
	/// a draw of it binds, since writing it may have grown the records into a new buffer.
	/// </summary>
	public uint Offset( SurfaceMaterial material, out BufferHandle holder )
	{
		if ( LockFreeReads && TryCurrent( material, out var current, out holder ) ) return current;
		var asked = TimeLock ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
		lock ( written )
		{
			if ( asked != 0 ) LockWaitTicks += System.Diagnostics.Stopwatch.GetTimestamp() - asked;
			LockedLookups++;
			var version = material.Version;

			// A released material can reuse its saved record from this store until the store restarts.
			if ( !written.TryGetValue( material, out var known ) && material.LetGo && Volatile.Read( ref material.RecordSlot ) is Written own && own.Owner == identity && own.Restart == Restarts ) known = own;
			if ( known is not null && known.Version == version )
			{
				known.Frame = frame;
				holder = table.Buffer;
				if ( known.Generation != place.Generation ) known.Set( version, known.Offset, place.Generation );

				// Drawn on another device's records since: this one's record is the one its next draws here find without the lock
				if ( !ReferenceEquals( Volatile.Read( ref material.RecordSlot ), known ) ) Volatile.Write( ref material.RecordSlot, known );
				return known.Offset;
			}

			var bytes = (Math.Max( material.RecordSize, 4 ) + 15) & ~15;
			if ( !table.Buffer.IsValid || used + bytes > table.Size ) Grow( used + bytes );

			var offset = (uint)used;
			Span<byte> record = stackalloc byte[bytes];
			record.Clear();
			material.WriteRecord( record, static ( texture, srgb ) => texture.ViewIndex( srgb, TextureViewDimension.Default ) );
			table.Write( offset, record );
			used += bytes;
			BytesWritten += bytes;
			if ( known is null )
			{
				known = new Written { Owner = identity, Restart = Restarts };
				if ( !material.LetGo ) written[material] = known;
			}

			if ( !ReferenceEquals( Volatile.Read( ref material.RecordSlot ), known ) ) Volatile.Write( ref material.RecordSlot, known );

			known.Set( version, offset, place.Generation );
			known.Bytes = bytes;
			known.Frame = frame;
			holder = table.Buffer;
			return offset;
		}
	}

	/// <summary>
	/// Forget the records of freed surfaces (<paramref name="freed"/>), which their keys held for good: what's written stays in
	/// the buffer for draws already recorded, and one drawn again writes its record again.
	/// </summary>
	public void Forget( IReadOnlySet<GpuMaterial> freed )
	{
		lock ( written )
		{
			if ( written.Count == 0 ) return;
			foreach ( var material in freed )
			{
				if ( material is SurfaceMaterial surface ) written.Remove( surface );
			}
		}
	}

	void Grow( long needed )
	{
		// Draws already recorded keep the old buffer until they're submitted (RetireFrames)
		if ( table.Buffer.IsValid ) BytesCopied += used;
		table.Grow( needed, used, frame );
		Moved();
	}

	/// <summary>Counts a move into a new buffer and publishes it.</summary>
	void Moved()
	{
		Grows++;

		// Records found without the lock are read from the new buffer once they're written in it (or seen again under the lock)
		Volatile.Write( ref place, new Place( table.Buffer, place.Generation + 1 ) );
	}

	/// <summary>
	/// Retires old buffers and checks periodically for a buffer over half full with recent records below a quarter of its used bytes.
	/// On restart, capacity doubles from 64 KiB until it covers twice the recent record bytes.
	/// </summary>
	public void BeginFrame()
	{
		lock ( written )
		{
			frame++;
			table.FreeRetired( frame, RetireFrames );

			// Only once it's over half full: a material whose record changes every frame appends one every frame, and starting
			// again then stands in for growing rather than coming round every check
			if ( !table.Buffer.IsValid || frame % 60 != 0 || used * 2 <= table.Size ) return;

			long live = 0;
			foreach ( var record in written.Values )
				if ( frame - record.Frame < IdleFrames ) live += record.Bytes;
			if ( live * 4 >= used ) return;

			written.Clear();
			used = 0;
			table.Restart( live * 2, frame );
			Moved();
			Restarts++;
		}
	}

	/// <summary>Times the records moved into a bigger buffer, for tests.</summary>
	internal int Grows { get; private set; }

	/// <summary>Bytes of records written, and bytes copied into a bigger buffer as the records grew, for benchmarks.</summary>
	internal long BytesWritten { get; private set; }

	/// <inheritdoc cref="BytesWritten"/>
	internal long BytesCopied { get; private set; }

	/// <summary>Whether <see cref="LockWaitTicks"/> is counted (off: the benchmark turns it on).</summary>
	internal static bool TimeLock { get; set; }

	/// <summary>Stopwatch ticks threads waited to take the records' lock while <see cref="TimeLock"/> is on, for benchmarks.</summary>
	internal long LockWaitTicks { get; private set; }

	/// <summary>Lookups that took the lock (not found current without it, <see cref="TryCurrent"/>), for tests.</summary>
	internal long LockedLookups { get; private set; }

	/// <summary>Times the records started again in a smaller buffer, for tests.</summary>
	internal int Restarts { get; private set; }

	/// <summary>The current buffer's size and the bytes written in it, for tests.</summary>
	internal (long Size, long Used) Use
	{
		get
		{
			lock ( written ) return (table.Size, used);
		}
	}

	/// <summary>Buffers the records moved out of, still waiting to go, for tests.</summary>
	internal int Retired
	{
		get
		{
			lock ( written ) return table.Retired;
		}
	}

	/// <summary>Materials with a record, for tests.</summary>
	internal int Materials
	{
		get
		{
			lock ( written ) return written.Count;
		}
	}

	public void Dispose()
	{
		lock ( written )
		{
			table.Dispose();
			written.Clear();
		}
	}
}
