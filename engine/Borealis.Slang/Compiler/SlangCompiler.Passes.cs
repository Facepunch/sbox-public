using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Borealis.Slang.Native;

namespace Borealis.Slang;

public sealed partial class SlangCompiler
{
	/// <summary>
	/// Compile one stage of a pass module (<see cref="PassModule"/>) with these combo values (and any other defines, such
	/// as a mode's combos): its entry point (<c>MainVs</c>, <c>MainPs</c>, <c>MainCs</c>, or <c>MainTs</c> and <c>MainMs</c>)
	/// with the values as defines, as vfx compiles a combo. Pixel resources go in set 1, as for every other shader; task
	/// and mesh resources in set 0, as the vertex stage's. A mesh stage's positions aren't flipped as a vertex stage's
	/// are: it negates y itself. Kept in <see cref="CacheFolder"/> per stage and values. Throws
	/// <see cref="ShaderCompileException"/> on errors.
	/// </summary>
	public CompiledPassStage CompilePass( PassModule module, StageKind stage, IReadOnlyDictionary<string, int> values ) => Wait( CompilePassAsync( module, stage, values ) );

	/// <summary>
	/// <see cref="CompilePass"/> on a compile thread: from the cache at once when it's there. <paramref name="priority"/>
	/// (null: urgent) orders it among the other compiles.
	/// </summary>
	public Task<CompiledPassStage> CompilePassAsync( PassModule module, StageKind stage, IReadOnlyDictionary<string, int> values, CompilePriority priority = null )
	{
		if ( Warning is not null ) includesChecked.GetValue( module, m =>
		{
			CheckIncludes( m.Path, m.Text );
			return includesChecked;
		} );
		var key = StageKey( module, stage, values, out var defines );
		using ( Zone( CompilePhase.CacheLoad ) )
		{
			if ( PassCache.Load( ReadsCache ? CacheFolder : null, Offline( module.Path ), Paths( module.Path ), slangDirectory, key, module ) is { } cached )
			{
				if ( GpuDrivenGlobalsError( module, stage, values, cached.Stage ) is { } error ) return Task.FromException<CompiledPassStage>( error );
				System.Threading.Interlocked.Increment( ref cachedStages );
				if ( saved is { } collect && PassCache.Entry( Paths( module.Path ), slangDirectory, key, module, cached ) is var (entryKey, bytes, dependencies) ) collect( entryKey, bytes, dependencies );
				return Task.FromResult( cached );
			}
		}

		var what = $"{Path.GetFileName( module.Path )} {stage} {string.Join( ' ', defines.Select( d => $"{d.Key}={d.Value}" ) )}";
		Compiling?.Invoke( what );
		var cause = Compiled is null ? default : MissCause( module.Path, module.Text, PassCache.Key( slangDirectory, key, module ) );

		Task<CompiledPassStage> Compile() => SlangWorkers.Run( () => Reported( what, module.Path, cause, () => CompilePassStage( module, stage, values, defines, key ) ), priority );

		// A generated GPU-driven form is made from its CPU-driven stage, whatever its lines say
		if ( SameCode is null || values.GetValueOrDefault( PassModule.GpuDrivenCombo ) == 1 || module.CodeKey( stage, values ) is not { } code ) return Compile();
		var mine = new Lazy<Task<CompiledPassStage>>( Compile );
		var first = SameCode.GetOrAdd( code, mine );
		return ReferenceEquals( first, mine ) ? mine.Value : SharedStage( first.Value, module, key );
	}

	/// <summary>A stage of the same code as <paramref name="first"/>'s, kept under its own key.</summary>
	async Task<CompiledPassStage> SharedStage( Task<CompiledPassStage> first, PassModule module, string key )
	{
		var compiled = await first.ConfigureAwait( false );
		System.Threading.Interlocked.Increment( ref sharedStages );
		var result = new CompiledPassStage { Stage = compiled.Stage, ThreadGroupSize = compiled.ThreadGroupSize, Dependencies = compiled.Dependencies };
		if ( CacheFolder is not null || saved is not null )
		{
			using ( Zone( CompilePhase.CacheSave ) ) PassCache.Save( CacheFolder, Paths( module.Path ), slangDirectory, key, module, result, saved );
		}

		return result;
	}

	/// <summary>A stage's cache key (the stage, the module's file name and the values) and the values as defines.</summary>
	static string StageKey( PassModule module, StageKind stage, IReadOnlyDictionary<string, int> values, out SortedDictionary<string, string> defines )
	{
		defines = new SortedDictionary<string, string>( StringComparer.Ordinal );
		foreach ( var (name, value) in values ) defines[name] = value.ToString( System.Globalization.CultureInfo.InvariantCulture );
		return $"{stage}|{Path.GetFileName( module.Path ).ToLowerInvariant()}|{string.Join( ';', defines.Select( d => $"{d.Key}={d.Value}" ) )}";
	}

	/// <summary>
	/// The CPU-driven stage a generated GPU-driven form (<see cref="EmbeddedGpuDriven"/>) is made from: the same values with
	/// the GPU-driven define 0, from the cache, else compiled here (on this compile thread: waiting for another could
	/// wait behind this one) and kept as any stage is.
	/// </summary>
	CompiledStage CpuDrivenStage( PassModule module, StageKind stage, IReadOnlyDictionary<string, int> values )
	{
		var cpuDriven = new Dictionary<string, int>( values, StringComparer.Ordinal ) { [PassModule.GpuDrivenCombo] = 0 };
		var key = StageKey( module, stage, cpuDriven, out var defines );
		using ( Zone( CompilePhase.CacheLoad ) )
		{
			if ( PassCache.Load( ReadsCache ? CacheFolder : null, Offline( module.Path ), Paths( module.Path ), slangDirectory, key, module ) is { } cached ) return cached.Stage;
		}

		return CompilePassStage( module, stage, cpuDriven, defines, key ).Stage;
	}

	/// <summary>
	/// A stage's GPU-driven form (<see cref="PassModule.GpuDrivenCombo"/> set) that reads <c>$Globals</c>: an error naming the
	/// stage, its combos and the members read. A GPU-driven bucket draws many materials and objects in one draw, so no one
	/// constant buffer holds their values: bound there, every member would read 0. Null when the stage reads none.
	/// </summary>
	internal static ShaderCompileException GpuDrivenGlobalsError( PassModule module, StageKind stage, IReadOnlyDictionary<string, int> values, CompiledStage compiled )
	{
		if ( values.GetValueOrDefault( PassModule.GpuDrivenCombo ) != 1 || compiled?.Spirv is null ) return null;
		if ( compiled.Globals is not { } globals || !compiled.Bindings.Any( b => b.Kind == BindingKind.Globals ) ) return null;

		var members = Spirv.ReadMembers( compiled.Spirv, StageReflection.GlobalsVariable );
		if ( members is { Count: 0 } ) return null;
		string Named( (string Name, int Offset) m ) => m.Name ?? globals.Members.FirstOrDefault( g => g.Offset == m.Offset )?.Name ?? $"the member at byte {m.Offset}";
		var read = members is null ? string.Join( ", ", globals.Members.Select( g => g.Name ) ) : string.Join( ", ", members.Select( Named ) );
		var combos = string.Join( ' ', values.OrderBy( v => v.Key, StringComparer.Ordinal ).Select( v => $"{v.Key}={v.Value}" ) );
		return new ShaderCompileException( module.Path, $"{PassModule.Entry( stage )} ({stage}, {combos}): the GPU-driven form reads $Globals ({read}), which a GPU-driven stage doesn't have: " +
			"its draws are many materials and objects at once, so every member would read 0. Read per-draw values from the draw's records (sbox/gpu_driven.slangh), " +
			"or leave this form out with GpuDrivenVariant's condition so these draws stay CPU-driven. Attributes, Default( ... ) values, material values and engine " +
			"globals such as g_bFogEnabled are all $Globals. ProcessVertex's g_bUncompressedTangentFrame isn't in a GPU-driven form: set it from the draw " +
			"(g_bUncompressedTangentFrame = BorealisGpuDrivenUncompressedTangentFrame( vDraw )). See docs/reference/borealis-gpu-driven.md, \"An engine module's own form\"." );
	}

	/// <summary>Modules whose includes were checked (<see cref="CheckIncludes"/>): once each, not per variant.</summary>
	readonly System.Runtime.CompilerServices.ConditionalWeakTable<PassModule, object> includesChecked = new();

	CompiledPassStage CompilePassStage( PassModule module, StageKind stage, IReadOnlyDictionary<string, int> values, IReadOnlyDictionary<string, string> defines, string key )
	{
		using var zone = Zone( CompilePhase.PassStage );
		var clock = Stopwatch.StartNew();
		var (compiled, dependencies) = CompilePassNow( module, stage, values, defines );
		if ( GpuDrivenGlobalsError( module, stage, values, compiled ) is { } error ) throw error;
		var result = new CompiledPassStage
		{
			Stage = compiled,
			ThreadGroupSize = stage is StageKind.Compute or StageKind.Task or StageKind.Mesh ? LocalSize( compiled.Spirv ) : (0, 0, 0),
			Dependencies = dependencies,
			Milliseconds = clock.Elapsed.TotalMilliseconds,
		};

		if ( CacheFolder is not null || saved is not null )
		{
			using ( Zone( CompilePhase.CacheSave ) ) PassCache.Save( CacheFolder, Paths( module.Path ), slangDirectory, key, module, result, saved );
		}

		return result;
	}

	(CompiledStage, List<string>) CompilePassNow( PassModule module, StageKind stage, IReadOnlyDictionary<string, int> values, IReadOnlyDictionary<string, string> defines )
	{
		using var zone = Zone( CompilePhase.Stage );
		System.Threading.Interlocked.Increment( ref stages );
		var directory = Path.GetDirectoryName( module.Path );
		var read = new ReadFiles( module.Path, keepTexts: true );
		var validate = Validates( module.Path );

		// A module made from a package's embedded source has its GPU-driven form made from its CPU-driven stage's code and layout;
		// it reads the lightmap's and probe volume's constants from the draw's lighting record as a GPU-driven surface pass does
		EmbeddedGpuDriven.Plan plan = null;
		if ( values.GetValueOrDefault( PassModule.GpuDrivenCombo ) == 1 && stage is StageKind.Vertex or StageKind.Pixel && module.GeneratesGpuDriven )
		{
			plan = EmbeddedGpuDriven.For( CpuDrivenStage( module, stage, values ) );
			defines = new Dictionary<string, string>( defines ) { ["SURFACE_GPU_DRIVEN"] = "1", [EmbeddedGpuDriven.Define] = "1" };
		}

		var depth = values.GetValueOrDefault( "S_MODE_DEPTH" ) != 0;
		using var request = Request( stage, [directory], read, defines, Legacy( module.Path, module.Text ), validate, PackageFolders( module.Path ), plan is null ? null : text => EmbeddedGpuDriven.Declarations( text, plan ) );
		var source = VfxIncludes.Rewrite( module.StageText( stage ), request.Annotations );
		if ( plan is not null ) source = EmbeddedGpuDriven.Declarations( source, plan );
		// A Depth mode's GPU-driven pixel stage writes ids at target 1 rather than the normals
		if ( stage == StageKind.Pixel && !(plan is not null && depth) ) source = ForwardNormalsEntry( source );
		if ( plan is not null ) source = EmbeddedGpuDriven.Entry( source, stage, plan, depth, module.Path );
		if ( plan is not null ) EmbeddedGpuDriven.Dump( module.Path, stage, values, source );

		request.AddSource( module.Path, source );
		var entry = PassModule.Entry( stage );
		request.AddEntryPoint( entry, stage );
		request.Compile( module.Path );

		// Each file the compile read recorded every declaration's annotations, whatever its #if branches say. A global declared in
		// several branches, in the module or an include (embedded_end.slangh's TextureFiltering, a texture read as sRGB with one
		// combo), takes the active branch's, as vfx reads them from the preprocessed program: read once all the includes are in
		var active = new Dictionary<string, int>( values, StringComparer.Ordinal ) { ["__SLANG__"] = 1 };
		foreach ( var (name, value) in Defines( stage ) )
		{
			if ( int.TryParse( value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number ) ) active.TryAdd( name, number );
		}

		VfxIncludes.Rewrite( module.ActiveText( stage, active ), request.Annotations, module.Text + "\n" + read.Texts() );

		var spirv = request.Code() ?? throw new ShaderCompileException( module.Path, $"{entry}: Slang returned no code. {request.Diagnostics}" );
		using ( Zone( CompilePhase.Optimize ) ) spirv = SpirvOptimizer.Optimize( slangDirectory, spirv, out _ );
		if ( plan is not null ) spirv = EmbeddedGpuDriven.MoveHeap( spirv );
		if ( stage == StageKind.Pixel ) spirv = Spirv.MoveSet( spirv, 0, 1 );
		CompiledStage compiled;
		using ( Zone( CompilePhase.Describe ) ) compiled = StageReflection.Describe( stage, entry, spirv, request.ReflectionJson(), request.Annotations );
		compiled = AppendBuffers( compiled, request.Annotations );
		if ( plan is not null ) compiled = EmbeddedGpuDriven.Describe( compiled, plan, stage, module.Path );
		return (compiled, read.Sorted());
	}

	/// <summary>
	/// A source compiled without the uniformity check: <c>asDynamicUniform</c> as the identity, defined before anything it
	/// includes (once: a unit and the headers it includes may each be given it).
	/// </summary>
	internal static string Unchecked( string source ) => "#ifndef asDynamicUniform\n#define asDynamicUniform( x ) ( x )\n#endif\n#line 1\n" + source;

	/// <summary>
	/// Wrap a lit MainPs so the opaque forward pass can write normal and roughness to target 1 for screen-space reflections.
	/// Only a single unambiguous entry without its own target 1 can be wrapped.
	/// </summary>
	internal static string ForwardNormalsEntry( string source )
	{
		// One writing target 1 itself (an ids output, its own normals) keeps its outputs
		if ( !source.Contains( "ShadingModelStandard::Shade", StringComparison.Ordinal ) || source.Contains( "SV_Target1", StringComparison.Ordinal ) ) return source;
		var definitions = LitPixelEntry().Matches( source );
		if ( definitions.Count != 1 || PixelEntryName().Matches( source ).Count != 1 ) return source;

		var definition = definitions[0];
		var parameters = definition.Groups["parameters"].Value.Trim();
		var arguments = ShaderDeclaration.ParameterNames( parameters );
		if ( arguments is null ) return source;

		// Shade keeps them while FORWARD_NORMALS_KEEP is defined (sbox/shading_model.slangh), before anything is included; Slang
		// finds the keeping, declared at the end, from there
		var name0 = definition.Groups["name"];
		var renamed = source[..name0.Index] + "MainPsLit" + source[(name0.Index + name0.Length)..];
		return "#define FORWARD_NORMALS_KEEP 1\n#line 1\n" + renamed +
			"\n// Generated by Borealis.Slang: the forward entry also writes the normal and roughness Shade kept\n" +
			"#include \"sbox/forward_normals.slangh\"\n" +
			$"[shader( \"pixel\" )] ForwardOutput MainPs( {parameters} ) {{ return ForwardOut( MainPsLit( {string.Join( ", ", arguments )} ), s_ForwardNormalsKept ); }}\n";
	}

	// A float4 MainPs definition (its [shader] attribute and its return semantic kept with it), its parameters on any lines
	[GeneratedRegex( @"\bfloat4\s+(?<name>MainPs)\s*\((?<parameters>[^()]*)\)\s*(?::\s*SV_Target0?\s*)?\{" )]
	private static partial Regex LitPixelEntry();

	[GeneratedRegex( @"\bMainPs\s*\(" )]
	private static partial Regex PixelEntryName();

	/// <summary>
	/// An append or consume buffer is two bindings in SPIR-V, <c>X.elements</c> and <c>X.counter</c>: the elements bind as
	/// <c>X</c> did, with its annotations; the counter keeps its name, which says whose it is, and no annotations.
	/// </summary>
	static CompiledStage AppendBuffers( CompiledStage stage, IReadOnlyDictionary<string, Annotations> annotations )
	{
		if ( !stage.Bindings.Any( b => b.Variable.EndsWith( ".elements", StringComparison.Ordinal ) || b.Variable.EndsWith( ".counter", StringComparison.Ordinal ) ) ) return stage;

		var bindings = stage.Bindings.Select( b =>
		{
			if ( b.Variable.EndsWith( ".elements", StringComparison.Ordinal ) )
			{
				var name = b.Variable[..^".elements".Length];
				return b with { Variable = name, Annotations = annotations.GetValueOrDefault( name ) };
			}

			return b.Variable.EndsWith( ".counter", StringComparison.Ordinal ) ? b with { Annotations = null } : b;
		} ).ToList();

		return new CompiledStage
		{
			Stage = stage.Stage,
			Entry = stage.Entry,
			Spirv = stage.Spirv,
			Bindings = bindings,
			Globals = stage.Globals,
			Inputs = stage.Inputs,
			Specializations = stage.Specializations,
		};
	}

	/// <summary>A compute entry's thread group size (<c>OpExecutionMode LocalSize</c>).</summary>
	static (int X, int Y, int Z) LocalSize( byte[] spirv )
	{
		var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( spirv.AsSpan() );
		for ( int i = 5; i < words.Length; )
		{
			var count = (int)(words[i] >> 16);
			var opcode = words[i] & 0xFFFF;
			if ( count == 0 ) break;
			// OpExecutionMode %entry LocalSize x y z
			if ( opcode == 16 && count >= 6 && words[i + 2] == 17 ) return ((int)words[i + 3], (int)words[i + 4], (int)words[i + 5]);
			i += count;
		}

		return (1, 1, 1);
	}
}

/// <summary>One stage of a pass module, compiled for some combo values.</summary>
public sealed class CompiledPassStage
{
	/// <summary>The stage: SPIR-V, bindings, <c>$Globals</c>, vertex inputs, specialization constants.</summary>
	public CompiledStage Stage { get; init; }

	/// <summary>Thread group size of a compute stage; zeros otherwise.</summary>
	public (int X, int Y, int Z) ThreadGroupSize { get; init; }

	/// <summary>Every file the compile read.</summary>
	public IReadOnlyList<string> Dependencies { get; init; } = [];

	/// <summary>Compile time, or the cache lookup's.</summary>
	public double Milliseconds { get; init; }

	/// <summary>Whether it came from the compiler's disk cache.</summary>
	public bool FromCache { get; init; }

	/// <summary>Whether it came from its module's offline compile (<see cref="SlangOutput"/>), which build-shaders makes.</summary>
	public bool Offline { get; init; }
}

/// <summary>
/// Compiled pass stages on disk, one file per stage and combo values: used while the compiler, the module's text and
/// every file the compile read are as they were.
/// </summary>
internal static class PassCache
{
	const int Format = 3;
	static readonly Dictionary<string, (DateTime Time, long Length, string Hash, long CheckedAt, int Generation)> fileHashes = new( StringComparer.OrdinalIgnoreCase );
	// Files a thread is looking at again: the rest take the last look meanwhile, where every compile worker and the render
	// thread asked the file system for the same includes at once, each look taking up to 30 ms under load. Locked with
	// fileHashes; internal for the tests, which stand in for a thread looking.
	internal static readonly HashSet<string> Looking = new( StringComparer.OrdinalIgnoreCase );
	static int generation;

	/// <summary>
	/// A file's hash, read again only when its time or length changed; null when it's gone. Its time is looked at again at
	/// most every <see cref="PassModule.IncludeCheckMs"/>, by one thread at a time (the others take the last look meanwhile),
	/// and at once by every thread after <see cref="Recheck"/>: each stage a variant loads checks every file its compile read,
	/// and a map's first frame asked the file system thousands of times. Without <paramref name="trustRecentLook"/>, its time
	/// is looked at now whatever the last look.
	/// </summary>
	internal static string FileHash( string path, bool trustRecentLook = true )
	{
		var now = Environment.TickCount64;
		var claimed = false;
		lock ( fileHashes )
		{
			if ( trustRecentLook && KeepLooks && fileHashes.TryGetValue( path, out var known ) && known.Generation == generation )
			{
				if ( now - known.CheckedAt < PassModule.IncludeCheckMs ) return known.Hash;
				if ( !Looking.Add( path ) ) return known.Hash;
				claimed = true;
			}
		}

		try
		{
			System.Threading.Interlocked.Increment( ref Looks );
			var info = new FileInfo( path );
			if ( !info.Exists )
			{
				// A legacy include from the set native embeds, where its folder doesn't ship: the same while the process runs
				lock ( fileHashes )
				{
					if ( fileHashes.TryGetValue( path, out var kept ) && kept.Length < 0 )
					{
						fileHashes[path] = kept with { CheckedAt = now, Generation = generation };
						return kept.Hash;
					}

					fileHashes.Remove( path );
				}

				if ( LegacyShaders.EmbeddedText( path ) is not { } embedded ) return null;
				var embeddedHash = CompileCache.Hash( embedded );
				lock ( fileHashes ) fileHashes[path] = (default, -1, embeddedHash, now, generation);
				return embeddedHash;
			}

			lock ( fileHashes )
			{
				if ( fileHashes.TryGetValue( path, out var known ) && known.Time == info.LastWriteTimeUtc && known.Length == info.Length )
				{
					fileHashes[path] = known with { CheckedAt = now, Generation = generation };
					return known.Hash;
				}
			}

			var hash = CompileCache.Hash( File.ReadAllText( path ) );
			lock ( fileHashes ) fileHashes[path] = (info.LastWriteTimeUtc, info.Length, hash, now, generation);
			return hash;
		}
		finally
		{
			if ( claimed )
			{
				lock ( fileHashes ) Looking.Remove( path );
			}
		}
	}

	/// <summary>The lock <see cref="Looking"/> is read and written under, for the tests.</summary>
	internal static object LookingGate => fileHashes;

	/// <summary>Whether <see cref="FileHash"/> trusts its last look for a while (on); off asks each time, for comparisons.</summary>
	internal static bool KeepLooks { get; set; } = true;

	/// <summary>Times <see cref="FileHash"/> asked the file system, for tests.</summary>
	internal static int Looks;

	/// <summary>A watched file changed: the next <see cref="FileHash"/> of each file looks at it again.</summary>
	internal static void Recheck()
	{
		lock ( fileHashes ) generation++;
	}

	/// <summary>An entry's key: the compiler, the stage, module file name and values (<paramref name="key"/>), and the module's text.</summary>
	internal static string Key( string slangDirectory, string key, PassModule module ) => CompileCache.Hash( $"{Format}|{CompileCache.Identity( slangDirectory )}|{key}|{module.Text}" );

	static string Place( string folder, string key, PassModule module ) =>
		Path.Combine( folder, $"{Path.GetFileNameWithoutExtension( module.Path )}.{CompileCache.Hash( $"{Path.GetFullPath( module.Path ).ToLowerInvariant()}|{key}" )[..16].ToLowerInvariant()}.bin" );

	public static CompiledPassStage Load( string folder, IReadOnlyList<SlangOutput> offline, DependencyPaths paths, string slangDirectory, string key, PassModule module )
	{
		var full = Key( slangDirectory, key, module );
		CompiledPassStage Read( ReadOnlySpan<byte> bytes, bool fromOffline ) => ShaderCacheFile.TryRead( bytes, fromOffline ? "" : full, paths.Resolve, ( r, dependencies ) => ShaderBinary.ReadPassStage( r, dependencies, fromOffline ), out var stage ) ? stage : null;
		foreach ( var output in offline )
		{
			if ( output.TryGet( full, out var bytes ) && Read( bytes.Span, true ) is { } compiled ) return compiled;
		}

		if ( folder is not null )
		{
			var file = Place( folder, key, module );
			try
			{
				if ( File.Exists( file ) && Read( File.ReadAllBytes( file ), false ) is { } cached ) return cached;
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
			}
		}

		return null;
	}

	/// <summary>An entry for <paramref name="stage"/>: its key, bytes and the files it read as named there, or null when it read a file <paramref name="paths"/> can't name.</summary>
	public static (string Key, byte[] Bytes, List<(string Name, string Hash)> Dependencies)? Entry( DependencyPaths paths, string slangDirectory, string key, PassModule module, CompiledPassStage stage )
	{
		var dependencies = new List<(string, string)>();
		foreach ( var dependency in stage.Dependencies )
		{
			if ( paths.Name( dependency ) is not { } name ) return null;
			dependencies.Add( (name, FileHash( dependency )) );
		}

		var full = Key( slangDirectory, key, module );
		return (full, ShaderCacheFile.Write( full, dependencies, w => ShaderBinary.WritePassStage( w, stage ) ), dependencies);
	}

	public static void Save( string folder, DependencyPaths paths, string slangDirectory, string key, PassModule module, CompiledPassStage stage, Action<string, byte[], List<(string Name, string Hash)>> saved = null )
	{
		if ( Entry( paths, slangDirectory, key, module, stage ) is not var (full, bytes, dependencies) ) return;
		saved?.Invoke( full, bytes, dependencies );
		if ( folder is not null ) ShaderCacheFile.Save( Place( folder, key, module ), bytes );
	}
}
