using Sandbox.ShaderCompiler;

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
}
