using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Borealis.Slang.Native;

namespace Borealis.Slang;

/// <summary>What a compile is doing, for <see cref="SlangCompiler.Profile"/>.</summary>
public enum CompilePhase
{
	/// <summary>A surface or raw module, all its stages.</summary>
	Surface,

	/// <summary>One stage of a pass module.</summary>
	PassStage,

	/// <summary>A surface's material struct, reflected.</summary>
	Reflect,

	/// <summary>One stage's request: Slang and reflection.</summary>
	Stage,

	/// <summary>Slang compiling and optimizing a request.</summary>
	Slang,

	/// <summary>Reading a stage's bindings and inputs.</summary>
	Describe,

	/// <summary>Waiting for a Slang session.</summary>
	Session,

	/// <summary>Waiting for a surface's stages on the compile threads.</summary>
	Wait,

	/// <summary>Looking for a compiled shader in the disk cache.</summary>
	CacheLoad,

	/// <summary>Writing a compiled shader to the disk cache.</summary>
	CacheSave,

	/// <summary>Preprocessing a pass module for some combo values (what a variant's entry, render states and expansion read).</summary>
	Preprocess,
}

/// <summary>
/// Compiles new-tier shaders with the engine's Slang. A surface (surface struct implementing <c>ISurface</c>)
/// gets the engine's passes, instantiated for it in a generated instance file; a raw module is compiled as written, its
/// <c>[shader]</c> entry points mapped to passes by name. Both come out the same: SPIR-V per pass, bindings, and the
/// material record's layout. See docs/reference/borealis-slang-materials.md.
/// </summary>
public sealed partial class SlangCompiler
{
	readonly string slangDirectory;
	/// <summary>The engine's folders (the core shaders first): what an include is looked for in after its own folder, and what counts as engine content.</summary>
	readonly List<string> engineFolders;

	/// <summary>The include search folders used by compilation and offline metadata export.</summary>
	public IReadOnlyList<string> IncludeFolders => searchPaths.AsReadOnly();

	List<string> searchPathsCache;
	IReadOnlyList<string> searchPathsFor;

	/// <summary>
	/// Everything an include is looked for in after its own folder: <see cref="engineFolders"/>, then each of <see cref="ContentRoots"/>
	/// (<c>shaders</c> inside it, then it). A file in any of them can be named by a cache entry (<see cref="DependencyPaths"/>), so a
	/// shader reading a header that sits outside its own folder (another content root's, another folder's) still compiles offline.
	/// </summary>
	List<string> searchPaths
	{
		get
		{
			var roots = ContentRoots;
			lock ( engineFolders )
			{
				if ( searchPathsCache is null || !ReferenceEquals( roots, searchPathsFor ) )
				{
					searchPathsCache = [.. engineFolders, .. ContentFolders( roots )];
					searchPathsFor = roots;
				}

				return searchPathsCache;
			}
		}
	}

	/// <summary>
	/// The content folders of the game and anything else mounted (their assets): searched for includes after the engine's, as the
	/// <c>shaders</c> folder in each (<c>postprocess/common.hlsl</c>) and the folder itself (<c>shaders/shadingmodels/x.hlsl</c>).
	/// Set by whatever knows them (the editor: the active projects; a device: its mounted content). Replace the list to change it.
	/// </summary>
	public static IReadOnlyList<string> ContentRoots { get; set; } = [];

	/// <summary>The include folders for <paramref name="roots"/>: each one's <c>shaders</c> folder when it has one, then the folder.</summary>
	public static IEnumerable<string> ContentFolders( IEnumerable<string> roots )
	{
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var root in roots ?? [] )
		{
			if ( string.IsNullOrEmpty( root ) || !Directory.Exists( root ) ) continue;
			var full = Path.GetFullPath( root );
			var shaders = Path.Combine( full, "shaders" );
			if ( Directory.Exists( shaders ) && seen.Add( shaders ) ) yield return shaders;
			if ( seen.Add( full ) ) yield return full;
		}
	}

	/// <summary>The engine's legacy include set (<see cref="LegacyShaders"/>), searched only by legacy compiles; null for none.</summary>
	readonly string legacyFolder;

	/// <summary>
	/// A compiler using <c>slang.dll</c> from <paramref name="slangDirectory"/> (the engine's <c>game/bin/win64</c>),
	/// finding includes and modules in <paramref name="searchPaths"/> (the engine's <c>game/core/shaders</c> first).
	/// </summary>
	public SlangCompiler( string slangDirectory, IEnumerable<string> searchPaths )
	{
		this.slangDirectory = slangDirectory;
		this.engineFolders = searchPaths.Select( p => Path.GetFullPath( p ) ).ToList();
		legacyFolder = LegacyShaders.In( engineFolders );
	}

	/// <summary>Whether a compile of the module at <paramref name="path"/> searches the legacy include set (<see cref="LegacyShaders.Sees"/>).</summary>
	bool Legacy( string path, string text = null ) => legacyFolder is not null && LegacyShaders.Sees( path, text, searchPaths );

	/// <summary>
	/// Run Slang's uniformity check and report wave operations and derivatives in potentially divergent control flow through
	/// <see cref="Warning"/>. Disabled by default. The check does not affect the generated SPIR-V.
	/// </summary>
	public bool ValidateUniformity { get; init; }

	/// <summary>
	/// With <see cref="ValidateUniformity"/> on, the sources (by path) that still compile without the check. Null: none.
	/// </summary>
	public Func<string, bool> Unvalidated { get; init; }

	/// <summary>Whether a compile of the source at <paramref name="path"/> runs the uniformity check.</summary>
	internal bool Validates( string path ) => ValidateUniformity && Unvalidated?.Invoke( path ) != true;

	/// <summary>
	/// Where compiled shaders are kept between runs (null: nowhere). An entry is used only while the compiler
	/// (<see cref="Version"/>, its Slang and optimizer), the search paths, the source and every file the compile read are
	/// as they were.
	/// </summary>
	public string CacheFolder { get; init; }

	/// <summary>
	/// Whether a pass stage found in <see cref="CacheFolder"/> is used (on); off, every stage compiles and is kept there anew.
	/// Off for a checked offline compile: a cached stage doesn't say whether the uniformity check ran when it was made.
	/// </summary>
	internal bool ReadsCache { get; init; } = true;

	/// <summary>Offline compiles (<see cref="CompileCacheAsync"/>) compile everything again: no output is up to date and no stage cache is read.</summary>
	public bool Rebuild { get; init; }

	/// <summary>Told each offline compile job and what compile threads spent on it.</summary>
	internal Action<string, Native.SlangWorkers.Tally> JobTimes { get; init; }

	/// <summary>
	/// Pass stages compiling or compiled, by what decides their code (<see cref="CodeKey"/>): a stage whose values
	/// give the same code as one here is that one's, kept under its own key, rather than another compile. Set for offline
	/// compiles, which ask for every combination.
	/// </summary>
	internal System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<CompiledPassStage>>> SameCode { get; init; }

	/// <summary>Pass stages taken from another of the same code (<see cref="SameCode"/>) rather than compiled.</summary>
	internal int SharedStages => System.Threading.Volatile.Read( ref sharedStages );
	int sharedStages;

	/// <summary>
	/// What this compiler makes of a source, for the caches' keys in place of this assembly's build, so a build that
	/// changes nothing here keeps every compiled shader. Raise it with any change to what a compile emits: the options,
	/// defines and passes, the generated instance and GPU-driven files, the source rewrites, reflection. A change to the
	/// generated text alone fails <c>GeneratedCodeNeedsAVersion</c> until <see cref="GeneratedFingerprint"/> is updated here too.
	/// </summary>
	public const int Version = 46;

	/// <summary>The <see cref="Fingerprint"/> of the generated code <see cref="Version"/> was raised for.</summary>
	internal const string GeneratedFingerprint = "F836C6AC4164B624";

	/// <summary>
	/// A hash of what the compiler generates for fixed inputs (the Slang command lines, instance and GPU-driven files and
	/// source rewrites), to catch a change to them made without raising <see cref="Version"/>.
	/// </summary>
	internal static string Fingerprint()
	{
		var text = new StringBuilder();
		Dictionary<string, string>[] sets = [null, AlphaTested, Translucent, Lightmapped, VertexAnimation, GpuDriven, AlphaTestedDepth, With( GpuDriven, Lightmapped ), With( GpuDriven, VertexAnimation )];
		foreach ( var stage in Enum.GetValues<StageKind>() )
		{
			foreach ( var set in sets )
			{
				var defines = Defines( stage );
				foreach ( var (name, value) in set ?? [] ) defines[name] = value;
				// Validation does not affect the generated code, so both modes share a fingerprint.
				text.AppendJoin( ' ', SlangRequest.Arguments( ["include"], defines, stage == StageKind.Vertex, validateUniformity: true ) ).Append( '\n' );
			}
		}

		MaterialField[] features = [new( "Feature", MaterialFieldKind.Bool, 1, 0, [0], null, null, null, false ), new( "Count", MaterialFieldKind.UInt, 1, 4, [0], null, null, null, false )];
		SurfaceHooks[] hookSets = [SurfaceHooks.None, SurfaceHooks.Varyings, SurfaceHooks.Displace, SurfaceHooks.Vertex | SurfaceHooks.Varyings, SurfaceHooks.Light, SurfaceHooks.SunLight, SurfaceHooks.Composite,
			SurfaceHooks.ShadowOpacity, SurfaceHooks.ShadeLayers | SurfaceHooks.Varyings, SurfaceHooks.Shade, SurfaceHooks.VertexStage | SurfaceHooks.Varyings, SurfaceHooks.VertexStage | SurfaceHooks.Varyings | SurfaceHooks.Shade];
		VertexInputSlot[] inputs = [new( 0, "POSITION", 0, ScalarKind.Float, 3 ) { Field = "i.vPositionOs" }, new( 1, "TEXCOORD", 13, ScalarKind.UInt, 1 ) { Field = "i.nInstance" }, new( 2, "BLENDINDICES", 0, ScalarKind.UInt, 4 ) { Field = "i.vIndices" }];
		foreach ( var hooks in hookSets )
		{
			var stage = hooks.HasFlag( SurfaceHooks.VertexStage );
			foreach ( var all in new[] { false, true } )
			{
				var shape = new SurfaceShape( "module", "Material" )
				{
					Hooks = hooks,
					UsesLightingRecord = all,
					OpacityField = all ? "Opacity" : null,
					Features = all ? features : null,
					Defines = all ? [("A", "1")] : [],
					VaryingFields = hooks.HasFlag( SurfaceHooks.Varyings ) ? ["A", "B"] : null,
					MeshVaryings = hooks.HasFlag( SurfaceHooks.Varyings ) && !stage && all ? [("float4", "A", "COLOR0")] : [],
					ClipDistances = stage && all ? 2 : 0,
				};
				text.Append( InstanceFile( shape ) ).Append( GpuDrivenVertex( shape, inputs ) );
			}
		}

		const string sample = "ExternalDescriptorSet g_viewSet Slot 2;\nfloat3 Tint < Attribute( \"Tint\" ); Default3( 1, 1, 1 ); >;\n"
			+ "CreateTexture2D( g_tColor ) < Attribute( \"Color\" ); SrgbRead( true ); Filter( MIN_MAG_MIP_LINEAR ); >;\n"
			+ "import sbox.surface.v1;\n[Attribute( \"Glow\" )] float GlowScale = 2;\n"
			+ "[Blend( BlendMode.Alpha )] public struct Material : ISurface { [Group( \"Color\", 10, 20 )] float3 Tint = float3( 1, 1, 1 ); Texture2D Color; [Sampler( Filter.Trilinear, Address.Wrap )] SamplerState S; void Evaluate( SurfaceInput i, inout SurfaceOutput o ) {} };\n"
			+ "struct V\n{\n\tfloat2 A;\n\tnointerpolation uint B;\n};\n[Material] public struct Staged\n{\n\ttypealias Varyings = V;\n\tfloat X;\n};\n";
		text.Append( VfxIncludes.Rewrite( sample, new() ) ).Append( ShaderDeclaration.Parse( sample ).Source );
		foreach ( var header in SlangHeaders.Replaced.Keys.Order( StringComparer.OrdinalIgnoreCase ) ) text.Append( VfxIncludes.Rewrite( $"#include \"{header}\"\n", new() ) );
		text.Append( ForwardNormalsEntry( "[shader( \"pixel\" )] float4 MainPs( PixelInput i, bool front : SV_IsFrontFace ) : SV_Target0 { return ShadingModelStandard::Shade( i, m ); }\n" ) );
		const string flat = "#define K 2\nfloat g_flA;\nfloat g_flB < Attribute( \"B\" ); >;\nfloat A() { return g_flA * K; }\nstruct S { float4 P : SV_Position; };\n"
			+ "[shader( \"vertex\" )] S MainVs() { DynamicCombo( D_V, 0..1, Sys( ALL ) ); S s; s.P = A(); return s; }\n[shader( \"pixel\" )] float4 MainPs( S s ) : SV_Target0 { return g_flB; }\n";
		foreach ( var stage in Enum.GetValues<StageKind>() ) text.Append( EntryStages.For( flat, stage ) );
		return CompileCache.Hash( text.ToString() )[..16];
	}

	/// <summary>
	/// Opened on the thread doing each phase of a compile and disposed when it ends, for a profiler (the engine's profile
	/// scopes); null for none.
	/// </summary>
	public static Func<CompilePhase, IDisposable> Profile { get; set; }

	internal static IDisposable Zone( CompilePhase phase ) => Profile?.Invoke( phase );

	/// <summary>
	/// A shader source changed on disk (a watcher saw it, or a device was told a shader file was written): the next cache
	/// check reads every file's time again rather than trusting the last look, which is kept for up to
	/// <see cref="PassModule.IncludeCheckMs"/>, and modules are preprocessed again (one may include a file that wasn't there).
	/// </summary>
	public static void SourceChanged()
	{
		PassCache.Recheck();
		PassModule.Recheck();
		SurfaceDeclarations.Recheck();
	}

	/// <summary>
	/// What <paramref name="files"/> (a compile's <see cref="CompiledShader.Dependencies"/>) hold now, as one hash: the same
	/// while each has the contents it had, as the compile cache checks them. Each file's time is looked at now, not trusted
	/// from a recent look.
	/// </summary>
	internal static string DependencyFingerprint( IEnumerable<string> files )
	{
		var text = new StringBuilder();
		foreach ( var file in files.Order( StringComparer.OrdinalIgnoreCase ) )
			text.Append( Path.GetFullPath( file ).ToLowerInvariant() ).Append( '|' ).Append( PassCache.FileHash( file, trustRecentLook: false ) ?? "gone" ).Append( '\n' );
		return CompileCache.Hash( text.ToString() );
	}

	/// <summary>
	/// How many requests compile at once, one Slang session each: half the cores, at most 8, unless set before the first
	/// compile (an offline compile uses every core).
	/// </summary>
	public static int CompileThreads
	{
		get => SlangApi.MaxSessions;
		set => SlangApi.MaxSessions = Math.Max( value, 1 );
	}

	/// <summary>Bound compiler memory during game loads and retire every session once the burst of work ends.</summary>
	public static void ConfigureGameClient()
	{
		CompileThreads = Math.Min( CompileThreads, 2 );
		KeepCompilerWarm = false;
		SlangWorkers.IdleTimeout = TimeSpan.FromMilliseconds( 750 );
	}

	/// <summary>Keep one compiler session after its idle timeout. Disable for apps that rarely need new shaders.</summary>
	public static bool KeepCompilerWarm
	{
		get => SlangWorkers.KeepWarm;
		set => SlangWorkers.KeepWarm = value;
	}

	/// <summary>Compiles in this process so far, by kind, from the compiler or from its cache, for reports and tests.</summary>
	public static (int Surfaces, int Stages, int CachedSurfaces, int CachedStages) Counts => (surfaces, stages, cachedSurfaces, cachedStages);

	static int surfaces, stages, cachedSurfaces, cachedStages;

	/// <summary>
	/// The result of <paramref name="task"/>, waited for in a <see cref="CompilePhase.Wait"/> zone: the synchronous form of
	/// each compile. Its continuations never need the waiting thread.
	/// </summary>
	static T Wait<T>( Task<T> task )
	{
		if ( !task.IsCompleted )
		{
			using ( Zone( CompilePhase.Wait ) ) ((IAsyncResult)task).AsyncWaitHandle.WaitOne();
		}

		return task.GetAwaiter().GetResult();
	}

	// Observe the aggregate failure here. Callers read individual results in stage order
	// so the reported error doesn't depend on which worker finished first.
	static ConfiguredTaskAwaitable Settled( Task[] tasks ) =>
		Task.WhenAll( tasks ).ConfigureAwait( ConfigureAwaitOptions.SuppressThrowing );

	/// <summary>
	/// A file read set safe to add to from several compile threads at once; with <paramref name="keepTexts"/>, the texts read
	/// too (what a pass's annotation macros are defined in).
	/// </summary>
	sealed class ReadFiles( string first, bool keepTexts = false, string varyingType = null )
	{
		readonly HashSet<string> files = new( StringComparer.OrdinalIgnoreCase ) { first };
		readonly Dictionary<string, SourceFile> kept = keepTexts ? new( StringComparer.OrdinalIgnoreCase ) : null;
		readonly List<string> texts = keepTexts ? [] : null;

		public void Add( string path, SourceFile file )
		{
			lock ( files )
			{
				files.Add( path );
				if ( texts is null ) return;
				kept[path] = file;
				if ( varyingType is null || file.Text.Contains( varyingType, StringComparison.Ordinal ) ) texts.Add( file.Text );
			}
		}

		/// <summary>A file as it was read; null when it wasn't, or isn't kept.</summary>
		public SourceFile Find( string path )
		{
			lock ( files ) return kept?.GetValueOrDefault( path );
		}

		/// <summary>The texts read, one after another; empty unless they're kept.</summary>
		public string Texts()
		{
			lock ( files ) return texts is null ? "" : string.Join( '\n', texts );
		}

		/// <summary>Whether one of the texts kept is as <paramref name="condition"/> says.</summary>
		public bool Any( Predicate<string> condition )
		{
			lock ( files ) return texts.Exists( condition );
		}

		public List<string> Sorted()
		{
			lock ( files ) return files.Order( StringComparer.OrdinalIgnoreCase ).ToList();
		}
	}

	/// <summary>
	/// Whether compiles read a source's offline compile (<see cref="SlangOutput"/>: <c>name.shader_c</c> beside it, or in the
	/// first search path for a source made at run time) before <see cref="CacheFolder"/>.
	/// </summary>
	public bool UseOffline { get; init; } = true;

	/// <summary>
	/// Told what's about to compile with Slang here, not read from an offline compile or the cache: a surface's or raw
	/// module's path, or a pass module's file, stage and combo values. For logging run-time compiles.
	/// </summary>
	public Action<string> Compiling { get; init; }

	/// <summary>
	/// Told of each compile here that wasn't read from an offline compile or the cache once it's done or failed: what, why
	/// (<see cref="RuntimeCompileCause"/>) and how long it took. Null: not told. For logging and counting run-time compiles.
	/// </summary>
	public Action<RuntimeCompile> Compiled { get; init; }

	/// <summary>Why a compile of <paramref name="path"/> missed its offline compiles, for <see cref="Compiled"/>.</summary>
	RuntimeCompileCause MissCause( string path, string text, string key ) =>
		SlangOutput.MissCause( Offline( path ), CompileCache.Identity( slangDirectory ), text, key );

	/// <summary><paramref name="compile"/>, told to <see cref="Compiled"/> with its wall time when it ends.</summary>
	T Reported<T>( string what, string path, RuntimeCompileCause cause, Func<T> compile )
	{
		if ( Compiled is null ) return compile();
		var clock = Stopwatch.StartNew();
		T result;
		try
		{
			result = compile();
		}
		catch ( ShaderCompileException )
		{
			Compiled( new RuntimeCompile( what, path, cause, clock.Elapsed.TotalMilliseconds, true ) );
			throw;
		}

		Compiled( new RuntimeCompile( what, path, cause, clock.Elapsed.TotalMilliseconds, false ) );
		return result;
	}

	/// <summary>
	/// Told each shader API warning once per process, as <c>path(line): warning: message</c>: a deprecated name (a shim kept
	/// for the previous level, <see cref="ShaderApi"/>) used, or an author's file including a header that isn't public (an
	/// engine-internal <c>sbox/*.slangh</c>, a legacy <c>.fxc</c> shim or HLSL header), naming the replacement; and, in a compile
	/// with the uniformity check, what it found (<see cref="ShaderApi.Uniformity"/>). Null: none are looked for.
	/// </summary>
	public Action<string> Warning { get; init; }

	static readonly HashSet<string> warned = new( StringComparer.Ordinal );

	void Warn( string message )
	{
		lock ( warned )
		{
			if ( !warned.Add( message ) ) return;
		}

		Warning( message );
	}

	/// <summary>
	/// Tell <see cref="Warning"/> what an author's module at <paramref name="path"/> and the files beside it that it includes or
	/// imports include that isn't public (<see cref="ShaderApi.IncludeWarning"/>). The engine's own shaders (under the search
	/// paths) and modules converted from a <c>.shader</c> aren't checked.
	/// </summary>
	void CheckIncludes( string path, string text )
	{
		if ( Warning is null || Engine( path ) || ShaderApi.IsConverted( text ) ) return;
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { Path.GetFullPath( path ) };
		var files = new Queue<(string Path, string Text)>();
		files.Enqueue( (path, text) );
		while ( files.TryDequeue( out var file ) )
		{
			foreach ( var (line, name, import) in ShaderApi.References( file.Text ) )
			{
				if ( ShaderApi.IncludeWarning( name, import ) is { } warning )
				{
					Warn( $"{file.Path}({line}): warning: {warning}" );
					continue;
				}

				// The author's own files beside it: checked too
				var local = Path.GetFullPath( Path.Combine( Path.GetDirectoryName( file.Path ), import ? name.Replace( '.', '/' ) + ".slang" : name ) );
				var exists = File.Exists( local );

				// A legacy header (common/shared.hlsl), which only the legacy include set has
				if ( !import && !exists && LegacyShaders.Find( legacyFolder, name ) is { } legacy && !searchPaths.Exists( p => File.Exists( Path.Combine( p, name ) ) ) )
				{
					Warn( $"{file.Path}({line}): warning: {ShaderApi.LegacyWarning( name, LegacyShaders.ForwardOf( legacy ) )}" );
					continue;
				}

				if ( Engine( local ) || !seen.Add( local ) || !exists ) continue;
				files.Enqueue( (local, File.ReadAllText( local )) );
			}
		}

		bool Engine( string file ) => engineFolders.Exists( p => Path.GetFullPath( file ).StartsWith( p.TrimEnd( '/', '\\' ) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase ) );
	}

	/// <summary>The offline compiles of the source at <paramref name="path"/> that exist.</summary>
	IReadOnlyList<SlangOutput> Offline( string path )
	{
		if ( !UseOffline ) return [];
		var beside = SlangOutput.Of( path );
		var shipped = searchPaths.Count > 0 ? SlangOutput.At( SlangOutput.PathOf( Path.Combine( searchPaths[0], Path.GetFileName( path ) ) ) ) : null;
		return beside is null ? (shipped is null ? [] : [shipped]) : shipped is null || ReferenceEquals( shipped, beside ) ? [beside] : [beside, shipped];
	}

	/// <summary>Where a compile of the module at <paramref name="path"/> found what it read, for naming it in cache entries.</summary>
	internal DependencyPaths Paths( string path ) => new( searchPaths, Path.GetDirectoryName( Path.GetFullPath( path ) ), SlangOutput.ExtractedRootOf( path ) );

	/// <summary>
	/// Insert the package's folders after engine includes and before mounted content roots.
	/// </summary>
	internal static IReadOnlyList<string> WithPackage( IReadOnlyList<string> searchPaths, IReadOnlyList<string> package )
	{
		if ( package is not { Count: > 0 } ) return searchPaths;
		var content = ContentFolders( ContentRoots ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		var at = 0;
		while ( at < searchPaths.Count && !content.Contains( Path.GetFullPath( searchPaths[at] ) ) ) at++;
		return [.. searchPaths.Take( at ), .. package, .. searchPaths.Skip( at )];
	}

	internal static IReadOnlyList<string> PackageFolders( string path ) => SlangOutput.ExtractedRootOf( path ) is { } root ? ContentFolders( [root] ).ToList() : [];

	/// <summary>Told of every cache entry made or found, while an offline compile is made (<see cref="CompileCacheAsync"/>).</summary>
	Action<string, byte[], List<(string Name, string Hash)>> saved;

	async Task<CompiledShader> Cached( string path, ShaderTier tier, Func<string, Task<CompiledShader>> compile )
	{
		path = Path.GetFullPath( path );
		var text = File.ReadAllText( path );
		CheckIncludes( path, text );
		var salt = ShaderDeclaration.CacheSalt( text );
		using ( Zone( CompilePhase.CacheLoad ) )
		{
			if ( CompileCache.Load( ReadsCache ? CacheFolder : null, Offline( path ), Paths( path ), slangDirectory, tier, path, text, salt: salt ) is { } cached )
			{
				Interlocked.Increment( ref cachedSurfaces );
				if ( saved is not null ) CompileCache.Save( null, Paths( path ), slangDirectory, path, text, cached, saved: saved, salt: salt );
				return cached;
			}
		}

		Compiling?.Invoke( path );
		var cause = Compiled is null ? default : MissCause( path, text, CompileCache.Key( slangDirectory, tier, path, text, false, salt ) );
		var clock = Stopwatch.StartNew();
		CompiledShader compiled;
		try
		{
			compiled = await compile( path ).ConfigureAwait( false );
		}
		catch ( ShaderCompileException )
		{
			Compiled?.Invoke( new RuntimeCompile( Path.GetFileName( path ), path, cause, clock.Elapsed.TotalMilliseconds, true ) );
			throw;
		}

		Compiled?.Invoke( new RuntimeCompile( Path.GetFileName( path ), path, cause, clock.Elapsed.TotalMilliseconds, false ) );
		using ( Zone( CompilePhase.CacheSave ) ) CompileCache.Save( CacheFolder, Paths( path ), slangDirectory, path, text, compiled, saved: saved, salt: salt );
		return compiled;
	}

	/// <summary>
	/// A surface's or raw module's name and material layout as its compile gives them, without its stages (no passes): from
	/// the cache's layout entry when it's there, else one Slang request on a compile thread. For loading materials while
	/// the stages compile. Faults with <see cref="ShaderCompileException"/> where the compile would.
	/// </summary>
	public Task<CompiledShader> ReflectAsync( string path, CompilePriority priority = null ) => ReflectAsync( path, null, priority );

	/// <summary>
	/// <see cref="ReflectAsync(string, CompilePriority)"/> of the module at <paramref name="path"/> as read already
	/// (<paramref name="declaration"/>; null reads it), so the layout is of that revision and the text isn't read or parsed again.
	/// </summary>
	public Task<CompiledShader> ReflectAsync( string path, ShaderDeclaration declaration, CompilePriority priority = null )
	{
		path = Path.GetFullPath( path );
		declaration ??= ShaderDeclaration.Parse( File.ReadAllText( path ) );
		var text = declaration.Text;
		var tier = declaration.Kind == ShaderModuleKind.Raw ? ShaderTier.Raw : ShaderTier.Surface;
		using ( Zone( CompilePhase.CacheLoad ) )
		{
			if ( CompileCache.Load( ReadsCache ? CacheFolder : null, Offline( path ), Paths( path ), slangDirectory, tier, path, text, layout: true, declaration: declaration ) is { } cached ) return Task.FromResult( cached );
		}

		var declared = declaration.Materials;
		try
		{
			declaration.Check( path );
		}
		catch ( ShaderCompileException e )
		{
			return Task.FromException<CompiledShader>( e );
		}

		if ( tier == ShaderTier.Raw && declared.Count > 1 )
			return Task.FromException<CompiledShader>( new ShaderCompileException( path, $"A raw module declares at most one [Material] struct; this one declares {declared.Count}" ) );

		var name = declared.Count == 1 ? declared[0].Name : Path.GetFileNameWithoutExtension( path );
		if ( declared.Count == 0 ) return Task.FromResult( new CompiledShader { Name = name, Tier = tier, Path = path, Material = MaterialLayout.Create( "", [] ), Passes = new Dictionary<string, CompiledPass>(), Dependencies = [path] } );

		return SlangWorkers.Run( () =>
		{
			var read = new ReadFiles( path );
			MaterialLayout layout;
			try
			{
				layout = Reflected( path, declaration, tier, read ).Layout;
			}
			catch ( ShaderCompileException e ) when ( e.Dependencies.Count == 0 )
			{
				// With what it read before failing, so a caller keeping the failure knows when to try again
				throw new ShaderCompileException( e.Path, e.Errors ) { Dependencies = read.Sorted() };
			}

			return new CompiledShader { Name = name, Tier = tier, Path = path, Material = layout, Passes = new Dictionary<string, CompiledPass>(), Dependencies = read.Sorted() };
		}, priority );
	}

	/// <summary>Defines vfx gives every program, which the core includes test.</summary>
	internal static Dictionary<string, string> Defines( StageKind stage ) => new()
	{
		["SHADER_MODEL"] = "60",
		["PROGRAM"] = stage switch { StageKind.Vertex => "1", StageKind.Compute => "6", StageKind.Task => "9", StageKind.Mesh => "10", _ => "2" },
		["VFX_PROGRAM_TS"] = "9",
		["VFX_PROGRAM_MS"] = "10",
		["D3D"] = "1",
		["VULKAN"] = "1",
		["DXC"] = "1",
		["SLANG"] = "1",
		[ShaderApi.Define] = ShaderApi.Level.ToString( System.Globalization.CultureInfo.InvariantCulture ),
	};

	/// <summary>
	/// What Slang compiles for each file: vfx's include rewrite for HLSL, the material rewrite for modules, whose globals'
	/// annotations (a sampler's <c>Filter</c>) are recorded as the includes' are.
	/// </summary>
	static string Rewrite( string path, string text, Dictionary<string, Annotations> annotations )
	{
		if ( path.EndsWith( ".slang", StringComparison.OrdinalIgnoreCase ) || (path.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase ) && !ShaderFormat.IsVfxSource( text )) )
			return VfxIncludes.Rewrite( ShaderDeclaration.Parse( text ).Source, annotations );
		return VfxIncludes.Rewrite( text, annotations );
	}

	/// <summary>
	/// Cache rewritten source and annotations by file path. Reuse the entry when its content hash matches.
	/// </summary>
	static SourceFile Source( string path )
	{
		var hash = PassCache.FileHash( path );
		lock ( sources )
		{
			if ( hash is not null && sources.TryGetValue( path, out var known ) && known.Hash == hash ) return known;
		}

		// On disk, or the legacy include set native embeds
		var text = LegacyShaders.Read( path ) ?? throw new FileNotFoundException( $"Could not find file '{path}'.", path );
		var annotations = new Dictionary<string, Annotations>( StringComparer.Ordinal );
		var made = new SourceFile( hash, text, Rewrite( path, text, annotations ), [.. annotations] );
		lock ( sources ) sources[path] = made;
		return made;
	}

	sealed record SourceFile( string Hash, string Text, string Rewritten, KeyValuePair<string, Annotations>[] Annotations );
	static readonly Dictionary<string, SourceFile> sources = new( StringComparer.OrdinalIgnoreCase );

	SlangRequest Request( StageKind stage, IReadOnlyList<string> extraSearchPaths, ReadFiles read, IReadOnlyDictionary<string, string> extraDefines = null, bool legacy = false, bool validateUniformity = false, IReadOnlyList<string> packageFolders = null, Func<string, string> transform = null, bool preprocess = false, ReadFiles sources = null )
	{
		Dictionary<string, Annotations> annotations = null;
		var defines = Defines( stage );
		foreach ( var (name, value) in extraDefines ?? new Dictionary<string, string>() ) defines[name] = value;
		// Package includes take precedence over other mounted content. Legacy includes are searched last.
		List<string> paths = [.. extraSearchPaths, .. WithPackage( searchPaths, packageFolders )];
		if ( legacy && legacyFolder is not null ) paths.Add( legacyFolder );
		var request = new SlangRequest( slangDirectory, paths, defines, stage == StageKind.Vertex, path =>
		{
			var file = sources?.Find( path ) ?? Source( path );
			read?.Add( path, file );
			// In load order, as the rewrite added them: a later file's global of the same name wins
			foreach ( var (name, annotation) in file.Annotations ) annotations[name] = annotation;
			// A compile's own rewrite of what it reads (a generated GPU-driven form's declarations), after the shared one
			return transform is null ? file.Rewritten : transform( file.Rewritten );
		}, validateUniformity, preprocess );
		annotations = request.Annotations;
		if ( Warning is not null )
		{
			request.Warned = ( _, diagnostics ) =>
			{
				foreach ( var line in ShaderApi.Deprecations( diagnostics ) ) Warn( line );
				// Checked, what the uniformity check found (it only warns: the compile still succeeds)
				if ( validateUniformity ) foreach ( var line in ShaderApi.Uniformity( diagnostics ) ) Warn( line );
			};
		}

		return request;
	}

	/// <summary>
	/// Compile a surface: the module at <paramref name="path"/> with one surface struct implementing
	/// <c>ISurface</c>. Throws <see cref="ShaderCompileException"/> with Slang's messages on errors.
	/// </summary>
	public CompiledShader CompileSurface( string path ) => Wait( CompileSurfaceAsync( path ) );

	/// <summary>
	/// <see cref="CompileSurface"/> on the compile threads, with its stages in parallel; <paramref name="priority"/> (null: urgent)
	/// orders it among the other compiles. Faults with <see cref="ShaderCompileException"/> on errors.
	/// </summary>
	public Task<CompiledShader> CompileSurfaceAsync( string path, CompilePriority priority = null ) => Cached( path, ShaderTier.Surface, p => CompileSurfaceNow( p, priority ) );

	async Task<CompiledShader> CompileSurfaceNow( string path, CompilePriority priority )
	{
		Interlocked.Increment( ref surfaces );
		var clock = Stopwatch.StartNew();
		var declaration = ShaderDeclaration.Parse( File.ReadAllText( path ) );
		declaration.Check( path );
		var material = declaration.Material;
		if ( material is not { IsSurface: true } ) throw new ShaderCompileException( path, $"{path}(1): error: Expected one struct implementing ISurface in this module" );

		// Rewrite the source on this thread before queuing reflection.
		_ = declaration.Source;
		var directory = Path.GetDirectoryName( path );
		var module = Path.GetFileNameWithoutExtension( path );

		// A surface can declare its mesh semantics in a shared include. Only keep headers naming its varyings.
		var type = material.VaryingsType;
		var read = new ReadFiles( path, keepTexts: type is not null && type != "NoVaryings", varyingType: type );
		var (layout, hooks, varyingFields) = await SlangWorkers.Run( () => Reflected( path, declaration, ShaderTier.Surface, read ), priority ).ConfigureAwait( false );
		CheckHooks( path, material, hooks );

		var defines = material.LightingDefines.ToList();
		// A vertex layout that streams SecondaryUv, with or without a condition: the vertex stage hands on the mesh's second uv
		// set (Uv2). The vertex input always declares it, and a mesh without one reads zero
		if ( layout.Attributes.Any( a => a.Name == "Vertex" && a[0]?.Split( ',', StringSplitOptions.TrimEntries ).Any( s => s == "SecondaryUv" || s.StartsWith( "SecondaryUv if ", StringComparison.Ordinal ) ) == true ) ) defines.Add( ("SURFACE_SECONDARY_UV", "1") );
		var stage = hooks.HasFlag( SurfaceHooks.VertexStage );
		var shape = new SurfaceShape( module, material.Name )
		{
			Hooks = hooks,
			UsesLightingRecord = read.Sorted().Any( file => Path.GetFileName( file ) is "baked_lighting.slangh" or "light_probe_volume.slangh" ),
			OpacityField = layout.Fields.FirstOrDefault( f => f.Opacity )?.Access,
			Defines = defines,
			Features = layout.Features,
			VaryingFields = varyingFields,
			MeshVaryings = stage ? [] : MaterialSource.MeshVaryings( declaration.Text + "\n" + read.Texts(), type ),
			ClipDistances = material.ClipDistances,
		};
		var instance = InstanceFile( shape );
		var instancePath = Path.Combine( directory, $"{module}.instance.slang" );

		// Every stage at once, each a request on its own compile thread; the GPU-driven vertex stages once the CPU-driven ones
		// they're generated from are done. All are waited for before anything is thrown, the first failure in this order
		Task<CompiledStage> Entry( string text, string name, StageKind kind, IReadOnlyDictionary<string, string> extra = null ) =>
			SlangWorkers.Run( () => HookChecked( path, material.Name, () => CompileEntry( instancePath, text, name, kind, directory, read, extra ) ), priority );
		var vertexJob = Entry( instance, "MainVs", StageKind.Vertex );
		var vertexLightmappedJob = stage ? vertexJob : Entry( instance, "MainVs", StageKind.Vertex, Lightmapped );
		var forwardJob = Entry( instance, "ForwardPs", StageKind.Pixel );
		var forwardAlphaTestJob = Entry( instance, "ForwardAlphaTestPs", StageKind.Pixel, AlphaTested );
		var depthAlphaTestJob = Entry( instance, "DepthAlphaTestPs", StageKind.Pixel, AlphaTestedDepth );
		var shadow = hooks.HasFlag( SurfaceHooks.ShadowOpacity );
		var depthTranslucentJob = shadow ? Entry( instance, "DepthTranslucentPs", StageKind.Pixel, DitheredDepth ) : null;
		var translucent = layout.States().CanDrawTranslucent;
		var forwardTranslucentJob = translucent ? Entry( instance, "ForwardTranslucentPs", StageKind.Pixel, Translucent ) : null;
		var depthVertexJob = Entry( instance, "DepthVs", StageKind.Vertex );
		// A Vertex hook moves vertices when opaque depth with it differs from opaque depth without it
		var vertexHook = hooks.HasFlag( SurfaceHooks.Vertex );
		var depthVertexPlainJob = vertexHook ? Entry( instance, "DepthVs", StageKind.Vertex, DepthPlain ) : null;
		var vertexSkinnedJob = stage ? null : Entry( instance, "MainVs", StageKind.Vertex, VertexAnimation );
		var depthVertexSkinnedJob = stage ? null : Entry( instance, "DepthVs", StageKind.Vertex, VertexAnimation );
		var gpuForwardJob = Entry( instance, "ForwardPsGpuDriven", StageKind.Pixel, GpuDriven );
		var gpuForwardAlphaTestJob = Entry( instance, "ForwardAlphaTestPsGpuDriven", StageKind.Pixel, With( GpuDriven, AlphaTested ) );
		var gpuDepthAlphaTestJob = Entry( instance, "DepthAlphaTestPsGpuDriven", StageKind.Pixel, With( GpuDriven, AlphaTestedDepth ) );
		var gpuForwardTranslucentJob = !translucent ? null : Entry( instance, "ForwardTranslucentPsGpuDriven", StageKind.Pixel, With( GpuDriven, Translucent ) );
		Task<CompiledStage> GpuVertex( Task<CompiledStage> cpuDriven, IReadOnlyDictionary<string, string> extra ) => cpuDriven.ContinueWith( done =>
			done.IsCompletedSuccessfully ? Entry( instance + GpuDrivenVertex( shape, done.Result.Inputs, path ), "MainVsGpuDriven", StageKind.Vertex, extra ) : done, TaskScheduler.Default ).Unwrap();
		var gpuVertexJob = GpuVertex( vertexJob, GpuDriven );
		var gpuVertexLightmappedJob = stage ? null : GpuVertex( vertexLightmappedJob, With( GpuDriven, Lightmapped ) );
		var gpuVertexSkinnedJob = stage ? null : GpuVertex( vertexSkinnedJob, With( GpuDriven, VertexAnimation ) );
		Task<CompiledStage>[] jobs = [vertexJob, vertexLightmappedJob, forwardJob, forwardAlphaTestJob, depthAlphaTestJob, depthTranslucentJob, forwardTranslucentJob, depthVertexJob, depthVertexPlainJob, vertexSkinnedJob, depthVertexSkinnedJob,
			gpuForwardJob, gpuForwardAlphaTestJob, gpuDepthAlphaTestJob, gpuForwardTranslucentJob, gpuVertexJob, gpuVertexLightmappedJob, gpuVertexSkinnedJob];
		await Settled( [.. jobs.Where( j => j is not null ).Distinct()] );

		var vertex = vertexJob.GetAwaiter().GetResult();
		var vertexLightmapped = vertexLightmappedJob.GetAwaiter().GetResult();
		var forward = forwardJob.GetAwaiter().GetResult();
		var forwardAlphaTest = forwardAlphaTestJob.GetAwaiter().GetResult();
		var depthAlphaTest = depthAlphaTestJob.GetAwaiter().GetResult();
		var depthTranslucent = depthTranslucentJob?.GetAwaiter().GetResult();
		var forwardTranslucent = forwardTranslucentJob?.GetAwaiter().GetResult();
		var depthVertex = depthVertexJob.GetAwaiter().GetResult();
		var depthVertexPlain = depthVertexPlainJob?.GetAwaiter().GetResult();
		var vertexSkinned = vertexSkinnedJob?.GetAwaiter().GetResult();
		var depthVertexSkinned = depthVertexSkinnedJob?.GetAwaiter().GetResult();
		if ( hooks.HasFlag( SurfaceHooks.Displace ) || (depthVertexPlain is not null && !Spirv.SameShape( depthVertexPlain.Spirv, depthVertex.Spirv )) ) hooks |= SurfaceHooks.Displaces;

		// Each pass twice: as compiled, and with the vertex stage that passes on the mesh's lightmap uv
		var passes = new Dictionary<string, CompiledPass>();
		string gpuDrivenError = null;
		foreach ( var (v, suffix) in new[] { (vertex, ""), (vertexLightmapped, ShaderPasses.Lightmapped) } )
		{
			foreach ( var (name, pixel) in new[] { (ShaderPasses.Forward, forward), (ShaderPasses.Forward + "AlphaTest", forwardAlphaTest), (ShaderPasses.Forward + "Translucent", forwardTranslucent), (ShaderPasses.Depth, null), (ShaderPasses.DepthAlphaTest, depthAlphaTest) }.Where( p => p.Item2 is not null || p.Item1 == ShaderPasses.Depth ) )
				passes[name + suffix] = new() { Name = name + suffix, Vertex = name == ShaderPasses.Depth ? depthVertex : v, Pixel = pixel };

			// A surface with a ShadowOpacity hook: its dithered depth, drawn the CPU-driven way
			if ( depthTranslucent is not null ) passes[DepthTranslucentPass + suffix] = new() { Name = DepthTranslucentPass + suffix, Vertex = v, Pixel = depthTranslucent };
		}

		// And with the vertex stage of skinned draws from the vertex cache, which reads the skinned vertices by vertex id. A
		// surface that builds its vertices has none: its vertices are what it places
		foreach ( var (name, pixel) in stage ? [] : new[] { (ShaderPasses.Forward, forward), (ShaderPasses.Forward + "AlphaTest", forwardAlphaTest), (ShaderPasses.Forward + "Translucent", forwardTranslucent), (ShaderPasses.Depth, null), (ShaderPasses.DepthAlphaTest, depthAlphaTest) }.Where( p => p.Item2 is not null || p.Item1 == ShaderPasses.Depth ) )
			passes[name + ShaderPasses.Skinned] = new() { Name = name + ShaderPasses.Skinned, Vertex = name == ShaderPasses.Depth ? depthVertexSkinned : vertexSkinned, Pixel = pixel };
		if ( depthTranslucent is not null && !stage ) passes[DepthTranslucentPass + ShaderPasses.Skinned] = new() { Name = DepthTranslucentPass + ShaderPasses.Skinned, Vertex = vertexSkinned, Pixel = depthTranslucent };

		// The same passes GPU-driven, each with a vertex entry generated from what the CPU-driven one reads; a surface whose
		// GPU-driven compile fails draws the CPU-driven way. One that builds its vertices has the plain ones alone
		try
		{
			var gpuVertex = gpuVertexJob.GetAwaiter().GetResult();
			var gpuVertexLightmapped = gpuVertexLightmappedJob?.GetAwaiter().GetResult();
			var gpuVertexSkinned = gpuVertexSkinnedJob?.GetAwaiter().GetResult();
			var gpuForward = gpuForwardJob.GetAwaiter().GetResult();
			var gpuForwardAlphaTest = gpuForwardAlphaTestJob.GetAwaiter().GetResult();
			var gpuDepthAlphaTest = gpuDepthAlphaTestJob.GetAwaiter().GetResult();
			var gpuForwardTranslucent = gpuForwardTranslucentJob?.GetAwaiter().GetResult();
			// Skinned draws from the vertex cache too: the vertex stage generated from the skinned one, which pulls the vertex
			// ids its CPU-driven draw binds (GpuDrivenTables.VertexCacheGeometry)
			foreach ( var (v, suffix) in new[] { (gpuVertex, ShaderPasses.GpuDriven), (gpuVertexLightmapped, ShaderPasses.GpuDriven + ShaderPasses.Lightmapped), (gpuVertexSkinned, ShaderPasses.GpuDriven + ShaderPasses.Skinned) }.Where( p => p.Item1 is not null ) )
			{
				foreach ( var (name, pixel) in new[] { (ShaderPasses.Forward, gpuForward), (ShaderPasses.Forward + "AlphaTest", gpuForwardAlphaTest), (ShaderPasses.Forward + "Translucent", gpuForwardTranslucent), (ShaderPasses.Depth, null), (ShaderPasses.DepthAlphaTest, gpuDepthAlphaTest) }.Where( p => p.Item2 is not null || p.Item1 == ShaderPasses.Depth ) )
					passes[name + suffix] = new() { Name = name + suffix, Vertex = v, Pixel = pixel };
			}
		}
		catch ( ShaderCompileException e )
		{
			gpuDrivenError = e.Errors;
		}

		return new CompiledShader
		{
			Name = material.Name,
			Tier = ShaderTier.Surface,
			Path = path,
			Material = layout,
			Passes = passes,
			GpuDrivenError = gpuDrivenError,
			Generated = instance,
			Hooks = hooks,
			Milliseconds = clock.Elapsed.TotalMilliseconds,
			Dependencies = read.Sorted(),
		};
	}

	/// <summary>
	/// Throws when a surface's hooks can't go together: two owners of the same stage, or a hook the chosen shading route
	/// doesn't call. Tells <see cref="Warning"/> of a method named nearly like a hook.
	/// </summary>
	void CheckHooks( string path, MaterialDeclaration material, SurfaceHooks hooks )
	{
		string Error( string message ) => $"{path}({material.Line}): error: {material.Name}: {message}";
		if ( hooks.HasFlag( SurfaceHooks.Shade ) && hooks.HasFlag( SurfaceHooks.ShadeLayers ) ) throw new ShaderCompileException( path, Error( "Shade and ShadeLayers both shade forward; declare one" ) );
		if ( hooks.HasFlag( SurfaceHooks.Light ) && hooks.HasFlag( SurfaceHooks.SunLight ) ) throw new ShaderCompileException( path, Error( "Light (every light) and SunLight (the sun alone) would both light the sun; declare one" ) );
		if ( (hooks & (SurfaceHooks.Shade | SurfaceHooks.ShadeLayers)) != 0 && (hooks & (SurfaceHooks.Light | SurfaceHooks.SunLight | SurfaceHooks.Composite)) != 0 )
			throw new ShaderCompileException( path, Error( $"{(hooks.HasFlag( SurfaceHooks.Shade ) ? "Shade" : "ShadeLayers")} lights the surface itself, so the engine's Light, SunLight and Composite hooks aren't called; fold them into it" ) );
		if ( hooks.HasFlag( SurfaceHooks.VertexStage ) && (hooks & (SurfaceHooks.Displace | SurfaceHooks.Vertex)) != 0 )
			throw new ShaderCompileException( path, Error( "BuildVertex owns the whole vertex stage; Displace and Vertex work on the engine's, so declare BuildVertex alone" ) );
		if ( hooks.HasFlag( SurfaceHooks.VertexStage ) && hooks.HasFlag( SurfaceHooks.ShadowOpacity ) )
			throw new ShaderCompileException( path, Error( "a surface that builds its vertices can't have a ShadowOpacity depth pass yet" ) );
		if ( hooks.HasFlag( SurfaceHooks.VertexStage ) && !material.NamesVertexInput )
			throw new ShaderCompileException( path, Error( "BuildVertex reads the surface's own vertex input: name it with typealias VertexInput = YourStruct;" ) );
		if ( material.NamesVertexInput && !hooks.HasFlag( SurfaceHooks.VertexStage ) )
			throw new ShaderCompileException( path, Error( "typealias VertexInput is BuildVertex's input, and there's no BuildVertex( VertexInput v, VertexStageInput s, out Varyings values )" ) );

		if ( Warning is null ) return;
		foreach ( var method in material.Methods.Distinct() )
		{
			if ( SurfaceSyntax.HookNames.Contains( method ) || method == "Evaluate" ) continue;
			var near = SurfaceSyntax.HookNames.Append( "Evaluate" ).FirstOrDefault( h => SurfaceSyntax.Distance( method.ToLowerInvariant(), h.ToLowerInvariant() ) <= h.Length / 5 );
			if ( near is not null ) Warn( $"{path}({material.Line}): warning: {material.Name}.{method} isn't a hook and isn't called; did you mean {near}?" );
		}
	}

	/// <summary>
	/// <paramref name="compile"/>, with a stage compile failing on a hook's signature (the instance file's conformance of the
	/// surface to the hook) explained: which hook, and the signature it takes.
	/// </summary>
	static T HookChecked<T>( string path, string type, Func<T> compile )
	{
		try
		{
			return compile();
		}
		catch ( ShaderCompileException e ) when ( HookInterface().Match( e.Errors ) is { Success: true } m && HookSignatures.TryGetValue( m.Groups["hook"].Value, out var signature ) )
		{
			throw new ShaderCompileException( e.Path, $"{type}.{m.Groups["hook"].Value} doesn't match the hook's signature: {signature}\n{e.Errors}" ) { Dependencies = e.Dependencies };
		}
	}

	[GeneratedRegex( @"SurfaceHook(?<hook>Displace|BuildVertex|Vertex|SunLight|Light|Composite|ShadowOpacity|ShadeLayers|Shade)" )]
	private static partial Regex HookInterface();

	/// <summary>Each hook's signature, as a surface declares it.</summary>
	static readonly Dictionary<string, string> HookSignatures = new( StringComparer.Ordinal )
	{
		["Displace"] = "float3 Displace( VertexSurfaceInput v )",
		["Vertex"] = "void Vertex( inout WorldVertexInput v, inout Varyings values )",
		["BuildVertex"] = "SurfaceVertex BuildVertex( VertexInput v, VertexStageInput s, out Varyings values )",
		["Light"] = "float3 Light( SurfaceOutput o, SurfaceInput<Varyings> i, LightSample light )",
		["SunLight"] = "float3 SunLight( SurfaceOutput o, SurfaceInput<Varyings> i, LightSample sun )",
		["Composite"] = "float4 Composite( float4 shaded, SurfaceOutput o, SurfaceInput<Varyings> i )",
		["ShadowOpacity"] = "float ShadowOpacity( SurfaceInput<Varyings> i )",
		["ShadeLayers"] = "float3 ShadeLayers<L : ILayerLighting>( SurfaceInput<Varyings> i, L lighting, inout SurfaceOutput o )",
		["Shade"] = "float4 Shade<L : ISurfaceLighting>( SurfaceInput<Varyings> i, L lighting, inout SurfaceOutput o )",
	};

	/// <summary>
	/// Compile a raw module: its author owns the entry points. <c>MainVs</c> and <c>MainPs</c> make the forward pass,
	/// <c>MainVs</c> alone the depth pass, and <c>DepthPs</c>, when there is one, the alpha-tested depth pass. Its
	/// parameters are a <c>[Material]</c> struct read with <c>LoadMaterial&lt;T&gt;()</c>, as surfaces' are.
	/// </summary>
	public CompiledShader CompileRaw( string path ) => Wait( CompileRawAsync( path ) );

	/// <summary><see cref="CompileRaw"/> on the compile threads, as <see cref="CompileSurfaceAsync"/>.</summary>
	public Task<CompiledShader> CompileRawAsync( string path, CompilePriority priority = null ) => Cached( path, ShaderTier.Raw, p => CompileRawNow( p, priority ) );

	async Task<CompiledShader> CompileRawNow( string path, CompilePriority priority )
	{
		Interlocked.Increment( ref surfaces );
		var clock = Stopwatch.StartNew();
		var declaration = ShaderDeclaration.Parse( File.ReadAllText( path ) );
		declaration.Check( path );
		var declared = declaration.Materials;
		if ( declared.Count > 1 ) throw new ShaderCompileException( path, $"A raw module declares at most one [Material] struct; this one declares {declared.Count}" );

		var source = declaration.Source;
		bool Has( string name, string stage ) => declaration.Entries.Contains( (stage, name) );
		if ( !Has( "MainVs", "vertex" ) || !Has( "MainPs", "pixel" ) ) throw new ShaderCompileException( path, "A raw module has [shader(\"vertex\")] MainVs and [shader(\"pixel\")] MainPs" );

		var directory = Path.GetDirectoryName( path );
		{
			var read = new ReadFiles( path );
			var layoutJob = declared.Count == 1 ? SlangWorkers.Run( () => Reflected( path, declaration, ShaderTier.Raw, read ).Layout, priority ) : Task.FromResult( MaterialLayout.Create( "", [] ) );
			var vertexJob = SlangWorkers.Run( () => CompileEntry( path, source, "MainVs", StageKind.Vertex, directory, read ), priority );
			var forwardJob = SlangWorkers.Run( () => CompileEntry( path, source, "MainPs", StageKind.Pixel, directory, read ), priority );
			var depthJob = Has( "DepthPs", "pixel" ) ? SlangWorkers.Run( () => CompileEntry( path, source, "DepthPs", StageKind.Pixel, directory, read ), priority ) : null;
			await Settled( depthJob is null ? [layoutJob, vertexJob, forwardJob] : [layoutJob, vertexJob, forwardJob, depthJob] );

			var layout = layoutJob.GetAwaiter().GetResult();
			var vertex = vertexJob.GetAwaiter().GetResult();
			var forward = forwardJob.GetAwaiter().GetResult();
			var passes = new Dictionary<string, CompiledPass>
			{
				[ShaderPasses.Forward] = new() { Name = ShaderPasses.Forward, Vertex = vertex, Pixel = forward },
				[ShaderPasses.Depth] = new() { Name = ShaderPasses.Depth, Vertex = vertex },
			};

			if ( depthJob is not null )
				passes[ShaderPasses.DepthAlphaTest] = new() { Name = ShaderPasses.DepthAlphaTest, Vertex = vertex, Pixel = depthJob.GetAwaiter().GetResult() };

			return new CompiledShader
			{
				Name = declared.Count == 1 ? declared[0].Name : Path.GetFileNameWithoutExtension( path ),
				Tier = ShaderTier.Raw,
				Path = path,
				Material = layout,
				Passes = passes,
				Milliseconds = clock.Elapsed.TotalMilliseconds,
				Dependencies = read.Sorted(),
			};
		}
	}

	[GeneratedRegex( @"^[A-Za-z_][A-Za-z0-9_]*$" )]
	private static partial Regex ModuleName();

	/// <summary>
	/// <see cref="ReflectMaterial"/> as a compile's first step, its layout entry written at once (<see cref="ReflectAsync(string, CompilePriority)"/>),
	/// so a material that loads while the stages compile has its layout without a request of its own.
	/// </summary>
	(MaterialLayout Layout, SurfaceHooks Hooks, List<string> VaryingFields) Reflected( string path, ShaderDeclaration declaration, ShaderTier tier, ReadFiles read )
	{
		var reflected = ReflectMaterial( path, declaration, Path.GetDirectoryName( path ), read );
		if ( CacheFolder is null ) return reflected;

		var type = declaration.Material.Name;
		var shader = new CompiledShader { Name = type, Tier = tier, Path = path, Material = reflected.Layout, Passes = new Dictionary<string, CompiledPass>(), Dependencies = read.Sorted() };
		using ( Zone( CompilePhase.CacheSave ) ) CompileCache.Save( CacheFolder, Paths( path ), slangDirectory, path, declaration.Text, shader, layout: true, salt: ShaderDeclaration.CacheSalt( declaration ) );
		return reflected;
	}

	/// <summary>
	/// The struct of a surface's <paramref name="declaration"/>, reflected without caching, waited for: what its material
	/// inputs are generated from (<see cref="SurfaceDeclarations"/>). Null when it declares no single struct.
	/// </summary>
	internal MaterialLayout ReflectLayout( string path, ShaderDeclaration declaration )
	{
		if ( declaration.Material is null ) return null;
		declaration.Check( path );
		var read = new ReadFiles( path );
		return SlangWorkers.Run( () => ReflectMaterial( path, declaration, Path.GetDirectoryName( path ), read ).Layout, null ).GetAwaiter().GetResult();
	}

	/// <summary>
	/// Phase 1: the module alone, to reflect its struct's fields, the hooks its type declares, and its Varyings' float
	/// fields (for their derivatives).
	/// </summary>
	(MaterialLayout Layout, SurfaceHooks Hooks, List<string> VaryingFields) ReflectMaterial( string path, ShaderDeclaration declaration, string directory, ReadFiles read )
	{
		using var zone = Zone( CompilePhase.Reflect );
		using var request = Request( StageKind.Pixel, [directory], read, legacy: Legacy( path ), validateUniformity: Validates( path ), packageFolders: PackageFolders( path ) );
		request.AddSource( path, declaration.Source );
		request.SkipCodegen();
		request.Compile( path );
		var material = declaration.Material;
		var layout = MaterialReflection.Read( request, material, path );
		if ( !material.IsSurface ) return (layout, SurfaceHooks.None, null);
		var hooks = MaterialReflection.Hooks( request, material.Name, path );
		List<string> varyings = null;
		if ( material.VaryingsType is { } type )
		{
			hooks |= SurfaceHooks.Varyings;
			varyings = MaterialReflection.FloatFields( request, type, path );
		}

		return (layout, hooks, varyings);
	}

	/// <summary>Enables alpha-to-coverage in Shade.</summary>
	static readonly Dictionary<string, string> AlphaTested = new() { ["S_ALPHA_TEST"] = "1" };

	/// <summary>Preserves opacity in alpha and disables screen-space occlusion for translucent forward draws.</summary>
	static readonly Dictionary<string, string> Translucent = new() { ["S_TRANSLUCENT"] = "1" };

	/// <summary>
	/// Pass the mesh's lightmap UV (TEXCOORD3) to the shared pixel stage, which samples the lightmap when present.
	/// </summary>
	static readonly Dictionary<string, string> Lightmapped = new() { ["D_BAKED_LIGHTING_FROM_LIGHTMAP"] = "1" };

	/// <summary>
	/// Fetch skinned positions and tangent frames from the vertex cache using the draw's vertex IDs (TEXCOORD14 and TEXCOORD15).
	/// </summary>
	static readonly Dictionary<string, string> VertexAnimation = new() { ["D_CS_VERTEX_ANIMATION"] = "1" };

	/// <summary>GPU-driven passes (<c>sbox/surface_passes.slangh</c>, docs/reference/borealis-gpu-driven.md).</summary>
	static readonly Dictionary<string, string> GpuDriven = new() { ["SURFACE_GPU_DRIVEN"] = "1" };

	static Dictionary<string, string> With( Dictionary<string, string> a, Dictionary<string, string> b )
	{
		var both = new Dictionary<string, string>( a );
		foreach ( var (name, value) in b ) both[name] = value;
		return both;
	}

	/// <summary>The alpha-tested depth pass also in Depth mode: Shade returns the coverage before lighting.</summary>
	static readonly Dictionary<string, string> AlphaTestedDepth = new() { ["S_ALPHA_TEST"] = "1", ["S_MODE_DEPTH"] = "1" };

	/// <summary>Opaque depth's vertex stage without the surface's vertex hooks: what tells whether its Vertex hook moves vertices.</summary>
	static readonly Dictionary<string, string> DepthPlain = new() { ["SURFACE_DEPTH_PLAIN"] = "1" };

	/// <summary>The dithered depth pass of a surface with a ShadowOpacity hook, in Depth mode.</summary>
	static readonly Dictionary<string, string> DitheredDepth = new() { ["S_MODE_DEPTH"] = "1" };

	/// <summary>
	/// The pass of a surface with a shadow of its own (a <c>ShadowOpacity</c> hook): depth dithered by it, for
	/// draws with no colour of a surface that otherwise has no depth passes (translucent, or writing no depth).
	/// </summary>
	const string DepthTranslucentPass = ShaderPasses.Depth + "Translucent";

	static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Time, string Text)> includeTexts = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// An include's path and text as a raw module's compile finds it (beside the file including it, beside the module, then
	/// the search paths), kept while the file is unchanged, for <see cref="EntryStages"/> to read what the module's includes name.
	/// </summary>
	(string Path, string Text)? IncludeText( string from, string name, string directory )
	{
		var here = string.IsNullOrEmpty( from ) ? directory : Path.GetDirectoryName( from );
		foreach ( var folder in new[] { here, directory }.Concat( searchPaths ) )
		{
			if ( folder is null ) continue;
			var full = Path.GetFullPath( Path.Combine( folder, name ) );
			if ( !File.Exists( full ) ) continue;
			var time = File.GetLastWriteTimeUtc( full );
			if ( !includeTexts.TryGetValue( full, out var known ) || known.Time != time ) includeTexts[full] = known = (time, File.ReadAllText( full ));
			return (full, known.Text);
		}

		return null;
	}

	CompiledStage CompileEntry( string path, string source, string entry, StageKind stage, string directory, ReadFiles read, IReadOnlyDictionary<string, string> defines = null )
	{
		using var zone = Zone( CompilePhase.Stage );
		Interlocked.Increment( ref stages );
		using var request = Request( stage, [directory], read, defines, Legacy( path ), Validates( path ), PackageFolders( path ) );
		// The other stages' entries left out, and in a module with no PROGRAM conditionals what this stage doesn't use (EntryStages)
		request.AddSource( path, EntryStages.For( source, stage, ( from, name ) => IncludeText( from, name, directory ), path ) );
		request.AddEntryPoint( entry, stage );
		request.Compile( path );

		var spirv = request.Code() ?? throw new ShaderCompileException( path, $"{entry}: Slang returned no code. {request.Diagnostics}" );

		// The pixel stage's own resources go in set 1, as vfx puts them, so the two stages' bindings never collide
		if ( stage == StageKind.Pixel ) spirv = Spirv.MoveSet( spirv, 0, 1 );

		using ( Zone( CompilePhase.Describe ) ) return StageReflection.Describe( path, stage, entry, spirv, request.ReflectionJson(), request.Annotations );
	}

	/// <summary>
	/// The hooks of a cached surface whose cache entry has no hook metadata, from its instance file's defines.
	/// </summary>
	internal static SurfaceHooks InstanceHooks( string instance )
	{
		if ( instance is null ) return SurfaceHooks.None;
		var hooks = SurfaceHooks.None;
		foreach ( Match m in InstanceDefine().Matches( instance ) )
		{
			hooks |= m.Groups["hook"].Value switch
			{
				"VARYINGS" => SurfaceHooks.Varyings,
				"DISPLACE" => SurfaceHooks.Displace | SurfaceHooks.Displaces,
				"VERTEX_HOOK" => SurfaceHooks.Vertex | SurfaceHooks.Displaces,
				"BUILD_VERTEX" => SurfaceHooks.VertexStage,
				"LIGHT_HOOK" => SurfaceHooks.Light,
				"SUN_LIGHT" => SurfaceHooks.SunLight,
				"COMPOSITE" => SurfaceHooks.Composite,
				"SHADOW_OPACITY" => SurfaceHooks.ShadowOpacity,
				"SHADE_LAYERS" => SurfaceHooks.ShadeLayers,
				"SHADE" => SurfaceHooks.Shade,
				_ => SurfaceHooks.None,
			};
		}

		return hooks;
	}

	[GeneratedRegex( @"^#define SURFACE_(?<hook>[A-Z_]+) 1\r?$", RegexOptions.Multiline )]
	private static partial Regex InstanceDefine();

	/// <summary>The define each hook sets in the instance file, for sbox/surface_passes.slangh.</summary>
	static readonly (SurfaceHooks Hook, string Define, string Conformance)[] HookDefines =
	[
		(SurfaceHooks.Varyings, "SURFACE_VARYINGS", null),
		(SurfaceHooks.Displace, "SURFACE_DISPLACE", "SurfaceHookDisplace"),
		(SurfaceHooks.Vertex, "SURFACE_VERTEX_HOOK", "SurfaceHookVertex"),
		(SurfaceHooks.VertexStage, "SURFACE_BUILD_VERTEX", "SurfaceHookBuildVertex"),
		(SurfaceHooks.Light, "SURFACE_LIGHT_HOOK", "SurfaceHookLight"),
		(SurfaceHooks.SunLight, "SURFACE_SUN_LIGHT", "SurfaceHookSunLight"),
		(SurfaceHooks.Composite, "SURFACE_COMPOSITE", "SurfaceHookComposite"),
		(SurfaceHooks.ShadowOpacity, "SURFACE_SHADOW_OPACITY", "SurfaceHookShadowOpacity"),
		(SurfaceHooks.ShadeLayers, "SURFACE_SHADE_LAYERS", "SurfaceHookShadeLayers"),
		(SurfaceHooks.Shade, "SURFACE_SHADE", "SurfaceHookShade"),
	];

	/// <summary>
	/// Generate pass entry points for a surface and its hooks. Pixel stages load the material record by offset and use
	/// specialization constants for features when the pipeline specializes the material.
	/// </summary>
	internal static string InstanceFile( SurfaceShape shape )
	{
		var type = shape.Type;
		var stage = shape.Hooks.HasFlag( SurfaceHooks.VertexStage );
		var mesh = shape.MeshVaryings is { Count: > 0 };
		var specialize = shape.Features is { Count: > 0 } ? " SurfaceSpecialize( m );" : "";
		var opacity = shape.OpacityField is null ? "0" : $"m.{shape.OpacityField}.Slot";
		const string output = "SurfaceVertexOutput";
		string Shade( bool alphaTest ) => $"{type} m = SurfaceRecord<{type}>( PixelMaterialOffset( i.MaterialOffset ) );{specialize} return SurfaceForward( i, m, {opacity}, {(alphaTest ? "true" : "false")} );";
		string Shaded( string entry, bool alphaTest, string body = null ) => $"float4 Shaded{entry}( {output} i ) {{ {body ?? Shade( alphaTest )} }}\n";

		// Shade each distinct material or draw in the wave. Helper lanes take their quad's turn to preserve derivatives.
		// A wave-uniform exit would keep interpolants live across the loop and increase register pressure.
		static string ForEachInWave( string key, string body ) =>
			$"[loop] for ( uint n = 0; n < 64; n++ ) {{ uint first = WaveReadLaneFirst( {key} ); uint turn = first == {key} ? 1u : 0u; " +
			$"turn |= QuadReadAcrossX( turn ) | QuadReadAcrossY( turn ) | QuadReadAcrossDiagonal( turn ); if ( turn != 0 ) {{ {body} break; }} }}";

		// Every pixel entry takes the facing, so a two-sided material's back faces shade with the normal turned to the viewer.
		// The opaque forward entries also write the normal and roughness at target 1 (ForwardOutput, sbox/forward_normals.slangh),
		// which pipelines with the opaque pass's normals target switch on (kForwardNormalsOutput)
		static string Returns( bool normals ) => normals ? "ForwardOutput" : "float4";
		static string Target( bool normals ) => normals ? "" : " : SV_Target0";
		static string Result( bool normals ) => normals ? "SurfaceForwardOut( color )" : "color";
		string Pixel( string entry, bool alphaTest, bool normals = false, string body = null ) => Shaded( entry, alphaTest, body ) +
			$"[shader( \"pixel\" )] {Returns( normals )} {entry}( {output} i, bool front : SV_IsFrontFace ){Target( normals )} {{ s_SurfaceFrontFace = front; float4 color = 0; {ForEachInWave( "i.MaterialOffset", $"{output} w = i; w.MaterialOffset = first; color = Shaded{entry}( w );" )} return {Result( normals )}; }}\n";

		// GPU-driven: the draw's lighting record first; the alpha-tested depth pass also writes the visibility id (the vertex
		// bit + 1, and the instance record) at target 1, which the visibility pass's prepass reads and other passes have no
		// target for. A draw has one material record, so the draw is the value the wave goes through. Alpha-tested entries
		// then apply the instance's fade (SurfaceGpuDrivenFade), after the wave's quad operations: its alpha, dropping a pixel
		// it doesn't keep
		string GpuDrivenShade( string entry, string result ) =>
			ForEachInWave( "v.Draw", $"SurfaceFetchLighting( first ); {output} i = v.o; i.MaterialOffset = WaveReadLaneFirst( i.MaterialOffset ); {result} = Shaded{entry}( i );" );
		static string FadeClip( bool alphaTest, string result ) => alphaTest ? $" if ( !SurfaceGpuDrivenFade( v.Fade, v.o.Pixel.vPositionSs, {result}.a ) ) discard;" : "";
		string GpuDrivenPixel( string entry, bool alphaTest, bool ids, bool normals = false ) => Shaded( entry, alphaTest ) + (ids
			? $"[shader( \"pixel\" )] SurfaceIdsOutput {entry}( SurfaceGpuDrivenVertexOutput v, bool front : SV_IsFrontFace ) {{ s_SurfaceFrontFace = front; SurfaceIdsOutput o; o.Color = 0; {GpuDrivenShade( entry, "o.Color" )}{FadeClip( alphaTest, "o.Color" )} o.Id = uint2( v.Ids.x + 1, v.Ids.y ); return o; }}\n"
			: $"[shader( \"pixel\" )] {Returns( normals )} {entry}( SurfaceGpuDrivenVertexOutput v, bool front : SV_IsFrontFace ){Target( normals )} {{ s_SurfaceFrontFace = front; float4 color = 0; {GpuDrivenShade( entry, "color" )}{FadeClip( alphaTest, "color" )} return {Result( normals )}; }}\n");

		var text = new StringBuilder();
		text.Append( "// Generated by Borealis.Slang for the surface struct " ).Append( type ).Append( " in " ).Append( shape.Module ).Append( ".slang.\n" );
		if ( shape.OpacityField is not null ) text.Append( "#define SURFACE_OPACITY_TEXTURE 1\n" );
		foreach ( var (hook, define, _) in HookDefines )
		{
			if ( shape.Hooks.HasFlag( hook ) ) text.Append( "#define " ).Append( define ).Append( " 1\n" );
		}

		if ( shape.ClipDistances > 0 ) text.Append( "#define SURFACE_CLIP_DISTANCES " ).Append( shape.ClipDistances ).Append( '\n' );
		foreach ( var (name, value) in shape.Defines ?? [] ) text.Append( "#define " ).Append( name ).Append( ' ' ).Append( value ).Append( '\n' );
		text.Append( "#include \"sbox/surface_passes.slangh\"\n" );
		// A file named like an identifier is imported by name; any other (a graph named "My Graph-2") by its file name
		// A material using baked or probe lighting reads state set by the GPU entry for this draw. An imported
		// module has its own scope, so compile that material in the GPU pass alongside its record accessors.
		if ( shape.UsesLightingRecord ) text.Append( "#ifdef SURFACE_GPU_DRIVEN\n#include \"" ).Append( shape.Module ).Append( ".slang\"\n#else\n" );
		text.Append( ModuleName().IsMatch( shape.Module ) ? $"import {shape.Module};\n\n" : $"import \"{shape.Module}.slang\";\n\n" );
		if ( shape.UsesLightingRecord ) text.Append( "#endif\n" );
		text.Append( "typealias SurfaceType = " ).Append( type ).Append( ";\n" );
		text.Append( "// The hooks the surface declares, checked against their signatures\n" );
		foreach ( var (hook, _, conformance) in HookDefines )
		{
			if ( conformance is not null && shape.Hooks.HasFlag( hook ) ) text.Append( "extension " ).Append( type ).Append( " : " ).Append( conformance ).Append( " {}\n" );
		}

		text.Append( "\n#ifdef SURFACE_GPU_DRIVEN\n" );
		text.Append( "// What a GPU-driven vertex stage hands the pixel stage: the draw, the vertex's visibility ids (BorealisGpuDrivenIds) and the instance's LOD fade (BorealisGpuDrivenFade), flat, first\n" );
		text.Append( "struct SurfaceGpuDrivenVertexOutput { nointerpolation uint Draw : BOREALIS_DRAW; nointerpolation uint2 Ids : BOREALIS_VERTEX; nointerpolation uint Fade : BOREALIS_FADE; " ).Append( output ).Append( " o; };\n" );
		text.Append( "struct SurfaceIdsOutput { float4 Color : SV_Target0; uint2 Id : SV_Target1; };\n" );
		text.Append( "#endif\n\n" );
		text.Append( "#if ( PROGRAM == VFX_PROGRAM_VS )\n" );
		if ( stage )
		{
			// The surface's own vertex stage, in every pass: its vertex input, the instance transform and the ids
			const string inputs = "uint transform : TEXCOORD13, uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID";
			text.Append( $"[shader( \"vertex\" )] {output} MainVs( SurfaceStageVertexInput v, {inputs} ) {{ return SurfaceStageVertex( v, transform, vertexId, instanceId ); }}\n" );
			text.Append( "// Opaque depth: the same vertex stage's position and clip distances alone\n" );
			text.Append( $"[shader( \"vertex\" )] SurfaceStageDepthOutput DepthVs( SurfaceStageVertexInput v, {inputs} ) {{ return SurfaceStageDepth( v, transform, vertexId, instanceId ); }}\n" );
		}
		else
		{
			if ( mesh )
			{
				// The Varyings' fields that read the mesh, as the vertex stage's input, and the Varyings they start
				text.Append( "struct SurfaceMeshVaryings {" );
				foreach ( var (fieldType, name, semantic) in shape.MeshVaryings ) text.Append( $" {fieldType} {name} : {semantic};" );
				text.Append( " };\n" );
				text.Append( "SurfaceVaryings SurfaceFromMesh( SurfaceMeshVaryings mesh ) { SurfaceVaryings v = {};" );
				foreach ( var (_, name, _) in shape.MeshVaryings ) text.Append( $" v.{name} = mesh.{name};" );
				text.Append( " return v; }\n" );
			}

			var meshInput = mesh ? ", SurfaceMeshVaryings mesh" : "";
			var start = mesh ? "SurfaceVaryings v = SurfaceFromMesh( mesh );" : "SurfaceVaryings v = {};";
			text.Append( $"[shader( \"vertex\" )] {output} MainVs( VertexInput i{meshInput} ) {{ {start} return SurfaceVertexMain( i, v ); }}\n" );
			text.Append( "// Opaque depth: the position alone, so its draws can read a positions-only vertex copy, unless a hook moves vertices\n" );
			text.Append( $"[shader( \"vertex\" )] float4 DepthVs( VertexInput i{meshInput} ) : SV_Position {{ {start} return SurfaceDepthMain( i, v ); }}\n" );
		}

		text.Append( "#else\n" );
		if ( shape.Hooks.HasFlag( SurfaceHooks.Varyings ) )
		{
			// The Varyings' derivatives, field by field: the float ones in hardware, the rest zero
			text.Append( "void SurfaceVaryingsDerivatives( SurfaceVaryings v, out SurfaceVaryings dx, out SurfaceVaryings dy ) { SurfaceVaryings zero = {}; dx = zero; dy = zero;" );
			foreach ( var field in shape.VaryingFields ?? [] ) text.Append( $" dx.{field} = ddx( v.{field} ); dy.{field} = ddy( v.{field} );" );
			text.Append( " }\n" );
		}

		if ( shape.Features is { Count: > 0 } ) text.Append( Specialization( type, shape.Features ) );

		text.Append( Pixel( "ForwardPs", false, normals: true ) );
		text.Append( Pixel( "ForwardAlphaTestPs", true, normals: true ) );
		text.Append( "// Compiled with S_TRANSLUCENT, for blended materials\n" );
		text.Append( Pixel( "ForwardTranslucentPs", false ) );
		text.Append( "// Compiled in Depth mode: the alpha-tested coverage before lighting\n" );
		text.Append( Pixel( "DepthAlphaTestPs", true ) );
		if ( shape.Hooks.HasFlag( SurfaceHooks.ShadowOpacity ) )
		{
			text.Append( "// ShadowOpacity: compiled in Depth mode, the depth dithered by it\n" );
			text.Append( Pixel( "DepthTranslucentPs", false, body: $"{type} m = SurfaceRecord<{type}>( PixelMaterialOffset( i.MaterialOffset ) );{specialize} return SurfaceDepthDithered( i, m );" ) );
		}

		text.Append( "#ifdef SURFACE_GPU_DRIVEN\n" );
		text.Append( GpuDrivenPixel( "ForwardPsGpuDriven", false, false, normals: true ) );
		text.Append( GpuDrivenPixel( "ForwardAlphaTestPsGpuDriven", true, false, normals: true ) );
		text.Append( GpuDrivenPixel( "ForwardTranslucentPsGpuDriven", false, false ) );
		text.Append( GpuDrivenPixel( "DepthAlphaTestPsGpuDriven", true, true ) );
		text.Append( "#endif\n" );
		text.Append( "#endif\n" );
		return text.ToString();
	}

	/// <summary>
	/// A pixel stage's feature constants: the flag that the pipeline is specialised for one material, each feature's value,
	/// and <c>SurfaceSpecialize</c>, which puts them in the record's place. Unspecialised, the record's values stand.
	/// </summary>
	static string Specialization( string type, IReadOnlyList<MaterialField> features )
	{
		var text = new StringBuilder();
		text.Append( "// The material's features as constants, when the pipeline is specialised for it\n" );
		text.Append( $"[vk::constant_id( {MaterialLayout.SpecializedId} )] const bool kSurfaceSpecialized = false;\n" );
		for ( int n = 0; n < features.Count; n++ ) text.Append( $"[vk::constant_id( {MaterialLayout.FirstFeatureId + n} )] const int kSurfaceFeature{n} = 0;\n" );
		text.Append( $"void SurfaceSpecialize( inout {type} m )\n{{\n\tif ( !kSurfaceSpecialized ) return;\n" );
		for ( int n = 0; n < features.Count; n++ )
		{
			var field = features[n];
			var value = field.Kind switch
			{
				MaterialFieldKind.Bool => $"kSurfaceFeature{n} != 0",
				MaterialFieldKind.UInt => $"uint( kSurfaceFeature{n} )",
				_ => $"kSurfaceFeature{n}",
			};
			text.Append( $"\tm.{field.Access} = {value};\n" );
		}

		text.Append( "}\n" );
		return text.ToString();
	}

	/// <summary>Usages in the order GPU-driven geometry records number semantics (<c>usage * 16 + index</c>).</summary>
	static readonly string[] Usages = ["POSITION", "BLENDWEIGHT", "BLENDINDICES", "NORMAL", "PSIZE", "TEXCOORD", "TANGENT", "BINORMAL", "POSITIONT", "COLOR"];

	/// <summary>
	/// A surface's GPU-driven vertex entry (<c>MainVsGpuDriven</c>), generated from what its vertex stage reads
	/// (<paramref name="inputs"/>, from reflection): each input pulled from the draw's geometry by its semantic, the
	/// transform slot from the instance record, the tangent frame's encoding from the draw's flags, then the same stage.
	/// Appended to the instance file for a GPU-driven compile (<c>SURFACE_GPU_DRIVEN</c>). A surface that builds its vertices
	/// (<c>BuildVertex</c>) gets its own vertex input pulled the same way, the instance record's transform slot, and the
	/// vertex and instance ids as the CPU-driven stage has them (less the command's base vertex and first instance): the draw's
	/// only where a draw is one command, so a stage reading them draws GPU-driven only in those (game code's draws, the
	/// batch's <c>DrawIds</c>) and CPU-driven elsewhere.
	/// </summary>
	internal static string GpuDrivenVertex( SurfaceShape shape, IReadOnlyList<VertexInputSlot> inputs, string path = null )
	{
		var stage = shape.Hooks.HasFlag( SurfaceHooks.VertexStage );
		var mesh = !stage && shape.MeshVaryings is { Count: > 0 };
		var text = new StringBuilder();
		text.Append( "\n#if ( PROGRAM == VFX_PROGRAM_VS )\n" );

		// A surface's own vertex input is its module's, its members not ours to set: its reflected members (in order) are
		// pulled into a struct of the same layout here, then reinterpreted as it
		var stageFields = new List<string>();
		if ( stage )
		{
			text.Append( "struct SurfaceGpuDrivenStageInput {" );
			foreach ( var input in inputs )
			{
				if ( input.Field is null || !input.Field.StartsWith( "v.", StringComparison.Ordinal ) ) continue;
				var scalar = input.Kind switch { ScalarKind.Float => "float", ScalarKind.Int => "int", ScalarKind.UInt => "uint", _ => throw new ShaderCompileException( path, $"vertex input {input.Field} is of a kind a GPU-driven stage can't pull" ) };
				text.Append( $" {scalar}{(input.Components > 1 ? input.Components.ToString() : "")} f{stageFields.Count};" );
				stageFields.Add( input.Field );
			}

			text.Append( " };\n" );
		}

		var instanceId = stage ? ", uint vertexId : SV_VertexID, uint instanceId : SV_InstanceID" : "";
		text.Append( $"[shader( \"vertex\" )] SurfaceGpuDrivenVertexOutput MainVsGpuDriven( uint vertex : SV_VulkanVertexID, uint instance : SV_VulkanInstanceID{instanceId} )\n{{\n" );
		text.Append( "\tuint2 record = BorealisGpuDrivenInstance( instance );\n" );
		text.Append( "\tuint4 draw = BorealisGpuDrivenDraw( record.y );\n" );
		text.Append( "\ts_SurfaceDrawRecord = draw.y;\n" );
		text.Append( "\tg_bUncompressedTangentFrame = ( draw.w & 1 ) != 0;\n" );
		text.Append( "\tSurfaceFetchBakedLighting( record.y );\n" );
		text.Append( stage ? "\tSurfaceGpuDrivenStageInput pulled = {};\n\tuint transform = record.x;\n" : "\tVertexInput i = {};\n" );
		if ( mesh ) text.Append( "\tSurfaceMeshVaryings mesh = {};\n" );
		foreach ( var input in inputs )
		{
			if ( input.Field is null ) throw new ShaderCompileException( path, $"vertex input {input.Semantic}{input.SemanticIndex} has no field" );
			var field = stageFields.IndexOf( input.Field ) is >= 0 and var at ? $"pulled.f{at}" : input.Field;
			if ( input.Semantic == "TEXCOORD" && input.SemanticIndex == 13 )
			{
				text.Append( $"\t{field} = record.x;\n" );
				continue;
			}

			var presence = input.PresenceSemantic;
			var usage = Array.IndexOf( Usages, presence ?? input.Semantic );
			if ( usage < 0 || input.SemanticIndex >= 16 ) throw new ShaderCompileException( path, $"vertex input {input.Field} : {input.Semantic}{input.SemanticIndex} has no stream semantic" );
			int semantic = usage * 16 + input.SemanticIndex;
			if ( presence is not null )
			{
				if ( input.Components != 1 || input.Kind != ScalarKind.Float )
					throw new ShaderCompileException( path, $"{input.Semantic}{input.SemanticIndex} must be a float" );

				// A missing stream and an authored (0, 0, 0, 1) fetch the same value. Query the layout directly.
				text.Append( $"\t{field} = (g_bindless_VertexBuffers[g_nBorealisGeometry].Load( draw.x + GeometryRecord_Semantics + {semantic / 32} * GeometryRecord_SemanticsStride ) & {1u << (semantic % 32)}u) != 0 ? 1.0 : 0.0;\n" );
				continue;
			}

			var isFloat = input.Kind == ScalarKind.Float;
			var convert = isFloat ? "asfloat" : input.Kind == ScalarKind.Int ? "asint" : "";
			var swizzle = "xyzw"[..input.Components];
			text.Append( $"\t{field} = {convert}( BorealisGpuDrivenFetch( draw.x, {semantic}, vertex, {(isFloat ? "true" : "false")} ) ).{swizzle};\n" );
		}

		text.Append( "\tSurfaceGpuDrivenVertexOutput o;\n" );
		if ( stage )
		{
			text.Append( "\tSurfaceStageVertexInput v = reinterpret<SurfaceStageVertexInput>( pulled );\n" );
			text.Append( "\to.o = SurfaceStageVertex( v, transform, vertexId, instanceId );\n" );
		}
		else
		{
			text.Append( mesh ? "\tSurfaceVaryings v = SurfaceFromMesh( mesh );\n" : "\tSurfaceVaryings v = {};\n" );
			text.Append( "\to.o = SurfaceVertexMain( i, v );\n" );
		}

		text.Append( "\to.o.MaterialOffset = draw.z;\n" );
		text.Append( "\to.Draw = record.y;\n" );
		text.Append( "\to.Ids = BorealisGpuDrivenIds( instance, vertex );\n" );
		text.Append( "\to.Fade = BorealisGpuDrivenFade( instance );\n" );
		text.Append( "\treturn o;\n}\n#endif\n" );
		return text.ToString();
	}
}

/// <summary>What a surface's instance file is generated for: its struct, the hooks it declares and what its passes need.</summary>
internal sealed record SurfaceShape( string Module, string Type )
{
	public bool UsesLightingRecord { get; init; }

	/// <summary>The hooks it declares.</summary>
	public SurfaceHooks Hooks { get; init; }

	/// <summary>Its <c>[Opacity]</c> texture field, or null.</summary>
	public string OpacityField { get; init; }

	/// <summary>Defines ahead of the engine's includes: its lighting capabilities, the second uv set.</summary>
	public IReadOnlyList<(string Name, string Value)> Defines { get; init; } = [];

	/// <summary>Its <c>[Specialize]</c> fields.</summary>
	public IReadOnlyList<MaterialField> Features { get; init; }

	/// <summary>Its Varyings' float fields, whose derivatives the pixel stage takes.</summary>
	public IReadOnlyList<string> VaryingFields { get; init; }

	/// <summary>Its Varyings' fields that read the mesh (a semantic each).</summary>
	public IReadOnlyList<(string Type, string Name, string Semantic)> MeshVaryings { get; init; } = [];

	/// <summary>How many clip distances BuildVertex writes.</summary>
	public int ClipDistances { get; init; }
}
