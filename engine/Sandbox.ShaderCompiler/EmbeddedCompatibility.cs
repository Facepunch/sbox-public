using System.Text;
using System.Text.RegularExpressions;

namespace Sandbox.ShaderCompiler;

/// <summary>
/// Adapts embedded package shader source for the engine's legacy includes. The compatibility declarations live in
/// <c>sbox/embedded.slangh</c> and <c>sbox/embedded_end.slangh</c>.
/// </summary>
public static partial class EmbeddedCompatibility
{
	/// <summary>
	/// Map package-declared engine buffers to their headers. ViewEnvironment preserves the member names of the five
	/// legacy environment buffers.
	/// </summary>
	static readonly Dictionary<string, string> EngineCbuffers = new( StringComparer.Ordinal )
	{
		["PerViewConstantBuffer_t"] = "common.fxc",
		["PerViewConstantBufferVR_t"] = "common/ViewEnvironment.hlsl",
		["ViewLightingConfigV2"] = "common/ViewEnvironment.hlsl",
		["DirectionalLightCB"] = "common/ViewEnvironment.hlsl",
		["ClusteredLightingConstants"] = "common/ViewEnvironment.hlsl",
		["FogConstants"] = "common/ViewEnvironment.hlsl",
	};

	/// <summary>
	/// Samplers supplied to every pass module through <c>sbox/samplers.slangh</c>.
	/// </summary>
	public static readonly string[] EngineSamplers =
	[
		"g_sDefault", "g_sAniso", "g_sBilinearClamp", "g_sBilinearWrap", "g_sBilinearMirror", "g_sTrilinearWrap", "g_sTrilinearClamp",
		"g_sTrilinearMirror", "g_sTrilinearBorder", "g_sPointBorder", "g_sPointClamp", "g_sPointWrap", "g_sPointMirror",
	];

	/// <summary>
	/// Fallback headers for includes missing from a package. A packaged header takes precedence.
	/// </summary>
	static readonly Dictionary<string, string> StandIns = new( StringComparer.OrdinalIgnoreCase )
	{
		["environmentsystems/shaders/tonemap_exempt.hlsl"] = "tonemap_exempt.slangh",
		["materials/shaders/void_infection.hlsl"] = "void_infection.slangh",
	};

	/// <summary>
	/// Adapt one program to the engine's includes. <paramref name="found"/> checks for a real header before substituting
	/// a stand-in. A null callback treats those headers as missing. Each substitution emits a <see cref="PassConverter.NotePrefix"/> note.
	/// </summary>
	public static string Apply( string body, Func<string, bool> found = null )
	{
		body = EngineCbuffersOnce( body );
		body = PreprocessorBooleans( body );

		body = IncludeLine().Replace( body, m =>
		{
			var path = m.Groups["path"].Value.Replace( '\\', '/' );
			if ( !StandIns.TryGetValue( path, out var standIn ) || found?.Invoke( path ) == true ) return m.Value;
			return $"{PassConverter.NotePrefix}{path} isn't there: a stand-in that reads as it does and does nothing (sbox/standins/{standIn})\n{m.Groups["lead"].Value}#include \"sbox/standins/{standIn}\"";
		} );

		// Use the engine's descriptor sets at the original declaration site.
		body = DescriptorSetDeclaration().Replace( body, m => $"#include \"common.fxc\" // {m.Groups["name"].Value}, declared by the engine" );

		body = SamplerDeclaration().Replace( body, m => Array.IndexOf( EngineSamplers, m.Groups["name"].Value ) >= 0 ? $"// {m.Groups["name"].Value}: declared by the engine" : m.Value );

		// Tools read texture attributes from the compiled file. The pixel headers already declare the common ones.
		body = TextureAttributeLine().Replace( body, m => $"/* {m.Groups["name"].Value}: the compiled file's */" );

		// HLSL classes have value semantics. Slang classes are reference types.
		body = ClassKeyword().Replace( body, "struct" );

		// Adding zero disambiguates a comparison followed by a cast from Slang's generic argument syntax.
		body = GreaterThanCast().Replace( body, "> 0 + (${type})" );

		// Map the shader's front-face input to the shared pixel input. A shader that handles back faces itself must keep
		// the engine from flipping the normals a second time.
		var turnsFaces = false;
		body = PixelInputStruct().Replace( body, s => OwnFrontFace().Replace( s.Value, d =>
		{
			turnsFaces = true;
			return d.Groups["name"].Value == "face" ? "" : $"#define {d.Groups["name"].Value} face";
		} ) );

		if ( FrontFaceUse().IsMatch( body ) && !FrontFaceDeclaration().IsMatch( body ) )
		{
			body = PixelInputInclude().Replace( body, m => m.Value + FrontFaceMember, 1 );
			turnsFaces = true;
		}

		if ( turnsFaces ) body = "#define SBOX_TURNS_BACK_FACES\n" + body;

		// VFX treats an undefined feature as zero in #if. Engine includes can also use it in expressions that require a definition.
		body = FeatureAsCombo().Replace( body, m => $"{m.Groups["lead"].Value}#ifndef {m.Groups["feature"].Value}\n{m.Groups["lead"].Value}#define {m.Groups["feature"].Value} 0 // no program's combo: 0, as vfx's #if read it\n{m.Groups["lead"].Value}#endif\n{m.Value}" );

		if ( BinnedLightBufferUse().IsMatch( body ) && !BinnedLightBufferDeclaration().IsMatch( body ) ) body = "#define BinnedLightBuffer BinnedLightBufferV2\n" + body;

		// The merged cluster buffers start with the legacy light lists in their original layout.
		body = ClusterLightListAttribute().Replace( body, m => $"Attribute( \"ClusterItem{m.Groups["list"].Value}\" )" );

		// Each terrain instance draws one clipmap block. Forward the instance ID so the helper can position its vertices.
		if ( TerrainSingleMeshCall().IsMatch( body ) && !TerrainSingleMeshDeclaration().IsMatch( body ) && VertexInputStruct().IsMatch( body ) )
		{
			body = VertexInputStruct().Replace( body, m => m.Value + "\n\tuint EmbeddedInstanceId : SV_InstanceID < Semantic( InstanceTransformUv ); >;", 1 );
			body = TerrainSingleMeshCall().Replace( body, m => $"Terrain_ClipmapSingleMesh( {m.Groups["input"].Value}.EmbeddedInstanceId, {m.Groups["input"].Value}." );
		}

		// Some packaged shaders rely on common/pixel.hlsl to supply their material inputs.
		if ( UsesCommonInputs( body ) ) body = PixelInclude().Replace( body, m => $"{m.Groups["lead"].Value}#include \"common/utils/Material.CommonInputs.hlsl\" // common/pixel.hlsl's once\n{m.Value}" );

		var end = new StringBuilder();
		end.Append( '\n' );
		if ( PcfDiscUse().IsMatch( body ) && !PcfDiscDeclaration().IsMatch( body ) ) end.Append( "#define SBOX_EMBEDDED_PCF_DISCS\n" );
		if ( TextureFilteringUse().IsMatch( body ) && !TextureFilteringDeclaration().IsMatch( body ) && !body.Contains( "Material.CommonInputs.hlsl", StringComparison.OrdinalIgnoreCase ) )
			end.Append( "#define SBOX_EMBEDDED_TEXTURE_FILTERING\n" );
		if ( ExtraDataFromInput().Match( body ) is { Success: true } extra && Regex.IsMatch( body, $@"\b(?:VS_INPUT|VertexInput)\s+{extra.Groups["arg"].Value}\b" ) )
			end.Append( "#define SBOX_EMBEDDED_EXTRA_DATA_FROM_INPUT\n" );
		if ( !body.Contains( "g_nMorphTextureAtlasWidth", StringComparison.Ordinal ) ) end.Append( "#define SBOX_EMBEDDED_MORPH_ATLAS_WIDTH\n" );
		if ( InvProjectPositionUse().IsMatch( body ) && !InvProjectPositionDeclaration().IsMatch( body ) ) end.Append( "#define SBOX_EMBEDDED_INV_PROJECT_POSITION\n" );
		if ( MaterialFromSamples().IsMatch( body ) ) end.Append( "#define SBOX_EMBEDDED_MATERIAL_FROM_SAMPLES\n" );
		if ( DynamicLightUse().IsMatch( body ) && !DynamicLightDeclaration().IsMatch( body ) ) end.Append( "#define SBOX_EMBEDDED_DYNAMIC_LIGHT\n" );
		if ( ShadowFrustaUse().IsMatch( body ) ) end.Append( "#define SBOX_EMBEDDED_LIGHT_SHADOW_FRUSTA\n" );
		if ( InstancingMatrixUse().IsMatch( body ) && !InstancingMatrixDeclaration().IsMatch( body ) ) end.Append( "#define SBOX_EMBEDDED_INSTANCING_MATRIX\n" );
		if ( body.Contains( ".EmbeddedInstanceId, ", StringComparison.Ordinal ) ) end.Append( "#define SBOX_EMBEDDED_TERRAIN_SINGLE_MESH\n" );
		end.Append( "#include \"sbox/embedded_end.slangh\"\n" );
		return body + end;
	}

	/// <summary>
	/// DXC treats boolean literals in preprocessor conditions as 1 and 0. Slang treats them as undefined identifiers.
	/// </summary>
	static string PreprocessorBooleans( string body )
	{
		var conditions = ConditionLine().Matches( body );
		if ( conditions.Count == 0 ) return body;

		body = ConditionLine().Replace( body, m => BooleanWord().Replace( m.Value, b => b.Value == "true" ? "1" : "0" ) );
		return BooleanDefine().Replace( body, m =>
		{
			var name = m.Groups["name"].Value;
			if ( !conditions.Any( c => Regex.IsMatch( c.Value, $@"\b{name}\b" ) ) ) return m.Value;
			return m.Groups["lead"].Value + (m.Groups["value"].Value == "true" ? "1" : "0");
		} );
	}

	[GeneratedRegex( @"(?<=^|\n)[ \t]*#[ \t]*(?:el)?if\b[^\n]*" )]
	private static partial Regex ConditionLine();

	[GeneratedRegex( @"\b(?:true|false)\b" )]
	private static partial Regex BooleanWord();

	// An object-like define whose whole value is true or false, on its own line
	[GeneratedRegex( @"(?<=^|\n)(?<lead>[ \t]*#[ \t]*define[ \t]+(?<name>\w+)[ \t]+)(?<value>true|false)(?=[ \t]*(?:\r?\n|$))" )]
	private static partial Regex BooleanDefine();

	/// <summary>Material.CommonInputs.hlsl's declarations, which older engines' common/pixel.hlsl made for every shader.</summary>
	static readonly string[] CommonInputs = ["g_tColor", "g_tNormal", "g_tRma", "g_flTintColor"];

	/// <summary>
	/// Whether the text reads one of <see cref="CommonInputs"/> it doesn't declare, through common/pixel.hlsl without
	/// Material.CommonInputs.hlsl or CUSTOM_MATERIAL_INPUTS.
	/// </summary>
	static bool UsesCommonInputs( string body )
	{
		if ( !PixelInclude().IsMatch( body ) || body.Contains( "Material.CommonInputs.hlsl", StringComparison.OrdinalIgnoreCase ) || body.Contains( "CUSTOM_MATERIAL_INPUTS", StringComparison.Ordinal ) ) return false;
		return CommonInputs.Any( name => Regex.IsMatch( body, $@"\b{name}\b" ) && !Regex.IsMatch( body, $@"\b(?:Texture2D|float[34])\s+{name}\b|\bCreateTexture2D\w*\(\s*{name}\s*\)" ) );
	}

	[GeneratedRegex( @"(?<=^|\n)(?<lead>[ \t]*)#[ \t]*include[ \t]+""common/pixel\.hlsl""" )]
	private static partial Regex PixelInclude();

	[GeneratedRegex( @"(?<=^|\n)(?<lead>[ \t]*)#[ \t]*include[ \t]+""(?<path>[^""\n]+)""" )]
	private static partial Regex IncludeLine();

	/// <summary>
	/// The package's copies of the engine's cbuffers replaced by the engine's include, so each member is declared once and
	/// binds where the engine fills it. The preprocessor lines inside a copy (its <c>#define</c> shorthands) stay.
	/// </summary>
	static string EngineCbuffersOnce( string body )
	{
		var text = new StringBuilder( body.Length );
		var at = 0;
		foreach ( Match m in CbufferStart().Matches( body ) )
		{
			if ( m.Index < at || !EngineCbuffers.TryGetValue( m.Groups["name"].Value, out var include ) ) continue;
			var open = m.Index + m.Length - 1;
			var close = Close( body, open );
			if ( close < 0 ) continue;

			var after = close + 1;
			while ( after < body.Length && body[after] is ' ' or '\t' ) after++;
			if ( after < body.Length && body[after] == ';' ) after++;

			text.Append( body, at, m.Index - at );
			text.Append( "#include \"" ).Append( include ).Append( "\" // " ).Append( m.Groups["name"].Value ).Append( ", declared by the engine\n" );
			foreach ( var line in body[(open + 1)..close].Split( '\n' ) )
			{
				if ( line.TrimStart().StartsWith( '#' ) ) text.Append( line.TrimEnd( '\r' ) ).Append( '\n' );
			}

			at = after;
		}

		text.Append( body, at, body.Length - at );
		return text.ToString();
	}

	/// <summary>The brace closing the one at <paramref name="open"/>, past comments; -1 when there's none.</summary>
	static int Close( string text, int open )
	{
		var depth = 0;
		for ( int i = open; i < text.Length; i++ )
		{
			if ( text[i] == '/' && i + 1 < text.Length && text[i + 1] == '/' )
			{
				i = text.IndexOf( '\n', i );
				if ( i < 0 ) return -1;
				continue;
			}

			if ( text[i] == '/' && i + 1 < text.Length && text[i + 1] == '*' )
			{
				i = text.IndexOf( "*/", i + 2, StringComparison.Ordinal );
				if ( i < 0 ) return -1;
				i++;
				continue;
			}

			if ( text[i] == '{' ) depth++;
			else if ( text[i] == '}' && --depth == 0 ) return i;
		}

		return -1;
	}

	[GeneratedRegex( @"(?<=^|\n)[ \t]*cbuffer[ \t]+(?<name>\w+)[^{;\n]*\s*\{" )]
	private static partial Regex CbufferStart();

	// A file-scope declaration of one of common.fxc's descriptor sets on its own line
	[GeneratedRegex( @"(?<=^|\n)[ \t]*ExternalDescriptorSet[ \t]+(?<name>g_globalLateBoundBindlessSet|g_viewSet)[ \t]+Slot[ \t]+\d+[ \t]*;" )]
	private static partial Regex DescriptorSetDeclaration();

	// A file-scope sampler declaration on its own line, with its annotations (which hold semicolons)
	[GeneratedRegex( @"(?<=^|\n)[ \t]*SamplerState[ \t]+(?<name>\w+)\s*(?:<[^>]*>)?\s*;" )]
	private static partial Regex SamplerDeclaration();

	[GeneratedRegex( @"(?<!\benum\s+)\bclass(?=\s+\w+\s*[:{\n])" )]
	private static partial Regex ClassKeyword();

	// A comparison's > (not ->, >>, >= or the close of a template's arguments before a name) and a C cast to a scalar
	[GeneratedRegex( @"(?<=[\w\)\]]\s*)(?<![-=<>])>(?![>=])\s*\(\s*(?<type>int|uint|float|half)\s*\)" )]
	private static partial Regex GreaterThanCast();

	[GeneratedRegex( @"\bPCFDiscSamples(?:5|12|29)\b" )]
	private static partial Regex PcfDiscUse();

	[GeneratedRegex( @"\bfloat2\s+PCFDiscSamples(?:5|12|29)\s*\[" )]
	private static partial Regex PcfDiscDeclaration();

	const string FrontFaceMember = "#if ( PROGRAM == VFX_PROGRAM_PS )\n#define bIsFrontFace face\n#endif\n";

	// A pixel input struct built on the engine's (no braces inside it), and a front-face member a shader declared in it
	[GeneratedRegex( @"\bstruct\s+PixelInput\s*\{[^{}]*?#include\s+""common/pixelinput\.hlsl""[^{}]*\}" )]
	private static partial Regex PixelInputStruct();

	[GeneratedRegex( @"\bbool\s+(?<name>\w+)\s*:\s*SV_IsFrontFace\s*;" )]
	private static partial Regex OwnFrontFace();

	[GeneratedRegex( @"\.\s*bIsFrontFace\b" )]
	private static partial Regex FrontFaceUse();

	[GeneratedRegex( @"(?:\bbool\s+|#define\s+)bIsFrontFace\b" )]
	private static partial Regex FrontFaceDeclaration();

	[GeneratedRegex( @"\bstruct\s+PixelInput\s*\{[^}]*?#include\s+""common/pixelinput\.hlsl""[^\n]*\n" )]
	private static partial Regex PixelInputInclude();

	// GetExtraPerInstanceShaderData called with a variable (an older engine took the vertex input) rather than a member
	[GeneratedRegex( @"\bGetExtraPerInstanceShaderData\(\s*(?<arg>\w+)\s*\)" )]
	private static partial Regex ExtraDataFromInput();

	[GeneratedRegex( @"\bInvProjectPosition\s*\(" )]
	private static partial Regex InvProjectPositionUse();

	[GeneratedRegex( @"\bfloat3\s+InvProjectPosition\s*\(" )]
	private static partial Regex InvProjectPositionDeclaration();

	// Material::From given its samples (an older engine's overload), not only the pixel input
	[GeneratedRegex( @"\bMaterial::From\s*\(\s*\w+\s*," )]
	private static partial Regex MaterialFromSamples();

	[GeneratedRegex( @"\bTextureAttribute\(\s*(?<name>\w+)\s*,[^;\n]*\)\s*;" )]
	private static partial Regex TextureAttributeLine();

	/// <summary>Light's lookups by their older name, DynamicLight.</summary>
	[GeneratedRegex( @"\bDynamicLight\s*::" )]
	private static partial Regex DynamicLightUse();

	[GeneratedRegex( @"\b(?:struct|class|typedef|typealias)\s+(?:\w+\s+)?DynamicLight\b" )]
	private static partial Regex DynamicLightDeclaration();

	// A combo's name defined as a feature's, on its own line
	[GeneratedRegex( @"(?<=^|\n)(?<lead>[ \t]*)#[ \t]*define[ \t]+S_\w+[ \t]+(?<feature>F_\w+)[ \t]*(?=\r?\n)" )]
	private static partial Regex FeatureAsCombo();

	[GeneratedRegex( @"\bBinnedLightBuffer\b" )]
	private static partial Regex BinnedLightBufferUse();

	[GeneratedRegex( @"\bStructuredBuffer\s*<[^>]*>\s*BinnedLightBuffer\b|#define\s+BinnedLightBuffer\b" )]
	private static partial Regex BinnedLightBufferDeclaration();

	[GeneratedRegex( @"\bAttribute\s*\(\s*""ClusterLight(?<list>Counts|Indices)""\s*\)" )]
	private static partial Regex ClusterLightListAttribute();

	/// <summary>An older BinnedLight's shadow frusta, each light with its own.</summary>
	[GeneratedRegex( @"\.\s*NumShadowFrusta\s*\(" )]
	private static partial Regex ShadowFrustaUse();

	// Legacy instancing overload taking a vertex input.
	[GeneratedRegex( @"\bCalculateInstancingObjectToWorldMatrix\(\s*\w+\s*\)" )]
	private static partial Regex InstancingMatrixUse();

	[GeneratedRegex( @"\bfloat3x4\s+CalculateInstancingObjectToWorldMatrix\s*\(" )]
	private static partial Regex InstancingMatrixDeclaration();

	// The single mesh's placement called with the vertex input's member, the first argument
	[GeneratedRegex( @"\bTerrain_ClipmapSingleMesh\(\s*(?<input>\w+)\s*\." )]
	private static partial Regex TerrainSingleMeshCall();

	[GeneratedRegex( @"\bfloat3\s+Terrain_ClipmapSingleMesh\s*\(" )]
	private static partial Regex TerrainSingleMeshDeclaration();

	[GeneratedRegex( @"\bstruct\s+VertexInput\s*\{" )]
	private static partial Regex VertexInputStruct();

	[GeneratedRegex( @"\bTextureFiltering\b" )]
	private static partial Regex TextureFilteringUse();

	[GeneratedRegex( @"\bSamplerState\s+TextureFiltering\b" )]
	private static partial Regex TextureFilteringDeclaration();
}
