using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Sandbox;

public static partial class Http
{
	/// <summary>
	/// Send a HTTP request to the specified URI and return the response body as a string in an asynchronous operation.
	/// </summary>
	/// <param name="requestUri">The URI to request.</param>
	/// <param name="method">The HTTP verb for the request (eg. GET, POST, etc.).</param>
	/// <param name="content">The content to include within the request, or null if none should be sent.</param>
	/// <param name="headers">Headers to add to the request, or null if none should be added.</param>
	/// <param name="cancellationToken">An optional cancellation token for canceling this request.</param>
	/// <returns>An asynchronous task which resolves to the response body as a string.</returns>
	/// <exception cref="HttpRequestException">The request responded with a non-2xx HTTP status code.</exception>
	/// <exception cref="InvalidOperationException">The request was not allowed, either an unallowed URI or header.</exception>
	public static async Task<string> RequestStringAsync( string requestUri, string method = "GET", HttpContent content = null, Dictionary<string, string> headers = null, CancellationToken cancellationToken = default )
	{
		using var response = await RequestAsync( requestUri, method, content, headers: headers, cancellationToken: cancellationToken );
		response.EnsureSuccessStatusCode();
		return await response.Content.ReadAsStringAsync( cancellationToken );
	}

	/// <summary>
	/// Send a HTTP request to the specified URI and return the response body as a byte array in an asynchronous operation.
	/// </summary>
	/// <param name="requestUri">The URI to request.</param>
	/// <param name="method">The HTTP verb for the request (eg. GET, POST, etc.).</param>
	/// <param name="content">The content to include within the request, or null if none should be sent.</param>
	/// <param name="headers">Headers to add to the request, or null if none should be added.</param>
	/// <param name="cancellationToken">An optional cancellation token for canceling this request.</param>
	/// <returns>An asynchronous task which resolves to the response body as a byte array.</returns>
	/// <exception cref="HttpRequestException">The request responded with a non-2xx HTTP status code.</exception>
	/// <exception cref="InvalidOperationException">The request was not allowed, either an unallowed URI or header.</exception>
	public static async Task<byte[]> RequestBytesAsync( string requestUri, string method = "GET", HttpContent content = null, Dictionary<string, string> headers = null, CancellationToken cancellationToken = default )
	{
		using var response = await RequestAsync( requestUri, method, content, headers: headers, cancellationToken: cancellationToken );
		response.EnsureSuccessStatusCode();
		return await response.Content.ReadAsByteArrayAsync( cancellationToken );
	}

	/// <summary>
	/// Send a HTTP request to the specified URI and return the response body as a stream in an asynchronous operation.
	/// </summary>
	/// <param name="requestUri">The URI to request.</param>
	/// <param name="method">The HTTP verb for the request (eg. GET, POST, etc.).</param>
	/// <param name="content">The content to include within the request, or null if none should be sent.</param>
	/// <param name="headers">Headers to add to the request, or null if none should be added.</param>
	/// <param name="cancellationToken">An optional cancellation token for canceling this request.</param>
	/// <returns>An asynchronous task which resolves to the response body as a <see cref="System.IO.Stream"/>.</returns>
	/// <remarks>
	/// The task completes once the response headers have been read, so the body can be consumed
	/// incrementally. The returned stream owns the response - dispose it or the connection stays open.
	/// The request timeout and token apply until the headers arrive. Pass a cancellation token to
	/// each asynchronous read or copy to bound how long you are willing to read for.
	/// </remarks>
	/// <exception cref="HttpRequestException">The request responded with a non-2xx HTTP status code.</exception>
	/// <exception cref="InvalidOperationException">The request was not allowed, either an unallowed URI or header.</exception>
	public static async Task<System.IO.Stream> RequestStreamAsync( string requestUri, string method = "GET", HttpContent content = null, Dictionary<string, string> headers = null, CancellationToken cancellationToken = default )
	{
		if ( string.IsNullOrWhiteSpace( method ) )
		{
			throw new ArgumentNullException( nameof( method ) );
		}

		using var request = CreateRequest( new HttpMethod( method ), requestUri, headers );
		request.Content = content;
		return await OpenResponseStreamAsync( Client, request, cancellationToken );
	}

	internal static async Task<System.IO.Stream> OpenResponseStreamAsync( HttpClient client, HttpRequestMessage request, CancellationToken cancellationToken )
	{
		// Continuous feeds may never reach the end of the body.
		var response = await client.SendAsync( request, HttpCompletionOption.ResponseHeadersRead, cancellationToken );

		try
		{
			response.EnsureSuccessStatusCode();
			var stream = await response.Content.ReadAsStreamAsync( cancellationToken );

			return new ResponseStream( stream, response );
		}
		catch
		{
			response.Dispose();
			throw;
		}
	}

	/// <summary>
	/// Owns the response and prevents concurrent reads or disposal from racing the decoder.
	/// </summary>
	private sealed class ResponseStream : System.IO.Stream
	{
		private readonly System.IO.Stream inner;
		private readonly HttpResponseMessage response;
		private readonly CancellationTokenSource stop = new();
		private const int Idle = 0, Reading = 1, ReadingAsync = 2, Disposed = 3;
		private int state;

		public ResponseStream( System.IO.Stream inner, HttpResponseMessage response )
		{
			this.inner = inner;
			this.response = response;
		}

		public override bool CanRead => Volatile.Read( ref state ) != Disposed && inner.CanRead;
		public override bool CanSeek => false;
		public override bool CanWrite => false;
		public override long Length => throw new NotSupportedException();
		public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

		private void EnterRead( int operation )
		{
			var previous = Interlocked.CompareExchange( ref state, operation, Idle );
			ObjectDisposedException.ThrowIf( previous == Disposed, this );
			if ( previous != Idle ) throw new InvalidOperationException( "A response read is already in progress." );
		}

		private void ExitRead( int operation )
		{
			if ( Interlocked.CompareExchange( ref state, Idle, operation ) == Disposed )
				response.Dispose();
		}

		private bool IsDecoderError( Exception e ) =>
			response.Content is SboxHttpHandler.DecodedContent && SboxHttpHandler.DecodedContent.IsDecoderError( e );

		public override int Read( byte[] buffer, int offset, int count ) => Read( buffer.AsSpan( offset, count ) );

		public override int Read( Span<byte> buffer )
		{
			EnterRead( Reading );
			try { return inner.Read( buffer ); }
			catch ( Exception e ) when ( IsDecoderError( e ) ) { throw new IOException( "Invalid compressed HTTP response.", e ); }
			finally { ExitRead( Reading ); }
		}

		public override Task<int> ReadAsync( byte[] buffer, int offset, int count, CancellationToken cancellationToken )
			=> ReadAsync( buffer.AsMemory( offset, count ), cancellationToken ).AsTask();

		public override async ValueTask<int> ReadAsync( Memory<byte> buffer, CancellationToken cancellationToken = default )
		{
			EnterRead( ReadingAsync );
			try
			{
				var token = stop.Token;
				using var linked = cancellationToken.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource( cancellationToken, token ) : null;
				return await inner.ReadAsync( buffer, linked?.Token ?? token ).ConfigureAwait( false );
			}
			catch ( OperationCanceledException ) when ( !cancellationToken.IsCancellationRequested && stop.IsCancellationRequested )
			{
				throw new ObjectDisposedException( nameof( ResponseStream ) );
			}
			catch ( Exception e ) when ( IsDecoderError( e ) ) { throw new IOException( "Invalid compressed HTTP response.", e ); }
			finally { ExitRead( ReadingAsync ); }
		}

		public override void Flush() { }

		public override long Seek( long offset, System.IO.SeekOrigin origin ) => throw new NotSupportedException();
		public override void SetLength( long value ) => throw new NotSupportedException();
		public override void Write( byte[] buffer, int offset, int count ) => throw new NotSupportedException();

		protected override void Dispose( bool disposing )
		{
			if ( disposing )
			{
				// Don't start draining the connection underneath a pending async read. Cancel it
				// first and let ExitRead release the response when the decoder is idle.
				var previous = Interlocked.Exchange( ref state, Disposed );
				if ( previous == Disposed ) return;
				if ( previous == ReadingAsync ) stop.Cancel();
				else if ( previous == Reading && response.Content is SboxHttpHandler.DecodedContent decoded ) decoded.Abort();
				else response.Dispose();
				stop.Dispose();
			}

			base.Dispose( disposing );
		}
	}

	/// <summary>
	/// Sends a HTTP request to the specified URI and return the response body as a JSON deserialized object in an asynchronous operation.
	/// </summary>
	/// <param name="requestUri">The URI to request.</param>
	/// <param name="method">The HTTP verb for the request (eg. GET, POST, etc.).</param>
	/// <param name="content">The content to include within the request, or null if none should be sent.</param>
	/// <param name="headers">Headers to add to the request, or null if none should be added.</param>
	/// <param name="cancellationToken">An optional cancellation token for canceling this request.</param>
	/// <returns>An asynchronous task which resolves to the response body deserialized from JSON.</returns>
	/// <exception cref="HttpRequestException">The request responded with a non-2xx HTTP status code.</exception>
	/// <exception cref="InvalidOperationException">The request was not allowed, either an unallowed URI or header.</exception>
	public static async Task<T> RequestJsonAsync<T>( string requestUri, string method = "GET", HttpContent content = null, Dictionary<string, string> headers = null, CancellationToken cancellationToken = default )
	{
		using var response = await RequestAsync( requestUri, method, content, headers: headers, cancellationToken: cancellationToken );
		response.EnsureSuccessStatusCode();
		return await response.Content.ReadFromJsonAsync<T>( cancellationToken: cancellationToken );
	}

	/// <summary>
	/// Sends a HTTP request to the specified URI and returns the response in an asynchronous operation. 
	/// </summary>
	/// <param name="requestUri">The URI to request.</param>
	/// <param name="method">The HTTP verb for the request (eg. GET, POST, etc.).</param>
	/// <param name="content">The content to include within the request, or null if none should be sent.</param>
	/// <param name="headers">Headers to add to the request, or null if none should be added.</param>
	/// <param name="cancellationToken">An optional cancellation token for canceling this request.</param>
	/// <returns>An asynchronous task which resolves to a <see cref="HttpResponseMessage"/> containing the response for the request.</returns>
	/// <exception cref="HttpRequestException">The request responded with a non-2xx HTTP status code.</exception>
	/// <exception cref="InvalidOperationException">The request was not allowed, either an unallowed URI or header.</exception>
	public static async Task<HttpResponseMessage> RequestAsync( string requestUri, string method = "GET", HttpContent content = null, Dictionary<string, string> headers = null, CancellationToken cancellationToken = default )
	{
		if ( string.IsNullOrWhiteSpace( method ) )
		{
			throw new ArgumentNullException( nameof( method ) );
		}

		using var request = CreateRequest( new HttpMethod( method ), requestUri, headers );
		request.Content = content;
		return await Client.SendAsync( request, cancellationToken );
	}

	/// <summary>
	/// Creates a new <see cref="HttpContent"/> instance containing the specified object serialized to JSON.
	/// </summary>
	public static HttpContent CreateJsonContent<T>( T target )
	{
		return JsonContent.Create( target, new MediaTypeHeaderValue( "application/json" ) );
	}

	internal static HttpRequestMessage CreateRequest( HttpMethod method, string requestUri, Dictionary<string, string> headers )
	{
		var uri = new Uri( requestUri, UriKind.Absolute );

		// Note: IsAllowed is enforced by SboxHttpHandler.HandleRequestAsync before every async send
		// (including redirects). Synchronous sends are explicitly unsupported and throw NotSupportedException.

		var request = new HttpRequestMessage( method, uri );
		if ( headers != null )
		{
			foreach ( var (key, value) in headers )
			{
				if ( !IsHeaderAllowed( key ) )
				{
					throw new InvalidOperationException( $"Not allowed to set header '{key}'." );
				}

				request.Headers.TryAddWithoutValidation( key, value );
			}
		}

		return request;
	}
}
