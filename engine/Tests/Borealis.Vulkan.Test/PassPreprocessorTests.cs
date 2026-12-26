using Borealis.Slang;

namespace BorealisVulkanTests;

/// <summary>
/// The pass module preprocessor's expressions: a define's value is expanded inside its user's, up to a depth, so a define
/// that names itself, directly or through others, is a format error its callers handle rather than a stack overflow.
/// </summary>
[TestClass]
public class PassPreprocessorTests
{
	static Dictionary<string, string> Chain( int length )
	{
		var defines = new Dictionary<string, string>();
		for ( int i = 0; i < length - 1; i++ ) defines[$"D{i}"] = $"D{i + 1}";
		defines[$"D{length - 1}"] = "7";
		return defines;
	}

	[TestMethod]
	public void CyclesAreFormatErrors()
	{
		Assert.IsNull( PassPreprocessor.Holds( "A", new Dictionary<string, string> { ["A"] = "A" } ), "a define naming itself" );
		Assert.IsNull( PassPreprocessor.Holds( "A + 1", new Dictionary<string, string> { ["A"] = "B", ["B"] = "C && A" } ), "defines naming each other" );
		Assert.ThrowsException<FormatException>( () => PassPreprocessor.ActiveLines( "/m.shader", "#define A (A)\n#if A\nx\n#endif\n", new Dictionary<string, int>() ),
			"an #if with a cycle is a format error for the module's reader" );
	}

	/// <summary>
	/// Values that compile to the same code share a key: a combo only render states read (and the comments beside them)
	/// changes nothing; one that code reads, directly, through a define or by picking other code, does.
	/// </summary>
	[TestMethod]
	public void CodeKeysIgnoreWhatCompilesToNothing()
	{
		var module = PassModule.FromText( "/m.shader", """
			#define RenderState( ... )
			#define DynamicCombo( name, range, sys ) ;
			DynamicCombo( D_STATE, 0..1, Sys( ALL ) );
			DynamicCombo( D_READ, 0..1, Sys( ALL ) );
			DynamicCombo( D_PICK, 0..1, Sys( ALL ) );
			DynamicCombo( D_DEFINED, 0..1, Sys( ALL ) );
			#if D_STATE
				// Off
				RenderState( DepthEnable, false );
			#else
				// On
				RenderState( DepthEnable, true );
			#endif
			#if 1 /* keep the rest of the condition */ && D_PICK
			static const float g_flPicked = 1;
			#else
			static const float g_flPicked = 0;
			#endif
			#define DEFINED D_DEFINED
			[shader( "pixel" )] float4 MainPs() : SV_Target0 { return float4( D_READ, g_flPicked, DEFINED, 1 ); }
			""" );

		string Key( string combo, int value ) => module.CodeKey( StageKind.Pixel, new Dictionary<string, int> { ["D_STATE"] = 0, ["D_READ"] = 0, ["D_PICK"] = 0, ["D_DEFINED"] = 0, [combo] = value } );
		Assert.AreEqual( Key( "D_STATE", 0 ), Key( "D_STATE", 1 ), "render states and comments alone" );
		Assert.AreNotEqual( Key( "D_READ", 0 ), Key( "D_READ", 1 ), "read by code" );
		Assert.AreNotEqual( Key( "D_PICK", 0 ), Key( "D_PICK", 1 ), "picks other lines" );
		Assert.AreNotEqual( Key( "D_DEFINED", 0 ), Key( "D_DEFINED", 1 ), "read through a define" );
	}

	[TestMethod]
	public void GeneratedGpuDrivenCodeKeysCoverBothForms()
	{
		var module = PassModule.FromText( "/m.shader", """
			#include "sbox/pass.slangh"
			Mode( Forward );
			[shader( "vertex" )] float4 MainVs( float3 p : POSITION ) : SV_Position { return float4( p, 1 ); }
			#if BOREALIS_EMBEDDED_GPU_DRIVEN
			static const float g_flForm = D_OWN;
			#else
			static const float g_flForm = D_CPU;
			#endif
			[shader( "pixel" )] float4 MainPs() : SV_Target0 { return g_flForm; }
			""" );
		Assert.IsTrue( module.GeneratesGpuDriven );

		string Key( StageKind stage, string combo, int value ) => module.CodeKey( stage, new Dictionary<string, int>
		{
			[PassModule.GpuDrivenCombo] = 1,
			["D_OWN"] = 0,
			["D_CPU"] = 0,
			["S_MODE_DEPTH"] = 0,
			[combo] = value,
		} );
		Assert.AreNotEqual( Key( StageKind.Pixel, "D_OWN", 0 ), Key( StageKind.Pixel, "D_OWN", 1 ), "the GPU-driven code" );
		Assert.AreNotEqual( Key( StageKind.Pixel, "D_CPU", 0 ), Key( StageKind.Pixel, "D_CPU", 1 ), "the CPU-driven layout" );
		Assert.AreNotEqual( Key( StageKind.Pixel, "S_MODE_DEPTH", 0 ), Key( StageKind.Pixel, "S_MODE_DEPTH", 1 ), "Depth writes ids in the pixel stage" );
		var vertex = Key( StageKind.Vertex, "S_MODE_DEPTH", 0 );
		Assert.IsNotNull( vertex );
		Assert.AreEqual( vertex, Key( StageKind.Vertex, "S_MODE_DEPTH", 1 ), "the generated vertex entry ignores Depth" );
	}

	[TestMethod]
	public void ChainsUpToTheDepthExpand()
	{
		Assert.AreEqual( true, PassPreprocessor.Holds( "D0 == 7", Chain( 32 ) ), "32 defines deep" );
		Assert.IsNull( PassPreprocessor.Holds( "D0 == 7", Chain( 33 ) ), "33 is past the depth" );

		// Siblings don't add up: many defines side by side, each a few deep
		var defines = Chain( 30 );
		Assert.AreEqual( true, PassPreprocessor.Holds( string.Join( " && ", Enumerable.Repeat( "D0 == 7", 40 ) ), defines ) );
		var lines = PassPreprocessor.ActiveLines( "/m.shader", "#define C 7\n#define B C\n#define A B\n#if A == 7 && B == 7\nkept\n#endif\n", new Dictionary<string, int>() );
		CollectionAssert.Contains( lines, "kept" );
	}

	/// <summary>
	/// A line that starts inside a block comment is text, never a directive: an <c>#endif*/</c> closing a commented-out
	/// <c>/*#if</c> ends no <c>#if</c>, and stays among the lines with the comment's close, so a material input after it is
	/// still read when a later comment follows.
	/// </summary>
	[TestMethod]
	public void DirectivesInBlockCommentsAreText()
	{
		var module = PassModule.FromText( "/m.shader", """
			/*#if S_X
			#endif*/
			CreateInputTexture2D( TextureColor, Srgb, 8, "", "_color", "Color", Default3( 1, 1, 1 ) );
			Texture2D g_tColor < Channel( RGB, Box( TextureColor ), Srgb ); OutputFormat( DXT1 ); SrgbRead( true ); >;
			[shader( "pixel" )] float4 MainPs() : SV_Target0 { return g_tColor.Sample( g_sSampler, 0 ); }
			/* a later comment */
			""" );
		Assert.IsTrue( MaterialInputs.Read( module, new Dictionary<string, int>() ).Inputs.ContainsKey( "TextureColor" ), "the input between the comments" );

		var lines = PassPreprocessor.ActiveLines( "/m.shader", "#if 0\n/*#if 1\n#endif*/\nhidden\n#endif\nkept\n", new Dictionary<string, int>() );
		CollectionAssert.DoesNotContain( lines, "hidden", "the #endif in the comment ends no #if" );
		CollectionAssert.Contains( lines, "kept" );
	}
}
