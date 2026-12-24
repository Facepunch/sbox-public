using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace WebTests;

[TestClass]
public class ManifestDownloadTests
{
	sealed class SlowStream( bool stall ) : MemoryStream( "123456"u8.ToArray() )
	{
		public override async ValueTask<int> ReadAsync( Memory<byte> buffer, CancellationToken token = default )
		{
			if ( Position == Length ) return 0;
			if ( stall ) await Task.Delay( Timeout.Infinite, token );
			return await base.ReadAsync( buffer[..1], token );
		}
	}

	sealed class Transport : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync( HttpRequestMessage request, CancellationToken token )
			=> Task.FromResult( new HttpResponseMessage( HttpStatusCode.OK ) { Content = new StreamContent( new SlowStream( true ) ) } );
	}

	[TestMethod]
	public async Task SlowManifestResetsTimeoutOnEachRead()
	{
		using var stream = new SlowStream( false );
		int resets = 0;
		var text = await Sandbox.Utility.Web.ReadManifestText( stream, () => resets++, default );
		Assert.AreEqual( 7, resets, "One reset before each byte and the final EOF read" );
		Assert.AreEqual( "123456", text );
	}

	[TestMethod]
	public async Task StalledManifestStopsWaiting()
	{
		using var transport = new Transport();
		using var client = new HttpClient( transport, disposeHandler: false );
		try
		{
			await Sandbox.Utility.Web.DownloadManifestText( client, "https://fixture.invalid/", TimeSpan.FromMilliseconds( 100 ), default )
				.WaitAsync( TimeSpan.FromSeconds( 3 ) );
			Assert.Fail( "Expected the stalled read to time out" );
		}
		catch ( OperationCanceledException ) { }
	}
}
