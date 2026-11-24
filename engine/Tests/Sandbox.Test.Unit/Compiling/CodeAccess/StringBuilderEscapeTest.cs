using System.Linq;

namespace CompilingTests.CodeAccess;

// StringBuilder and StringWriter aren't thread safe. Raw source must be rejected if the safe
// wrapper redirects did not run, however the type was reached.
[TestClass]
[DoNotParallelize]
public class StringBuilderEscapeTest
{
	static CodeAccessGate.Result Verify( string source, bool runGenerator )
	{
		var result = CodeAccessGate.Verify( source, runGenerator: runGenerator );
		Assert.IsFalse( result.EmitFailed, $"fixture must be valid C#: {result}" );
		return result;
	}

	[DataTestMethod]
	[DataRow( "public static class P { public static object M() => new System.Text.StringBuilder(); }", "System.Text.StringBuilder" )]
	[DataRow( "public static class P { public static object M() => new System.IO.StringWriter(); }", "System.IO.StringWriter" )]
	[DataRow( "public static class P { public static void M( System.IO.StringWriter w ) { var sb = w.GetStringBuilder(); sb.Length = 0; } }", "System.Text.StringBuilder" )]
	[DataRow( "public static class P { public static void M( System.IO.TextWriter w ) { w.Write( (System.Text.StringBuilder)null ); } }", "System.Text.StringBuilder" )]
	public void RawBuilder_Is_Rejected( string source, string expected )
	{
		var result = Verify( source, runGenerator: false );

		Assert.IsTrue( result.Denied.Any( x => x.Contains( expected ) ), $"Expected a {expected} access error: {result}" );
	}

	// Never spells StringBuilder, so only the writer redirect and the rules stand in the way
	[TestMethod]
	public void WriterBuilder_Is_Redirected()
	{
		const string source = """
			public static class P
			{
				public static string M()
				{
					var writer = new System.IO.StringWriter();
					writer.Write( "hello" );
					var sb = writer.GetStringBuilder();
					sb.Length = 1;
					sb.Append( 'i' );
					return writer.ToString();
				}
			}
			""";

		var raw = Verify( source, runGenerator: false );
		Assert.IsTrue( raw.Denied.Any( x => x.Contains( "System.IO.StringWriter" ) ), $"Expected a StringWriter access error: {raw}" );

		var redirected = Verify( source, runGenerator: true );
		Assert.AreEqual( 0, redirected.Denied.Count, $"Redirected source must pass: {redirected}" );
	}
}
