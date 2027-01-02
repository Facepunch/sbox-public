using Borealis.Backend;
using Borealis.Content;
using Borealis.Slang;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// A Slang module's declarations read once (<see cref="ShaderDeclaration"/>): its kind, the struct implementing <c>ISurface</c> and the
/// typed attributes on it and its fields, and the contract level it imports. Comments and strings declare nothing, so a
/// comment naming the pass header, a raw entry or an old struct doesn't change what a module is.
/// </summary>
[TestClass]
public class ShaderDeclarationTests
{
	const string Surface = "import sbox.surface.v1;\n\npublic struct Rock : ISurface\n{\n\tfloat Glow;\n\tpublic void Evaluate( SurfaceInput i, inout SurfaceOutput o ) { o.Emission = Glow; }\n}\n";

	/// <summary>Comments naming what other kinds declare, as a creator's notes might.</summary>
	const string Notes = "// Not a pass module: those #include \"sbox/pass.slangh\" and declare Mode( Default );\n"
		+ "/* A raw module would declare [shader( \"pixel\" )] float4 MainPs() itself.\n"
		+ "   The old version was:\n"
		+ "public struct OldRock : ISurface\n{\n\tfloat Glow;\n}\n*/\n";

	static ShaderDeclaration Parse( string head, string body = "", string bases = "ISurface" ) =>
		ShaderDeclaration.Parse( $"import sbox.surface.v1;\n{head}\npublic struct S : {bases}\n{{\n{body}}}\n" );

	[TestMethod]
	public void MaterialStepsReachTheEditor()
	{
		var declaration = Parse( "", "[Group( \"Light\" ), Range( 0, 2 ), Step( 0.25 )] float4 Tint;\n" );
		var attributes = declaration.Material.FieldAttributes["Tint"];
		var tint = new MaterialField( "Tint", MaterialFieldKind.Float, 4, 0, null, "Light", 0, 2, false ) { Attributes = attributes };
		var inputs = SurfaceDeclarations.Generate( Borealis.Slang.MaterialLayout.Create( "S", [tint] ), "tint", null );
		var module = PassModule.FromText( "tint.shader", Surface + $"#if MATERIAL_INPUTS\n{inputs}\n#endif\n" );
		var schema = MaterialSchema.Read( module, new Dictionary<string, int>() );
		var property = schema.Properties.Single( p => p.Name == "g_vTint" );
		Assert.AreEqual( 0.25f, property.Step );
		Assert.AreEqual( 2f, property.Max[3] );
	}

	[TestMethod]
	public void InvalidMaterialStepsAreReported()
	{
		foreach ( var value in new[] { "0", "-1", "1e50" } )
			StringAssert.Contains( string.Join( "\n", Parse( "", $"[Step( {value} )] float X;\n" ).Problems ), "[Step] takes a positive, finite number" );

		StringAssert.Contains( string.Join( "\n", Parse( "", "[Step( 1 )] bool Toggle;\n" ).Problems ), "[Step] requires a numeric field" );
	}

	[TestMethod]
	public void KindsAreToldByWhatIsDeclared()
	{
		Assert.AreEqual( ShaderModuleKind.Surface, ShaderDeclaration.KindOf( Surface ) );
		Assert.AreEqual( ShaderModuleKind.Pass, ShaderDeclaration.KindOf( "#include \"sbox/pass.slangh\"\nMode( Default );\n" ) );
		Assert.AreEqual( ShaderModuleKind.Pass, ShaderDeclaration.KindOf( "  #  include <sbox/pass.slangh>\n" ), "spacing and angle brackets" );
		Assert.AreEqual( ShaderModuleKind.Raw, ShaderDeclaration.KindOf( "[shader( \"vertex\" )] float4 MainVs() : SV_Position { return 0; }\n" ) );
		Assert.AreEqual( ShaderModuleKind.Raw, ShaderDeclaration.KindOf( "[Material] struct P { float X; };\n[shader(\"pixel\")] float4 MainPs() { return 0; }\n" ), "a raw module's parameters" );
		Assert.AreEqual( ShaderModuleKind.None, ShaderDeclaration.KindOf( "module library;\npublic float Twice( float x ) { return x * 2; }\n" ) );
		Assert.AreEqual( ShaderModuleKind.None, ShaderDeclaration.KindOf( "import sbox.surface.v1;\npublic float3 Helper( SurfaceInput i ) { return i.Normal; }\n" ), "a helper module importing the contract" );
	}

	[TestMethod]
	public void CommentsDeclareNothing()
	{
		var declaration = ShaderDeclaration.Parse( Notes + Surface );
		Assert.AreEqual( ShaderModuleKind.Surface, declaration.Kind, "neither a pass nor a raw module" );
		Assert.AreEqual( 1, declaration.Materials.Count, "the commented-out struct isn't one" );
		Assert.AreEqual( "Rock", declaration.Material.Name );
		Assert.AreEqual( 0, declaration.Entries.Count );
		Assert.AreEqual( 0, declaration.Problems.Count, string.Join( "\n", declaration.Problems ) );

		Assert.AreEqual( ShaderModuleKind.None, ShaderDeclaration.KindOf( Notes ), "comments alone declare nothing" );
		Assert.AreEqual( ShaderModuleKind.Surface, ShaderDeclaration.KindOf( "#define URL \"http://example\" // a // in a string isn't a comment\n" + Surface ) );

		// The rewrite finds the structs where the declaration did: the commented-out one is left as written
		var source = declaration.Source;
		StringAssert.Contains( source, "\tpublic float Glow;" );
		StringAssert.Contains( source, "public struct OldRock : ISurface\n{\n\tfloat Glow;\n}" );
		Assert.AreEqual( (Notes + Surface).Count( c => c == '\n' ), source.Count( c => c == '\n' ), "lines are kept" );
	}

	/// <summary>The surface states the contract it's written against; it's what its compiles and cache keys are of.</summary>
	[TestMethod]
	public void TheSourceStatesItsContractLevel()
	{
		Assert.AreEqual( 1, ShaderDeclaration.Parse( Surface ).ContractLevel );
		Assert.AreEqual( "|surface1", ShaderDeclaration.CacheSalt( Surface ) );
		Assert.AreEqual( ShaderDeclaration.CacheSalt( Surface ), ShaderDeclaration.CacheSalt( ShaderDeclaration.Parse( Surface ) ), "from a declaration read already, the same" );
		Assert.AreEqual( "", ShaderDeclaration.CacheSalt( "#include \"sbox/pass.slangh\"\n" ), "a module stating none" );
		Assert.AreEqual( 1, ShaderApi.LevelOf( Surface ) );

		var unversioned = ShaderDeclaration.Parse( Surface.Replace( "sbox.surface.v1", "sbox.surface" ) );
		Assert.IsNull( unversioned.ContractLevel );
		StringAssert.Contains( string.Join( "\n", unversioned.Problems ), "import sbox.surface.v1;" );
		var unknown = ShaderDeclaration.Parse( Surface.Replace( "sbox.surface.v1", "sbox.surface.v9" ) );
		StringAssert.Contains( string.Join( "\n", unknown.Problems ), "sbox.surface.v9: this engine's surface contract levels are sbox.surface.v1" );
	}

	/// <summary>The surface is the struct conforming to ISurface, with no marker; its attributes stand alone, in any lists.</summary>
	[TestMethod]
	public void TheSurfaceIsTheStructConformingToISurface()
	{
		Assert.AreEqual( "S", Parse( "" ).Material.Name );
		Assert.IsTrue( Parse( "[TwoSided]\n[AlphaTest]" ).Material.Attributes.Any( a => a.Name == "AlphaTest" ), "lists of their own" );
		Assert.IsTrue( Parse( "[TwoSided,\n\tAlphaTest]" ).Material.IsSurface, "over lines" );
		Assert.AreEqual( 0, Parse( "", bases: "IMine" ).Materials.Count, "a struct conforming to something else isn't one" );

		StringAssert.Contains( string.Join( "\n", Parse( "[Surface]" ).Problems ), "S: [Surface] isn't an attribute a surface struct takes" );
		StringAssert.Contains( string.Join( "\n", Parse( "[TwoSided, PostProcess]" ).Problems ), "S: [PostProcess] isn't an attribute a surface struct takes" );

		var two = ShaderDeclaration.Parse( Surface + "public struct Other : ISurface\n{\n}\n" );
		StringAssert.Contains( string.Join( "\n", two.Problems ), "Expected one struct implementing ISurface in this module; this one declares 2: Rock, Other" );
	}

	/// <summary>The interfaces this contract replaced are refused with what to write instead.</summary>
	[TestMethod]
	public void ReplacedInterfacesSayWhatToWrite()
	{
		StringAssert.Contains( string.Join( "\n", Parse( "", bases: "ICombinerSurface" ).Problems ), "ICombinerSurface is gone: every surface lights through the final combiner" );
		StringAssert.Contains( string.Join( "\n", Parse( "", bases: "ISurface, ILitSurface" ).Problems ), "ILitSurface is gone: declare Light( SurfaceOutput o, SurfaceInput<Varyings> i, LightSample light )" );
		StringAssert.Contains( string.Join( "\n", Parse( "", bases: "ICombinerSurface" ).Problems ), "a surface implements ISurface" );
		StringAssert.Contains( string.Join( "\n", Parse( "[Material]" ).Problems ), "S: a surface (a struct implementing ISurface) isn't a raw module's [Material] parameter record too" );
	}

	/// <summary>Unknown attributes, enum members and names are errors with a suggestion where one is close.</summary>
	[TestMethod]
	public void UnknownAttributesAreErrors()
	{
		static string Problems( string head, string body = "" ) => string.Join( "\n", Parse( head, body ).Problems );
		StringAssert.Contains( Problems( "", "\t[Rnage( 0, 1 )] float X;\n" ), "S.X: [Rnage] isn't an attribute a surface field takes: did you mean [Range]?" );
		StringAssert.Contains( Problems( "[TwoSidd]" ), "S: [TwoSidd] isn't an attribute a surface struct takes: did you mean [TwoSided]?" );
		StringAssert.Contains( Problems( "[Blend( BlendMode.Alpah )]" ), "not Alpah: did you mean BlendMode.Alpha?" );
		StringAssert.Contains( Problems( "[Blend( \"Alpha\" )]" ), "[Blend] takes BlendMode." );
		StringAssert.Contains( Problems( "", "\t[ShowIf( \"Detial != 0\" )] float X;\n\tbool Detail;\n" ), "Detial isn't a field of S: did you mean Detail?" );
		StringAssert.Contains( Problems( "[StreamWhen( Stream.SecondaryUv, Secondary )]", "\tbool SecondaryUv;\n" ), "Secondary isn't a field of S: did you mean SecondaryUv?" );
		StringAssert.Contains( Problems( "", "\t[Group( \"A\" ), Pack( TextureFormat.BC7 ), Channel( Mask.RGB, Inputs.Colour )] Texture2D T;\n" ), "Inputs.Colour isn't a conventional input" );
		StringAssert.Contains( Problems( "", "\t[Opacity] Texture2D A;\n\t[Opacity] Texture2D B;\n" ), "A and B all have it" );
		StringAssert.Contains( Problems( "", "\t[Opacity] float A;\n" ), "S.A: [Opacity] is for a Texture2D field, not a float" );
		StringAssert.Contains( Problems( "[ClipDistances( 2 )]" ), "[ClipDistances( n )] is for a surface that builds its vertices" );
		StringAssert.Contains( Problems( "", "\t[Engine( \"Terrain\" )] float X;\n" ), "bind \"Terrain\" with [Attribute( \"Terrain\" )]" );
		StringAssert.Contains( Problems( "[Legacy]" ), "S: [Legacy] isn't an attribute a surface struct takes" );
	}

	/// <summary>
	/// [Attribute( "X" )] on a field or global binds it to the draw's attribute X; a flag the shader sets is [ShaderFlag] on the
	/// struct. The old [DrawAttribute], and either one in the other's place, is an error saying where it goes.
	/// </summary>
	[TestMethod]
	public void AttributeBindsAndShaderFlagFlags()
	{
		static string Problems( string head, string body = "" ) => string.Join( "\n", Parse( head, body ).Problems );
		var bound = Parse( "[Attribute( \"Origin\" )] float3 Center;\n[ShaderFlag( \"overlay\" ), ShaderFlagIf( \"alphatest\", \"Cut\" ), ShaderFlagOf( \"translucent\", \"Cut\" )]",
			"\t[Attribute( \"Glow\" )] float GlowScale = 2;\n\tbool Cut;\n\tpublic void Evaluate( SurfaceInput i, inout SurfaceOutput o ) { o.Emission = GlowScale + Center; }\n" );
		Assert.AreEqual( 0, bound.Problems.Count, string.Join( "\n", bound.Problems ) );
		StringAssert.Contains( bound.Source, "float3 Center < Attribute( \"Origin\" ); >;" );
		StringAssert.Contains( bound.Source, "float GlowScale < Attribute( \"Glow\" ); Default( 2 ); >;" );
		var flags = bound.Material.Attributes.Where( a => a.Name is "Attribute" or "AttributeIf" or "AttributeOf" ).Select( a => $"{a.Name}( {string.Join( ", ", a.Arguments )} )" ).ToArray();
		CollectionAssert.AreEqual( new[] { "Attribute( overlay )", "AttributeIf( alphatest, Cut )", "AttributeOf( translucent, Cut )" }, flags );

		StringAssert.Contains( Problems( "", "\t[DrawAttribute( \"Glow\" )] float GlowScale;\n" ), "S.GlowScale: [DrawAttribute] is [Attribute( \"Name\" )], binding it to the draw's attribute Name" );
		StringAssert.Contains( Problems( "[DrawAttribute( \"Glow\" )] float GlowScale;" ), "GlowScale: [DrawAttribute] is [Attribute( \"Name\" )]" );
		StringAssert.Contains( Problems( "[Attribute( \"overlay\" )]" ), "S: [Attribute] isn't a struct's: a flag the shader sets is [ShaderFlag( \"Name\" )]; [Attribute( \"Name\" )] goes on a field or global" );
		StringAssert.Contains( Problems( "[AttributeIf( \"alphatest\", \"Cut\" )]", "\tbool Cut;\n" ), "a flag the shader sets is [ShaderFlagIf( \"Name\", condition )]" );
		StringAssert.Contains( Problems( "[DrawAttribute( \"X\" )]" ), "S: [DrawAttribute] is [Attribute( \"Name\" )], which goes on a field or global" );
		StringAssert.Contains( Problems( "", "\t[ShaderFlag( \"overlay\" )] float X;\n" ), "S.X: [ShaderFlag] goes on the struct" );
	}

	/// <summary>
	/// [ParameterKey] takes a name, and the engine adds the .vmat prefix from the field's type (g_fl, g_v, g_b, g_n, g_t). A key
	/// written with the prefix, as the old .vmat keys were, would be saved as g_flg_flX and never get the material's value.
	/// </summary>
	[TestMethod]
	public void ParameterKeyTakesTheNameWithoutItsPrefix()
	{
		static string Problems( string body ) => string.Join( "\n", Parse( "", body ).Problems );
		StringAssert.Contains( Problems( "\t[ParameterKey( \"g_flBee\" )] float B;\n" ),
			"S.B: [ParameterKey] takes the name without a g_ prefix, which the engine adds from the field's type: [ParameterKey( \"Bee\" )] keeps a .vmat value saved as g_flBee" );
		StringAssert.Contains( Problems( "\t[ParameterKey( \"g_vTintColor\" ), Color] float3 T = 1;\n" ), "[ParameterKey( \"TintColor\" )] keeps a .vmat value saved as g_vTintColor" );
		StringAssert.Contains( Problems( "\t[ParameterKey( \"g_flTintColor\" ), Color] float3 T = 1;\n" ), "[ParameterKey( \"TintColor\" )] keeps a .vmat value saved as g_vTintColor", "the prefix comes from the type, not from what was written" );
		StringAssert.Contains( Problems( "\t[ParameterKey( \"g_tDetail\" )] Texture2D D;\n" ), "[ParameterKey( \"Detail\" )] keeps a .vmat value saved as g_tDetail" );

		var named = Parse( "", "\t[ParameterKey( \"Bee\" )] float B;\n\t[ParameterKey( \"g_Glow\" )] float G;\n\t[ParameterKey( \"g_vertexScale\" )] float V;\n"
			+ "\tpublic void Evaluate( SurfaceInput i, inout SurfaceOutput o ) { o.Emission = B + G + V; }\n" );
		Assert.AreEqual( 0, named.Problems.Count, "a plain name, and names that only start like a prefix: " + string.Join( "\n", named.Problems ) );
		Assert.AreEqual( "g_flBee", named.Material.FieldAttributes["B"].Single( a => a.Name == "Source" )[0] );
	}

	/// <summary>
	/// The legacy material vocabulary (.vmat names, render state rules) is engine-internal: an author's module using it is told
	/// the author form, while the engine's own shaders and generated ones (converted, ShaderGraph) keep it.
	/// </summary>
	[TestMethod]
	public void LegacyVocabularyIsEngineInternal()
	{
		static string Problems( string head, string body = "" ) => string.Join( "\n", Parse( head, body ).Problems );
		StringAssert.Contains( Problems( "", "\t[Feature( \"F_X\" )] bool X;\n" ), "S.X: [Feature( \"F_X\" )] (a .vmat feature name) is engine-internal material vocabulary; [Feature] alone makes the field's own" );
		StringAssert.Contains( Problems( "", "\t[Source( \"g_flX\" )] float X;\n" ), "S.X: [Source] is engine-internal material vocabulary; use [ParameterKey( \"Name\" )]" );
		StringAssert.Contains( Problems( "[AttributeExpression( \"A\", \"X\" )]", "\tbool X;\n" ), "S: [AttributeExpression] is engine-internal material vocabulary; use [ShaderFlagOf( \"Name\", \"expression\" )]" );
		StringAssert.Contains( Problems( "", "\t[Group( \"A\" ), Pack( \"RGBA: Color Srgb\", \"BC7\" )] Texture2D T;\n" ), "S.T: [Pack( \"recipe\", \"format\" )] is engine-internal material vocabulary" );

		const string body = "\t[Feature( \"F_X\" ), Source( \"F_X\" )] bool X;\n";
		var author = Parse( "", body );
		Assert.AreEqual( 2, author.Problems.Count, string.Join( "\n", author.Problems ) );
		Assert.AreEqual( "F_X", author.Material.FieldAttributes["X"].Single( a => a.Name == "Feature" )[0], "read the same either way" );

		var core = ContentFiles.FindGame().Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		if ( core is not null ) author.Check( Path.Combine( core, "shaders", "made_up.shader" ) );
		Assert.ThrowsException<ShaderCompileException>( () => author.Check( Path.Combine( Path.GetTempPath(), "made_up.shader" ) ) );

		var converted = ShaderDeclaration.Parse( "// s.shader as a surface, converted by Borealis.Slang's ShaderConverter; the .shader stays.\n"
			+ $"import sbox.surface.v1;\npublic struct S : ISurface\n{{\n{body}}}\n" );
		Assert.AreEqual( 0, converted.Problems.Count, string.Join( "\n", converted.Problems ) );
		var graph = ShaderDeclaration.Parse( "// S: a surface ShaderGraph generated from its graph. Edit the graph, not this file: saving the graph writes it again.\n"
			+ $"import sbox.surface.v1;\npublic struct S : ISurface\n{{\n{body}}}\n" );
		Assert.AreEqual( 0, graph.Problems.Count, string.Join( "\n", graph.Problems ) );
	}

	/// <summary>
	/// A field's default is its initializer, evaluated by the compiler: a number, true or false, one splatted over a vector,
	/// a vector constructor or initializer list of them, each converted to the field's scalar; no initializer, no default.
	/// </summary>
	[TestMethod]
	public void InitializersAreDefaults()
	{
		var declaration = Parse( "",
			"\tfloat Roughness = 1;\n"
			+ "\tfloat3 Tint = float3( 1, 0.5, 0.25f );\n"
			+ "\tfloat3 Splat = 1;\n"
			+ "\tfloat2 Scale = float2( 2 );\n"
			+ "\tfloat4 Listed = { 1, 2, 3, 4 };\n"
			+ "\tbool UseX = true;\n"
			+ "\tbool UseY = 0;\n"
			+ "\tint Mode = 2;\n"
			+ "\tuint Mask = 0xFF;\n"
			+ "\tint Truncated = 2.75;\n"
			+ "\tbool2 Flags = bool2( true, false );\n"
			+ "\tfloat None;\n" );
		Assert.AreEqual( 0, declaration.Problems.Count, string.Join( "\n", declaration.Problems ) );
		var f = declaration.Material.FieldAttributes;
		string Default( string field ) => f[field].SingleOrDefault( a => a.Name == "Default" ) is { } d ? string.Join( ", ", d.Arguments ) : null;
		Assert.AreEqual( "1", Default( "Roughness" ) );
		Assert.AreEqual( "1, 0.5, 0.25", Default( "Tint" ) );
		Assert.AreEqual( "1, 1, 1", Default( "Splat" ), "a scalar fills every component" );
		Assert.AreEqual( "2, 2", Default( "Scale" ), "a constructor of one fills every component" );
		Assert.AreEqual( "1, 2, 3, 4", Default( "Listed" ) );
		Assert.AreEqual( "1", Default( "UseX" ) );
		Assert.AreEqual( "0", Default( "UseY" ) );
		Assert.AreEqual( "2", Default( "Mode" ) );
		Assert.AreEqual( "255", Default( "Mask" ) );
		Assert.AreEqual( "2", Default( "Truncated" ), "an int's is truncated, as Slang converts it" );
		Assert.AreEqual( "1, 0", Default( "Flags" ) );
		Assert.IsNull( Default( "None" ) );
		Assert.AreEqual( "float3( 1, 0.5, 0.25f )", declaration.Material.FieldInitializers["Tint"] );
		Assert.IsFalse( declaration.Material.FieldInitializers.ContainsKey( "None" ) );

		// An engine-bound value's initializer is its annotation's default, as many values as it has components
		var bound = ShaderDeclaration.Parse( "import sbox.surface.v1;\n[Attribute( \"Axis\" )] float3 Axis = float3( 1, 0, 0 );\n[Attribute( \"Scale\" )] float2 Scale = 1;\n[Attribute( \"On\" )] bool On = true;\n" );
		Assert.AreEqual( 0, bound.Problems.Count, string.Join( "\n", bound.Problems ) );
		StringAssert.Contains( bound.Source, "float3 Axis < Attribute( \"Axis\" ); Default3( 1, 0, 0 ); >;" );
		StringAssert.Contains( bound.Source, "float2 Scale < Attribute( \"Scale\" ); Default2( 1, 1 ); >;" );
		StringAssert.Contains( bound.Source, "bool On < Attribute( \"On\" ); Default( 1 ); >;" );
		Assert.IsFalse( bound.Source.Contains( "= float3", StringComparison.Ordinal ), "the initializer goes with the declaration" );
	}

	/// <summary>
	/// <c>[Default]</c> is gone: on a field or a value the engine binds it's an error that says to use an initializer, with
	/// the one to write. An initializer the compiler can't evaluate is an error naming the field (a scalar's goes on to
	/// Slang's reflection, which errors in turn when it has no value either), as is one on a texture.
	/// </summary>
	[TestMethod]
	public void DefaultIsRejectedForInitializers()
	{
		static string Problems( string head, string body = "" ) => string.Join( "\n", Parse( head, body ).Problems );
		StringAssert.Contains( Problems( "", "\t[Group( \"Color\" ), Default( 1, 1, 1 )] float3 Tint;\n" ),
			"S.Tint: [Default] is gone: a field's default is its initializer, so use an initializer instead: float3 Tint = float3( 1, 1, 1 );" );
		StringAssert.Contains( Problems( "", "\t[Default( 1 )] bool UseX;\n" ), "use an initializer instead: bool UseX = true;" );
		var global = string.Join( "\n", ShaderDeclaration.Parse( "import sbox.surface.v1;\n[Attribute( \"Glow\" ), Default( 2 )] float GlowScale;\n" ).Problems );
		StringAssert.Contains( global, "GlowScale: [Default] is gone: a field's default is its initializer, so use an initializer instead: float GlowScale = 2;" );

		StringAssert.Contains( Problems( "", "\tfloat3 Tint = Brightness * float3( 1, 1, 1 );\n" ),
			"S.Tint: its initializer (Brightness * float3( 1, 1, 1 )) isn't a constant the compiler evaluates: write a number, true or false, or float3( ... ) of them, one per component" );
		StringAssert.Contains( Problems( "", "\tfloat3 Tint = float2( 1, 1 );\n" ), "S.Tint: its initializer (float2( 1, 1 )) isn't a constant" );
		StringAssert.Contains( Problems( "", "\tfloat4 Tint = float4( 1, 2, 3 );\n" ), "S.Tint: its initializer (float4( 1, 2, 3 )) isn't a constant" );
		StringAssert.Contains( Problems( "", "\tTexture2D Color = 1;\n" ), "S.Color: a Texture2D takes no initializer" );
		var unbound = string.Join( "\n", ShaderDeclaration.Parse( "import sbox.surface.v1;\n[Attribute( \"Glow\" )] float GlowScale = Brightness();\n" ).Problems );
		StringAssert.Contains( unbound, "GlowScale: its initializer (Brightness()) isn't a constant the compiler evaluates: write a number, true or false" );
		Assert.AreEqual( 0, Parse( "", "\tfloat Half = 1.0 / 2.0;\n" ).Problems.Count, "a scalar's is left to Slang's reflection" );
	}

	/// <summary>The typed declarations become what the material compiler, editor and model compiler read.</summary>
	[TestMethod]
	public void TypedDeclarationsAreTranslated()
	{
		var declaration = Parse( "[Blend( BlendMode.Premultiplied ), VertexLayout( VertexLayout.Standard ), Stream( Stream.Color ), StreamWhen( Stream.SecondaryUv, UseUv2 ), Features( FeatureSet.Sbox ), Subsurface( SubsurfaceModel.Wrap ), DiffuseTwoSided]",
			"\t[Group( \"Color\", 10, 20 ), Color] float3 Tint = float3( 1, 1, 1 );\n"
			+ "\t[Group( \"Animation\", 10 ), Subgroup( \"Detail\" ), Range( 0, 1 )] float Amount;\n"
			+ "\t[Group( \"Texture Coordinates\" ), Order( 20 )] float2 Offset;\n"
			+ "\t[Feature, Group( \"Rendering\" ), AlphaTest] bool UseUv2;\n"
			+ "\t[Feature, BlendMap( BlendMode.Opaque, BlendMode.Alpha )] int Mode;\n"
			+ "\t[ParameterKey( \"Roughness\" )] float SurfaceRoughness;\n"
			+ "\t[Pack( TextureFormat.BC7 ), Channel( Mask.RGB, Inputs.Color ), Channel( Mask.A, Inputs.TintMask ),\n\t\tPackWhen( TextureFormat.DXT5, UseUv2 ), Channel( Mask.RGBA, ChannelOp.HemiOctIsoRoughness, Inputs.Normal, Inputs.Roughness )] Texture2D Color;\n"
			+ "\t[Input( Inputs.Noise, \"Fur\", 20, 10 ), InputKey( Inputs.Noise, \"FurNoise\" ), Process( Inputs.Noise, ImageOp.None ), Suffix( Inputs.Noise, \"_fur\" ), InputDefault( Inputs.Noise, 0.5 ), Pack( TextureFormat.BC7 ), Channel( Mask.A, ChannelOp.PreserveCoverage, Inputs.Noise ), Channel( Mask.RGB, Inputs.TintLookup, ColorSpace.Srgb )] Texture2D Noise;\n"
			+ "\t[Input( Inputs.TintLookup, \"Tinting\" ), InputOrder( Inputs.TintLookup, 3 ), InputSpace( Inputs.TintLookup, ColorSpace.Linear ), InputDefault( Inputs.TintLookup, 1, 1, 1 ), InputFile( Inputs.TintLookup, \"x.tga\" )] Texture2D Lookup;\n" );
		Assert.AreEqual( 0, declaration.Problems.Count, string.Join( "\n", declaration.Problems ) );
		var m = declaration.Material;
		string Attribute( IEnumerable<SurfaceAttribute> attributes, string name ) => string.Join( " | ", attributes.Where( a => a.Name == name ).Select( a => string.Join( "; ", a.Arguments ) ) );

		Assert.AreEqual( "Premultiplied", Attribute( m.Attributes, "Blend" ) );
		Assert.AreEqual( "Standard, Color, SecondaryUv if UseUv2", Attribute( m.Attributes, "Vertex" ) );
		Assert.AreEqual( "Sbox", Attribute( m.Attributes, "Features" ) );
		CollectionAssert.AreEqual( new[] { ("S_SUBSURFACE_SCATTERING", "SUBSURFACE_SCATTERING_WRAP"), ("S_DIFFUSE_TWO_SIDED", "1") }, m.LightingDefines.ToArray() );

		var f = m.FieldAttributes;
		Assert.AreEqual( "Color,10/20", Attribute( f["Tint"], "Group" ) );
		Assert.AreEqual( "1; 1; 1", Attribute( f["Tint"], "Default" ) );
		Assert.AreEqual( "Animation,10/Detail", Attribute( f["Amount"], "Group" ) );
		Assert.AreEqual( "Texture Coordinates/20", Attribute( f["Offset"], "Group" ) );
		Assert.AreEqual( "F_USE_UV2", Attribute( f["UseUv2"], "Feature" ) );
		Assert.AreEqual( "AlphaTest", Attribute( f["UseUv2"], "RenderState" ) );
		Assert.AreEqual( "Blend: Opaque, Alpha", Attribute( f["Mode"], "RenderState" ) );
		Assert.AreEqual( "g_flRoughness", Attribute( f["SurfaceRoughness"], "Source" ) );
		Assert.AreEqual( "RGB: Color; A: TintMask; BC7", Attribute( f["Color"], "Pack" ) );
		Assert.AreEqual( "RGBA: HemiOctIsoRoughness_RG_B( Normal, Roughness ); DXT5; UseUv2", Attribute( f["Color"], "PackIf" ) );
		Assert.AreEqual( "A: PreserveCoverage( Noise ); RGB: TintLookup Srgb; BC7", Attribute( f["Noise"], "Pack" ) );
		Assert.AreEqual( "FurNoise; Fur,20/10; None; _fur; Default( 0.5 )", Attribute( f["Noise"], "InputWith" ) );
		Assert.AreEqual( "TextureTintLookup; Tinting/3; Linear; Default3AndFile( 1, 1, 1, \"x.tga\" )", Attribute( f["Lookup"], "InputWith" ) );

		// The surface defaults: the common feature set and vertex layout, none of either where it says so
		var plain = Parse( "" ).Material;
		Assert.AreEqual( "Common", Attribute( plain.Attributes, "Features" ) );
		Assert.AreEqual( "Common", Attribute( plain.Attributes, "Vertex" ) );
		var none = Parse( "[Features( FeatureSet.None ), VertexLayout( VertexLayout.None )]" ).Material;
		Assert.AreEqual( "", Attribute( none.Attributes, "Features" ) + Attribute( none.Attributes, "Vertex" ) );
		Assert.AreEqual( "", Attribute( Parse( "", "\ttypealias VertexInput = V;\n" ).Material.Attributes, "Vertex" ), "a surface that builds its vertices has no mesh layout" );
	}

	/// <summary>
	/// The rewrite Slang compiles: attribute lists blanked (it never sees the vocabulary), fields public, textures as slots,
	/// NoVaryings for a surface that names none, values the engine binds as annotated globals; lines kept.
	/// </summary>
	[TestMethod]
	public void TheRewriteKeepsLines()
	{
		var text = "import sbox.surface.v1;\n[Attribute( \"Glow\" ),\n\tSrgb] float GlowScale =\n\t2;\n[AlphaTest,\n\tTwoSided]\npublic struct S : ISurface\n{\n\t[Sampler( Filter.Anisotropic, Address.Clamp, 8 )] SamplerState Filtering;\n\t[Group( \"Color\" ),\n\t\tSrgb] Texture2D Color;\n\tRma Rma;\n\tpublic void Evaluate( SurfaceInput i, inout SurfaceOutput o ) { }\n}\n";
		var declaration = ShaderDeclaration.Parse( text );
		Assert.AreEqual( 0, declaration.Problems.Count, string.Join( "\n", declaration.Problems ) );
		var source = declaration.Source;
		Assert.AreEqual( text.Count( c => c == '\n' ), source.Count( c => c == '\n' ), "lines are kept" );
		StringAssert.Contains( source, "float GlowScale < Attribute( \"Glow\" ); SrgbRead( true ); Default( 2 ); >;" );
		StringAssert.Contains( source, "SamplerState Filtering < Filter( ANISOTROPIC ); MaxAniso( 8 ); AddressU( CLAMP ); AddressV( CLAMP ); AddressW( CLAMP ); >;" );
		StringAssert.Contains( source, "public typealias Varyings = NoVaryings;" );
		StringAssert.Contains( source, "public MaterialTexture2D Color;" );
		StringAssert.Contains( source, "public MaterialTexture2D Rma;" );
		Assert.IsFalse( source.Contains( "TwoSided", StringComparison.Ordinal ) || source.Contains( "Group(", StringComparison.Ordinal ), "the vocabulary isn't Slang's" );
		Assert.AreEqual( "Rma", declaration.Material.FieldAttributes["Rma"].Single( a => a.Name == "Packed" )[0] );
	}

	/// <summary>
	/// A surface read back from the cache or an offline compile knows its hooks from the instance file written for it, as a
	/// fresh compile knows them from its type (<see cref="CompiledShader.Hooks"/>).
	/// </summary>
	[TestMethod]
	public void HooksReadBackFromTheInstanceFile()
	{
		static string Instance( SurfaceHooks hooks ) => SlangCompiler.InstanceFile( new SurfaceShape( "m", "T" ) { Hooks = hooks } );
		Assert.AreEqual( SurfaceHooks.None, SlangCompiler.InstanceHooks( Instance( SurfaceHooks.None ) ) );
		Assert.AreEqual( SurfaceHooks.Light, SlangCompiler.InstanceHooks( Instance( SurfaceHooks.Light ) ), "a lit surface's vertices are the engine's" );
		Assert.AreEqual( SurfaceHooks.Displace | SurfaceHooks.Displaces, SlangCompiler.InstanceHooks( Instance( SurfaceHooks.Displace ) ) );
		Assert.AreEqual( SurfaceHooks.VertexStage | SurfaceHooks.Varyings | SurfaceHooks.Shade, SlangCompiler.InstanceHooks( Instance( SurfaceHooks.VertexStage | SurfaceHooks.Varyings | SurfaceHooks.Shade ) ) );
		Assert.AreEqual( SurfaceHooks.None, SlangCompiler.InstanceHooks( null ), "a raw module has none" );

		// Defines, not names: a surface whose struct is named like a define has no hook
		Assert.AreEqual( SurfaceHooks.None, SlangCompiler.InstanceHooks( SlangCompiler.InstanceFile( new SurfaceShape( "m", "SURFACE_DISPLACE" ) ) ) );
		StringAssert.Contains( Instance( SurfaceHooks.Light ), "extension T : SurfaceHookLight {}", "the hook is checked against its signature" );
	}

	[TestMethod]
	public void ImportedSpecializationsShareOnePipelineEntryPerId()
	{
		var stage = new CompiledStage
		{
			Specializations = [new( 107, "Fog", null ), new( 103, "Shadows", null ), new( 107, "Fog", null )]
		};

		var constants = BackendContext.LikelySurfaceConstants( stage, false, new Dictionary<string, int> { ["Fog"] = 1 } );
		Assert.AreEqual( constants.Length, constants.DistinctBy( c => c.Id ).Count() );
		Assert.AreEqual( 1u, constants.Single( c => c.Id == 107 ).Value );
		CollectionAssert.AreEqual( new[] { 107, 103 }, stage.Specializations.Select( s => s.Id ).ToArray() );
	}

	/// <summary>A compiled shader's hooks are kept with it (<see cref="ShaderBinary"/>), every one.</summary>
	[TestMethod]
	public void HooksAreKeptWithTheCompiledShader()
	{
		var instance = SlangCompiler.InstanceFile( new SurfaceShape( "m", "T" ) { Hooks = SurfaceHooks.Light | SurfaceHooks.ShadowOpacity } );
		var shader = new CompiledShader { Name = "T", Tier = ShaderTier.Surface, Material = Borealis.Slang.MaterialLayout.Create( "T", [] ), Passes = new Dictionary<string, CompiledPass>(), Generated = instance, Hooks = SurfaceHooks.Light | SurfaceHooks.ShadowOpacity };

		byte[] Written( bool hooks )
		{
			using var stream = new MemoryStream();
			using ( var w = new BinaryWriter( stream, System.Text.Encoding.UTF8, leaveOpen: true ) ) ShaderBinary.WriteShader( w, shader );
			var bytes = stream.ToArray();
			// An entry from before hooks were written: the same without its last eight bytes
			return hooks ? bytes : bytes[..^8];
		}

		CompiledShader Read( byte[] bytes, Func<string, SurfaceHooks> declared = null )
		{
			using var r = new BinaryReader( new MemoryStream( bytes ) );
			return ShaderBinary.ReadShader( r, "m.shader", [], false, declared );
		}

		Assert.AreEqual( SurfaceHooks.Light | SurfaceHooks.ShadowOpacity, Read( Written( true ) ).Hooks );
		Assert.AreEqual( SurfaceHooks.Light | SurfaceHooks.ShadowOpacity, Read( Written( false ), SlangCompiler.InstanceHooks ).Hooks, "an older entry: read from its instance file" );
	}

	/// <summary>
	/// Declarations are read where they can be: not inside string literals (a group label can say anything), attributes
	/// only in an attribute list.
	/// </summary>
	[TestMethod]
	public void StringsDeclareNothing()
	{
		var labelled = Parse( "", "\t[Group( \"ClipDistances(2)\" )] float A;\n\t[Group( \"try [shader(\" )] float B;\n\t[Group( \"struct Fake : ISurface {\" )] float C;\n\t[Group( \"Subsurface( SubsurfaceModel.Wrap )\" )] float D;\n" );
		Assert.AreEqual( ShaderModuleKind.Surface, labelled.Kind, "a label naming a raw entry isn't one" );
		Assert.AreEqual( 0, labelled.Material.ClipDistances );
		Assert.AreEqual( 1, labelled.Materials.Count );
		Assert.AreEqual( 0, labelled.Material.LightingDefines.Count );
		Assert.AreEqual( 0, labelled.Problems.Count, string.Join( "\n", labelled.Problems ) );
		StringAssert.Contains( labelled.Source, "public float A;" );

		Assert.AreEqual( 0, Parse( "", "\tfloat f() { return ClipDistances( 3 ); }\n" ).Material.ClipDistances, "a call isn't the attribute" );
		Assert.AreEqual( 2, Parse( "[ClipDistances( 2 )]\n[TwoSided]", "\ttypealias VertexInput = V;\n" ).Material.ClipDistances, "an attribute list of its own is the struct's too" );

		// A brace in a label doesn't hide the fields after it from the rewrite
		var braced = Parse( "", "\t[Group( \"Layer {\" )] float A;\n\tTexture2D Color;\n\tfloat B;\n" ).Source;
		StringAssert.Contains( braced, "\tpublic MaterialTexture2D Color;" );
		StringAssert.Contains( braced, "\tpublic float B;" );
		Assert.AreEqual( ShaderModuleKind.None, ShaderDeclaration.KindOf( "static const string Note = \"struct T : ISurface {\";\n" ), "a string naming a struct isn't one" );
	}

	/// <summary>
	/// A surface's own material inputs are the lines active only with <c>MATERIAL_INPUTS</c> defined, by the preprocessor's
	/// branches: an <c>#else</c> of <c>#ifndef</c> is one, <c>#if !MATERIAL_INPUTS</c> alone or the word in a comment isn't.
	/// </summary>
	[TestMethod]
	public void OwnMaterialInputsFollowThePreprocessor()
	{
		const string own = "float OwnKnob < Default( 1.0 ); UiGroup( \"Own\" ); >;\n";
		Assert.IsTrue( SurfaceDeclarations.HasOwnBlock( "s.shader", Surface + "#if MATERIAL_INPUTS\n" + own + "#endif\n" ) );
		Assert.IsTrue( SurfaceDeclarations.HasOwnBlock( "s.shader", Surface + "#ifdef MATERIAL_INPUTS\n" + own + "#endif\n" ) );
		Assert.IsTrue( SurfaceDeclarations.HasOwnBlock( "s.shader", Surface + "#ifndef MATERIAL_INPUTS\nfloat Other;\n#else\n" + own + "#endif\n" ), "its #else" );
		Assert.IsFalse( SurfaceDeclarations.HasOwnBlock( "s.shader", Surface + "#if !MATERIAL_INPUTS\nfloat Other;\n#endif\n" ), "inactive where inputs are read" );
		Assert.IsFalse( SurfaceDeclarations.HasOwnBlock( "s.shader", Surface + "#ifndef MATERIAL_INPUTS\nfloat Other;\n#endif\n" ) );
		Assert.IsFalse( SurfaceDeclarations.HasOwnBlock( "s.shader", "// MATERIAL_INPUTS are generated\n" + Surface ) );
	}

	/// <summary>
	/// A package's surface shipped compiled alone mounts though its notes name the pass header: only a pass module (one
	/// that includes it) is left to the pass modules.
	/// </summary>
	[TestMethod]
	public void CompiledSurfaceNamingThePassHeaderInACommentMounts()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-declaration-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( folder );
		try
		{
			SlangOutput.Write( Path.Combine( folder, "noted.shader_c" ), "test", Notes + Surface, true, [], [], null, [("noted.shader", Notes + Surface)] );
			const string pass = "#include \"sbox/pass.slangh\"\nMode( Default );\n";
			SlangOutput.Write( Path.Combine( folder, "passes.shader_c" ), "test", pass, true, [], [], null, [("passes.shader", pass)] );
			// Loose sources follow the same rule: a pass module isn't a surface to compile, a surface with notes is
			File.WriteAllText( Path.Combine( folder, "loose_pass.shader" ), pass );
			File.WriteAllText( Path.Combine( folder, "loose_noted.shader" ), Notes + Surface );

			var names = SurfaceShaders.MountFiles( folder ).Select( Path.GetFileName ).Order( StringComparer.Ordinal ).ToArray();
			CollectionAssert.AreEqual( new[] { "loose_noted.shader", "noted.shader" }, names );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A field of a layer struct's type is its members, each a material field named for it and the instance, its inputs and
	/// keys carrying the instance's name too; the instance's group and condition reach every member.
	/// </summary>
	[TestMethod]
	public void LayerStructInstancesAreTheirMembers()
	{
		var declaration = ShaderDeclaration.Parse( "import sbox.surface.v1;\n"
			+ "public struct Layer\n{\n"
			+ "\t[Channel( Mask.RGB, Inputs.Color )] Texture2D Color;\n"
			+ "\t[Process( Inputs.Roughness, ImageOp.Inverse ), Channel( Mask.R, Inputs.Roughness )] Texture2D Rough;\n"
			+ "\t[Order( 80 ), ParameterKey( \"Tint\" ), Color] float3 Tint = 1;\n"
			+ "\t[Order( 90 )] float Softness = 0.5;\n}\n"
			+ "public struct S : ISurface\n{\n"
			+ "\t[Range( 0, 1 )] int Extra;\n"
			+ "\t[Group( \"First\", 10 ), Hide( Softness ), TextureAttribute( Color, \"RepresentativeTexture\" )] Layer A;\n"
			+ "\t[Group( \"Second\", 20 ), When( \"Extra >= 1\" ), Source( Softness, \"g_flOldSoftness\" )] Layer B;\n"
			+ "\tpublic void Evaluate( SurfaceInput i, inout SurfaceOutput o ) { o.Albedo = A.Tint * B.Softness; }\n}\n" );
		Assert.IsTrue( declaration.Problems.All( p => p.Contains( "engine-internal", StringComparison.Ordinal ) ), string.Join( "\n", declaration.Problems ) );
		StringAssert.Contains( declaration.Problems[0], "S.B: [Source( Member, \"key\" )] (a .vmat key) is engine-internal material vocabulary", "an engine shader's" );
		var material = declaration.Material;
		CollectionAssert.AreEqual( new[] { "ColorA", "RoughA", "TintA", "SoftnessA", "ColorB", "RoughB", "TintB", "SoftnessB" }, material.Layers.Values.SelectMany( l => l.Members ).Select( m => m.Name ).ToArray() );

		IReadOnlyList<SurfaceAttribute> Of( string field ) => material.FieldAttributes[field];
		string Arguments( string field, string name ) => Of( field ).FirstOrDefault( a => a.Name == name ) is { } a ? string.Join( " | ", a.Arguments ) : null;
		Assert.AreEqual( "First,10", Arguments( "ColorA", "Group" ) );
		Assert.AreEqual( "RGB: ColorA | BC7", Arguments( "ColorA", "Pack" ), "a channel without a [Pack] makes a BC7 texture" );
		Assert.IsNotNull( Arguments( "ColorA", "Srgb" ), "its colour follows the recipe's first input" );
		Assert.IsNull( Arguments( "RoughA", "Srgb" ) );
		Assert.AreEqual( "RepresentativeTexture", Arguments( "ColorA", "TextureAttribute" ) );
		Assert.IsNull( Arguments( "ColorB", "TextureAttribute" ) );
		Assert.AreEqual( "TextureRoughnessB | Second,20/30 | Inverse", Arguments( "RoughB", "InputWith" ), "an input without [Input] keeps its field's pane" );
		Assert.AreEqual( "First,10/80", Arguments( "TintA", "Group" ) );
		Assert.AreEqual( "g_vTintA", Arguments( "TintA", "Source" ) );
		Assert.IsNotNull( Arguments( "SoftnessA", "Hidden" ) );
		Assert.AreEqual( "g_flOldSoftness", Arguments( "SoftnessB", "Source" ) );
		Assert.AreEqual( "Extra >= 1", Arguments( "ColorB", "When" ), "a texture exists when the instance's condition holds" );
		Assert.AreEqual( "Extra >= 1", Arguments( "TintB", "ShowIf" ), "a value is shown when it holds" );

		var source = declaration.Source;
		StringAssert.Contains( source, "public MaterialTexture2D Color;" );
		StringAssert.Contains( source, "public float3 Tint = 1;" );
		StringAssert.Contains( source, "public Layer A;" );

		var wrong = ShaderDeclaration.Parse( declaration.Text.Replace( "Hide( Softness )", "Hide( Softnes )" ).Replace( "Source( Softness, \"g_flOldSoftness\" )", "Range( 0, 1 )" ) );
		StringAssert.Contains( string.Join( "\n", wrong.Problems ), "S.A: [Hide] names a member of the layer struct (Color, Rough, Tint, Softness), not Softnes: did you mean Softness?" );
		StringAssert.Contains( string.Join( "\n", wrong.Problems ), "S.B: a layer struct's field takes [Group]" );
	}

	/// <summary>
	/// What a surface is implies the attributes it would otherwise restate: a lit one needs a light probe, an opaque one that
	/// keeps the mesh's vertices draws its depth by the shared positions-only material, and [VertexPaint( Field )] is the
	/// vertex paint tool's attributes for each layer count the field allows.
	/// </summary>
	[TestMethod]
	public void WhatASurfaceIsImpliesItsAttributes()
	{
		static string Struct( ShaderDeclaration d ) => string.Join( "; ", d.Material.Attributes.Where( a => a.Name != "Features" && a.Name != "Vertex" ).Select( a => $"{a.Name}( {string.Join( ", ", a.Arguments )} )" ) );
		const string evaluate = "\tpublic void Evaluate( SurfaceInput i, inout SurfaceOutput o ) {}\n";
		Assert.AreEqual( "Inferred( NeedsLightProbe ); Inferred( ShadowFastPath )", Struct( Parse( "", evaluate ) ) );
		Assert.AreEqual( "Inferred( ShadowFastPath )", Struct( Parse( "", "\tpublic void Evaluate( SurfaceInput i, inout SurfaceOutput o ) { o.Albedo = 1; o.Unlit = true; }\n" ) ), "an unlit surface reads no probe" );
		Assert.AreEqual( "Inferred( NeedsLightProbe ); Inferred( ShadowFastPath )", Struct( Parse( "", "\tbool Glow;\n\tpublic void Evaluate( SurfaceInput i, inout SurfaceOutput o ) { if ( Glow ) { o.Unlit = true; } }\n" ) ), "unlit behind a branch is lit as far as it knows" );
		Assert.AreEqual( "Inferred( NeedsLightProbe ); Inferred( ShadowFastPath )", Struct( Parse( "", "\tbool Glow;\n\tpublic void Evaluate( SurfaceInput i, inout SurfaceOutput o ) { o.Unlit = Glow; }\n" ) ), "unlit from a field" );
		StringAssert.Contains( string.Join( "\n", Parse( "[Unlit]" ).Problems ), "S: [Unlit] isn't an attribute a surface struct takes" );
		Assert.AreEqual( "Inferred( NeedsLightProbe ); AlphaTest(  )", Struct( Parse( "[AlphaTest]", evaluate ) ) );
		Assert.AreEqual( "Inferred( NeedsLightProbe )", Struct( Parse( "", evaluate + "\tpublic void Vertex( inout WorldVertexInput v, inout Varyings values ) { v.Position.z += 1; }\n" ) ), "a Vertex that moves its vertices" );
		Assert.AreEqual( "Inferred( NeedsLightProbe ); Inferred( ShadowFastPath )", Struct( Parse( "", evaluate + "\tpublic void Vertex( inout WorldVertexInput v, inout Varyings values ) { values.Paint = v.Position.z; }\n" ) ), "one that reads them" );
		Assert.AreEqual( "AttributeIf( NeedsLightProbe, Lit ); Inferred( ShadowFastPath )", Struct( Parse( "[ShaderFlagIf( \"NeedsLightProbe\", \"Lit\" )]", "\tbool Lit;\n" + evaluate ) ), "one it writes stands" );

		var painted = Parse( "[VertexPaint( Extra )]", "\t[Range( 0, 2 )] int Extra;\n" + evaluate );
		Assert.AreEqual( "Inferred( NeedsLightProbe ); AttributeExpression( VertexPaintUI2Layer, Extra == 1 ); AttributeExpression( VertexPaintUI3Layer, Extra == 2 ); Attribute( VertexPaintUIPickColor ); Inferred( ShadowFastPath )", Struct( painted ) );
		StringAssert.Contains( string.Join( "\n", Parse( "[VertexPaint( Extra )]", "\tint Extra;\n" + evaluate ).Problems ), "[VertexPaint( Extra )] takes a bool, or an int whose [Range( 0, n )]" );

		var converted = ShaderDeclaration.Parse( "// rock.shader, converted by Borealis.Slang's ShaderConverter\n" + Surface );
		Assert.IsFalse( converted.Material.Attributes.Any( a => a.Name == "Inferred" ), "a converted module's declarations stay as written" );
	}
}
