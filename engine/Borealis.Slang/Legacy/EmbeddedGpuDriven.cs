using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Borealis.Slang;

/// <summary>
/// Generate GPU-driven vertex and pixel stages from the CPU-driven stage of an embedded shader. Vertex and instance IDs
/// select the geometry and draw records, and the stage sees <c>SV_VertexID</c> and <c>SV_InstanceID</c> relative to the
/// draw's base, as the CPU-driven draw has them. The pixel stage reads constants and texture slots from the material record
/// and baked lighting from the draw's lighting record. Unsupported stages fall back to CPU-driven draws.
/// </summary>
public static partial class EmbeddedGpuDriven
{
	/// <summary>The line the converter puts in a module's vertex and pixel programs when it gets this GPU-driven form.</summary>
	public const string Line = "GpuDrivenVariant( 1 ); // generated from the stage's own code (EmbeddedGpuDriven)";

	/// <summary>A material texture's register in the description: this plus its word in the material record.</summary>
	public const int TextureRegister = 1024;

	/// <summary><c>BOREALIS_GPU_DRIVEN_MATERIAL_PER_DRAW_ID</c>: set, the pixel stage reads the bucket's material record.</summary>
	const int MaterialPerDrawId = 0x10001;

	/// <summary>The define a generated GPU-driven compile has, which also puts Slang's bindless heap in <see cref="HeapSet"/>.</summary>
	public const string Define = "BOREALIS_EMBEDDED_GPU_DRIVEN";

	/// <summary>The descriptor set Slang's bindless heap is compiled in, before <see cref="MoveHeap"/>: one no stage uses.</summary>
	internal const int HeapSet = 7;

	/// <summary>
	/// The compiled code's bindless heap (its sampled images, binding 2 of <see cref="HeapSet"/>) moved to the bindless set's
	/// texture array, t16 of set 4 (binding 62 after vfx's t shift of 46, <see cref="SlangRequest"/>), where every texture's
	/// slot is: declared there in the source, the compile aliases it with the include's array, which Slang doesn't survive.
	/// </summary>
	internal static byte[] MoveHeap( byte[] spirv ) => Spirv.MoveBinding( spirv, HeapSet, 2, 4, 62 );

	/// <summary>Whether a module's stages get this GPU-driven form (the converter put <see cref="Line"/> in them).</summary>
	public static bool Generates( string module ) => module?.Contains( Line, StringComparison.Ordinal ) ?? false;

	/// <summary>
	/// Why a compiled shader's embedded programs get no GPU-driven form, or null when they do: a mesh material's vertex and
	/// pixel programs, without a compute program or a geometry or tessellation program (dropped, so the CPU-driven draw isn't
	/// the shader's either), and with a <c>MainVs</c> that takes no system values but <c>SV_VertexID</c> and
	/// <c>SV_InstanceID</c> (a shader building its geometry from its own buffers by them).
	/// </summary>
	public static string Refuse( IReadOnlyDictionary<string, string> programs )
	{
		if ( !programs.TryGetValue( "VFX_PROGRAM_VS", out var vertex ) || !programs.ContainsKey( "VFX_PROGRAM_PS" ) ) return "it has no vertex and pixel programs";
		if ( programs.ContainsKey( "VFX_PROGRAM_CS" ) ) return "it has a compute program";
		foreach ( var program in new[] { "GS", "HS", "DS" } )
		{
			if ( programs.ContainsKey( "VFX_PROGRAM_" + program ) ) return $"it has a {program} program";
		}

		var entries = EntryDefinition( "MainVs" ).Matches( vertex );
		if ( entries.Count == 0 ) return "its vertex program's MainVs isn't found";
		foreach ( Match entry in entries )
		{
			foreach ( Match value in SystemValue().Matches( entry.Groups["parameters"].Value ) )
			{
				if ( !DrawId().IsMatch( value.Value ) ) return $"its MainVs reads a system value a GPU-driven draw has no value for ({value.Value.TrimStart( ':' ).Trim()})";
			}
		}

		return null;
	}

	/// <summary>
	/// Whether a converted module's code names <c>SV_VertexID</c> or <c>SV_InstanceID</c> anywhere: its GPU-driven vertex
	/// stage may read them (a parameter, or a member of its input struct), so its draws suit only unculled calls.
	/// </summary>
	public static bool ReadsDrawIds( string module ) => module is not null && DrawId().IsMatch( module );

	/// <summary>What a stage's GPU-driven form reads from its material record: the CPU-driven stage's layout.</summary>
	internal sealed class Plan
	{
		/// <summary>The CPU-driven stage it's made from.</summary>
		public CompiledStage CpuDriven { get; init; }

		/// <summary>The <c>$Globals</c> members loaded from the record, at their CPU-driven offsets.</summary>
		public IReadOnlyList<GlobalMember> Members { get; init; }

		/// <summary>The material textures and their words in the record.</summary>
		public IReadOnlyList<(ShaderBinding Binding, int Word)> Textures { get; init; }

		/// <summary>The names <see cref="Declarations"/> rewrites, for one search over a file.</summary>
		public Regex Names { get; init; }

		/// <summary>Each name's kind: a member's, or a texture's.</summary>
		public Dictionary<string, (GlobalMember Member, ShaderBinding Texture)> ByName { get; init; }
	}

	/// <summary>The macro the declaration rewrite defines beside a member's static (<see cref="Declarations"/>), which the fetch loads only under.</summary>
	static string StaticMacro( string name ) => $"__bgStatic_{name}";

	/// <summary>The record layout of a CPU-driven stage (<paramref name="cpuDriven"/>, the same stage and values without the GPU-driven define).</summary>
	internal static Plan For( CompiledStage cpuDriven )
	{
		var members = new List<GlobalMember>();
		foreach ( var member in cpuDriven.Globals?.Members ?? [] )
		{
			// The tangent format is the draw's (BorealisGpuDrivenUncompressedTangentFrame), a static already in this form
			if ( member.Attribute == "UncompressedTangentFrame" ) continue;
			// A matrix the record's writer can't encode stays a member (read, the form keeps $Globals and doesn't compile:
			// GpuDrivenGlobalsError): it writes 3x4 and 4x4 floats as they lie, and 2x2s as a 4-vector, but a 3x3 as 12 words
			// (scalar layout packs it in 9), other shapes as a 4x4 and integer ones as float bits (PassModules.Type,
			// ShaderVariant.WriteMaterialConstant)
			if ( member.Components > 4 && (member.Kind != ScalarKind.Float || member.Components is not (12 or 16)) ) continue;
			members.Add( member );
		}

		var constantWords = (cpuDriven.Globals?.Size ?? 0) / 4;
		var textures = new List<(ShaderBinding, int)>();
		foreach ( var binding in cpuDriven.Bindings )
		{
			if ( !IsMaterialTexture( binding ) ) continue;
			textures.Add( (binding, constantWords + textures.Count) );
		}

		var byName = new Dictionary<string, (GlobalMember, ShaderBinding)>( StringComparer.Ordinal );
		foreach ( var member in members ) byName[member.Name] = (member, null);
		foreach ( var (texture, _) in textures ) byName[texture.Variable] = (null, texture);
		var alternation = string.Join( '|', byName.Keys.Select( Regex.Escape ) );

		return new Plan
		{
			CpuDriven = cpuDriven,
			Members = members,
			Textures = textures,
			ByName = byName,
			Names = byName.Count == 0 ? null : Declaration( alternation ),
		};
	}

	/// <summary>A material texture: a texture binding in the stage's own sets with no <c>Attribute()</c>, not an array.</summary>
	static bool IsMaterialTexture( ShaderBinding binding ) => IsMaterialOwned( binding ) && binding.Count == 1;

	/// <summary>A texture the material owns (its own sets, no <c>Attribute()</c>), an array or not.</summary>
	static bool IsMaterialOwned( ShaderBinding binding ) =>
		binding.Kind == BindingKind.Texture && binding.Set < 4 && binding.Annotations?.Attribute is null
		&& !binding.Variable.StartsWith( "g_bindless_", StringComparison.Ordinal ) && binding.Shape != TextureShape.None;

	static readonly HashSet<string> NotTypes = ["return", "static", "const", "case", "else", "goto", "typedef", "using", "throw", "in", "out", "inout", "groupshared"];

	/// <summary>
	/// A file's text (as the compiler rewrote it for Slang) with the plan's globals declared as statics: a member's
	/// <c>float2 g_vX &lt; ... &gt;;</c> as <c>static float2 g_vX;</c>, a texture's <c>Texture2D g_tX &lt; ... &gt;;</c> (or
	/// <c>CreateTexture2D( g_tX ) &lt; ... &gt;;</c>, its sampler kept) as <c>static DescriptorHandle&lt;Texture2D&gt; g_tX;</c>.
	/// Only declarations outside any braces; lines are kept. A material constant array becomes a static too (<see cref="UniformArrays"/>).
	/// </summary>
	internal static string Declarations( string text, Plan plan )
	{
		if ( text is null ) return text;
		text = UniformArrays( text );
		if ( plan.Names is null ) return text;
		var matches = plan.Names.Matches( text );
		if ( matches.Count == 0 ) return text;

		var depths = BraceDepths( text );
		var result = new StringBuilder( text.Length + 256 );
		var at = 0;
		foreach ( Match m in matches )
		{
			if ( DepthAt( depths, m.Index ) != 0 ) continue;
			// The statement starts where the match does: no qualifier left on an earlier line (row_major, a type's first word)
			if ( !m.Groups["create"].Success && !StatementStartsAt( text, m.Index ) ) continue;
			var name = m.Groups["name"].Value;
			if ( !plan.ByName.TryGetValue( name, out var kind ) ) continue;

			string declaration;
			if ( m.Groups["create"].Success )
			{
				// CreateTexture2D( g_tX ): the texture's own sampler stays
				if ( kind.Texture is null ) continue;
				var suffix = m.Groups["suffix"].Value;
				var sampler = suffix == "WithoutSampler" ? "" : $"{(suffix == "Cmp" ? "SamplerComparisonState" : "SamplerState")} {name}_sampler; ";
				declaration = $"{sampler}static DescriptorHandle<{m.Groups["kind"].Value}> {name};";
			}
			else
			{
				var type = m.Groups["type"].Value;
				if ( NotTypes.Contains( type ) ) continue;
				if ( kind.Texture is not null )
				{
					if ( !type.StartsWith( "Texture", StringComparison.Ordinal ) ) continue;
					declaration = $"static DescriptorHandle<{type}{m.Groups["element"].Value}> {name};";
				}
				else
				{
					// The macro tells the fetch the static is there to load (Fetch); on lines of its own, so the source's lines
					// after it move down two
					declaration = $"static {type} {name};\n#define {StaticMacro( name )} 1\n";
				}
			}

			result.Append( text, at, m.Index - at ).Append( m.Groups["lead"].Value ).Append( declaration );
			// The lines the declaration took (annotations over several lines) stay
			foreach ( var c in m.ValueSpan ) if ( c == '\n' ) result.Append( '\n' );
			at = m.Index + m.Length;
		}

		if ( at == 0 ) return text;
		return result.Append( text, at, text.Length - at ).ToString();
	}

	/// <summary>
	/// A declaration of one of the names: <c>[uniform] Type[&lt;element&gt;] name [: register( ... )] [&lt; annotations &gt;];</c>
	/// at the start of a statement, or <c>CreateTexture2D[WithoutSampler|Cmp]( name ) ...;</c>.
	/// </summary>
	static Regex Declaration( string names ) => new(
		$@"(?:(?<=^|[;{{}}\n])(?<lead>[ \t]*)(?:uniform[ \t]+)?(?<type>[A-Za-z_]\w*)(?<element>[ \t]*<[ \t]*\w+[ \t]*>)?[ \t]+(?<name>{names})\b\s*(?::\s*register\s*\([^)]*\)\s*)?(?:<[^<>]*>\s*)?;"
		+ $@"|(?<lead>)\b(?<create>Create(?<kind>Texture2DArray|Texture2D|Texture3D|TextureCubeArray|TextureCube)(?<suffix>WithoutSampler|Cmp)?)\(\s*(?<name>{names})\s*\)\s*(?::\s*register\s*\([^)]*\)\s*)?(?:<[^<>]*>\s*)?;)",
		RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture );

	/// <summary>
	/// A file's <c>$Globals</c> arrays (<c>float4 g_vX[4];</c> outside any braces, no initializer, no qualifier) as statics: zero,
	/// as the CPU-driven stage reads them. The record's writer fills only reflected members, which arrays aren't, so their words in
	/// <c>$Globals</c> are always the cleared buffer's zeros; a static array zeroed (<c>= {}</c>: a static without one is
	/// undefined in SPIR-V) reads the same, and the form keeps no <c>$Globals</c>.
	/// </summary>
	internal static string UniformArrays( string text )
	{
		var matches = UniformArray().Matches( text );
		if ( matches.Count == 0 ) return text;

		var depths = BraceDepths( text );
		var result = new StringBuilder( text.Length + 64 );
		var at = 0;
		foreach ( Match m in matches )
		{
			if ( DepthAt( depths, m.Index ) != 0 || !StatementStartsAt( text, m.Index ) ) continue;
			result.Append( text, at, m.Index - at ).Append( m.Groups["lead"].Value ).Append( "static " ).Append( m.Groups["declaration"].Value ).Append( " = {};" );
			foreach ( var c in m.ValueSpan ) if ( c == '\n' ) result.Append( '\n' );
			at = m.Index + m.Length;
		}

		if ( at == 0 ) return text;
		return result.Append( text, at, text.Length - at ).ToString();
	}

	[GeneratedRegex( @"(?<=^|[;{}\n])(?<lead>[ \t]*)(?:uniform[ \t]+)?(?<declaration>(?:float|int|uint|bool|half)(?:[1-4](?:x[1-4])?)?[ \t]+\w+[ \t]*\[[^\]\n]*\](?:[ \t]*\[[^\]\n]*\])*)\s*(?::\s*register\s*\([^)]*\)\s*)?(?:<[^<>]*>\s*)?;", RegexOptions.CultureInvariant )]
	private static partial Regex UniformArray();

	/// <summary>
	/// Whether a statement starts at <paramref name="at"/>: only whitespace, comments (line or block, such as the
	/// <c>/* LightSim_Opacity_A: the compiled file's */</c> the converter leaves for an annotation), preprocessor lines and
	/// whole-line annotation calls that take no ';' (<c>TextureAttribute( RepresentativeTexture, g_tX )</c>, as graph exports
	/// write them) lie between it and the last ';', '{' or '}' before it (so a declaration split after a qualifier,
	/// "row_major\nfloat3x4 m;", isn't taken).
	/// </summary>
	static bool StatementStartsAt( string text, int at )
	{
		// The last ';', '{' or '}' outside a line comment: a comment's "0 = off; set x" doesn't end the statement before it
		var from = 0;
		for ( var i = Math.Min( at, text.Length ) - 1; i >= 0; i-- )
		{
			if ( text[i] is not (';' or '{' or '}') ) continue;
			var lineStart = text.LastIndexOf( '\n', i ) + 1;
			if ( text.AsSpan( lineStart, i - lineStart ).Contains( "//", StringComparison.Ordinal ) ) continue;
			from = i + 1;
			break;
		}

		if ( at == 0 || from >= at ) return true;
		foreach ( var line in BlockComment().Replace( text.Substring( from, at - from ), "" ).Split( '\n' ) )
		{
			var trimmed = line.Trim();
			if ( trimmed.Length == 0 || trimmed.StartsWith( '#' ) || trimmed.StartsWith( "//", StringComparison.Ordinal ) || AnnotationCall().IsMatch( trimmed ) ) continue;
			return false;
		}

		return true;
	}

	[System.Text.RegularExpressions.GeneratedRegex( @"^[A-Za-z_]\w*\s*\(.*\)$" )]
	private static partial System.Text.RegularExpressions.Regex AnnotationCall();

	[System.Text.RegularExpressions.GeneratedRegex( @"/\*.*?\*/", System.Text.RegularExpressions.RegexOptions.Singleline )]
	private static partial System.Text.RegularExpressions.Regex BlockComment();

	/// <summary>Where the brace depth changes in a text, comments and strings skipped: (position, depth after it).</summary>
	static List<(int At, int Depth)> BraceDepths( string text )
	{
		var changes = new List<(int, int)>();
		var depth = 0;
		for ( int i = 0; i < text.Length; i++ )
		{
			var c = text[i];
			if ( c == '/' && i + 1 < text.Length && text[i + 1] == '/' )
			{
				while ( i < text.Length && text[i] != '\n' ) i++;
				continue;
			}

			if ( c == '/' && i + 1 < text.Length && text[i + 1] == '*' )
			{
				var end = text.IndexOf( "*/", i + 2, StringComparison.Ordinal );
				i = end < 0 ? text.Length : end + 1;
				continue;
			}

			if ( c == '"' )
			{
				for ( i++; i < text.Length && text[i] != '"' && text[i] != '\n'; i++ )
				{
					if ( text[i] == '\\' ) i++;
				}

				continue;
			}

			if ( c == '{' ) changes.Add( (i, ++depth) );
			else if ( c == '}' ) changes.Add( (i, --depth) );
		}

		return changes;
	}

	static int DepthAt( List<(int At, int Depth)> changes, int position )
	{
		int lo = 0, hi = changes.Count - 1, depth = 0;
		while ( lo <= hi )
		{
			var mid = (lo + hi) / 2;
			if ( changes[mid].At < position )
			{
				depth = changes[mid].Depth;
				lo = mid + 1;
			}
			else
			{
				hi = mid - 1;
			}
		}

		return depth;
	}

	/// <summary>
	/// The stage's source (the module's text as rewritten for Slang) with its entry point renamed and the GPU-driven entry
	/// point and the record's loads after it. <paramref name="depth"/>: a Depth mode's pixel stage, which also writes the ids
	/// at target 1 for the visibility pass's prepass. Throws <see cref="ShaderCompileException"/> for an entry point it
	/// can't wrap.
	/// </summary>
	internal static string Entry( string source, StageKind stage, Plan plan, bool depth, string path )
	{
		var entry = stage == StageKind.Vertex ? "MainVs" : "MainPs";
		var definitions = EntryDefinition( entry ).Matches( source );
		if ( definitions.Count == 0 ) throw new ShaderCompileException( path, $"{entry}: its definition isn't found, so it has no GPU-driven form" );

		// Every definition (one per #if branch) is renamed; the wrapper takes the first's parameters, which must be all of theirs
		var first = definitions[0];
		var returns = first.Groups["returns"].Value;
		var parameters = first.Groups["parameters"].Value.Trim();
		var semantic = first.Groups["semantic"].Value.Trim();
		foreach ( Match other in definitions )
		{
			if ( other.Groups["returns"].Value != returns || Squash( other.Groups["parameters"].Value ) != Squash( parameters ) )
				throw new ShaderCompileException( path, $"{entry}: its definitions differ between branches, so it has no GPU-driven form" );
		}

		var original = "__Borealis" + entry;
		var text = new StringBuilder( source.Length + 4096 );
		var at = 0;
		foreach ( Match definition in definitions )
		{
			var name = definition.Groups["name"];
			text.Append( source, at, name.Index - at ).Append( original );
			at = name.Index + name.Length;
		}

		text.Append( source, at, source.Length - at );
		// The original keeps no [shader] of its own: the wrapper is the entry point
		var renamed = ShaderAttribute( original ).Replace( text.ToString(), "" );

		var arguments = new List<(string Type, string Name, string Semantic)>();
		foreach ( var parameter in SplitParameters( parameters ) )
		{
			var colon = parameter.IndexOf( ':' );
			var declaration = (colon >= 0 ? parameter[..colon] : parameter).Trim();
			var parameterSemantic = colon >= 0 ? parameter[(colon + 1)..].Trim() : "";
			var words = Regex.Matches( declaration, @"[\w<>]+" ).Select( w => w.Value ).Where( w => w is not ("in" or "const" or "uniform" or "nointerpolation" or "linear" or "centroid" or "noperspective" or "sample") ).ToList();
			if ( declaration.Contains( '=' ) || declaration.Contains( '[' ) || words.Count != 2 || words.Contains( "out" ) || words.Contains( "inout" ) )
				throw new ShaderCompileException( path, $"{entry}: can't wrap its parameter '{parameter}', so it has no GPU-driven form" );
			arguments.Add( (words[0], words[1], parameterSemantic) );
		}

		var epilogue = new StringBuilder();
		epilogue.Append( "\n// Generated by Borealis.Slang: this stage's GPU-driven form (EmbeddedGpuDriven, docs/reference/borealis-gpu-driven.md)\n" );
		epilogue.Append( "#include \"sbox/gpu_driven.slangh\"\n" );
		epilogue.Append( "#include \"sbox/record_offsets.slangh\"\n" );
		Lighting( epilogue );
		Fetch( epilogue, plan );

		if ( stage == StageKind.Vertex ) Vertex( epilogue, plan, returns, semantic, arguments, source, path );
		else Pixel( epilogue, returns, semantic, parameters, arguments, depth );

		return renamed + epilogue;
	}

	static string Squash( string text ) => Regex.Replace( text, @"\s+", " " ).Trim();

	/// <summary>The lighting record's words where the lightmap's and probe volume's constants read them (SURFACE_GPU_DRIVEN).</summary>
	static void Lighting( StringBuilder text )
	{
		text.Append( "static uint s_SurfaceLightingRecord = 0;\n" );
		// The instance's LOD fade (BorealisGpuDrivenFade), for a stage that dithers it itself: under BOREALIS_EMBEDDED_GPU_DRIVEN,
		// BorealisLodFadeClip( s_BorealisLodFade, vPositionSs ) once its coverage is worked out; 0 (none) in its classic form
		text.Append( "static uint s_BorealisLodFade = 0;\n" );
		text.Append( "uint4 SurfaceLightingWords( uint offset ) { return g_bindless_VertexBuffers[g_nBorealisLighting].Load4( s_SurfaceLightingRecord + offset ); }\n" );
		text.Append( "float4x3 SurfaceLightProbeVolumeWorldToLocal() { uint m = LightingRecord_ProbeVolumeWorldToLocal; " +
			"return transpose( float3x4( asfloat( SurfaceLightingWords( m ) ), asfloat( SurfaceLightingWords( m + LightingRecord_ProbeVolumeWorldToLocalStride ) ), asfloat( SurfaceLightingWords( m + 2 * LightingRecord_ProbeVolumeWorldToLocalStride ) ) ) ); }\n" );
	}

	/// <summary>The material record's loads into the statics, and the bindless lookup the texture handles read through.</summary>
	static void Fetch( StringBuilder text, Plan plan )
	{
		if ( plan.Textures.Count > 0 )
		{
			// Material texture handles can vary per pixel. MoveHeap maps their heap onto the bindless texture array.
			text.Append( "export T getDescriptorFromHandle<T>( DescriptorHandle<T> handle ) where T : IOpaqueDescriptor { return defaultGetDescriptorFromHandle( nonuniform( handle ) ); }\n" );
		}

		// Each member loads as the type its static is declared with, chosen by overload (a float2x2 is no float4): scalars and
		// vectors element by element, matrices as $Globals lays them out, which the record copies. Float matrices are SPIR-V
		// matrices, column-major in scalar layout (element r, c of an R x C matrix at ( c * R + r ) * 4); integer and bool ones
		// have no SPIR-V matrix type and lie as arrays of rows (at ( r * C + c ) * 4) whatever the compile's matrix layout
		foreach ( var (scalar, convert, columnMajor) in new[] { ("float", "asfloat", true), ("int", "asint", false), ("uint", "", false), ("bool", "0 != ", false) } )
		{
			const string material = "ByteAddressBuffer b = g_bindless_VertexBuffers[ g_nBorealisMaterials ];";
			var element = columnMajor ? "( c * R + r )" : "( r * C + c )";
			text.Append( $"void __BorealisLoadMaterial( out {scalar} value, uint nAt ) {{ {material} value = {convert}( b.Load( nAt ) ); }}\n" );
			text.Append( $"void __BorealisLoadMaterial<let N : int>( out vector<{scalar}, N> value, uint nAt ) {{ {material} [ForceUnroll] for ( int i = 0; i < N; i++ ) value[i] = {convert}( b.Load( nAt + i * 4 ) ); }}\n" );
			text.Append( $"void __BorealisLoadMaterial<let R : int, let C : int>( out matrix<{scalar}, R, C> value, uint nAt ) {{ {material} " );
			text.Append( $"[ForceUnroll] for ( int c = 0; c < C; c++ ) [ForceUnroll] for ( int r = 0; r < R; r++ ) value[r][c] = {convert}( b.Load( nAt + {element} * 4 ) ); }}\n" );
		}

		text.Append( "void __BorealisFetchMaterial( uint nOffset )\n{\n" );
		if ( plan.Members.Count > 0 || plan.Textures.Count > 0 ) text.Append( "\tByteAddressBuffer __bgMaterial = g_bindless_VertexBuffers[ g_nBorealisMaterials ];\n" );
		foreach ( var member in plan.Members )
		{
			// Undefine the specialization macro so the shader static receives the value from the material record. Only a
			// member whose declaration became a static (StaticMacro) is loaded: one left a uniform (a row_major matrix the
			// rewrite doesn't take) can't be assigned, and the form fails only if the stage reads it ($Globals)
			text.Append( $"#ifdef {member.Name}\n#undef {member.Name}\n#endif\n#ifdef {StaticMacro( member.Name )}\n" );
			text.Append( $"\t__BorealisLoadMaterial( {member.Name}, nOffset + {member.Offset} );\n" );
			text.Append( "#endif\n" );
		}

		foreach ( var (texture, word) in plan.Textures )
			text.Append( $"\t{texture.Variable} = __bgHandle( {texture.Variable}, __bgMaterial.Load( nOffset + {word * 4} ) );\n" );
		text.Append( "}\n" );
		// A handle of the static's own type (its declaration's), from the slot
		if ( plan.Textures.Count > 0 ) text.Append( "DescriptorHandle<T> __bgHandle<T : IOpaqueDescriptor>( DescriptorHandle<T> of, uint slot ) { return DescriptorHandle<T>( uint2( slot, 0 ) ); }\n" );
	}

	/// <summary>Usages in the order GPU-driven geometry records number semantics (<c>usage * 16 + index</c>).</summary>
	static readonly string[] Usages = ["POSITION", "BLENDWEIGHT", "BLENDINDICES", "NORMAL", "PSIZE", "TEXCOORD", "TANGENT", "BINORMAL", "POSITIONT", "COLOR"];

	/// <summary>
	/// The draw's system values (<c>BuiltIn</c> decorations of the CPU-driven stage): <c>SV_VertexID</c> and <c>SV_InstanceID</c>
	/// (Slang reads each as an index less its base, <c>BaseVertex</c> and <c>BaseInstance</c>), which the GPU-driven form passes
	/// on where the stage declares them (<see cref="DrawIdsOf"/>), and a draw index, which it has no value for.
	/// </summary>
	const int BuiltInVertexIndex = 42, BuiltInInstanceIndex = 43, BuiltInBaseVertex = 4424, BuiltInBaseInstance = 4425, BuiltInDrawIndex = 4426;

	static void Vertex( StringBuilder text, Plan plan, string returns, string returnsSemantic, List<(string Type, string Name, string Semantic)> arguments, string source, string path )
	{
		// Where the stage takes its vertex and instance numbers: its parameters, or members of its input structs (as the
		// terrain conversion's EmbeddedInstanceId)
		var drawIds = DrawIdsOf( source, arguments, path );
		if ( plan.CpuDriven.Spirv is { } cpuDrivenCode )
		{
			var builtIns = Spirv.BuiltIns( cpuDrivenCode );
			if ( builtIns.Contains( BuiltInDrawIndex ) ) throw new ShaderCompileException( path, "MainVs: its CPU-driven stage reads DrawIndex, which a GPU-driven draw has no value for, so it has no GPU-driven form" );
			if ( (builtIns.Contains( BuiltInVertexIndex ) || builtIns.Contains( BuiltInBaseVertex )) && !drawIds.Exists( d => !d.Instance ) )
				throw new ShaderCompileException( path, "MainVs: its CPU-driven stage reads SV_VertexID where it isn't a parameter or a member of one, so it has no GPU-driven form" );
			if ( (builtIns.Contains( BuiltInInstanceIndex ) || builtIns.Contains( BuiltInBaseInstance )) && !drawIds.Exists( d => d.Instance ) )
				throw new ShaderCompileException( path, "MainVs: its CPU-driven stage reads SV_InstanceID where it isn't a parameter or a member of one, so it has no GPU-driven form" );
		}

		var vertexId = drawIds.Exists( d => !d.Instance ) ? ", uint __bgVertexId : SV_VertexID" : "";
		var instanceId = drawIds.Exists( d => d.Instance ) ? ", uint __bgInstanceId : SV_InstanceID" : "";
		// A MainVs returning its position by its own semantic (float4 MainVs( ... ) : SV_Position) keeps it on the field
		var returnSemantic = returnsSemantic.Length > 0 ? " : " + returnsSemantic : "";
		text.Append( $"struct __BorealisVsOutput {{ nointerpolation uint Draw : BOREALIS_DRAW; nointerpolation uint2 Ids : BOREALIS_VERTEX; nointerpolation uint Fade : BOREALIS_FADE; {returns} o{returnSemantic}; }};\n" );
		text.Append( $"[shader( \"vertex\" )] __BorealisVsOutput MainVs( uint __bgVertex : SV_VulkanVertexID, uint __bgInstance : SV_VulkanInstanceID{vertexId}{instanceId} )\n{{\n" );
		text.Append( "\tuint2 __bgRecord = BorealisGpuDrivenInstance( __bgInstance );\n" );
		text.Append( "\tuint4 __bgDraw = BorealisGpuDrivenDraw( __bgRecord.y );\n" );
		text.Append( "#ifdef SBOX_TANGENT_FRAME_PER_DRAW\n\tg_bUncompressedTangentFrame = BorealisGpuDrivenUncompressedTangentFrame( __bgDraw );\n#endif\n" );
		text.Append( "\ts_SurfaceLightingRecord = ( __bgDraw.w >> 8 ) * 16;\n" );
		text.Append( "\t__BorealisFetchMaterial( __bgDraw.y );\n" );
		foreach ( var (type, name, semantic) in arguments )
		{
			if ( DrawId().IsMatch( semantic ) ) continue;
			if ( semantic.StartsWith( "SV_", StringComparison.OrdinalIgnoreCase ) ) throw new ShaderCompileException( path, $"MainVs: its parameter {name} is a system value ({semantic}), so it has no GPU-driven form" );
			text.Append( $"\t{type} {name} = {{}};\n" );
		}

		foreach ( var (target, type, instance) in drawIds )
		{
			var value = instance ? "__bgInstanceId" : "__bgVertexId";
			text.Append( target.Contains( '.' ) ? $"\t{target} = ({type}){value};\n" : $"\t{type} {target} = ({type}){value};\n" );
		}

		// Each input the CPU-driven stage reads, by its semantic
		foreach ( var input in plan.CpuDriven.Inputs )
		{
			if ( input.Field is null || !arguments.Exists( a => input.Field == a.Name || input.Field.StartsWith( a.Name + ".", StringComparison.Ordinal ) ) )
				throw new ShaderCompileException( path, $"MainVs: vertex input {input.Semantic}{input.SemanticIndex} has no field, so it has no GPU-driven form" );
			if ( input.Semantic == "TEXCOORD" && input.SemanticIndex == 13 )
			{
				text.Append( $"\t{input.Field} = __bgRecord.x;\n" );
				continue;
			}

			var usage = Array.IndexOf( Usages, input.Semantic );
			if ( usage < 0 || input.SemanticIndex >= 16 ) throw new ShaderCompileException( path, $"MainVs: vertex input {input.Field} : {input.Semantic}{input.SemanticIndex} isn't a stream semantic, so it has no GPU-driven form" );
			var isFloat = input.Kind == ScalarKind.Float;
			var convert = isFloat ? "asfloat" : input.Kind == ScalarKind.Int ? "asint" : "";
			text.Append( $"\t{input.Field} = {convert}( BorealisGpuDrivenFetch( __bgDraw.x, {usage * 16 + input.SemanticIndex}, __bgVertex, {(isFloat ? "true" : "false")} ) ).{"xyzw"[..Math.Clamp( input.Components, 1, 4 )]};\n" );
		}

		text.Append( "\t__BorealisVsOutput o;\n" );
		text.Append( $"\to.o = __BorealisMainVs( {string.Join( ", ", arguments.Select( a => a.Name ) )} );\n" );
		text.Append( "\to.Draw = __bgRecord.y;\n" );
		text.Append( "\to.Ids = BorealisGpuDrivenIds( __bgInstance, __bgVertex );\n" );
		text.Append( "\to.Fade = BorealisGpuDrivenFade( __bgInstance );\n" );
		text.Append( "\treturn o;\n}\n" );
	}

	static void Pixel( StringBuilder text, string returns, string semantic, string parameters, List<(string Type, string Name, string Semantic)> arguments, bool depth )
	{
		text.Append( $"[vk::constant_id( {MaterialPerDrawId} )] const bool __bgMaterialPerDraw = false;\n" );
		var call = $"__BorealisMainPs( {string.Join( ", ", arguments.Select( a => a.Name ) )} )";
		var inputs = "nointerpolation uint __bgDrawIndex : BOREALIS_DRAW, nointerpolation uint2 __bgIds : BOREALIS_VERTEX, nointerpolation uint __bgFade : BOREALIS_FADE" + (parameters.Length > 0 ? ", " + parameters : "");
		const string fetch = "\tuint4 __bgDraw = BorealisGpuDrivenDraw( __bgDrawIndex );\n" +
			"\ts_SurfaceLightingRecord = ( __bgDraw.w >> 8 ) * 16;\n" +
			"\ts_BorealisLodFade = __bgFade;\n" +
			"\t__BorealisFetchMaterial( __bgMaterialPerDraw ? g_nBorealisPixelMaterial : __bgDraw.z );\n";
		var returnSemantic = semantic.Length > 0 ? " : " + semantic : "";
		if ( !depth )
		{
			text.Append( $"[shader( \"pixel\" )] {returns} MainPs( {inputs} ){returnSemantic}\n{{\n{fetch}" );
			text.Append( returns == "void" ? $"\t{call};\n}}\n" : $"\treturn {call};\n}}\n" );
			return;
		}

		// Depth: the ids at target 1 after the shader's own outputs (a target 0 of 1s for a shader with none), which the
		// visibility pass's prepass reads; elsewhere the pipeline drops the output
		text.Append( "struct __BorealisPsOutput\n{\n" );
		text.Append( returns == "void" ? "\tfloat4 o : SV_Target0;\n" : $"\t{returns} o{returnSemantic};\n" );
		text.Append( "\tuint2 Id : SV_Target1;\n};\n" );
		text.Append( $"[shader( \"pixel\" )] __BorealisPsOutput MainPs( {inputs} )\n{{\n{fetch}" );
		text.Append( "\t__BorealisPsOutput o;\n" );
		text.Append( returns == "void" ? $"\to.o = 1.0;\n\t{call};\n" : $"\to.o = {call};\n" );
		text.Append( "\to.Id = uint2( __bgIds.x + 1, __bgIds.y );\n\treturn o;\n}\n" );
	}

	/// <summary>
	/// The GPU-driven form's compiled stage described as the backend reads one: checked to bind no material texture or
	/// per-draw lighting buffer, its <c>$Globals</c> the record's constants (the CPU-driven layout, in the stage's set at
	/// binding 0) and each material texture a texture binding at <see cref="TextureRegister"/> plus its word in the record.
	/// </summary>
	internal static CompiledStage Describe( CompiledStage compiled, Plan plan, StageKind stage, string path )
	{
		foreach ( var binding in compiled.Bindings )
		{
			if ( IsMaterialTexture( binding ) )
				throw new ShaderCompileException( path, $"{compiled.Entry}: material texture {binding.Variable} is declared in a form the GPU-driven rewrite doesn't read, so it has no GPU-driven form" );
			// An array of the material's textures stays bound by the bucket's first material, which every material of it would read
			if ( IsMaterialOwned( binding ) )
				throw new ShaderCompileException( path, $"{compiled.Entry}: material texture {binding.Variable}[{binding.Count}] is an array, which a material record has no slots for, so it has no GPU-driven form" );
			if ( binding.Kind == BindingKind.ConstantBuffer && binding.Variable is "BakedLightingConstantBuffer_t" or "PerBatchLightProbeVolumeConstantBuffer_t" )
				throw new ShaderCompileException( path, $"{compiled.Entry}: it declares {binding.Variable} itself, which a GPU-driven draw reads from its lighting record, so it has no GPU-driven form" );
		}

		var set = plan.CpuDriven.Globals?.Set ?? (stage == StageKind.Vertex ? 0 : 1);
		var bindings = new List<ShaderBinding>( compiled.Bindings );
		foreach ( var (texture, word) in plan.Textures ) bindings.Add( texture with { Set = set, Binding = TextureRegister + word } );

		return new CompiledStage
		{
			Stage = compiled.Stage,
			Entry = compiled.Entry,
			Spirv = compiled.Spirv,
			Bindings = bindings,
			// Retain unconverted globals so GpuDrivenGlobalsError can report them.
			Globals = compiled.Globals ?? (plan.CpuDriven.Globals is { } g ? new GlobalConstants( set, 0, g.Size, g.Members ) : null),
			Inputs = compiled.Inputs,
			Specializations = compiled.Specializations,
		};
	}

	/// <summary><c>BOREALIS_GPU_DRIVEN_DUMP=&lt;folder&gt;</c>: each GPU-driven stage's rewritten module text is written there.</summary>
	internal static void Dump( string path, StageKind stage, IReadOnlyDictionary<string, int> values, string source )
	{
		if ( Environment.GetEnvironmentVariable( "BOREALIS_GPU_DRIVEN_DUMP" ) is not { Length: > 0 } folder ) return;
		try
		{
			Directory.CreateDirectory( folder );
			var combos = string.Join( '_', values.OrderBy( v => v.Key, StringComparer.Ordinal ).Select( v => $"{v.Key}{v.Value}" ) );
			File.WriteAllText( Path.Combine( folder, $"{Path.GetFileNameWithoutExtension( path )}.{stage}.{CompileCache.Hash( combos )[..12]}.slang" ), $"// {combos}\n{source}" );
		}
		catch ( IOException )
		{
		}
	}

	/// <summary>Split a parameter list at its top-level commas.</summary>
	static IEnumerable<string> SplitParameters( string list )
	{
		var depth = 0;
		var start = 0;
		for ( int i = 0; i <= list.Length; i++ )
		{
			var c = i < list.Length ? list[i] : ',';
			if ( c is '<' or '(' or '[' ) depth++;
			if ( c is '>' or ')' or ']' ) depth--;
			if ( c != ',' || depth != 0 ) continue;
			var parameter = list[start..i].Trim();
			if ( parameter.Length > 0 && parameter != "void" ) yield return parameter;
			start = i + 1;
		}
	}

	/// <summary>An entry point's definition: return type, name, parameters (no nested parentheses), return semantic, then its body.</summary>
	static Regex EntryDefinition( string entry ) => new( $@"(?<returns>\w+)\s+(?<name>{entry})\s*\((?<parameters>[^()]*)\)\s*(?::\s*(?<semantic>\w+)\s*)?(?=\{{)", RegexOptions.CultureInvariant );

	/// <summary>A <c>[shader( "..." )]</c> attribute before the renamed entry point's definition.</summary>
	static Regex ShaderAttribute( string original ) => new( $@"\[\s*shader\s*\(\s*""\w+""\s*\)\s*\]\s*(?=\w+\s+{original}\s*\()", RegexOptions.CultureInvariant );

	/// <summary>
	/// The draw ids a vertex stage takes: <c>MainVs</c>'s parameters with <c>SV_VertexID</c> or <c>SV_InstanceID</c>, and its
	/// struct parameters' members with them (the struct as <paramref name="source"/> defines it), each as what the wrapper
	/// assigns (a parameter's name, or <c>parameter.member</c>), its type, and whether it's the instance's. A struct defined
	/// more than once (one definition an <c>#if</c> branch) whose definitions don't declare the same draw ids has no
	/// GPU-driven form: one assignment for every combo would give some of them the wrong id, or a member they don't have.
	/// </summary>
	static List<(string Target, string Type, bool Instance)> DrawIdsOf( string source, List<(string Type, string Name, string Semantic)> arguments, string path )
	{
		var ids = new List<(string Target, string Type, bool Instance)>();
		foreach ( var (type, name, semantic) in arguments )
		{
			if ( DrawId().Match( semantic ) is { Success: true } direct )
			{
				ids.Add( (name, type, direct.Groups["instance"].Success) );
				continue;
			}

			string first = null;
			foreach ( Match definition in StructDefinition( type ).Matches( source ) )
			{
				var body = definition.Groups["body"].Value;
				var found = DrawIdMember().Matches( body );
				if ( found.Any( m => Conditional( body, m.Index ) ) )
					throw new ShaderCompileException( path, $"MainVs: its input struct {type} declares SV_VertexID or SV_InstanceID inside an #if, so it has no GPU-driven form" );
				var members = found.Select( m => (Target: $"{name}.{m.Groups["name"].Value}", Type: m.Groups["type"].Value, Instance: m.Groups["instance"].Success) ).ToList();
				var signature = string.Join( ";", members.Select( m => $"{m.Target}:{m.Type}:{m.Instance}" ).Order() );
				if ( first is null )
				{
					first = signature;
					ids.AddRange( members );
				}
				else if ( signature != first )
				{
					throw new ShaderCompileException( path, $"MainVs: its input struct {type}'s definitions declare different SV_VertexID or SV_InstanceID members, so it has no GPU-driven form" );
				}
			}
		}

		return ids;
	}

	/// <summary>Whether <paramref name="at"/> in <paramref name="text"/> is inside an <c>#if</c>, <c>#ifdef</c> or <c>#ifndef</c> opened before it in the text.</summary>
	static bool Conditional( string text, int at )
	{
		var depth = 0;
		var prefix = text.AsSpan( 0, at );
		// Value matches have no groups; this regex ends at if/ifdef/ifndef (open) or endif (close).
		foreach ( var directive in Directive().EnumerateMatches( prefix ) )
			depth += prefix.Slice( directive.Index, directive.Length ).EndsWith( "endif", StringComparison.Ordinal ) ? -1 : 1;
		return depth > 0;
	}

	[GeneratedRegex( @"^[ \t]*#[ \t]*(?<kind>ifdef|ifndef|if|endif)\b", RegexOptions.Multiline )]
	private static partial Regex Directive();

	/// <summary>A struct's definition, its body without nested braces.</summary>
	static Regex StructDefinition( string type ) => new( $@"\bstruct\s+{Regex.Escape( type )}\s*\{{(?<body>[^{{}}]*)\}}", RegexOptions.CultureInvariant );

	[GeneratedRegex( @":\s*SV_\w+", RegexOptions.IgnoreCase )]
	private static partial Regex SystemValue();

	/// <summary><c>SV_VertexID</c> or <c>SV_InstanceID</c>.</summary>
	[GeneratedRegex( @"\bSV_(?:VertexID|(?<instance>InstanceID))\b", RegexOptions.IgnoreCase )]
	private static partial Regex DrawId();

	/// <summary>A struct member with <c>SV_VertexID</c> or <c>SV_InstanceID</c>: its type and name.</summary>
	[GeneratedRegex( @"(?<type>\w+)\s+(?<name>\w+)\s*:\s*SV_(?:VertexID|(?<instance>InstanceID))\b", RegexOptions.IgnoreCase )]
	private static partial Regex DrawIdMember();
}
