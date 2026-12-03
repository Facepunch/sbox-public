using System.Linq;

namespace CompilingTests.CodeAccess;

// Whatever a game installs in a process-wide framework table is called by the engine and the menu afterwards
[TestClass]
[DoNotParallelize]
public class ProcessWideHookTest
{
	static CodeAccessGate.Result Verify( string source )
	{
		var result = CodeAccessGate.Verify( source, runGenerator: false );
		Assert.IsFalse( result.EmitFailed, $"fixture must be valid C#: {result}" );
		return result;
	}

	static void AssertDenied( string source, string expected )
	{
		var result = Verify( source );

		Assert.IsTrue( result.Denied.Any( x => x.Contains( expected ) ), $"Expected an access error for '{expected}': {result}" );
	}

	static void AssertAllowed( string source )
	{
		var result = Verify( source );

		Assert.AreEqual( 0, result.Denied.Count, $"Control must pass: {result}" );
	}

	[DataTestMethod]
	[DataRow( "public static class P { public static void M( System.UriParser parser ) => System.UriParser.Register( parser, \"avatar\", -1 ); }" )]
	public void UriParser_Register_Is_Rejected( string source )
	{
		AssertDenied( source, "System.UriParser.Register" );
	}

	[DataTestMethod]
	[DataRow( "public static class P { public static string M( string url ) => System.Uri.TryCreate( url, System.UriKind.Absolute, out var uri ) ? uri.Host : null; }" )]
	[DataRow( "public static class P { public static bool M() => System.UriParser.IsKnownScheme( \"http\" ); }" )]
	[DataRow( "public sealed class P : System.UriParser { }" )]
	[DataRow( "public static class P { public static System.Uri M( string url ) => new System.UriBuilder( url ) { Scheme = System.Uri.UriSchemeHttps }.Uri; }" )]
	[DataRow( "public static class P { public static string M( string text ) { try { return System.Uri.EscapeDataString( text ); } catch ( System.UriFormatException ) { return null; } } }" )]
	public void Uri_Is_Allowed( string source )
	{
		AssertAllowed( source );
	}

	[DataTestMethod]
	[DataRow( "CurrentCulture" )]
	[DataRow( "CurrentUICulture" )]
	[DataRow( "DefaultThreadCurrentCulture" )]
	[DataRow( "DefaultThreadCurrentUICulture" )]
	public void AmbientCulture_Cannot_Be_Replaced( string property )
	{
		AssertDenied( $"using System.Globalization; public static class P {{ public static void M( CultureInfo culture ) {{ CultureInfo.{property} = culture; }} }}", $"set_{property}" );
	}

	[DataTestMethod]
	[DataRow( "public static class P { public static string M( float x ) => x.ToString( System.Globalization.CultureInfo.InvariantCulture ); }" )]
	[DataRow( "public static class P { public static string M() => System.Globalization.CultureInfo.CurrentCulture.Name; }" )]
	[DataRow( "public static class P { public static string M( System.DateTime x ) { var culture = new System.Globalization.CultureInfo( \"en-GB\" ); culture.NumberFormat = new System.Globalization.NumberFormatInfo(); return x.ToString( \"d\", culture ); } }" )]
	public void Culture_Is_Allowed( string source )
	{
		AssertAllowed( source );
	}

	[DataTestMethod]
	[DataRow( "public static class P { public static void M() => System.Text.Encoding.RegisterProvider( null ); }", "RegisterProvider" )]
	[DataRow( "public sealed class P : System.Text.EncodingProvider { public override System.Text.Encoding GetEncoding( int codepage ) => null; public override System.Text.Encoding GetEncoding( string name ) => null; }", "System.Text.EncodingProvider" )]
	public void EncodingProvider_Is_Rejected( string source, string expected )
	{
		AssertDenied( source, expected );
	}

	[DataTestMethod]
	[DataRow( "public static class P { public static string M( byte[] bytes ) => System.Text.Encoding.UTF8.GetString( bytes ); }" )]
	[DataRow( "public static class P { public static byte[] M( string text ) => System.Text.Encoding.GetEncoding( \"utf-16\" ).GetBytes( text ); }" )]
	[DataRow( "public static class P { public static string M( byte[] bytes ) => System.Text.Encoding.GetEncoding( \"utf-16\", System.Text.EncoderFallback.ReplacementFallback, new System.Text.DecoderReplacementFallback( \"?\" ) ).GetString( bytes ); }" )]
	public void Encoding_Is_Allowed( string source )
	{
		AssertAllowed( source );
	}
}
