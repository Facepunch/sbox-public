using System.Linq;

namespace CompilingTests.CodeAccess;

// Enumerable.Concat and the single selector SelectMany pass arrays rented from the process wide
// ArrayPool to a source's ICollection<T>.CopyTo. Raw source must be rejected if the
// SafeLinqExtensions redirect did not run, however the method was reached.
[TestClass]
[DoNotParallelize]
public class LinqPooledCopyEscapeTest
{
	const string Usings = "using System; using System.Linq; using System.Collections.Generic; ";

	static CodeAccessGate.Result Verify( string source, bool runGenerator )
	{
		var result = CodeAccessGate.Verify( Usings + source, runGenerator: runGenerator );
		Assert.IsFalse( result.EmitFailed, $"fixture must be valid C#: {result}" );
		return result;
	}

	[DataTestMethod]
	[DataRow( "public static class P { public static IEnumerable<byte> M( IEnumerable<byte> a, IEnumerable<byte> b ) => a.Concat( b ); }", "Enumerable.Concat" )]
	[DataRow( "public static class P { public static IEnumerable<byte> M( IEnumerable<byte> a, IEnumerable<byte> b ) => a.Concat<byte>( b ); }", "Enumerable.Concat" )]
	[DataRow( "public static class P { public static IEnumerable<byte> M( IEnumerable<byte> a, IEnumerable<byte> b ) => a?.Concat( b ); }", "Enumerable.Concat" )]
	[DataRow( "public static class P { public static IEnumerable<byte> M( IEnumerable<byte> a, IEnumerable<byte> b ) => Enumerable.Concat( a, b ); }", "Enumerable.Concat" )]
	[DataRow( "public static class P { public static IEnumerable<byte> M( IEnumerable<byte> a, IEnumerable<byte> b ) { Func<IEnumerable<byte>, IEnumerable<byte>, IEnumerable<byte>> f = Enumerable.Concat; return f( a, b ); } }", "Enumerable.Concat" )]
	[DataRow( "public class H { public List<byte> Items; } public static class P { public static List<byte> M( H h, IEnumerable<byte> b ) => h?.Items.Concat( b ).ToList(); }", "Enumerable.Concat" )]
	[DataRow( "public static class P { public static IEnumerable<byte> M( IEnumerable<byte[]> a ) => a.SelectMany( x => x ); }", "Enumerable.SelectMany" )]
	[DataRow( "public static class P { public static IEnumerable<byte> M( IEnumerable<byte[]> a ) => a?.SelectMany<byte[], byte>( x => x ); }", "Enumerable.SelectMany" )]
	[DataRow( "public static class P { public static IEnumerable<byte> M( IEnumerable<byte[]> a ) => System.Linq.Enumerable.SelectMany( a, x => x ); }", "Enumerable.SelectMany" )]
	[DataRow( "public static class P { public static string M( object[] a ) => a.OfType<string>().Select( x => x ).LastOrDefault(); }", "Enumerable.OfType" )]
	[DataRow( "public static class P { public static IEnumerable<string> M( System.Collections.IEnumerable a ) => Enumerable.OfType<string>( a ); }", "Enumerable.OfType" )]
	[DataRow( "public static class P { public static IEnumerable<string> M( object[] a ) => a?.OfType<string>(); }", "Enumerable.OfType" )]
	public void PooledCopy_Is_RejectedRaw_And_Redirected( string source, string expected )
	{
		var raw = Verify( source, runGenerator: false );
		Assert.IsTrue( raw.Denied.Any( x => x.Contains( expected ) ), $"Expected a {expected} access error: {raw}" );

		var redirected = Verify( source, runGenerator: true );
		Assert.AreEqual( 0, redirected.Denied.Count, $"Redirected source must pass: {redirected}" );
	}

	[DataTestMethod]
	[DataRow( "public static class P { public static IEnumerable<byte> M( IEnumerable<byte[]> a ) => a.SelectMany( ( x, i ) => x ); }" )]
	[DataRow( "public static class P { public static IEnumerable<int> M( IEnumerable<byte[]> a ) => a.SelectMany( x => x, ( x, y ) => x.Length + y ); }" )]
	[DataRow( "public static class P { public static IEnumerable<byte> M( IEnumerable<byte[]> a ) => from x in a from y in x select y; }" )]
	[DataRow( "public static class P { public static string M( string a, string b ) => string.Concat( a, b ); }" )]
	[DataRow( "public static class P { public static int Concat( int a, int b ) => a + b; public static int M() => Concat( 1, 2 ); }" )]
	public void OtherOverloads_Are_Allowed_Raw( string source )
	{
		var result = Verify( source, runGenerator: false );

		Assert.AreEqual( 0, result.Denied.Count, $"Control must pass: {result}" );
	}
}
