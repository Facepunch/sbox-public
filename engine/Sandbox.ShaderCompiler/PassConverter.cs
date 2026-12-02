using System.Text;
using System.Text.RegularExpressions;

namespace Sandbox.ShaderCompiler;

/// <summary>
/// Converts a <c>.shader</c> that isn't a material (post-processing, UI, tools, compute, the engine's fullscreen passes)
/// into a pass module (<see cref="PassModule"/>): its blocks in file order, each program's block in its
/// <c>#if ( PROGRAM == ... )</c>, <c>[shader]</c> on its entry points, the HEADER and MODES as comments, and the
/// declarations vfx reads (combos, features, render states) kept as written for the compiler to read. The code itself is
/// unchanged: vfx compiles it with Slang already.
/// </summary>
public static partial class PassConverter
{
	static readonly string[] Programs = ["VS", "PS", "CS", "GS", "HS", "DS"];

	/// <summary>
	/// Why a shader isn't converted, or null when it is: only one with no pixel or compute stage. A geometry or tessellation
	/// stage is dropped with a note (<see cref="Notes"/>), as Borealis.Vulkan draws none: the vertex stage's output goes to the
	/// pixel stage.
	/// </summary>
	public static string Refuse( string shader )
	{
		var blocks = Blocks( shader );
		if ( !blocks.Exists( b => b.Name is "PS" or "CS" ) ) return "it has no pixel or compute stage";
		return null;
	}

	/// <summary>
	/// A converted module's lines starting with this say what the conversion left out or stubbed, for the routes that read
	/// the module to log (<see cref="Notes"/>).
	/// </summary>
	public const string NotePrefix = "// compat: ";

	/// <summary>What a note of why a converted module has no GPU-driven form starts with (<see cref="EmbeddedGpuDriven.Refuse"/>).</summary>
	public const string GpuDrivenRefusedNote = "no GPU-driven form: ";

	/// <summary>The notes (<see cref="NotePrefix"/>) a converted module carries, in order.</summary>
	public static IEnumerable<string> Notes( string module ) => NoteLine().Matches( module ?? "" ).Select( m => m.Groups["note"].Value.TrimEnd( '\r' ) );

	[GeneratedRegex( @"^// compat: (?<note>[^\n]*)", RegexOptions.Multiline )]
	private static partial Regex NoteLine();

	/// <summary>The note for a dropped geometry or tessellation program.</summary>
	static string DroppedNote( string program ) => NotePrefix + program switch
	{
		"GS" => "the geometry stage (GS) is dropped: Borealis.Vulkan draws the vertex stage's primitives as they are",
		"HS" => "the hull stage (HS) is dropped: Borealis.Vulkan draws without tessellation",
		_ => "the domain stage (DS) is dropped: Borealis.Vulkan draws without tessellation",
	} + "\n";

	/// <summary>The pass module for <paramref name="shader"/>'s text, named <paramref name="name"/> in its comments.</summary>
	public static string Convert( string shader, string name )
	{
		var blocks = Blocks( shader );
		var text = new StringBuilder();
		var included = false;
		text.Append( "// " ).Append( name ).Append( ".shader as a pass module: Borealis.Vulkan draws this; the .shader stays for the other routes\n" );
		text.Append( "// and as the fallback (docs/reference/borealis-slang-materials.md, \"Pass modules\").\n" );

		foreach ( var block in blocks )
		{
			switch ( block.Name )
			{
				case "HEADER":
					foreach ( var line in Lines( block.Body ) ) text.Append( "// HEADER: " ).Append( line.Trim() ).Append( '\n' );
					break;
				case "MODES":
					foreach ( var line in Lines( block.Body ) ) text.Append( "// MODES: " ).Append( line.Trim() ).Append( '\n' );
					if ( !included ) text.Append( "\n#include \"sbox/pass.slangh\"\n" );
					included = true;
					break;
				case "FEATURES":
				case "COMMON":
				case null:
					// Code before MODES (an include of feature lines) needs the declarations' macros first
					if ( !included && Lines( block.Body ).Any( l => !l.TrimStart().StartsWith( "//", StringComparison.Ordinal ) ) )
					{
						text.Append( "\n#include \"sbox/pass.slangh\"\n" );
						included = true;
					}

					text.Append( block.Body );
					break;
				case "GS":
				case "HS":
				case "DS":
					text.Append( DroppedNote( block.Name ) );
					break;
				default:
					var program = block.Name;
					text.Append( "#if ( PROGRAM == VFX_PROGRAM_" ).Append( program ).Append( " )\n" );
					text.Append( Entries( block.Body, program ) );
					text.Append( "\n#endif // " ).Append( program ).Append( '\n' );
					break;
			}
		}

		// A shader without a MODES block still gets the header, first
		var result = text.ToString();
		if ( !result.Contains( "#include \"sbox/pass.slangh\"", StringComparison.Ordinal ) )
		{
			var at = result.IndexOf( '\n', result.IndexOf( '\n' ) + 1 ) + 1;
			result = result.Insert( at, "\n#include \"sbox/pass.slangh\"\n" );
		}

		return Regex.Replace( result.Replace( "\r\n", "\n" ), @"\n{3,}", "\n\n" );
	}

	/// <summary>
	/// A standalone module (docs/reference/borealis-standalone-modules.md) for <paramref name="shader"/>'s text: <see cref="Convert"/>'s
	/// module with its MODES as <c>Mode( ... )</c> declarations, so it describes its shader without a <c>.shader_c</c>.
	/// </summary>
	public static string ConvertStandalone( string shader, string name ) => Standalone( Convert( shader, name ), name );

	/// <summary>
	/// A converted pass module made standalone: its <c>// MODES:</c> comment lines (<c>Depth( S_MODE_DEPTH ); // ...</c>) become
	/// <c>Mode( Depth, S_MODE_DEPTH );</c> declarations after the <c>sbox/pass.slangh</c> include, which defines them, and the
	/// converter's first lines (which name the <c>.shader</c> as the fallback) say what it is now. Everything else is kept as
	/// it is; a module that's standalone already comes back unchanged. Line endings are the module's.
	/// </summary>
	public static string Standalone( string module, string name )
	{
		var crlf = module.Contains( "\r\n", StringComparison.Ordinal );
		var text = module.Replace( "\r\n", "\n" );
		if ( StandaloneModeLine().IsMatch( text ) ) return module;

		var modes = new List<string>();
		text = ModesComment().Replace( text, m =>
		{
			var arguments = m.Groups["args"].Value.Split( ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries );
			modes.Add( arguments.Length == 0 ? $"Mode( {m.Groups["name"].Value} );" : $"Mode( {m.Groups["name"].Value}, {string.Join( ", ", arguments )} );" );
			return "";
		} );

		// A MODES block of only comments (or none) is the Default mode
		if ( modes.Count == 0 ) modes.Add( "Mode( Default );" );
		text = ModesNote().Replace( text, "" );

		const string include = "#include \"sbox/pass.slangh\"\n";
		var at = text.IndexOf( include, StringComparison.Ordinal );
		if ( at < 0 ) throw new FormatException( $"{name}: no #include \"sbox/pass.slangh\"" );
		text = text.Insert( at + include.Length, "\n" + string.Join( "\n", modes ) + "\n" );

		text = ConverterNote().Replace( text, $"// {name}: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).\n" );
		text = Regex.Replace( text, @"\n{3,}", "\n\n" );
		return crlf ? text.Replace( "\n", "\r\n" ) : text;
	}

	[GeneratedRegex( @"^[ \t]*//[ \t]*MODES:[ \t]*(?<name>\w+)[ \t]*\((?<args>[^)]*)\)[^\n]*\n", RegexOptions.Multiline )]
	private static partial Regex ModesComment();

	// A MODES block's comment lines that aren't modes
	[GeneratedRegex( @"^[ \t]*//[ \t]*MODES:[^\n]*\n", RegexOptions.Multiline )]
	private static partial Regex ModesNote();

	[GeneratedRegex( @"^[ \t]*Mode\(\s*\w+", RegexOptions.Multiline )]
	private static partial Regex StandaloneModeLine();

	// Convert's first two lines
	[GeneratedRegex( @"^// \S+\.shader as a pass module: Borealis\.(?:Gpu|Vulkan) draws this; the \.shader stays for the other routes\n// and as the fallback \([^\n]*\n" )]
	private static partial Regex ConverterNote();

	/// <summary>
	/// Why a compiled shader's embedded source (each program's text, by <c>VFX_PROGRAM_*</c> name) isn't converted by
	/// <see cref="FromEmbedded"/>, or null when it is. A geometry or tessellation program is dropped, as <see cref="Refuse"/>
	/// drops its block.
	/// </summary>
	public static string RefuseEmbedded( IReadOnlyDictionary<string, string> programs )
	{
		if ( programs is null || programs.Count == 0 ) return "it has no embedded source";
		if ( !programs.ContainsKey( "VFX_PROGRAM_PS" ) && !programs.ContainsKey( "VFX_PROGRAM_CS" ) ) return "it has no pixel or compute stage";
		return null;
	}

	/// <summary>What the first line of a module <see cref="FromEmbedded"/> made says after the shader's name.</summary>
	const string EmbeddedHeading = " from the source embedded in its compiled file, as a pass module (docs/reference/borealis-pass-modules.md)";

	/// <summary>Whether <paramref name="module"/> is one <see cref="FromEmbedded"/> made: the engine's text, not an author's.</summary>
	public static bool IsFromEmbedded( string module )
	{
		if ( module is null || !module.StartsWith( "// ", StringComparison.Ordinal ) ) return false;
		var end = module.IndexOf( '\n' );
		return (end < 0 ? module : module[..end]).TrimEnd( '\r' ).EndsWith( EmbeddedHeading, StringComparison.Ordinal );
	}

	/// <summary>
	/// The pass module for a compiled shader's embedded source: each program's text (the <c>.shader</c> with the other
	/// programs' blocks blanked, its own includes expanded, as the compiler embeds it in a package's <c>.shader_c</c>) in
	/// its <c>#if ( PROGRAM == ... )</c> with <c>[shader]</c> on its entry point, and the shader's features (from the
	/// compiled file: the FEATURES block isn't in any program's text) declared first, so static combos that follow them
	/// get their ranges. <paramref name="found"/> says whether an include is there to read (<see cref="EmbeddedCompatibility.Apply(string, Func{string, bool})"/>).
	/// </summary>
	public static string FromEmbedded( IReadOnlyDictionary<string, string> programs, IEnumerable<(string Name, int Min, int Max)> features, string name, Func<string, bool> found = null )
	{
		var text = new StringBuilder();
		text.Append( "// " ).Append( name ).Append( EmbeddedHeading ).Append( '\n' );
		text.Append( "#include \"sbox/pass.slangh\"\n" );
		text.Append( "#include \"sbox/embedded.slangh\"\n" );
		foreach ( var (feature, min, max) in features ?? [] ) text.Append( "Feature( " ).Append( feature ).Append( ", " ).Append( min ).Append( ".." ).Append( max ).Append( ", \"\" );\n" );

		// A geometry or tessellation program is left out: the other programs' text has its block blanked already
		foreach ( var program in new[] { "GS", "HS", "DS" } )
		{
			if ( programs.ContainsKey( "VFX_PROGRAM_" + program ) ) text.Append( DroppedNote( program ) );
		}

		// A mesh material's vertex and pixel programs also have a GPU-driven form, made from their own code (EmbeddedGpuDriven).
		// Why one that has both doesn't is a note, which the conversion report gives a creator (ConversionReport.GpuDrivenRefused)
		var refusal = EmbeddedGpuDriven.Refuse( programs );
		var gpuDriven = refusal is null;
		// (a dropped geometry or tessellation program's own note says it already)
		var dropped = programs.ContainsKey( "VFX_PROGRAM_GS" ) || programs.ContainsKey( "VFX_PROGRAM_HS" ) || programs.ContainsKey( "VFX_PROGRAM_DS" );
		if ( refusal is not null && !dropped && programs.ContainsKey( "VFX_PROGRAM_VS" ) && programs.ContainsKey( "VFX_PROGRAM_PS" ) ) text.Append( NotePrefix ).Append( GpuDrivenRefusedNote ).Append( refusal ).Append( '\n' );

		// A post-processing pixel stage with no vertex stage (pp_caustics): its file has none to draw with, so nothing drew
		// it. It reads only what a screen quad's vertex stage gives, so it gets Graphics.Blit's
		if ( PostQuadVertexStage( programs ) is { } quad ) programs = new Dictionary<string, string>( programs ) { ["VFX_PROGRAM_VS"] = quad };

		foreach ( var (key, program) in new[] { ("VFX_PROGRAM_VS", "VS"), ("VFX_PROGRAM_PS", "PS"), ("VFX_PROGRAM_CS", "CS") } )
		{
			if ( !programs.TryGetValue( key, out var source ) ) continue;
			text.Append( "\n#if ( PROGRAM == " ).Append( key ).Append( " )\n" );
			if ( gpuDriven && program is "VS" or "PS" ) text.Append( EmbeddedGpuDriven.Line ).Append( '\n' );
			// #line names the .shader, which isn't here: includes are found from the module's folder, and the lines stay
			var body = LineDirective().Replace( source.Replace( "\r\n", "\n" ), "" );
			text.Append( Entries( EmbeddedCompatibility.Apply( body, found ), program ) );
			text.Append( "\n#endif // " ).Append( program ).Append( '\n' );
		}

		return text.ToString();
	}

	/// <summary>
	/// Programs to stand in for a compiled shader that embeds no source (an older compiler's, or one that left it out), for
	/// <see cref="FromEmbedded"/>: there's nothing to convert, so a material shader (<paramref name="material"/>) draws as a
	/// plain lit material, its colour from <paramref name="colorTexture"/> (the shader's own texture variable, so the
	/// material's texture binds to it; white without one) times the vertex colour, and any other shader (post-processing)
	/// draws nothing, leaving the frame as it was. Each says so in a note (<see cref="Notes"/>).
	/// </summary>
	public static IReadOnlyDictionary<string, string> StandIn( bool material, string colorTexture )
	{
		if ( !material )
		{
			const string declarations = """
				#include "system.fxc"
				struct VS_INPUT { float3 vPositionOs : POSITION < Semantic( PosXyz ); >; };
				struct PS_INPUT { float4 vPositionPs : SV_Position; };

				""";
			return new Dictionary<string, string>
			{
				["VFX_PROGRAM_VS"] = declarations + "PS_INPUT MainVs( VS_INPUT i ) { PS_INPUT o; o.vPositionPs = float4( i.vPositionOs.xy, 0, 1 ); return o; }\n",
				["VFX_PROGRAM_PS"] = NotePrefix + "it has no source to convert: a stand-in that draws nothing (the frame stays as it was)\n" + declarations
					+ "float4 MainPs( PS_INPUT i ) : SV_Target0 { discard; return 0; }\n",
			};
		}

		const string common = """
			#include "system.fxc"
			#include "common/shared.hlsl"
			struct VertexInput
			{
				#include "common/vertexinput.hlsl"
			};
			struct PixelInput
			{
				#include "common/pixelinput.hlsl"
			};

			""";
		var texture = colorTexture is null ? "" : $"""
			CreateInputTexture2D( TextureColor, Srgb, 8, "", "_color", "Color,10/10", Default3( 1.0, 1.0, 1.0 ) );
			Texture2D {colorTexture} < Channel( RGBA, Box( TextureColor ), Srgb ); OutputFormat( BC7 ); SrgbRead( true ); >;

			""";
		var color = colorTexture is null ? "float4( 1, 1, 1, 1 )" : $"{colorTexture}.Sample( g_sAniso, i.vTextureCoords.xy )";
		return new Dictionary<string, string>
		{
			["VFX_PROGRAM_VS"] = common + """
				#include "common/vertex.hlsl"
				PixelInput MainVs( VertexInput i )
				{
					PixelInput o = ProcessVertex( i );
					return FinalizeVertex( o );
				}

				""",
			["VFX_PROGRAM_PS"] = NotePrefix + $"it has no source to convert: a stand-in that draws a plain lit material ({(colorTexture is null ? "white" : $"colour from {colorTexture}")})\n"
				+ common + "#include \"common/pixel.hlsl\"\n" + texture + $$"""
				float4 MainPs( PixelInput i ) : SV_Target0
				{
					float4 color = {{color}};
					Material m = Material::Init( i );
					m.Albedo = color.rgb * i.vVertexColor.rgb;
					m.Opacity = color.a;
					return ShadingModelStandard::Shade( i, m );
				}

				""",
		};
	}

	/// <summary>
	/// A screen quad's vertex stage (clip-space position, the uv at <c>TEXCOORD0</c>) for a post-processing pixel stage that
	/// has none and whose <c>MainPs</c> takes only <c>SV_Position</c> and a <c>float2</c> at <c>TEXCOORD0</c>; null otherwise.
	/// </summary>
	static string PostQuadVertexStage( IReadOnlyDictionary<string, string> programs )
	{
		if ( programs.ContainsKey( "VFX_PROGRAM_VS" ) || programs.ContainsKey( "VFX_PROGRAM_CS" ) || !programs.TryGetValue( "VFX_PROGRAM_PS", out var pixel ) ) return null;
		if ( !pixel.Contains( "#include \"postprocess/", StringComparison.OrdinalIgnoreCase ) || PostQuadPixelEntry().Match( pixel ) is not { Success: true } entry ) return null;
		var parameters = entry.Groups["parameters"].Value.Split( ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries );
		if ( !parameters.All( p => Regex.IsMatch( p, @"^float4\s+\w+\s*:\s*SV_Position$", RegexOptions.IgnoreCase ) || Regex.IsMatch( p, @"^float2\s+\w+\s*:\s*TEXCOORD0$", RegexOptions.IgnoreCase ) ) ) return null;

		return NotePrefix + "it has no vertex stage: a screen quad's, as Graphics.Blit draws it\n" + """
			#include "system.fxc"
			struct VS_INPUT
			{
				float3 vPositionOs : POSITION < Semantic( PosXyz ); >;
				float2 vTexCoord : TEXCOORD0 < Semantic( LowPrecisionUv ); >;
			};
			struct PS_INPUT
			{
				float4 vPositionPs : SV_Position;
				float2 vTexCoord : TEXCOORD0;
			};
			PS_INPUT MainVs( VS_INPUT i )
			{
				PS_INPUT o;
				o.vPositionPs = float4( i.vPositionOs.xy, 0.5, 1.0 );
				o.vTexCoord = i.vTexCoord;
				return o;
			}

			""";
	}

	[GeneratedRegex( @"\bMainPs\s*\((?<parameters>[^)]*)\)\s*:\s*SV_Target0?\b" )]
	private static partial Regex PostQuadPixelEntry();

	/// <summary><c>[shader( "stage" )]</c> before each definition of the program's entry point.</summary>
	static string Entries( string body, string program )
	{
		var (entry, stage) = program switch
		{
			"VS" => ("MainVs", "vertex"),
			"PS" => ("MainPs", "pixel"),
			"CS" => ("MainCs", "compute"),
			_ => (null, null),
		};

		if ( entry is null ) return body;
		return Regex.Replace( body, $@"^(?<lead>[ \t]*)(?<sig>[^\n;]*?\b{entry}\s*\((?:[^;{{]|\n)*?\)\s*(?::\s*\w+\s*)?(?=\{{|\n\s*\{{))", m =>
			$"{m.Groups["lead"].Value}[shader( \"{stage}\" )] {m.Groups["sig"].Value}", RegexOptions.Multiline );
	}

	static IEnumerable<string> Lines( string body ) => body.Replace( "\r\n", "\n" ).Split( '\n' ).Where( l => l.Trim().Length > 0 && l.Trim() is not "{" and not "}" );

	sealed record Block( string Name, string Body );

	/// <summary>The file in order: named blocks (<c>NAME { ... }</c>, braces stripped) and the code between them (Name null).</summary>
	static List<Block> Blocks( string text )
	{
		text = text.Replace( "\r\n", "\n" );
		var blocks = new List<Block>();
		var loose = new StringBuilder();
		int i = 0;
		while ( i < text.Length )
		{
			var m = BlockStart().Match( text, i );
			if ( !m.Success || m.Index != i || !IsBlockName( m.Groups["name"].Value ) )
			{
				// Copy up to the next line, skipping comments and strings whole so braces in them don't count
				var end = SkipLine( text, i );
				loose.Append( text, i, end - i );
				i = end;
				continue;
			}

			var open = text.IndexOf( '{', m.Index + m.Length - 1 );
			var close = Matching( text, open );
			if ( loose.Length > 0 )
			{
				blocks.Add( new Block( null, loose.ToString() ) );
				loose.Clear();
			}

			blocks.Add( new Block( m.Groups["name"].Value, Dedent( text[(open + 1)..close] ) ) );
			i = close + 1;
		}

		if ( loose.Length > 0 ) blocks.Add( new Block( null, loose.ToString() ) );
		return blocks;
	}

	static bool IsBlockName( string name ) => name is "HEADER" or "MODES" or "FEATURES" or "COMMON" || Array.IndexOf( Programs, name ) >= 0;

	[GeneratedRegex( @"(?<=^|\n)[ \t]*(?<name>[A-Z]+)[ \t]*\n?[ \t]*\{", RegexOptions.Singleline )]
	private static partial Regex BlockStart();

	[GeneratedRegex( @"^[ \t]*#[ \t]*line\b[^\n]*", RegexOptions.Multiline )]
	private static partial Regex LineDirective();

	/// <summary>The end of the line starting at <paramref name="i"/>, past any block comment it opens.</summary>
	static int SkipLine( string text, int i )
	{
		while ( i < text.Length && text[i] != '\n' )
		{
			if ( text[i] == '/' && i + 1 < text.Length && text[i + 1] == '*' )
			{
				var end = text.IndexOf( "*/", i + 2, StringComparison.Ordinal );
				i = end < 0 ? text.Length : end + 2;
				continue;
			}

			if ( text[i] == '/' && i + 1 < text.Length && text[i + 1] == '/' )
			{
				var end = text.IndexOf( '\n', i );
				return end < 0 ? text.Length : end + 1;
			}

			i++;
		}

		return Math.Min( i + 1, text.Length );
	}

	/// <summary>The brace closing the one at <paramref name="open"/>, past comments and strings.</summary>
	static int Matching( string text, int open )
	{
		var depth = 0;
		for ( int i = open; i < text.Length; i++ )
		{
			var c = text[i];
			if ( c == '/' && i + 1 < text.Length && text[i + 1] == '/' )
			{
				i = text.IndexOf( '\n', i );
				if ( i < 0 ) break;
				continue;
			}

			if ( c == '/' && i + 1 < text.Length && text[i + 1] == '*' )
			{
				i = text.IndexOf( "*/", i + 2, StringComparison.Ordinal ) + 1;
				if ( i <= 0 ) break;
				continue;
			}

			// A string ends at the first quote that isn't escaped: \" and \\ are skipped as pairs
			if ( c == '"' )
			{
				for ( i++; i < text.Length && text[i] != '"'; i++ )
				{
					if ( text[i] == '\\' ) i++;
				}

				if ( i >= text.Length ) break;
				continue;
			}

			if ( c == '{' ) depth++;
			if ( c == '}' && --depth == 0 ) return i;
		}

		throw new FormatException( $"unbalanced braces from offset {open}" );
	}

	/// <summary>A block's body one tab less indented, without its first and last blank lines.</summary>
	static string Dedent( string body )
	{
		var lines = body.Split( '\n' ).ToList();
		while ( lines.Count > 0 && lines[0].Trim().Length == 0 ) lines.RemoveAt( 0 );
		while ( lines.Count > 0 && lines[^1].Trim().Length == 0 ) lines.RemoveAt( lines.Count - 1 );
		var indented = lines.Where( l => l.Trim().Length > 0 ).ToList();
		var tab = indented.Count > 0 && indented.All( l => l.StartsWith( '\t' ) );
		return string.Join( '\n', lines.Select( l => tab && l.StartsWith( '\t' ) ? l[1..] : l ) ) + "\n";
	}
}
