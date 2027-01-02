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

	/// <summary>A condition reads on after a comment in it, and divides as integers do.</summary>
	[TestMethod]
	[DataRow( "1 /* a comment */ && D_PICK", 1 )]
	[DataRow( "/* a comment */ D_PICK // another", 1 )]
	[DataRow( "1 / 2", 0 )]
	[DataRow( "3 / 2 == 1", 1 )]
	public void ConditionsReadAsSlangReadsThem( string condition, int holds )
	{
		var lines = PassPreprocessor.ActiveLines( "/m.shader", $"#if {condition}\nkept\n#endif\n", new Dictionary<string, int> { ["D_PICK"] = 1 } );
		Assert.AreEqual( holds == 1, lines.Contains( "kept" ) );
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
