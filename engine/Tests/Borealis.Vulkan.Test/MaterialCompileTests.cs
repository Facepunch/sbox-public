using Borealis.Backend;
using Borealis.Source2;
using Borealis.Slang;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// Materials of shaders only a module describes (<see cref="MaterialInputs"/>, <see cref="MaterialCompile"/>): the input
/// textures and made textures read from the module for the material's features, the <c>.vmat</c>'s values typed as
/// KeyValues types them, and the data and texture definitions written as the native material compiler writes them.
/// Compiles nothing; no device.
/// </summary>
[TestClass]
public class MaterialCompileTests
{
	static string Shaders()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		if ( core is null ) Missing.Content( "No core shaders" );
		return Path.Combine( core, "shaders" );
	}

	static PassModule Module( string name )
	{
		var shaders = Shaders();
		return PassModule.Read( Path.Combine( shaders, name + ".shader" ), [shaders] );
	}

	/// <summary>
	/// A texture declared and sampled in a pixel stage only <c>F_A=1 F_B=0</c> has (its features' static combos under
	/// <c>#if ( S_A &amp;&amp; !S_B )</c>, no entry with every feature at either end): a fresh module, which no draw has asked for that
	/// stage, reads it for a material that selects those features, and not for one that doesn't.
	/// </summary>
	[TestMethod]
	public void InputsOfAStageOnlySomeFeaturesHave()
	{
		var shaders = Shaders();
		var folder = Path.Combine( Path.GetTempPath(), "borealis-material-between-test-" + Guid.NewGuid().ToString( "N" ) );
		Directory.CreateDirectory( folder );
		try
		{
			var path = Path.Combine( folder, "material_between.shader" );
			File.WriteAllText( path, """
				#include "sbox/pass.slangh"
				Mode( Default );
				Feature( F_A, 0..1 );
				Feature( F_B, 0..1 );
				struct VS_INPUT { float3 vPositionSs : POSITION < Semantic( PosXyz ); >; };
				struct PS_INPUT { float4 vPositionPs : SV_Position; };
				#if ( PROGRAM == VFX_PROGRAM_VS )
				[shader( "vertex" )] PS_INPUT MainVs( const VS_INPUT i ) { PS_INPUT o; o.vPositionPs = float4( i.vPositionSs, 1 ); return o; }
				#endif
				#if ( PROGRAM == VFX_PROGRAM_PS )
				StaticCombo( S_A, F_A, Sys( ALL ) );
				StaticCombo( S_B, F_B, Sys( ALL ) );
				#if ( S_A && !S_B )
				CreateInputTexture2D( TextureBetween, Srgb, 8, "", "_color", "Color", Default3( 1.0, 1.0, 1.0 ) );
				Texture2D g_tBetween < Channel( RGB, Box( TextureBetween ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
				SamplerState g_sBetween;
				[shader( "pixel" )] float4 MainPs( PS_INPUT i ) : SV_Target0 { return g_tBetween.Sample( g_sBetween, i.vPositionPs.xy ); }
				#endif
				#endif
				""" );

			var selected = MaterialInputs.Read( PassModule.Read( path, [shaders] ), new Dictionary<string, int> { ["F_A"] = 1 } );
			Assert.IsTrue( selected.Textures.Any( t => t.Name == "g_tBetween" ), string.Join( ", ", selected.Textures.Select( t => t.Name ) ) );
			Assert.IsTrue( selected.Inputs.ContainsKey( "TextureBetween" ) );

			var other = MaterialInputs.Read( PassModule.Read( path, [shaders] ), new Dictionary<string, int> { ["F_A"] = 1, ["F_B"] = 1 } );
			Assert.IsFalse( other.Textures.Any( t => t.Name == "g_tBetween" ), "not where the stage has no entry" );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>tools_sprite's colour texture is the one its alpha test feature picks, with that one's channels and format.</summary>
	[TestMethod]
	public void FeaturesPickTheMadeTexture()
	{
		var module = Module( "tools/tools_sprite" );

		var none = MaterialInputs.Read( module, new Dictionary<string, int> { ["F_TEXTURED"] = 1 } );
		var a = none.Textures.Single( t => t.Name.StartsWith( "g_tColor", StringComparison.Ordinal ) );
		Assert.AreEqual( "g_tColorA", a.Name );
		Assert.AreEqual( "DXT1", a.Format );
		Assert.IsTrue( a.SrgbRead );
		Assert.AreEqual( "rgb", a.Channels.Single().Channels );
		Assert.AreEqual( "Box", a.Channels.Single().Algorithm );
		CollectionAssert.AreEqual( new[] { "TextureColor" }, a.Channels.Single().Inputs.ToArray() );

		var separate = MaterialInputs.Read( module, new Dictionary<string, int> { ["F_TEXTURED"] = 1, ["F_ALPHA_TEST"] = 1 } );
		var b = separate.Textures.Single( t => t.Name.StartsWith( "g_tColor", StringComparison.Ordinal ) );
		Assert.AreEqual( "g_tColorB", b.Name );
		Assert.AreEqual( 2, b.Channels.Count );
		Assert.AreEqual( "AlphaWeighted", b.Channels[0].Algorithm );
		CollectionAssert.AreEqual( new[] { "TextureColor", "TextureTranslucency" }, b.Channels[0].Inputs.ToArray() );
		Assert.AreEqual( "a", b.Channels[1].Channels );
		Assert.IsFalse( b.Channels[1].Srgb );

		var input = separate.Inputs["TextureColor"];
		Assert.IsTrue( input.Srgb );
		Assert.AreEqual( "color", input.FileEnding );
		Assert.AreEqual( "2D", input.Type );
		Assert.AreEqual( 1f, input.Default[0] );
	}

	/// <summary>
	/// A standard material with anisotropic gloss makes the u and v roughness texture its surface reads, and a normal map of
	/// the normal alone, as complex.shader did; without it the normal map keeps the roughness in its blue.
	/// </summary>
	[TestMethod]
	public void StandardAnisotropicGlossMakesItsRoughnessTexture()
	{
		var module = Module( "standard" );

		var plain = MaterialInputs.Read( module, new Dictionary<string, int>() );
		Assert.IsFalse( plain.Textures.Any( t => t.Name == "g_tAnisoGloss" ) );
		Assert.AreEqual( "BC7", plain.Textures.Single( t => t.Name == "g_tNormal" ).Format );

		var aniso = MaterialInputs.Read( module, new Dictionary<string, int> { ["F_ANISOTROPIC_GLOSS"] = 1 } );
		var gloss = aniso.Textures.Single( t => t.Name == "g_tAnisoGloss" );
		Assert.AreEqual( "ATI2N", gloss.Format );
		Assert.AreEqual( "AnisoRoughness_RG", gloss.Channels.Single().Algorithm );
		CollectionAssert.AreEqual( new[] { "TextureNormal", "TextureRoughness" }, gloss.Channels.Single().Inputs.ToArray() );
		Assert.AreEqual( "ATI2N", aniso.Textures.Single( t => t.Name == "g_tNormal" ).Format );
	}

	/// <summary>A material's values typed as KeyValues types them, in both <c>.vmat</c> spellings, and its attribute blocks.</summary>
	[TestMethod]
	public void MaterialTextIsTypedAsKeyValues()
	{
		var quoted = VmatSource.Parse( "\"Layer0\"\n{\n\t\"shader\"\t\t\"shaders/tools/tools_sprite.shader_c\"\n\t\"F_ALPHA_TEST\"\t\t\"2\"\n\t\"g_flAlphaTestReference\"\t\t\"0.300000\"\n\t\"g_vOverrideColor\"\t\t\"[1.000000 0.5 0.000000 1.000000]\"\n\t\"TextureColor\"\t\t\"materials\\tools\\x.tga\"\n\t\"Attributes\"\n\t{\n\t\t\"tools.toolsmaterial\"\t\t\"1\"\n\t}\n}\n" );
		Assert.AreEqual( "shaders/tools/tools_sprite.shader", MaterialCompile.ShaderName( quoted.Shader ) );
		Assert.AreEqual( 2, quoted.Features["F_ALPHA_TEST"] );
		Assert.AreEqual( VmatSource.Kind.Float, VmatSource.TypeOf( quoted.Value( "g_flAlphaTestReference" ) ) );
		Assert.AreEqual( VmatSource.Kind.Vector, VmatSource.TypeOf( quoted.Value( "g_vOverrideColor" ) ) );
		Assert.AreEqual( "materials\\tools\\x.tga", quoted.Value( "TextureColor" ), "backslashes are kept" );
		Assert.AreEqual( ("tools.toolsmaterial", "1"), quoted.Attributes.Single() );

		var bare = VmatSource.Parse( "// THIS FILE IS AUTO-GENERATED\n\nLayer0\n{\n\tshader \"shaders/tools/gizmo/gizmo_line.shader\"\n\n\tF_TRANSLUCENT 1\n\t//---- Line Thickness ----\n\tg_LineThickness \"1.000\"\n\tAttributes\n\t{\n\t\ttools.toolsmaterial \"1\"\n\t}\n}" );
		Assert.AreEqual( "shaders/tools/gizmo/gizmo_line.shader", MaterialCompile.ShaderName( bare.Shader ) );
		Assert.AreEqual( 1, bare.Features["F_TRANSLUCENT"] );
		Assert.AreEqual( VmatSource.Kind.Float, VmatSource.TypeOf( bare.Value( "g_LineThickness" ) ) );
		Assert.AreEqual( "shaders/complex.shader", MaterialCompile.ShaderName( "complex.vfx" ) );
	}

	/// <summary>
	/// A tools_sprite material's data has its values and its made texture, which is defined from the material's input file
	/// (and the shader's default colour for an input it doesn't set) and named after that file.
	/// </summary>
	[TestMethod]
	public void MaterialDataAndTexturesAreWritten()
	{
		var material = VmatSource.Parse( "\"Layer0\"\n{\n\t\"shader\"\t\t\"shaders/tools/tools_sprite.shader_c\"\n\t\"F_ALPHA_TEST\"\t\t\"1\"\n\t\"F_TEXTURED\"\t\t\"1\"\n\t\"g_flAlphaTestReference\"\t\t\"0.3\"\n\t\"g_vTint\"\t\t\"[1 0.5 0 1]\"\n\t\"TextureColor\"\t\t\"materials/tools/handle_circle_color.tga\"\n\t\"Attributes\"\n\t{\n\t\t\"tools.toolsmaterial\"\t\t\"1\"\n\t}\n}\n" );
		var inputs = MaterialInputs.Read( Module( "tools/tools_sprite" ), material.Features );
		var compiled = MaterialCompile.Compile( material, "materials/tools/handle_circle.vmat", "shaders/tools/tools_sprite.shader", inputs, _ => false );

		StringAssert.Contains( compiled.Data, "m_shaderName = \"shaders/tools/tools_sprite.shader\"" );
		StringAssert.Contains( compiled.Data, "{ m_name = \"F_ALPHA_TEST\" m_nValue = 1 }" );
		StringAssert.Contains( compiled.Data, "{ m_name = \"g_flAlphaTestReference\" m_flValue = 0.3 }" );
		StringAssert.Contains( compiled.Data, "{ m_name = \"g_vTint\" m_value = [ 1.0, 0.5, 0.0, 1.0 ] }" );
		StringAssert.Contains( compiled.Data, "m_intAttributes = [ { m_name = \"tools.toolsmaterial\" m_nValue = 1 }" );

		var texture = compiled.Generated.Single();
		StringAssert.StartsWith( texture.Path, "materials/tools/handle_circle_color_tga_" );
		StringAssert.EndsWith( texture.Path, ".generated.vtex" );
		StringAssert.Contains( compiled.Data, $"{{ m_name = \"g_tColorB\" m_pValue = resource:\"{texture.Path}\" }}" );
		StringAssert.Contains( texture.Definition, "\"m_fileName\" \"string\" \"materials/tools/handle_circle_color.tga\"" );
		StringAssert.Contains( texture.Definition, "\"m_fileName\" \"string\" \"materials/default/default.tga\"", "the translucency input it doesn't set, with no default image for its ending, is the grey default image" );
		StringAssert.Contains( texture.Definition, "\"m_outputFormat\" \"string\" \"DXT5\"" );
		StringAssert.Contains( texture.Definition, "\"m_algorithm\" \"string\" \"AlphaWeighted\"" );
		CollectionAssert.AreEqual( new[] { texture.Path }, compiled.Textures.ToArray() );
	}

	/// <summary>
	/// A material records its shader's version (<c>m_shaderVersion</c>), as the <c>.shader</c>'s HEADER gave it: blendable
	/// declares 1, which its surface reads to pick the layout roughness is packed in; a module that declares none records 0.
	/// </summary>
	[TestMethod]
	public void MaterialsRecordTheirShadersVersion()
	{
		var blend = VmatSource.Parse( "Layer0 { shader \"shaders/blendable.shader\" F_MULTIBLEND 1 }" );
		var blendable = MaterialCompile.Compile( blend, "materials/x.vmat", "shaders/blendable.shader", MaterialInputs.Read( Module( "blendable" ), blend.Features ), _ => false );
		StringAssert.Contains( blendable.Data, "m_shaderVersion = 1\n" );

		var sprite = VmatSource.Parse( "Layer0 { shader \"shaders/tools/tools_sprite.shader\" }" );
		var tools = MaterialCompile.Compile( sprite, "materials/y.vmat", "shaders/tools/tools_sprite.shader", MaterialInputs.Read( Module( "tools/tools_sprite" ), sprite.Features ), _ => false );
		StringAssert.Contains( tools.Data, "m_shaderVersion = 0\n" );
	}

	/// <summary>
	/// Attributes are typed as the native material compiler typed them: the material's own int is an int and a float
	/// attribute, and a system attribute that isn't an int is kept (PhysicsSurfaceProperties, which Material.Surface reads).
	/// </summary>
	[TestMethod]
	public void AttributesAreTypedAsTheNativeCompilerTypedThem()
	{
		var material = VmatSource.Parse( "Layer0 { shader \"shaders/tools/tools_sprite.shader\" Attributes { eyes \"1\" } SystemAttributes { PhysicsSurfaceProperties \"flesh\" } }" );
		var compiled = MaterialCompile.Compile( material, "materials/x.vmat", "shaders/tools/tools_sprite.shader", MaterialInputs.Read( Module( "tools/tools_sprite" ), material.Features ), _ => false );

		StringAssert.Contains( compiled.Data, "{ m_name = \"eyes\" m_nValue = 1 }" );
		StringAssert.Contains( compiled.Data, "{ m_name = \"eyes\" m_flValue = 1.0 }" );
		StringAssert.Contains( compiled.Data, "m_stringAttributes = [ { m_name = \"PhysicsSurfaceProperties\" m_value = \"flesh\" } ]" );
		StringAssert.Contains( compiled.Data, "m_vectorAttributes = [ ]" );
	}

	/// <summary>A compiled texture the material names for the variable is used as it is, read before the material compiles.</summary>
	[TestMethod]
	public void NamedCompiledTexturesAreKept()
	{
		var material = VmatSource.Parse( "Layer0 { shader \"shaders/tools/tools_sprite.shader\" F_TEXTURED 1 g_tColorA \"materials/x.vtex_c\" }" );
		var compiled = MaterialCompile.Compile( material, "materials/x.vmat", "shaders/tools/tools_sprite.shader", MaterialInputs.Read( Module( "tools/tools_sprite" ), material.Features ), _ => false );
		Assert.AreEqual( 0, compiled.Generated.Count );
		CollectionAssert.AreEqual( new[] { "materials/x.vtex" }, compiled.Prerequisites.ToArray() );
		StringAssert.Contains( compiled.Data, "m_pValue = resource:\"materials/x.vtex\"" );
	}

	/// <summary>
	/// A surface's inputs are its MATERIAL_INPUTS block's (water_simple's, the common inputs): the made textures its fields
	/// take, the attributes evaluated with the material's features, and the representative texture (a texture attribute, the
	/// material's first) and its size (a colour's is one texel; an image's from its file).
	/// </summary>
	[TestMethod]
	public void SurfaceInputsComeFromItsMaterialInputsBlock()
	{
		var material = VmatSource.Parse( "Layer0 { shader \"shaders/water_simple.shader\" F_RENDER_BACKFACES 1 TextureColor \"[1.000000 1.000000 1.000000 0.000000]\" TextureNormal \"textures/water/water_normal.jpg\" }" );
		var inputs = MaterialInputs.Read( Module( "water_simple" ), material.Features );
		CollectionAssert.AreEquivalent( new[] { "g_tColor", "g_tNormal", "g_tRma" }, inputs.Textures.Select( t => t.Name ).ToArray() );
		Assert.AreEqual( "g_tColor", inputs.RepresentativeTexture );
		Assert.AreEqual( 1f, inputs.Attributes.Single( a => a.Name == "renderbackfaces" ).Value[0], "F_RENDER_BACKFACES ? true : false" );
		Assert.AreEqual( 0f, inputs.Attributes.Single( a => a.Name == "DoNotCastShadows" ).Value[0] );

		var compiled = MaterialCompile.Compile( material, "materials/water/x.vmat", "shaders/water_simple.shader", inputs, _ => false, _ => (512, 256) );
		StringAssert.Contains( compiled.Data, "{ m_name = \"RepresentativeTextureWidth\" m_nValue = 1 }" );
		var color = compiled.Generated.Single( t => t.Path.Contains( "color", StringComparison.OrdinalIgnoreCase ) ).Path;
		StringAssert.Contains( compiled.Data, $"m_textureAttributes = [ {{ m_name = \"RepresentativeTexture\" m_pValue = resource:\"{color}\" }} ]" );
		StringAssert.Contains( compiled.Data, "{ m_name = \"renderbackfaces\" m_nValue = 1 }" );
		Assert.AreEqual( 3, compiled.Generated.Count );
	}

	/// <summary>Image sizes from the start of PNG, TGA, PSD and JPEG files.</summary>
	[TestMethod]
	public void ImageSizesRead()
	{
		byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 1, 44, 0, 0, 0, 200];
		Assert.AreEqual( (300, 200), MaterialCompile.ImageSize( png ) );

		var tga = new byte[18];
		tga[2] = 2;
		(tga[12], tga[13], tga[14], tga[15]) = (0, 2, 128, 0);
		Assert.AreEqual( (512, 128), MaterialCompile.ImageSize( tga ) );

		var psd = new byte[26];
		"8BPS"u8.CopyTo( psd );
		(psd[16], psd[17], psd[20], psd[21]) = (1, 0, 2, 0);
		Assert.AreEqual( (512, 256), MaterialCompile.ImageSize( psd ), "height first" );

		byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 4, 0, 0, 0xFF, 0xC0, 0, 17, 8, 0, 64, 0, 96, 3, 0, 0, 0];
		Assert.AreEqual( (96, 64), MaterialCompile.ImageSize( jpeg ) );
		Assert.IsNull( MaterialCompile.ImageSize( [1, 2, 3] ) );
	}

	/// <summary>The new-shader templates compile: the material and unlit templates are surfaces, the others standalone modules.</summary>
	[TestMethod]
	public void ShaderTemplatesCompile()
	{
		var shaders = Shaders();
		var templates = Path.Combine( Path.GetDirectoryName( Path.GetDirectoryName( shaders ) ), "templates" );
		var native = EngineFolders.NativeIn( Path.GetDirectoryName( Path.GetDirectoryName( shaders ) ) );
		if ( !File.Exists( Path.Combine( native, EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );
		var compiler = new SlangCompiler( native, [shaders] );

		// Every stage started before any is waited for: the compiler runs them on its own threads, and one after another took 4 s
		var compiles = new List<System.Threading.Tasks.Task>();
		var material = compiler.CompileSurfaceAsync( Path.Combine( templates, "material.shader" ) );
		var unlit = compiler.CompileSurfaceAsync( Path.Combine( templates, "unlit.shader" ) );
		compiles.Add( material );
		compiles.Add( unlit );
		foreach ( var name in new[] { "graphics_pass", "compute", "post_process" } )
		{
			var module = PassModule.Read( Path.Combine( templates, name + ".shader" ), [shaders] );
			Assert.IsTrue( module.Standalone, name );
			var compiled = 0;
			foreach ( var stage in new[] { StageKind.Vertex, StageKind.Pixel, StageKind.Compute } )
			{
				if ( !module.Has( stage ) ) continue;
				compiles.Add( compiler.CompilePassAsync( module, stage, module.Combos( stage ).ToDictionary( c => c.Name, c => c.Min ) ) );
				compiled++;
			}

			Assert.IsTrue( compiled > 0, name );
		}

		// A compile error throws here, as each compile did
		foreach ( var compile in compiles ) compile.GetAwaiter().GetResult();
		Assert.AreEqual( ShaderTier.Surface, material.Result.Tier );
		Assert.IsNotNull( material.Result.Pass( ShaderPasses.Forward )?.Pixel, "the material template's forward pixel stage" );
		Assert.IsNotNull( unlit.Result.Pass( ShaderPasses.Forward )?.Pixel, "the unlit template's forward pixel stage" );
	}

	/// <summary>
	/// A Slang compile reads our headers in place of the old .fxc ones they replace, also where a shared header that .shader
	/// files include names the old one (ui_basic's vertex stage, through ui/vertex.hlsl), so it never reads a replaced header.
	/// </summary>
	[TestMethod]
	public void CompilesReadOurHeadersInPlaceOfTheOldOnes()
	{
		Assert.AreEqual( "\t#include \"sbox/math.slangh\" // x\n#include \"common/shared.hlsl\"\n", SlangHeaders.Replace( "\t#include \"math_general.fxc\" // x\n#include \"common/shared.hlsl\"\n" ) );

		var shaders = Shaders();
		var native = EngineFolders.NativeIn( Path.GetDirectoryName( Path.GetDirectoryName( shaders ) ) );
		if ( !File.Exists( Path.Combine( native, EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );
		var compiler = new SlangCompiler( native, [shaders] );
		var module = Module( "ui/ui_basic" );
		var read = new List<string>();
		// A world panel's pixel stage reads the lighting library (sbox/ui/lighting.slangh)
		foreach ( var stage in new[] { StageKind.Vertex, StageKind.Pixel } )
			read.AddRange( compiler.CompilePass( module, stage, module.Combos( stage ).ToDictionary( c => c.Name, c => stage == StageKind.Pixel && c.Name == "D_WORLDPANEL" ? 1 : c.Min ) ).Dependencies );

		var names = read.Select( d => Path.GetRelativePath( shaders, d ).Replace( '\\', '/' ) ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		Assert.IsTrue( names.Contains( "sbox/math.slangh" ), string.Join( ", ", names ) );
		Assert.IsTrue( names.Contains( "sbox/lighting.slangh" ), string.Join( ", ", names ) );
		foreach ( var old in SlangHeaders.Replaced.Keys ) Assert.IsFalse( names.Contains( old ), old );
	}

	// complex.shader's vertex inputs as the native material compiler wrote them into a material's edit data
	// (VSInputSignature of materials/dev/primary_white.vmat_c, compiled by an engine that still had complex.shader)
	const string ComplexSignature = "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:generic:version{7412167c-06e9-4698-aff2-e63eb59037e7} -->\n{\n\tm_elems = \n\t[\n"
		+ "\t\t{\n\t\t\tm_pName = \"nBoneIndex\"\n\t\t\tm_pSemantic = \"BlendIndices\"\n\t\t\tm_pD3DSemanticName = \"BLENDINDICES\"\n\t\t\tm_nD3DSemanticIndex = 0\n\t\t},\n"
		+ "\t\t{\n\t\t\tm_pName = \"vBlendWeight\"\n\t\t\tm_pSemantic = \"BlendWeight\"\n\t\t\tm_pD3DSemanticName = \"BLENDWEIGHT\"\n\t\t\tm_nD3DSemanticIndex = 0\n\t\t},\n"
		+ "\t\t{\n\t\t\tm_pName = \"vNormalOs\"\n\t\t\tm_pSemantic = \"OptionallyCompressedTangentFrame\"\n\t\t\tm_pD3DSemanticName = \"NORMAL\"\n\t\t\tm_nD3DSemanticIndex = 0\n\t\t},\n"
		+ "\t\t{\n\t\t\tm_pName = \"vPositionOs\"\n\t\t\tm_pSemantic = \"PosXyz\"\n\t\t\tm_pD3DSemanticName = \"POSITION\"\n\t\t\tm_nD3DSemanticIndex = 0\n\t\t},\n"
		+ "\t\t{\n\t\t\tm_pName = \"vTangentUOs_flTangentVSign\"\n\t\t\tm_pSemantic = \"TangentU_SignV\"\n\t\t\tm_pD3DSemanticName = \"TANGENT\"\n\t\t\tm_nD3DSemanticIndex = 0\n\t\t},\n"
		+ "\t\t{\n\t\t\tm_pName = \"vTexCoord\"\n\t\t\tm_pSemantic = \"LowPrecisionUv\"\n\t\t\tm_pD3DSemanticName = \"TEXCOORD\"\n\t\t\tm_nD3DSemanticIndex = 0\n\t\t},\n"
		+ "\t\t{\n\t\t\tm_pName = \"vLightmapUV\"\n\t\t\tm_pSemantic = \"LightmapUV\"\n\t\t\tm_pD3DSemanticName = \"TEXCOORD\"\n\t\t\tm_nD3DSemanticIndex = 3\n\t\t},\n"
		+ "\t\t{\n\t\t\tm_pName = \"nInstanceTransformID\"\n\t\t\tm_pSemantic = \"InstanceTransformUv\"\n\t\t\tm_pD3DSemanticName = \"TEXCOORD\"\n\t\t\tm_nD3DSemanticIndex = 13\n\t\t},\n"
		+ "\t\t{\n\t\t\tm_pName = \"nVertexIndex\"\n\t\t\tm_pSemantic = \"MorphIndex\"\n\t\t\tm_pD3DSemanticName = \"TEXCOORD\"\n\t\t\tm_nD3DSemanticIndex = 14\n\t\t},\n"
		+ "\t\t{\n\t\t\tm_pName = \"nVertexCacheIndex\"\n\t\t\tm_pSemantic = \"MorphIndex\"\n\t\t\tm_pD3DSemanticName = \"TEXCOORD\"\n\t\t\tm_nD3DSemanticIndex = 15\n\t\t},\n"
		+ "\t]\n}";

	static string Inputs( MaterialInputs inputs ) => string.Join( " ", inputs.VertexInputs.Select( i => $"{i.Name}:{i.Semantic}:{i.D3DSemanticName}{i.D3DSemanticIndex}" ) );

	/// <summary>
	/// A standard material (complex, simple and generic are its aliases) gives the vertex inputs complex.shader did, written as
	/// the native compiler wrote them, byte for byte: the packed tangent frame, the tangent, the skinning streams (bone index
	/// and weights, the animated vertex cache's indices), the lightmap uv and the instance. The model compiler lays meshes
	/// out by these; without them models of these materials lost everything but position. The secondary uv set and generic's
	/// vertex paint come with the features that added them to the .shader's.
	/// </summary>
	[TestMethod]
	public void StandardMaterialsGiveComplexsVertexInputs()
	{
		var module = Module( "standard" );
		var plain = VmatSource.Parse( "Layer0 { shader \"shaders/complex.shader\" TextureColor \"materials/default/default_color.tga\" }" );
		var compiled = MaterialCompile.Compile( plain, "materials/x.vmat", "shaders/standard.shader", MaterialInputs.Read( module, plain.Features ), _ => false );
		Assert.AreEqual( ComplexSignature, compiled.VertexSignature );

		var uv2 = MaterialInputs.Read( module, new Dictionary<string, int> { ["F_SECONDARY_UV"] = 1 } );
		StringAssert.Contains( Inputs( uv2 ), "vTexCoord:LowPrecisionUv:TEXCOORD0 vTexCoord2:LowPrecisionUv1:TEXCOORD1 vLightmapUV" );
		var paint = MaterialInputs.Read( module, new Dictionary<string, int> { ["F_PAINT_VERTEX_COLORS"] = 1 } );
		StringAssert.Contains( Inputs( paint ), "vLightmapUV:LightmapUV:TEXCOORD3 vColorPaintValues:VertexPaintTintColor:TEXCOORD5 nInstanceTransformID" );
	}

	/// <summary>
	/// Every surface standing in for a deleted .shader gives that .shader's vertex inputs (as an engine with it compiled them
	/// into the materials named), from the VS_INPUT in its MATERIAL_INPUTS block; a standalone module, its vertex stage's.
	/// terrain.shader's meshlet index is the instance in its draw, the system value (SV_InstanceID, with the instance
	/// transform's annotation), not the instance's transform slot (TEXCOORD13): game draws keep it GPU-driven (DrawIds).
	/// </summary>
	[TestMethod]
	[DataRow( "skin", "", "nBoneIndex:BlendIndices:BLENDINDICES0 vBlendWeight:BlendWeight:BLENDWEIGHT0 vNormalOs:OptionallyCompressedTangentFrame:NORMAL0 vPositionOs:PosXyz:POSITION0 vTangentUOs_flTangentVSign:TangentU_SignV:TANGENT0 vTexCoord:LowPrecisionUv:TEXCOORD0 nInstanceTransformID:InstanceTransformUv:TEXCOORD13 nVertexIndex:MorphIndex:TEXCOORD14 nVertexCacheIndex:MorphIndex:TEXCOORD15" )]
	[DataRow( "skin", "F_USE_PER_VERTEX_CURVATURE", "nBoneIndex:BlendIndices:BLENDINDICES0 vBlendWeight:BlendWeight:BLENDWEIGHT0 vNormalOs:OptionallyCompressedTangentFrame:NORMAL0 vPositionOs:PosXyz:POSITION0 vTangentUOs_flTangentVSign:TangentU_SignV:TANGENT0 vTexCoord:LowPrecisionUv:TEXCOORD0 flSSSCurvature:Curvature:TEXCOORD2 nInstanceTransformID:InstanceTransformUv:TEXCOORD13 nVertexIndex:MorphIndex:TEXCOORD14 nVertexCacheIndex:MorphIndex:TEXCOORD15" )]
	[DataRow( "blendable", "", "nBoneIndex:BlendIndices:BLENDINDICES0 vBlendWeight:BlendWeight:BLENDWEIGHT0 vNormalOs:OptionallyCompressedTangentFrame:NORMAL0 vPositionOs:PosXyz:POSITION0 vTangentUOs_flTangentVSign:TangentU_SignV:TANGENT0 vTexCoord:LowPrecisionUv:TEXCOORD0 vTexCoord2:LowPrecisionUv1:TEXCOORD1 vLightmapUV:LightmapUV:TEXCOORD3 vColorBlendValues:VertexPaintBlendParams:TEXCOORD4 vColorPaintValues:VertexPaintTintColor:TEXCOORD5 nInstanceTransformID:InstanceTransformUv:TEXCOORD13 nVertexIndex:MorphIndex:TEXCOORD14 nVertexCacheIndex:MorphIndex:TEXCOORD15" )]
	[DataRow( "fur", "", "nBoneIndex:BlendIndices:BLENDINDICES0 vBlendWeight:BlendWeight:BLENDWEIGHT0 vColor:Color:COLOR0 vNormalOs:OptionallyCompressedTangentFrame:NORMAL0 vPositionOs:PosXyz:POSITION0 vTangentUOs_flTangentVSign:TangentU_SignV:TANGENT0 vTexCoord:LowPrecisionUv:TEXCOORD0 vTexCoord2:LowPrecisionUv1:TEXCOORD1 vLightmapUV:LightmapUV:TEXCOORD3 nInstanceTransformID:InstanceTransformUv:TEXCOORD13 nVertexIndex:MorphIndex:TEXCOORD14 nVertexCacheIndex:MorphIndex:TEXCOORD15" )]
	[DataRow( "vertex_color", "", "nBoneIndex:BlendIndices:BLENDINDICES0 vBlendWeight:BlendWeight:BLENDWEIGHT0 vColor:Color:COLOR0 vNormalOs:OptionallyCompressedTangentFrame:NORMAL0 vPositionOs:PosXyz:POSITION0 vTangentUOs_flTangentVSign:TangentU_SignV:TANGENT0 vTexCoord:LowPrecisionUv:TEXCOORD0 vLightmapUV:LightmapUV:TEXCOORD3 nInstanceTransformID:InstanceTransformUv:TEXCOORD13 nVertexIndex:MorphIndex:TEXCOORD14 nVertexCacheIndex:MorphIndex:TEXCOORD15" )]
	[DataRow( "glass", "", "nBoneIndex:BlendIndices:BLENDINDICES0 vBlendWeight:BlendWeight:BLENDWEIGHT0 vNormalOs:OptionallyCompressedTangentFrame:NORMAL0 vPositionOs:PosXyz:POSITION0 vTangentUOs_flTangentVSign:TangentU_SignV:TANGENT0 vTexCoord:LowPrecisionUv:TEXCOORD0 vTexCoord2:LowPrecisionUv1:TEXCOORD1 vLightmapUV:LightmapUV:TEXCOORD3 nInstanceTransformID:InstanceTransformUv:TEXCOORD13 nVertexIndex:MorphIndex:TEXCOORD14 nVertexCacheIndex:MorphIndex:TEXCOORD15" )]
	[DataRow( "water_simple", "", "nBoneIndex:BlendIndices:BLENDINDICES0 vBlendWeight:BlendWeight:BLENDWEIGHT0 vNormalOs:OptionallyCompressedTangentFrame:NORMAL0 vPositionOs:PosXyz:POSITION0 vTangentUOs_flTangentVSign:TangentU_SignV:TANGENT0 vTexCoord:LowPrecisionUv:TEXCOORD0 vTexCoord2:LowPrecisionUv1:TEXCOORD1 vLightmapUV:LightmapUV:TEXCOORD3 nInstanceTransformID:InstanceTransformUv:TEXCOORD13 nVertexIndex:MorphIndex:TEXCOORD14 nVertexCacheIndex:MorphIndex:TEXCOORD15" )]
	[DataRow( "tools/tools_solid", "", "vColor:Color:COLOR0 vNormalOs:OptionallyCompressedTangentFrame:NORMAL0 vPositionOs:PosXyz:POSITION0 nInstanceTransformID:InstanceTransformUv:TEXCOORD13" )]
	[DataRow( "terrain", "", "PositionAndLod:PosXyz:POSITION0 InstanceID:InstanceTransformUv:SV_InstanceID0" )]
	public void SurfacesGiveTheirShadersVertexInputs( string shader, string feature, string expected )
	{
		var features = new Dictionary<string, int>();
		if ( feature.Length > 0 ) features[feature] = 1;
		Assert.AreEqual( expected, Inputs( MaterialInputs.Read( Module( shader ), features ) ) );
	}
}
