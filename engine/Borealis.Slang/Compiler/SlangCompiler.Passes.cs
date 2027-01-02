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

		Task<CompiledPassStage> Compile( string save, CompiledPassStage cpuDriven = null, Keyed keyed = null ) =>
			SlangWorkers.Run( () => Reported( what, module.Path, cause, () => CompilePassStage( module, stage, values, defines, save, cpuDriven, keyed ) ), priority );

		return SameCode is null ? Compile( key ) : CompileOnce();

		// From the first compile of its code, else its own
		async Task<CompiledPassStage> CompileOnce()
		{
			// Waited for here, off the compile threads
			var cpuDriven = module.GeneratesForm( stage, values ) ? await CompilePassAsync( module, stage, CpuDriven( values ), priority ).ConfigureAwait( false ) : null;
			var keyed = await SlangWorkers.Run( () => CodeKey( module, stage, values, defines, cpuDriven ), priority ).ConfigureAwait( false );
			if ( keyed is null ) return await Compile( key, cpuDriven ).ConfigureAwait( false );

			var mine = new Lazy<Task<CompiledPassStage>>( () => Compile( null, cpuDriven, keyed ) );
			var first = SameCode.GetOrAdd( keyed.Code, mine );
			CompiledPassStage result;
			try
			{
				result = await first.Value.ConfigureAwait( false );
			}
			catch when ( !ReferenceEquals( first, mine ) )
			{
				// The same code may be on other lines here, which its errors name
				return await Compile( key, cpuDriven, keyed ).ConfigureAwait( false );
			}

			if ( !ReferenceEquals( first, mine ) )
			{
				System.Threading.Interlocked.Increment( ref sharedStages );
				result = new CompiledPassStage { Stage = result.Stage, ThreadGroupSize = result.ThreadGroupSize, Dependencies = keyed.Dependencies };
			}

			// Each checks its own: a $Globals error names the variant's combos
			return SaveStage( module, stage, values, key, result );
		}
	}

	/// <summary>
	/// What decides a pass stage's code (<see cref="CodeKey"/>), and what it was worked out from: the sources read, which its
	/// compile reads again as they were then, their active annotations, and the files it depends on.
	/// </summary>
	sealed record Keyed( string Code, ReadFiles Read, Dictionary<string, Annotations> Annotations, List<string> Dependencies );

	/// <summary>
	/// What decides a pass stage's code: everything its compile makes of its request, as Slang itself preprocesses it. Stages
	/// with the same one compile to the same code and reflection. Null when the preprocessed text doesn't say all that
	/// decides it, or there's none (the compile says why).
	/// </summary>
	Keyed CodeKey( PassModule module, StageKind stage, IReadOnlyDictionary<string, int> values, IReadOnlyDictionary<string, string> defines, CompiledPassStage cpuDriven )
	{
		try
		{
			var (preprocessed, read, activeAnnotations) = WithPassRequest( module, stage, values, defines, cpuDriven, null, Preprocess.Plain, ( request, _, _, read ) =>
			{
				var text = request.Preprocess( module.Path );
				ActiveAnnotations( module, stage, values, request, read );
				return (text, read, request.Annotations);
			} );
			if ( HidesFromPreprocessing( module.Text ) || read.Any( HidesFromPreprocessing ) ) return null;

			string Marked() => WithPassRequest( module, stage, values, defines, cpuDriven, read, Preprocess.LinesMarked, ( request, _, _, _ ) => request.Preprocess( module.Path ) );
			if ( Comparable( preprocessed, Marked ) is not { } code ) return null;

			using var bytes = new MemoryStream();
			using var w = new BinaryWriter( bytes );
			w.Write( module.Path );
			w.Write( (int)stage );
			// The forms' code may be the same, but only the GPU-driven one is refused for what it reads
			w.Write( values.GetValueOrDefault( PassModule.GpuDrivenCombo ) );
			w.Write( code );
			foreach ( var (name, annotations) in activeAnnotations.OrderBy( a => a.Key, StringComparer.Ordinal ) )
			{
				w.Write( name );
				ShaderBinary.Annotations( w, annotations );
			}

			if ( cpuDriven is not null ) ShaderBinary.WritePassStage( w, cpuDriven );
			var hash = System.Security.Cryptography.SHA256.HashData( bytes.GetBuffer().AsSpan( 0, (int)bytes.Length ) );
			return new Keyed( Convert.ToHexString( hash ), read, activeAnnotations, Dependencies( read, cpuDriven ) );
		}
		catch ( Exception e ) when ( e is ShaderCompileException or FormatException or OverflowException )
		{
			return null;
		}
	}

	/// <summary>
	/// Preprocessed text (<see cref="SlangRequest.Preprocess"/>) as stages are compared by: with each run of <c>;</c> outside
	/// any brackets as one, which is what render states and combos leave. Inside a function another <c>;</c> can mean something
	/// (an <c>else</c> after it, a <c>for</c>'s). What follows a type's body is a variable of the type on its line, but another
	/// declaration on the next: where it isn't a <c>;</c>, the lines are told too, from the same text preprocessed with its
	/// lines marked (<paramref name="marked"/>, <see cref="MarkLines"/>). Null where that doesn't decide what Slang compiles:
	/// <list type="bullet">
	/// <item>an import: the module compiles apart, with the same defines;</item>
	/// <item><c>( A::B ) * 3</c>, a cast or a product by the spaces round the operator, and the same with <c>+</c>, <c>-</c> and <c>&amp;</c>;</item>
	/// <item>a raw string or brackets that don't match, which this doesn't read.</item>
	/// </list>
	/// </summary>
	internal static string Comparable( string code, Func<string> marked )
	{
		if ( code is null ) return null;
		var text = new System.Text.StringBuilder( code.Length );
		var open = new Stack<(char Close, bool Type)>();
		var type = false; // in the head of a struct, class or enum
		var body = false; // after one's body
		var member = 0; // read of A::B ): 1 its ::, 2 its B, 3 its )
		var empty = false; // after a ; outside any brackets
		List<int> afterBodies = null;
		var at = 0;
		for ( int count = 0; NextToken( code, ref at, out var token ); count++ )
		{
			if ( token is "import" or "__import" or "__include" or "implementing" || token.StartsWith( "R\"" ) ) return null;
			if ( member == 3 && token is "+" or "-" or "*" or "&" ) return null;
			if ( body && token is not ";" ) (afterBodies ??= []).Add( count );
			body = false;
			member = token is "::" ? 1 : member == 1 ? 2 : member > 1 && token is ")" ? 3 : 0;
			var again = empty && token is ";";
			empty = false;
			switch ( token )
			{
				case "struct" or "class" or "enum":
					type = true;
					break;
				case "(" or "[" or "{":
					open.Push( (token[0] == '(' ? ')' : token[0] == '[' ? ']' : '}', type) );
					type = false;
					break;
				case ")" or "]" or "}":
					if ( !open.TryPop( out var opened ) || opened.Close != token[0] ) return null;
					if ( token[0] == '}' ) body = opened.Type;
					else type = opened.Type;
					break;
				case ";":
					type = false;
					empty = open.Count == 0;
					break;
			}

			if ( !again ) text.Append( token ).Append( ' ' );
		}

		if ( open.Count > 0 ) return null;
		if ( afterBodies is null ) return text.ToString();
		return Lines( code, marked(), afterBodies ) is { } lines ? text.Append( '\n' ).Append( lines ).ToString() : null;
	}

	/// <summary>
	/// The marks (<see cref="MarkLines"/>) before the tokens numbered <paramref name="wanted"/>; null when the marks changed what
	/// else there is, or such a token isn't the first its line has as written (a macro's, which starts a line by what's before it).
	/// </summary>
	static string Lines( string code, string marked, List<int> wanted )
	{
		if ( marked is null ) return null;
		var lines = new System.Text.StringBuilder();
		int at = 0, markedAt = 0, next = 0;
		for ( int count = 0; ; count++ )
		{
			var mark = ReadOnlySpan<char>.Empty;
			bool more;
			ReadOnlySpan<char> found;
			while ( (more = NextToken( marked, ref markedAt, out found )) && found.StartsWith( LineMark ) ) mark = found;
			if ( more != NextToken( code, ref at, out var token ) || !found.SequenceEqual( token ) ) return null;
			if ( !more ) return lines.ToString();
			if ( next == wanted.Count || wanted[next] != count ) continue;
			next++;
			var word = char.IsLetterOrDigit( token[0] ) || token[0] == '_' ? token : [];
			if ( !mark.IsEmpty && !mark[MarkLength..].SequenceEqual( word ) ) return null;
			lines.Append( mark ).Append( ' ' );
		}
	}

	// A token of preprocessed text, which has them a space apart
	static bool NextToken( string code, scoped ref int at, out ReadOnlySpan<char> token )
	{
		while ( at < code.Length && code[at] is ' ' or '\n' ) at++;
		var start = at;
		if ( at < code.Length && code[at] is '"' or '\'' )
		{
			var quote = code[at++];
			while ( at < code.Length && code[at] != quote ) at += code[at] == '\\' ? 2 : 1;
			at = Math.Min( at + 1, code.Length );
		}
		else while ( at < code.Length && code[at] is not (' ' or '\n') ) at++;

		token = code.AsSpan( start, at - start );
		return at > start;
	}

	// Then the text's hash and the line's place in it, 8 digits each with a _ after, and the line's first word
	const string LineMark = "__Line_";
	static readonly int MarkLength = LineMark.Length + 18;

	/// <summary>A source with a token at the start of each line but directives': which line of which text it is, and its first word.</summary>
	internal static string MarkLines( string text )
	{
		var source = $"{LineMark}{text.GetHashCode():x8}_";
		return LineStart().Replace( text, m => $"{source}{m.Index:x8}_{m.Groups["word"].Value} {m.Value}" );
	}

	// Not a line that goes on from the one before
	[GeneratedRegex( @"(?<!\\\r?\n)^[ \t]*(?![ \t#\r\n])(?<word>\w*)", RegexOptions.Multiline )]
	private static partial Regex LineStart();

	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<string, object> hides = new();

	/// <summary>
	/// Whether a source has a directive that decides more than its preprocessed text tells: the language's version, which
	/// warnings are errors, or a macro Slang reads itself. One in a comment counts too.
	/// </summary>
	static bool HidesFromPreprocessing( string text ) => (bool)hides.GetValue( text, static t => Hidden().IsMatch( Continued().Replace( t, "" ) ) );

	[GeneratedRegex( @"#(?:\s|/\*.*?\*/)*(?:lang|language|version|pragma(?:\s|/\*.*?\*/)+warning)\b|\bNV_SHADER_EXTN_", RegexOptions.Singleline )]
	private static partial Regex Hidden();

	// Lines that go on on the next
	[GeneratedRegex( @"\\(?:\r\n|\n|\r)" )]
	private static partial Regex Continued();

	/// <summary>The files a stage's compile read: its own, and those its CPU-driven stage was made from.</summary>
	static List<string> Dependencies( ReadFiles read, CompiledPassStage cpuDriven ) =>
		cpuDriven is null ? read.Sorted() : [.. read.Sorted().Union( cpuDriven.Dependencies, StringComparer.OrdinalIgnoreCase ).Order( StringComparer.OrdinalIgnoreCase )];

	/// <summary>A stage's cache key (the stage, the module's file name and the values) and the values as defines.</summary>
	internal static string StageKey( PassModule module, StageKind stage, IReadOnlyDictionary<string, int> values, out SortedDictionary<string, string> defines )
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
	CompiledPassStage CpuDrivenStage( PassModule module, StageKind stage, IReadOnlyDictionary<string, int> values )
	{
		var cpuDriven = CpuDriven( values );
		var key = StageKey( module, stage, cpuDriven, out var defines );
		using ( Zone( CompilePhase.CacheLoad ) )
		{
			if ( PassCache.Load( ReadsCache ? CacheFolder : null, Offline( module.Path ), Paths( module.Path ), slangDirectory, key, module ) is { } cached ) return cached;
		}

		return CompilePassStage( module, stage, cpuDriven, defines, key );
	}

	static Dictionary<string, int> CpuDriven( IReadOnlyDictionary<string, int> values ) => new( values, StringComparer.Ordinal ) { [PassModule.GpuDrivenCombo] = 0 };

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

	CompiledPassStage CompilePassStage( PassModule module, StageKind stage, IReadOnlyDictionary<string, int> values, IReadOnlyDictionary<string, string> defines, string key, CompiledPassStage cpuDriven = null, Keyed keyed = null )
	{
		using var zone = Zone( CompilePhase.PassStage );
		var clock = Stopwatch.StartNew();
		var (compiled, dependencies) = CompilePassNow( module, stage, values, defines, cpuDriven, keyed );
		var result = new CompiledPassStage
		{
			Stage = compiled,
			ThreadGroupSize = stage is StageKind.Compute or StageKind.Task or StageKind.Mesh ? LocalSize( compiled.Spirv ) : (0, 0, 0),
			Dependencies = dependencies,
			Milliseconds = clock.Elapsed.TotalMilliseconds,
		};

		return key is null ? result : SaveStage( module, stage, values, key, result );
	}

	CompiledPassStage SaveStage( PassModule module, StageKind stage, IReadOnlyDictionary<string, int> values, string key, CompiledPassStage result )
	{
		if ( GpuDrivenGlobalsError( module, stage, values, result.Stage ) is { } error ) throw error;
		if ( CacheFolder is not null || saved is not null )
		{
			using ( Zone( CompilePhase.CacheSave ) ) PassCache.Save( CacheFolder, Paths( module.Path ), slangDirectory, key, module, result, saved );
		}

		return result;
	}

	(CompiledStage, List<string>) CompilePassNow( PassModule module, StageKind stage, IReadOnlyDictionary<string, int> values, IReadOnlyDictionary<string, string> defines, CompiledPassStage cpuDriven, Keyed keyed )
	{
		using var zone = Zone( CompilePhase.Stage );
		System.Threading.Interlocked.Increment( ref stages );

		// A module made from a package's embedded source has its GPU-driven form made from its CPU-driven stage's code and layout;
		// it reads the lightmap's and probe volume's constants from the draw's lighting record as a GPU-driven surface pass does
		if ( module.GeneratesForm( stage, values ) ) cpuDriven ??= CpuDrivenStage( module, stage, values );
		return WithPassRequest( module, stage, values, defines, cpuDriven, keyed?.Read, Preprocess.None, ( request, source, plan, read ) =>
		{
			if ( plan is not null ) EmbeddedGpuDriven.Dump( module.Path, stage, values, source );
			var entry = PassModule.Entry( stage );
			request.AddEntryPoint( entry, stage );
			request.Compile( module.Path );
			if ( keyed is null ) ActiveAnnotations( module, stage, values, request, read );
			var annotations = keyed?.Annotations ?? request.Annotations;

			var spirv = request.Code() ?? throw new ShaderCompileException( module.Path, $"{entry}: Slang returned no code. {request.Diagnostics}" );
			if ( plan is not null ) spirv = EmbeddedGpuDriven.MoveHeap( spirv );
			if ( stage == StageKind.Pixel ) spirv = Spirv.MoveSet( spirv, 0, 1 );
			CompiledStage compiled;
			using ( Zone( CompilePhase.Describe ) ) compiled = StageReflection.Describe( module.Path, stage, entry, spirv, request.ReflectionJson(), annotations );
			compiled = AppendBuffers( compiled, annotations );
			if ( plan is not null ) compiled = EmbeddedGpuDriven.Describe( compiled, plan, stage, module.Path );
			return (compiled, Dependencies( read, cpuDriven ));
		} );
	}

	enum Preprocess { None, Plain, LinesMarked }

	/// <summary>
	/// Run <paramref name="use"/> with a stage's request, its source added: what a compile of it and its <see cref="CodeKey"/>
	/// both read. <paramref name="cpuDriven"/> is the stage a generated GPU-driven form is made from, null for any other; any
	/// of <paramref name="sources"/> is read as it was then.
	/// </summary>
	T WithPassRequest<T>( PassModule module, StageKind stage, IReadOnlyDictionary<string, int> values, IReadOnlyDictionary<string, string> defines, CompiledPassStage cpuDriven, ReadFiles sources, Preprocess preprocess, Func<SlangRequest, string, EmbeddedGpuDriven.Plan, ReadFiles, T> use )
	{
		var read = new ReadFiles( module.Path, keepTexts: true );
		EmbeddedGpuDriven.Plan plan = null;
		if ( cpuDriven is not null )
		{
			plan = EmbeddedGpuDriven.For( cpuDriven.Stage );
			defines = new Dictionary<string, string>( defines ) { ["SURFACE_GPU_DRIVEN"] = "1", [EmbeddedGpuDriven.Define] = "1" };
		}

		var depth = values.GetValueOrDefault( "S_MODE_DEPTH" ) != 0;
		string Transform( string text )
		{
			if ( plan is not null ) text = EmbeddedGpuDriven.Declarations( text, plan );
			return preprocess == Preprocess.LinesMarked ? MarkLines( text ) : text;
		}

		using var request = Request( stage, [Path.GetDirectoryName( module.Path )], read, defines, Legacy( module.Path, module.Text ), Validates( module.Path ), PackageFolders( module.Path ), Transform, preprocess != Preprocess.None, sources );
		var source = VfxIncludes.Rewrite( module.StageText( stage ), request.Annotations );
		if ( plan is not null ) source = EmbeddedGpuDriven.Declarations( source, plan );
		// A Depth mode's GPU-driven pixel stage writes ids at target 1 rather than the normals
		if ( stage == StageKind.Pixel && !(plan is not null && depth) ) source = ForwardNormalsEntry( source );
		if ( plan is not null ) source = EmbeddedGpuDriven.Entry( source, stage, plan, depth, module.Path );
		request.AddSource( module.Path, preprocess == Preprocess.LinesMarked ? MarkLines( source ) : source );
		return use( request, source, plan, read );
	}

	// Each file the compile read recorded every declaration's annotations, whatever its #if branches say. A global declared in
	// several branches, in the module or an include (embedded_end.slangh's TextureFiltering, a texture read as sRGB with one
	// combo), takes the active branch's, as vfx reads them from the preprocessed program: read once all the includes are in
	static void ActiveAnnotations( PassModule module, StageKind stage, IReadOnlyDictionary<string, int> values, SlangRequest request, ReadFiles read ) =>
		VfxIncludes.Rewrite( module.ActiveText( stage, values ), request.Annotations, module.Text + "\n" + read.Texts() );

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

/// <summary>
/// Compiled pass stages on disk, one file per stage and combo values: used while the compiler, the module's text and
/// every file the compile read are as they were.
/// </summary>
internal static class PassCache
{
	const int Format = 3;
	static readonly Dictionary<string, (DateTime Time, long Length, string Hash, long CheckedAt, int Generation)> fileHashes = new( StringComparer.OrdinalIgnoreCase );
	static int generation;

	/// <summary>
	/// A file's hash, read again only when its time or length changed; null when it's gone. Its time is looked at again at
	/// most every <see cref="PassModule.IncludeCheckMs"/>, and at once after <see cref="Recheck"/>: each stage a variant loads checks
	/// every file its compile read, and a map's first frame asked the file system thousands of times. Without
	/// <paramref name="trustRecentLook"/>, its time is looked at now whatever the last look.
	/// </summary>
	internal static string FileHash( string path, bool trustRecentLook = true )
	{
		var now = Environment.TickCount64;
		lock ( fileHashes )
		{
			if ( trustRecentLook && fileHashes.TryGetValue( path, out var known ) && KeepLooks && known.Generation == generation && now - known.CheckedAt < PassModule.IncludeCheckMs ) return known.Hash;
		}

		System.Threading.Interlocked.Increment( ref Looks );
		var info = new FileInfo( path );
		if ( LegacyShaders.IsEmbedded( path ) || !info.Exists )
		{
			// A legacy include from the set native embeds, never the folder: the same while the process runs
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
	internal static string Key( string slangDirectory, string key, PassModule module ) => KeyForIdentity( CompileCache.Identity( slangDirectory ), key, module );

	internal static string KeyForIdentity( string identity, string key, PassModule module ) => CompileCache.Hash( $"{Format}|{identity}|{key}|{module.Text}" );

	internal static string Place( string folder, string key, PassModule module, bool legacy = false ) =>
		Path.Combine( folder, $"{Path.GetFileNameWithoutExtension( module.Path )}.{CompileCache.Hash( $"{Path.GetFullPath( module.Path ).ToLowerInvariant()}|{key}{(!legacy && module.IsGenericForm ? "|generic" : "")}" )[..16].ToLowerInvariant()}.bin" );

	public static CompiledPassStage Load( string folder, IReadOnlyList<SlangOutput> offline, DependencyPaths paths, string slangDirectory, string key, PassModule module )
	{
		var full = Key( slangDirectory, key, module );
		CompiledPassStage Read( ReadOnlyMemory<byte> bytes, bool fromOffline ) => ShaderCacheFile.TryRead( bytes, fromOffline ? "" : full, paths.Resolve, ( r, dependencies ) => ShaderBinary.ReadPassStage( r, dependencies, fromOffline ), out var stage ) ? stage : null;
		foreach ( var output in offline )
		{
			if ( output.TryGet( full, out var bytes ) && Read( bytes, true ) is { } compiled ) return compiled;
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
