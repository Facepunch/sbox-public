using System.Linq;

namespace CompilingTests.CodeAccess;

// zlib keeps a pointer to unconsumed input when the inner stream throws, so packages only get the Safe* compression types
[TestClass]
[DoNotParallelize]
public class CompressionStreamEscapeTest
{
	[DataTestMethod]
	[DataRow( "public static class P { public static object M( System.IO.Stream s ) => new System.IO.Compression.DeflateStream( s, System.IO.Compression.CompressionMode.Compress ); }", "DeflateStream..ctor" )]
	[DataRow( "public static class P { public static object M( System.IO.Stream s ) => new System.IO.Compression.GZipStream( s, System.IO.Compression.CompressionLevel.Fastest, true ); }", "GZipStream..ctor" )]
	[DataRow( "public static class P { public static object M( System.IO.Stream s ) => new System.IO.Compression.ZipArchive( s, System.IO.Compression.ZipArchiveMode.Read ); }", "ZipArchive..ctor" )]
	[DataRow( "public static class P { public static System.IO.Compression.DeflateStream M( System.IO.Stream s ) { System.IO.Compression.DeflateStream d = new( s, System.IO.Compression.CompressionMode.Decompress ); return d; } }", "DeflateStream..ctor" )]
	[DataRow( "public class Own : System.IO.Compression.GZipStream { public Own( System.IO.Stream s ) : base( s, System.IO.Compression.CompressionMode.Compress ) { } }", "GZipStream..ctor" )]
	[DataRow( "public static class P { public static System.IO.Stream M( System.IO.Compression.ZipArchive z ) => z.GetEntry( \"a\" ).Open(); }", "ZipArchiveEntry.Open" )]
	[DataRow( "public static class P { public static System.Threading.Tasks.Task<System.IO.Stream> M( System.IO.Compression.ZipArchiveEntry e ) => e?.OpenAsync(); }", "ZipArchiveEntry.OpenAsync" )]
	[DataRow( "public static class P { public static System.Func<System.IO.Stream> M( System.IO.Compression.ZipArchiveEntry e ) => e.Open; }", "ZipArchiveEntry.Open" )]
	public void RawCreation_Is_RejectedRaw_And_Redirected( string source, string expected )
	{
		var raw = CodeAccessGate.Verify( source, runGenerator: false );
		Assert.IsFalse( raw.EmitFailed, $"fixture must be valid C#: {raw}" );
		Assert.IsTrue( raw.Denied.Any( x => x.Contains( expected ) ), $"Expected an access error for '{expected}': {raw}" );

		var redirected = CodeAccessGate.Verify( source, runGenerator: true );
		Assert.IsFalse( redirected.EmitFailed, $"rewritten source must compile: {redirected}" );
		Assert.AreEqual( 0, redirected.Denied.Count, $"Redirected source must pass: {redirected}" );
	}

	[TestMethod]
	public void CreateAsync_Is_Rejected()
	{
		var result = CodeAccessGate.Verify( "public static class P { public static object M( System.IO.Stream s ) => System.IO.Compression.ZipArchive.CreateAsync( s, System.IO.Compression.ZipArchiveMode.Read, false, null ); }", runGenerator: true );
		Assert.IsTrue( result.Denied.Any( x => x.Contains( "ZipArchive.CreateAsync" ) ), result.ToString() );
	}
}
