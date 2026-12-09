using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;

namespace ServicesTests;

// The encoding provider table is shared by the whole process, so backend replies can't be decoded through it
[TestClass]
public class BackendResponseEncodingTest
{
	// Only counts the lookups the test itself causes, and never answers one
	sealed class ProbeProvider : EncodingProvider
	{
		public static readonly AsyncLocal<bool> Armed = new();
		public static int Lookups;

		public override Encoding GetEncoding( int codepage ) => null;

		public override Encoding GetEncoding( string name )
		{
			if ( Armed.Value ) Interlocked.Increment( ref Lookups );
			return null;
		}
	}

	sealed class Transport( Func<HttpResponseMessage> respond ) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync( HttpRequestMessage request, CancellationToken cancellationToken ) => Task.FromResult( respond() );
	}

	sealed class Reply
	{
		public string Url { get; set; }
	}

	const string Json = "{\"Url\":\"https://test/file.dll\"}";

	[ClassInitialize]
	public static void Register( TestContext context )
	{
		Encoding.RegisterProvider( new ProbeProvider() );
	}

	[TestMethod]
	public async Task RepliesAreNotDecodedThroughEncodingProviders()
	{
		using var handler = new CachingHandler();
		handler.InnerHandler.Dispose();
		handler.InnerHandler = new Transport( () => new HttpResponseMessage( HttpStatusCode.OK ) { Content = new StringContent( Json ) } );
		using var client = new HttpMessageInvoker( handler );
		var serializer = new CustomJsonContentSerializer();

		ProbeProvider.Lookups = 0;
		ProbeProvider.Armed.Value = true;

		try
		{
			for ( var i = 0; i < 2; i++ )
			{
				using var request = new HttpRequestMessage( HttpMethod.Get, "https://test/package/dll" );
				using var response = await client.SendAsync( request, default );
				var reply = await serializer.FromHttpContentAsync<Reply>( response.Content );

				Assert.AreEqual( "https://test/file.dll", reply.Url );
			}
		}
		finally
		{
			ProbeProvider.Armed.Value = false;
		}

		Assert.AreEqual( 0, ProbeProvider.Lookups, "A backend reply was decoded through the process-wide encoding providers" );
	}

	[TestMethod]
	public async Task RepliesWithBomOrNoBodyStillRead()
	{
		var serializer = new CustomJsonContentSerializer();

		using var bom = new ByteArrayContent( [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes( Json )] );
		Assert.AreEqual( "https://test/file.dll", (await serializer.FromHttpContentAsync<Reply>( bom )).Url );

		using var empty = new ByteArrayContent( " \r\n"u8.ToArray() );
		Assert.IsNull( await serializer.FromHttpContentAsync<Reply>( empty ) );
	}
}
