using Borealis.Backend;
using Borealis.Source2;
using Sandbox.ShaderCompiler;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// The typed module kinds (<c>import sbox.compute.v1;</c>, <c>sbox.pass.v1</c>, <c>sbox.post.v1</c>): each compiles and binds
/// its globals by their names, a post-process struct's Shade is drawn by the engine's stages, and a misplaced or unknown
/// attribute, or the old dialect, is an error. See docs/reference/borealis-standalone-modules.md.
/// </summary>
[TestClass]
public class PassSyntaxTests
{
	/// <summary>The compiler, searching <paramref name="before"/> ahead of the core shaders.</summary>
	static (SlangCompiler Compiler, string Shaders) Compiler( params string[] before )
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "gpu_driven.slangh" ) ) );
		if ( core is null ) Missing.Content( "No core shaders" );
		var native = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !File.Exists( Path.Combine( native, EngineFolders.Library( "slang" ) ) ) ) Missing.Content( "The engine's Slang isn't built" );
		var shaders = Path.Combine( core, "shaders" );
		return (new SlangCompiler( native, [.. before, shaders] ), shaders);
	}

	/// <summary>An author's module: outside the engine's shaders.</summary>
	static PassModule Module( string shaders, string text, params string[] before ) => PassModule.FromText( Path.Combine( Path.GetTempPath(), "sbox-pass-syntax-test", "author_module.shader" ), text, [.. before, shaders] );

	static string Errors( string shaders, string text ) => Assert.ThrowsException<ShaderCompileException>( () => Module( shaders, text ) ).Errors;

	static string Template( string shaders, string name )
	{
		var path = Path.Combine( Path.GetDirectoryName( Path.GetDirectoryName( shaders ) ), "templates", name );
		if ( !File.Exists( path ) ) Missing.Content( $"No {name} template" );
		return File.ReadAllText( path );
	}

	static CompiledStage Compile( SlangCompiler compiler, PassModule module, StageKind stage, params (string Name, int Value)[] set )
	{
		var values = module.Combos( stage ).ToDictionary( c => c.Name, c => c.Min );
		foreach ( var (name, value) in set ) values[name] = value;
		return compiler.CompilePass( module, stage, values ).Stage;
	}

	static Dictionary<string, string> States( PassModule module )
	{
		var states = new Dictionary<string, string>();
		foreach ( var (state, value) in module.RenderStates( module.Combos( StageKind.Pixel ).ToDictionary( c => c.Name, c => c.Min ) ) ) states[state] = value;
		return states;
	}

	static string Pass( string globals = "", string pixelAttributes = "" ) => $$"""
		import sbox.pass.v1;
		{{globals}}
		[shader( "vertex" )] PixelInput MainVs( VertexInput i ) { return FinalizeVertex( ProcessVertex( i ) ); }
		{{pixelAttributes}}
		[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0 { return 1; }
		""";

	static string Post( string structAttributes = "", string fields = "", string shade = "return i.Scene( i.Uv );" ) => $$"""
		import sbox.post.v1;
		{{structAttributes}}
		public struct Effect : IPostProcess
		{
			{{fields}}
			public float4 Shade( PostInput i ) { {{shade}} }
		}
		""";

	/// <summary>A compute module's globals bind by their own names, or the one [Attribute] gives; defaults are initializers.</summary>
	[TestMethod]
	public void AComputeModuleBindsByName()
	{
		var (compiler, shaders) = Compiler();
		var module = Module( shaders, """
			import sbox.compute.v1;
			RWTexture2D<float4> Result;
			[Attribute( "Second" )] RWTexture2D<float4> Other;
			float Scale = 2;
			[numthreads( 8, 8, 1 )]
			[shader( "compute" )]
			void MainCs( uint3 id : SV_DispatchThreadID ) { Result[id.xy] = Scale; Other[id.xy] = 1; }
			""" );

		Assert.IsTrue( module.Standalone && module.Has( StageKind.Compute ) );
		CollectionAssert.AreEqual( new[] { "Default" }, module.Modes.Select( m => m.Name ).ToArray() );
		var compute = Compile( compiler, module, StageKind.Compute );
		CollectionAssert.AreEquivalent( new[] { "Result", "Second" }, compute.Bindings.Where( b => b.Kind == BindingKind.StorageTexture ).Select( b => b.Name ).ToArray() );
		var scale = compute.Globals.Members.Single( m => m.Attribute == "Scale" );
		CollectionAssert.AreEqual( new[] { 2f }, scale.Annotations.Default );
	}

	/// <summary>
	/// A graphics pass's [Feature] field is a static combo its branches fold on, a [Group] field a material value saved as a
	/// surface field is, and the pixel entry's attributes its render state.
	/// </summary>
	[TestMethod]
	public void AGraphicsPassHasFeaturesMaterialValuesAndState()
	{
		var (compiler, shaders) = Compiler();
		var module = Module( shaders, Template( shaders, "graphics_pass.shader" ) );

		var feature = module.Features.Single();
		Assert.AreEqual( ("F_WIREFRAME", 0, 1), (feature.Name, feature.Min, feature.Max) );
		CollectionAssert.AreEqual( new[] { "Forward" }, module.Modes.Select( m => m.Name ).ToArray(), "a blended pass draws in no depth prepass" );

		var off = Compile( compiler, module, StageKind.Pixel );
		var on = Compile( compiler, module, StageKind.Pixel, ("S_WIREFRAME", 1) );
		CollectionAssert.AreNotEqual( off.Spirv, on.Spirv, "the feature's branch folds per variant" );

		var tint = off.Globals.Members.Single( m => m.Attribute == "g_vTint" );
		CollectionAssert.AreEqual( new[] { 1f, 1f, 1f }, tint.Annotations.Default );
		Assert.IsNull( tint.Annotations.Attribute, "a material value, not the draw's" );

		var states = States( module );
		Assert.AreEqual( ("1", "SRC_ALPHA", "INV_SRC_ALPHA"), (states["BlendEnable"], states["SrcBlend"], states["DstBlend"]) );

		var opaque = Module( shaders, Pass( pixelAttributes: "[TwoSided, DepthBias( 1, 2 ), ShaderFlag( \"DoNotCastShadows\" )]" ) );
		CollectionAssert.AreEqual( new[] { "Forward", "Depth" }, opaque.Modes.Select( m => m.Name ).ToArray(), "an opaque mesh pass draws in the depth prepass" );
		var opaqueStates = States( opaque );
		Assert.AreEqual( ("NONE", "1", "2"), (opaqueStates["CullMode"], opaqueStates["DepthBias"], opaqueStates["SlopeScaleDepthBias"]) );
		StringAssert.Contains( opaque.Text, "BoolAttribute( DoNotCastShadows, true );" );
	}

	/// <summary>
	/// A post-process module's struct is drawn by stages the engine writes: a full-screen vertex stage, and a pixel entry
	/// that fills a PostInput and returns the struct's Shade. Its fields are the draw's values by name, its attributes the
	/// draw's state.
	/// </summary>
	[TestMethod]
	public void APostProcessModuleWrapsShade()
	{
		var (compiler, shaders) = Compiler();
		var module = Module( shaders, Template( shaders, "post_process.shader" ) );

		CollectionAssert.AreEqual( new[] { "Default", "Forward" }, module.Modes.Select( m => m.Name ).ToArray() );
		StringAssert.Contains( module.Text, $"{PassSyntax.ReservedPrefix}Tint effect = {{}};" );
		StringAssert.Contains( module.Text, "return effect.Shade( i );" );

		var vertex = Compile( compiler, module, StageKind.Vertex );
		CollectionAssert.AreEqual( new[] { "POSITION", "TEXCOORD" }, vertex.Inputs.OrderBy( i => i.Location ).Select( i => i.Semantic ).ToArray() );

		var pixel = Compile( compiler, module, StageKind.Pixel );
		Assert.IsTrue( pixel.Bindings.Any( b => b.Name == "ColorBuffer" && b.Annotations?.SrgbRead == true ), "the scene binds as ColorBuffer, read as sRGB" );
		CollectionAssert.AreEqual( new[] { 1f, 1f, 1f }, pixel.Globals.Members.Single( m => m.Attribute == "Color" ).Annotations.Default );
		CollectionAssert.AreEqual( new[] { 1f }, pixel.Globals.Members.Single( m => m.Attribute == "Strength" ).Annotations.Default );
		var states = States( module );
		Assert.AreEqual( ("0", "0"), (states["DepthEnable"], states["DepthWriteEnable"]), "drawn over the view" );

		// Depth and world position, and the struct's attributes as its state
		var fog = Module( shaders, Post( "[Blend( BlendMode.Additive )]", "float3 Haze;", "return float4( Haze *saturate( i.Depth( i.Uv ) / 1000 ) * frac( i.WorldPosition( i.Uv ).z ), 1 );" ) );
		Assert.IsNotNull( Compile( compiler, fog, StageKind.Pixel ).Spirv );
		var fogStates = States( fog );
		Assert.AreEqual( ("SRC_ALPHA", "ONE"), (fogStates["SrcBlend"], fogStates["DstBlend"]) );
	}

	/// <summary>An attribute a kind doesn't take, or one in the wrong place, is an error that says where it goes.</summary>
	[TestMethod]
	public void AnUnknownOrMisplacedAttributeIsAnError()
	{
		var (_, shaders) = Compiler();

		StringAssert.Contains( Errors( shaders, Pass( "[Grup( \"Color\" )] float3 Tint = 1;" ) ), "(2): error: Tint: [Grup] isn't an attribute of a graphics pass's global: did you mean [Group]?" );
		StringAssert.Contains( Errors( shaders, Pass( "[Blend( BlendMode.Alpha )] float3 Tint = 1;" ) ), "Tint: [Blend] goes on the pixel entry" );
		StringAssert.Contains( Errors( shaders, Pass( pixelAttributes: "[Blend( BlendMode.Alpah )]" ) ), "did you mean BlendMode.Alpha?" );
		StringAssert.Contains( Errors( shaders, Pass( pixelAttributes: "[NoDepthWirte]" ) ), "[NoDepthWirte] isn't an attribute" );
		StringAssert.Contains( Errors( shaders, Post( fields: "[Group( \"Look\" )] float Amount;" ) ), "Amount: [Group] makes a material value, which a post-process module doesn't have" );
		StringAssert.Contains( Errors( shaders, Post( "[PostProcess]" ) ), "[PostProcess] isn't an attribute" );
		StringAssert.Contains( Errors( shaders, Post() + "\npublic struct Again : IPostProcess { public float4 Shade( PostInput i ) { return 0; } }\n" ), "Expected one struct implementing IPostProcess in this module; this one declares 2: Effect, Again" );
		StringAssert.Contains( Errors( shaders, Pass().Replace( "MainPs", "Pixel" ) ), "Pixel: a graphics pass's pixel entry is MainPs" );
	}

	/// <summary>The old dialect stays the engine's own: a typed module using any of it is an error naming the typed form.</summary>
	[TestMethod]
	public void TheOldDialectIsAnErrorInATypedModule()
	{
		var (_, shaders) = Compiler();

		StringAssert.Contains( Errors( shaders, Pass( "#include \"sbox/pass.slangh\"" ) ), "(2): error: #include is the old dialect, which a graphics pass doesn't use" );
		StringAssert.Contains( Errors( shaders, Pass( "Mode( Forward );" ) ), "Mode( ... ) is the old dialect" );
		StringAssert.Contains( Errors( shaders, Pass( "Feature( F_GLOW, 0..1 );" ) ), "Feature( ... ) is the old dialect" );
		StringAssert.Contains( Errors( shaders, Post( fields: "float Amount < Attribute( \"Amount\" ); Default( 1 ); >;" ) ), "< Attribute( ... ); > is the old dialect's annotation" );
		StringAssert.Contains( Errors( shaders, Pass( "#if ( PROGRAM == VFX_PROGRAM_PS )\n#endif" ) ), "#if is the old dialect" );
		StringAssert.Contains( Errors( shaders, Pass( "static const int Stage = PROGRAM;" ) ), "PROGRAM is the old dialect" );
	}

	/// <summary>
	/// An author's global, feature or post-process field compiles under a reserved name, so one named like an engine global
	/// (g_vViewportSize, g_vFogColor) is the author's own: read by its written name (and as this.Name in the post struct, and
	/// from the module's other functions), bound by that name, its initializer its default.
	/// </summary>
	[TestMethod]
	public void AuthorNamesNeverMeetTheEngines()
	{
		var (compiler, shaders) = Compiler();

		var post = Module( shaders, Post( fields: "float3 FogColor = float3( 1, 0.5, 0 );\n\tfloat2 g_vViewportSize = 3;\n\t[Attribute( \"ColorBuffer\" ), Srgb] Texture2D Scene;",
			shade: "return float4( Fog() * this.g_vViewportSize.x * i.Depth( i.Uv ), 1 ) + Scene.SampleLevel( g_sBilinearClamp, i.Uv, 0 );" ) + "\nfloat3 Fog() { return FogColor; }\n" );
		var pixel = Compile( compiler, post, StageKind.Pixel );
		var fog = pixel.Globals.Members.Single( m => m.Attribute == "FogColor" );
		var size = pixel.Globals.Members.Single( m => m.Attribute == "g_vViewportSize" );
		CollectionAssert.AreEqual( new[] { 1f, 0.5f, 0f }, fog.Annotations.Default );
		CollectionAssert.AreEqual( new[] { 3f, 3f }, size.Annotations.Default );
		Assert.AreEqual( PassSyntax.ReservedPrefix + "g_vViewportSize", size.Name, "the field's name underneath is the reserved one" );
		Assert.IsTrue( pixel.Bindings.Any( b => b.Name == "ColorBuffer" && b.Annotations?.SrgbRead == true ), "a field bound to an engine attribute still binds" );

		var pass = Module( shaders, """
			import sbox.pass.v1;
			float3 g_vFogColor = 1;
			[Feature] bool g_bFogEnabled;
			[shader( "vertex" )] PixelInput MainVs( VertexInput i ) { return FinalizeVertex( ProcessVertex( i ) ); }
			[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0 { return float4( g_bFogEnabled ? g_vFogColor : 0, 1 ); }
			""" );
		var passPixel = Compile( compiler, pass, StageKind.Pixel, ("S" + pass.Features.Single().Name[1..], 1) );
		CollectionAssert.AreEqual( new[] { 1f, 1f, 1f }, passPixel.Globals.Members.Single( m => m.Attribute == "g_vFogColor" ).Annotations.Default );

		var compute = Module( shaders, """
			import sbox.compute.v1;
			RWTexture2D<float4> Result;
			float2 g_vViewportSize = 4;
			[numthreads( 8, 8, 1 )]
			[shader( "compute" )]
			void MainCs( uint3 id : SV_DispatchThreadID ) { Result[id.xy] = g_vViewportSize.x; }
			""" );
		var kernel = Compile( compiler, compute, StageKind.Compute );
		Assert.IsTrue( kernel.Bindings.Any( b => b.Name == "Result" && b.Kind == BindingKind.StorageTexture ) );
		CollectionAssert.AreEqual( new[] { 4f, 4f }, kernel.Globals.Members.Single( m => m.Attribute == "g_vViewportSize" ).Annotations.Default );

		StringAssert.Contains( Errors( shaders, Pass( "float __sbox_Tint;" ) ), "__sbox_Tint: names starting with __sbox_ are the compiler's" );
	}

	/// <summary>
	/// A global, function or type the engine adds to a kind's declarations later breaks no module written before it: the
	/// templates, and a module with its own functions and constants, still compile against kind headers that declare their
	/// names.
	/// </summary>
	[TestMethod]
	public void AnEngineGlobalAddedLaterBreaksNoModule()
	{
		var (_, shaders) = Compiler();
		var later = Path.Combine( Path.GetTempPath(), "sbox-pass-syntax-test", "later" );
		foreach ( var kind in new[] { "compute", "pass", "post" } )
		{
			var header = Path.Combine( later, "sbox", kind, "v1.slangh" );
			Directory.CreateDirectory( Path.GetDirectoryName( header ) );
			var text = File.ReadAllText( Path.Combine( shaders, "sbox", kind, "v1.slangh" ) );
			var guard = $"#define SBOX_{kind.ToUpperInvariant()}_V1_SLANGH";
			Assert.IsTrue( text.Contains( guard, StringComparison.Ordinal ), $"{kind}'s header guard" );
			File.WriteAllText( header, text.Replace( guard, guard + "\nfloat3 Color;\nfloat Strength;\nfloat3 Tint;\nTexture2D Result;\nstatic const bool Wireframe = true;\nstatic const int Taps = 2;\nfloat3 Fetch( float2 uv ) { return 0; }\nstruct Effect { float X; };\n", StringComparison.Ordinal ) );
		}

		var (compiler, _) = Compiler( later );
		var post = Module( shaders, Template( shaders, "post_process.shader" ), later );
		var strength = Compile( compiler, post, StageKind.Pixel ).Globals.Members.Single( m => m.Name == PassSyntax.ReservedPrefix + "Strength" );
		Assert.AreEqual( "Strength", strength.Attribute );
		CollectionAssert.AreEqual( new[] { 1f }, strength.Annotations.Default );

		var own = Module( shaders, Post( fields: "float Amount = 1;", shade: "return float4( Fetch( i.Uv ) * Taps * Amount, 1 );" ) + "\nstatic const int Taps = 6;\nfloat3 Fetch( float2 uv ) { return uv.xyy; }\n", later );
		Assert.IsNotNull( Compile( compiler, own, StageKind.Pixel ).Spirv );

		var pass = Module( shaders, Template( shaders, "graphics_pass.shader" ), later );
		Assert.IsNotNull( Compile( compiler, pass, StageKind.Pixel, ("S_WIREFRAME", 1) ).Spirv );

		var compute = Module( shaders, Template( shaders, "compute.shader" ), later );
		Assert.IsTrue( Compile( compiler, compute, StageKind.Compute ).Bindings.Any( b => b.Name == "Result" && b.Kind == BindingKind.StorageTexture ) );
	}

	/// <summary>
	/// [Attribute( "X" )] on a global or post field binds it to the attribute X; a flag the shader sets is [ShaderFlag] on the
	/// pixel entry or the post struct. The old [DrawAttribute], and either one where it doesn't go, is an error saying where.
	/// </summary>
	[TestMethod]
	public void AttributeBindsAndShaderFlagFlags()
	{
		var (_, shaders) = Compiler();

		var flagged = Module( shaders, Post( "[ShaderFlag( \"bWantsFBCopyTexture\" )]", "[Attribute( \"HudTexture\" )] Texture2D Hud;", "return Hud.SampleLevel( g_sBilinearClamp, i.Uv, 0 );" ) );
		StringAssert.Contains( flagged.Text, "BoolAttribute( bWantsFBCopyTexture, true );" );
		StringAssert.Contains( flagged.Text, $"Texture2D {PassSyntax.ReservedPrefix}Hud < Attribute( \"HudTexture\" ); >;" );

		StringAssert.Contains( Errors( shaders, Pass( "[DrawAttribute( \"Glow\" )] float Glow;" ) ), "(2): error: Glow: [DrawAttribute] is [Attribute( \"Name\" )]: it goes on a global, binding it to the attribute Name" );
		StringAssert.Contains( Errors( shaders, Post( fields: "[DrawAttribute( \"Glow\" )] float Glow;" ) ), "it goes on a global or a field of the struct implementing IPostProcess" );
		StringAssert.Contains( Errors( shaders, Pass( pixelAttributes: "[Attribute( \"DoNotCastShadows\" )]" ) ), "MainPs: [Attribute( \"Name\" )] binds a global to the attribute Name, so it goes on one; a flag the shader sets is [ShaderFlag( \"Name\" )] on the pixel entry" );
		StringAssert.Contains( Errors( shaders, Post( "[Attribute( \"bWantsFBCopyTexture\" )]" ) ), "a flag the shader sets is [ShaderFlag( \"Name\" )] on the struct implementing IPostProcess" );
		StringAssert.Contains( Errors( shaders, Pass( "[ShaderFlag( \"Glow\" )] float Glow;" ) ), "Glow: [ShaderFlag( \"Name\" )] goes on the pixel entry" );
		StringAssert.Contains( Errors( shaders, Pass( "[ShaderFlag( \"Glow\" )] float Helper() { return 1; }" ) ), "Helper: [ShaderFlag( \"Name\" )] goes on the pixel entry" );
		StringAssert.Contains( Errors( shaders, "import sbox.compute.v1;\n[ShaderFlag( \"X\" ), numthreads( 1, 1, 1 ), shader( \"compute\" )] void MainCs() {}\n" ), "MainCs: [ShaderFlag( \"Name\" )] isn't a compute module's: a compute module has no flags" );
	}
}
