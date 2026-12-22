using System.Linq;

namespace CompilingTests.CodeAccess;

// The runtime keeps StringBuilder and StringWriter memory-safe when calls race, so packages use the real
// types however they reach them, with or without the generator.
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
	[DataRow( "public static class P { public static object M() => new System.Text.StringBuilder(); }" )]
	[DataRow( "public static class P { public static object M() => new System.IO.StringWriter(); }" )]
	[DataRow( "public static class P { public static void M( System.IO.StringWriter w ) { var sb = w.GetStringBuilder(); sb.Length = 0; } }" )]
	[DataRow( "public static class P { public static void M( System.IO.TextWriter w ) { w.Write( (System.Text.StringBuilder)null ); } }" )]
	[DataRow( "public static class P { public static string M( System.Text.StringBuilder sb ) { foreach ( var c in sb.GetChunks() ) { } foreach ( var r in sb.EnumerateRunes() ) { } return sb.Append( $\"{1}\" ).ToString(); } }" )]
	public void RawBuilder_Is_Allowed( string source )
	{
		foreach ( bool runGenerator in new[] { false, true } )
		{
			var result = Verify( source, runGenerator );
			Assert.AreEqual( 0, result.Denied.Count, $"generator {runGenerator}: {result}" );
		}
	}

	// Its array overloads are handed framework buffers, so they stay closed to overrides like TextWriter's
	[TestMethod]
	public void WriterArrayOverride_Is_Rejected()
	{
		const string source = """
			public class W : System.IO.StringWriter
			{
				public override void Write( char[] buffer, int index, int count ) { }
			}
			""";

		var result = Verify( source, runGenerator: false );
		Assert.IsTrue( result.Denied.Any( x => x.Contains( "System.IO.TextWriter.Write( System.Char[], System.Int32, System.Int32 ) as an override" ) ), $"Expected an override error: {result}" );
	}
}
