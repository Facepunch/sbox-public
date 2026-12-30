using System;
using System.IO;
using System.IO.Compression;
using System.IO.Pipelines;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

namespace WebTests;

[TestClass]
public class HttpCompressionTest
{
	private const string Url = "http://127.0.0.1/";
	private static readonly TimeSpan Timeout = TimeSpan.FromSeconds( 10 );

	// Run the real HTTP parser and serializer without binding a fixed port or touching DNS.
	// Writes capture the request. The pipe lets the test hold back body bytes until a read completes.
	private sealed class Connection : MemoryStream
	{
		private readonly Pipe pipe = new();
		public readonly TaskCompletionSource WaitingForBody = new( TaskCreationOptions.RunContinuationsAsynchronously );
		public readonly TaskCompletionSource Closed = new( TaskCreationOptions.RunContinuationsAsynchronously );
		public Stream Server => pipe.Writer.AsStream();
		public string Request => Encoding.ASCII.GetString( ToArray() );

		public Connection( string headers = "", string status = "200 OK", bool keepAlive = false )
		{
			var connection = keepAlive ? "keep-alive" : "close";
			Server.Write( Encoding.ASCII.GetBytes( $"HTTP/1.1 {status}\r\nConnection: {connection}\r\n{headers}\r\n" ) );
		}

		public override int Read( byte[] buffer, int offset, int count ) => Read( buffer.AsSpan( offset, count ) );

		public override int Read( Span<byte> buffer )
		{
			WaitingForBody.TrySetResult();
			return pipe.Reader.AsStream().Read( buffer );
		}

		public override ValueTask<int> ReadAsync( Memory<byte> buffer, CancellationToken cancellationToken = default )
		{
			var read = pipe.Reader.AsStream().ReadAsync( buffer, cancellationToken );
			if ( !read.IsCompleted ) WaitingForBody.TrySetResult();
			return read;
		}

		protected override void Dispose( bool disposing )
		{
			// Closing a socket interrupts pending reads too.
			if ( disposing ) pipe.Writer.Complete( new IOException( "Connection closed" ) );
			base.Dispose( disposing );
			Closed.TrySetResult();
		}
	}

	private static HttpClient Client( params Connection[] connections ) => Client( Http.MaxBufferedDecodedBytes, connections );

	[System.Diagnostics.CodeAnalysis.SuppressMessage( "Reliability", "CA2000", Justification = "The returned HttpClient owns the transport." )]
	private static HttpClient Client( int maxBufferedDecodedBytes, params Connection[] connections )
	{
		int next = 0;
		return Http.CreateClient( new SocketsHttpHandler
		{
			UseProxy = false,
			ConnectCallback = ( _, _ ) => next < connections.Length
				? ValueTask.FromResult<Stream>( connections[next++] )
				: throw new AssertFailedException( "Unexpected HTTP connection" )
		}, maxBufferedDecodedBytes );
	}

	private static Stream Compress( string encoding, Stream output ) => encoding switch
	{
		"br" => new BrotliStream( output, CompressionLevel.Fastest, leaveOpen: true ),
		"gzip" => new GZipStream( output, CompressionLevel.Fastest, leaveOpen: true ),
		_ => output
	};

	private static Connection Response( string encoding, byte[] data )
	{
		using var wire = new MemoryStream();
		using ( var compressor = Compress( encoding, wire ) ) compressor.Write( data );
		var bytes = wire.ToArray();
		var headers = $"Content-Length: {bytes.Length}\r\nContent-Type: application/json; charset=utf-8\r\n";
		if ( encoding != null ) headers += $"Content-Encoding: {encoding}\r\n";
		var connection = new Connection( headers );
		connection.Server.Write( bytes );
		return connection;
	}

	[TestMethod]
	[DataRow( "br" )]
	[DataRow( "gzip" )]
	[DataRow( null )]
	public async Task NegotiatesAndBuffersDecodedContent( string encoding )
	{
		var data = "[123,456]"u8.ToArray();
		using var connection = Response( encoding, data );
		using var client = Client( connection );
		using var request = Http.CreateRequest( HttpMethod.Get, Url, null );
		using var response = await client.SendAsync( request ).WaitAsync( Timeout );
		StringAssert.Contains( connection.Request, "Accept-Encoding: br, gzip\r\n" );
		Assert.AreEqual( 0, response.Content.Headers.ContentEncoding.Count );
		Assert.AreEqual( data.Length, response.Content.Headers.ContentLength );
		Assert.AreEqual( "application/json", response.Content.Headers.ContentType.MediaType );
		CollectionAssert.AreEqual( data, await response.Content.ReadAsByteArrayAsync() );
		Assert.AreEqual( "[123,456]", await response.Content.ReadAsStringAsync() );
		CollectionAssert.AreEqual( new[] { 123, 456 }, await response.Content.ReadFromJsonAsync<int[]>() );
	}

	[TestMethod]
	public void PlainDownloadsKeepTheDefaultBufferLimit()
	{
		using var defaults = new HttpClient();
		using var client = Client();
		Assert.AreEqual( defaults.MaxResponseContentBufferSize, client.MaxResponseContentBufferSize );
	}

	[TestMethod]
	[DataRow( "br" )]
	[DataRow( "gzip" )]
	public async Task BufferLimitOnlyAppliesToDecodedBytes( string encoding )
	{
		Assert.AreEqual( 128 * 1024 * 1024, Http.MaxBufferedDecodedBytes );
		const int limit = 4096;
		using var plain = Response( null, new byte[limit + 1] );
		using var exact = Response( encoding, new byte[limit] );
		using var oversized = Response( encoding, new byte[limit + 1] );
		using var client = Client( limit, plain, exact, oversized );
		using var first = await client.GetAsync( Url ).WaitAsync( Timeout );
		Assert.AreEqual( limit + 1, (await first.Content.ReadAsByteArrayAsync()).Length );
		using var second = await client.GetAsync( Url ).WaitAsync( Timeout );
		Assert.AreEqual( limit, (await second.Content.ReadAsByteArrayAsync()).Length );
		var error = await Assert.ThrowsExceptionAsync<HttpRequestException>( () => client.GetAsync( Url ).WaitAsync( Timeout ) );
		StringAssert.Contains( error.Message, "RequestStreamAsync" );
	}

	[TestMethod]
	[DataRow( "br" )]
	[DataRow( "gzip" )]
	public async Task CorruptBodyFails( string encoding )
	{
		using var connection = new Connection( $"Content-Encoding: {encoding}\r\nContent-Length: 4\r\n" );
		connection.Server.Write( [255, 255, 255, 255] );
		using var client = Client( connection );
		var error = await Assert.ThrowsExceptionAsync<HttpRequestException>( () => client.GetAsync( Url ).WaitAsync( Timeout ) );
		Assert.IsTrue( error.InnerException is InvalidDataException or InvalidOperationException );
		await connection.Closed.Task.WaitAsync( Timeout );
	}

	[TestMethod]
	[DataRow( "br" )]
	[DataRow( "GZIP" )]
	public async Task CorruptStreamFailsOnRead( string encoding )
	{
		using var connection = new Connection( $"Content-Encoding: {encoding}\r\nContent-Length: 4\r\n" );
		connection.Server.Write( [255, 255, 255, 255] );
		using var client = Client( connection );
		using var request = Http.CreateRequest( HttpMethod.Get, Url, null );
		using var stream = await Http.OpenResponseStreamAsync( client, request, default ).WaitAsync( Timeout );
		await Assert.ThrowsExceptionAsync<IOException>( () => stream.ReadAsync( new byte[8] ).AsTask().WaitAsync( Timeout ) );
	}

	[TestMethod]
	[DataRow( "br" )]
	[DataRow( "gzip" )]
	public async Task CancelWhileBufferingClosesTheConnection( string encoding )
	{
		using var connection = new Connection( $"Content-Encoding: {encoding}\r\n" );
		using var client = Client( connection );
		using var cts = new CancellationTokenSource();
		var pending = client.GetAsync( Url, cts.Token );
		await connection.WaitingForBody.Task.WaitAsync( Timeout );
		cts.Cancel();
		try { await pending.WaitAsync( Timeout ); Assert.Fail( "Canceled request succeeded" ); }
		catch ( OperationCanceledException ) { }
		Assert.IsFalse( connection.CanWrite );
	}

	[TestMethod]
	public async Task StreamRejectsErrorStatusWithoutWaitingForBody()
	{
		using var connection = new Connection( "Content-Encoding: gzip\r\n", "403 Forbidden" );
		using var client = Client( connection );
		using var request = Http.CreateRequest( HttpMethod.Get, Url, null );
		await Assert.ThrowsExceptionAsync<HttpRequestException>( () => Http.OpenResponseStreamAsync( client, request, default ).WaitAsync( Timeout ) );
		Assert.IsFalse( connection.CanWrite );
	}

	[TestMethod]
	[DataRow( "br" )]
	[DataRow( "gzip" )]
	[DataRow( null )]
	public async Task StreamReadsBeforeEofAndDisposesConnection( string encoding )
	{
		using var connection = new Connection( encoding == null ? "" : $"Content-Encoding: {encoding}\r\n" );
		using var client = Client( 1, connection );
		client.MaxResponseContentBufferSize = 1;
		using var request = Http.CreateRequest( HttpMethod.Get, Url, null );
		await using var stream = await Http.OpenResponseStreamAsync( client, request, default ).WaitAsync( Timeout );
		using ( var compressor = Compress( encoding, connection.Server ) )
		{
			compressor.Write( "first"u8 );
			compressor.Flush();
			var bytes = new byte[5];
			await stream.ReadExactlyAsync( bytes ).AsTask().WaitAsync( Timeout );
			CollectionAssert.AreEqual( "first"u8.ToArray(), bytes );
			compressor.Write( "second"u8 );
		}
		connection.Server.Dispose();
		using var rest = new MemoryStream();
		await stream.CopyToAsync( rest ).WaitAsync( Timeout );
		CollectionAssert.AreEqual( "second"u8.ToArray(), rest.ToArray() );
		await stream.DisposeAsync();
		Assert.IsFalse( connection.CanWrite );
	}

	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public async Task PendingReadCanBeCanceledOrDisposed( bool cancel )
	{
		using var connection = new Connection( "Content-Encoding: br\r\nContent-Length: 42\r\n", keepAlive: true );
		using var client = Client( connection );
		using var request = Http.CreateRequest( HttpMethod.Get, Url, null );
		using var stream = await Http.OpenResponseStreamAsync( client, request, default ).WaitAsync( Timeout );
		using var cts = new CancellationTokenSource();
		var read = stream.ReadAsync( new byte[1], cts.Token ).AsTask();
		await connection.WaitingForBody.Task.WaitAsync( Timeout );
		Assert.ThrowsException<InvalidOperationException>( () => stream.ReadByte() );
		if ( cancel ) cts.Cancel();
		else stream.Dispose();
		try { await read.WaitAsync( Timeout ); Assert.Fail( "Pending read succeeded" ); }
		catch ( OperationCanceledException ) when ( cancel ) { }
		catch ( ObjectDisposedException ) when ( !cancel ) { }
		stream.Dispose();
		await connection.Closed.Task.WaitAsync( Timeout );
	}

	[TestMethod]
	[DataRow( "br" )]
	[DataRow( "gzip" )]
	public async Task DisposeInterruptsSynchronousRead( string encoding )
	{
		using var connection = new Connection( $"Content-Encoding: {encoding}\r\n" );
		using var client = Client( connection );
		using var request = Http.CreateRequest( HttpMethod.Get, Url, null );
		using var stream = await Http.OpenResponseStreamAsync( client, request, default ).WaitAsync( Timeout );
		var read = Task.Run( stream.ReadByte );
		await connection.WaitingForBody.Task.WaitAsync( Timeout );
		stream.Dispose();
		await Assert.ThrowsExceptionAsync<IOException>( () => read.WaitAsync( Timeout ) );
		await connection.Closed.Task.WaitAsync( Timeout );
	}

	[TestMethod]
	public async Task HeadRequestsIdentityForRangeMetadata()
	{
		using var connection = new Connection( "Content-Length: 123456\r\n" );
		using var client = Client( connection );
		using var request = Http.CreateRequest( HttpMethod.Head, Url, null );
		using var response = await client.SendAsync( request ).WaitAsync( Timeout );
		StringAssert.Contains( connection.Request, "Accept-Encoding: identity\r\n" );
		Assert.AreEqual( 123456L, response.Content.Headers.ContentLength );
	}

	[TestMethod]
	public async Task RangeKeepsOffsetsAcrossRedirect()
	{
		using var redirect = new Connection( "Location: /asset\r\nContent-Length: 0\r\n", "302 Found" );
		using var partial = new Connection( "Content-Range: bytes 3-5/10\r\nContent-Length: 3\r\n", "206 Partial Content" );
		partial.Server.Write( "abc"u8 );
		using var client = Client( redirect, partial );
		using var request = Http.CreateRequest( HttpMethod.Get, Url, new() { ["Range"] = "bytes=3-5" } );
		using var response = await client.SendAsync( request ).WaitAsync( Timeout );
		foreach ( var connection in new[] { redirect, partial } )
		{
			StringAssert.Contains( connection.Request, "Accept-Encoding: identity\r\n" );
			StringAssert.Contains( connection.Request, "Range: bytes=3-5\r\n" );
		}
		Assert.AreEqual( "abc", await response.Content.ReadAsStringAsync() );
	}

	[TestMethod]
	public async Task RedirectStripsAuthorizationAndCookiesStayWithClient()
	{
		using var redirect = new Connection( "Location: /asset\r\nSet-Cookie: fixture=1\r\nContent-Length: 0\r\n", "302 Found" );
		using var asset = Response( "br", "ok"u8.ToArray() );
		using var client = Client( redirect, asset );
		using var request = Http.CreateRequest( HttpMethod.Get, Url, new() { ["Authorization"] = "Bearer fixture" } );
		using var response = await client.SendAsync( request ).WaitAsync( Timeout );
		Assert.AreEqual( "ok", await response.Content.ReadAsStringAsync() );
		StringAssert.Contains( redirect.Request, "Authorization: Bearer fixture" );
		Assert.IsFalse( asset.Request.Contains( "Authorization:" ) );
		StringAssert.Contains( asset.Request, "Cookie: fixture=1" );
		StringAssert.Contains( asset.Request, "Accept-Encoding: br, gzip\r\n" );

		using var fresh = Response( "gzip", "ok"u8.ToArray() );
		using var other = Client( fresh );
		using var second = await other.GetAsync( Url ).WaitAsync( Timeout );
		Assert.IsFalse( fresh.Request.Contains( "Cookie:" ) );
	}

	[TestMethod]
	[DataRow( "206 Partial Content", "br" )]
	[DataRow( "200 OK", "unknown" )]
	[DataRow( "200 OK", "br, gzip" )]
	public async Task DoesNotDecodePartialOrUnsupportedRepresentations( string status, string encoding )
	{
		using var connection = new Connection( $"Content-Encoding: {encoding}\r\nContent-Length: 3\r\n", status );
		connection.Server.Write( "abc"u8 );
		using var client = Client( connection );
		using var response = await client.GetAsync( Url ).WaitAsync( Timeout );
		Assert.AreEqual( encoding, string.Join( ", ", response.Content.Headers.ContentEncoding ) );
		Assert.AreEqual( "abc", await response.Content.ReadAsStringAsync() );
	}

	[TestMethod]
	public async Task GameCannotOverrideEncodingOrFollowBlockedRedirect()
	{
		await Assert.ThrowsExceptionAsync<InvalidOperationException>( () =>
			Http.RequestAsync( Url, headers: new() { ["aCcEpT-EnCoDiNg"] = "identity" } ) );
		using var redirect = new Connection( "Location: http://192.168.1.1/\r\nContent-Length: 0\r\n", "302 Found" );
		using var client = Client( redirect );
		await Assert.ThrowsExceptionAsync<InvalidOperationException>( () => client.GetAsync( Url ).WaitAsync( Timeout ) );
		StringAssert.Contains( redirect.Request, "Accept-Encoding: br, gzip\r\n" );
	}
}

[TestClass]
public class WebSocketTest
{
	// Not inlined, so nothing on the test's stack keeps the refused sockets alive.
	[MethodImpl( MethodImplOptions.NoInlining )]
	private static WeakReference CreateRefusedSockets()
	{
		foreach ( var size in new[] { 5 * 1024 * 1024, 0, -1 } )
		{
			var e = Assert.ThrowsException<ArgumentOutOfRangeException>( () => { using var socket = new WebSocket( size ); } );
			Assert.AreEqual( "maxMessageSize", e.ParamName );
		}

		return new WeakReference( new object() );
	}

	[TestMethod]
	public void RefusedMaxMessageSizeSurvivesGarbageCollection()
	{
		// An exception in a finalizer ends the test host, so first make the finalizer's call here, where it can be caught.
		// The constructor refuses a size before it sets anything, which leaves the same blank object as this.
		var blank = (WebSocket)RuntimeHelpers.GetUninitializedObject( typeof( WebSocket ) );
		GC.SuppressFinalize( blank );

		Exception thrown = null;
		try { blank.Dispose(); }
		catch ( Exception e ) { thrown = e; }
		Assert.IsNull( thrown, $"finalizing a refused WebSocket would throw: {thrown}" );

		// Now the real thing. The test host has to survive it.
		var collected = CreateRefusedSockets();

		// A few times at least, so every refused socket is finalized before the test ends.
		for ( var i = 0; i < 3 || (collected.IsAlive && i < 20); i++ )
		{
			GC.Collect();
			GC.WaitForPendingFinalizers();
		}

		Assert.IsFalse( collected.IsAlive, "nothing was collected" );
	}
}
