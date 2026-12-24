using System.IO;
using System.IO.Compression;
using System.Net.Http;

namespace WebTests;

/// <summary>
/// Backend package metrics count HTTP body bytes independently of file and progress sizes.
/// </summary>
[TestClass]
public class PackageDownloadTests
{
	/// <summary>
	/// A compressed file is smaller on the network than in the asset cache.
	/// </summary>
	[TestMethod]
	[DataRow( "br" )]
	[DataRow( "gzip" )]
	[DataRow( "identity" )]
	public async Task CountsEncodedBytesAndWritesDecodedBytes( string encoding )
	{
		var asset = Enumerable.Range( 0, 65536 ).Select( i => (byte)i ).ToArray();
		using var encoded = new MemoryStream();

		using ( Stream encoder = encoding switch
		{
			"br" => new BrotliStream( encoded, CompressionMode.Compress, leaveOpen: true ),
			"gzip" => new GZipStream( encoded, CompressionMode.Compress, leaveOpen: true ),
			_ => null
		} )
		{
			(encoder ?? encoded).Write( asset );
		}

		using var content = new ByteArrayContent( encoded.ToArray() );
		content.Headers.ContentEncoding.Add( encoding );
		long bytes = 0;
		using var body = await Sandbox.Utility.Web.OpenDownloadStreamAsync( content, n => bytes += n, default );
		using var decoded = new MemoryStream();
		await body.CopyToAsync( decoded );

		Assert.AreEqual( encoded.Length, bytes );
		CollectionAssert.AreEqual( asset, decoded.ToArray() );
	}

	/// <summary>
	/// Concurrent workers report only files for which they received data, including retry bytes.
	/// </summary>
	[TestMethod]
	public void CountsOnlyTransferredFiles()
	{
		var stats = new Package.DownloadStats();
		var metric = new Api.Events.EventRecord( "package.download" );
		stats.AddFile( 0 );
		stats.WriteTo( metric );
		Assert.AreEqual( 0, metric.Data["files"] );
		Assert.AreEqual( 0L, metric.Data["size_sum"] );
		Assert.AreEqual( 0d, metric.Data["size_avg"] );

		Parallel.For( 0, 64, i => stats.AddFile( i % 2 == 0 ? 0 : 100_000_000L ) );
		stats.AddFile( 128 + 4096 );
		stats.WriteTo( metric );

		Assert.AreEqual( 33, metric.Data["files"] );
		Assert.AreEqual( 3_200_004_224L, metric.Data["size_sum"] );
		Assert.AreEqual( 3_200_004_224d / 33, metric.Data["size_avg"] );
	}
}
