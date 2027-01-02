using Sandbox.Utility;
using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Sandbox;

/// <summary>
/// Lets your game make async HTTP requests.
/// </summary>
/// <remarks>
/// Brotli and gzip responses are decoded automatically. Use <see cref="RequestStreamAsync"/>
/// for compressed responses that expand beyond 128 MiB or for continuous downloads.
/// </remarks>
public static partial class Http
{
	internal const string UserAgent = "facepunch-sbox"; // todo: add version?
	internal const string Referrer = "https://sbox.facepunch.com/"; // todo: link to current gamemode?
	internal const int MaxBufferedDecodedBytes = 128 * 1024 * 1024;

	private static readonly HttpClient Client;

	// Opens WebSocket connections through ConnectAllowedAsync
	internal static readonly HttpMessageInvoker WebSocketInvoker;

	[System.Diagnostics.CodeAnalysis.SuppressMessage( "Reliability", "CA2000:Dispose objects before losing scope", Justification = "HttpClient will dispose handlers." )]
	static Http()
	{
		var socketHttpHandler = new SocketsHttpHandler
		{
			PooledConnectionLifetime = TimeSpan.FromMinutes( 2 ),
			// Opens another connection if the server's stream limit is below what we're asking for.
			EnableMultipleHttp2Connections = true,
			ConnectCallback = ConnectAllowedAsync,
		};

		Client = CreateClient( socketHttpHandler );

		WebSocketInvoker = new HttpMessageInvoker( new SocketsHttpHandler
		{
			PooledConnectionLifetime = TimeSpan.FromMinutes( 2 ),
			AllowAutoRedirect = false,
			UseCookies = false,
			ConnectCallback = ConnectAllowedAsync,
		} );
	}

	[System.Diagnostics.CodeAnalysis.SuppressMessage( "Reliability", "CA2000", Justification = "The returned HttpClient owns and disposes the handler." )]
	internal static HttpClient CreateClient( SocketsHttpHandler transport, int maxBufferedDecodedBytes = MaxBufferedDecodedBytes )
	{
		// Must be false — SocketsHttpHandler bypasses DelegatingHandler on redirects, allowing SSRF.
		transport.AllowAutoRedirect = false;
		return new HttpClient( new SboxHttpHandler( transport, maxBufferedDecodedBytes ) )
		{
			Timeout = TimeSpan.FromMinutes( 120 ),
			// The default HTTP/1.1 request never offers h2 in ALPN to share parallel requests.
			DefaultRequestVersion = HttpVersion.Version20,
			DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
		};
	}

	// Connects to the addresses we checked, a second DNS lookup could hand back a private one
	private static async ValueTask<System.IO.Stream> ConnectAllowedAsync( SocketsHttpConnectionContext context, CancellationToken ct )
	{
		var uri = context.InitialRequestMessage.RequestUri;
		var endpoint = context.DnsEndPoint;

		IPAddress[] addresses;

		// Through a proxy we connect to the proxy, not the host we checked
		if ( !string.Equals( endpoint.Host, uri.IdnHost, StringComparison.OrdinalIgnoreCase )
			|| IsProxyTunnel( context.InitialRequestMessage, HttpClient.DefaultProxy ) )
		{
			addresses = await Dns.GetHostAddressesAsync( endpoint.Host, ct );
		}
		else
		{
			addresses = await uri.ResolveAddressesAsync();

			if ( !IsLocalAllowed && !IsResolvedAllowed( uri, addresses ) )
				throw new HttpRequestException( $"Access to '{uri}' is not allowed." );
		}

#pragma warning disable CA2000 // Owned by the returned NetworkStream, disposed below on failure
		var socket = new Socket( SocketType.Stream, ProtocolType.Tcp ) { NoDelay = true };
#pragma warning restore CA2000

		try
		{
			await socket.ConnectAsync( addresses, endpoint.Port, ct );
			return new NetworkStream( socket, ownsSocket: true );
		}
		catch
		{
			socket.Dispose();
			throw;
		}
	}

	/// <summary>
	/// For https through a proxy, SocketsHttpHandler first sends a CONNECT whose RequestUri is the
	/// proxy itself and whose Host header is the destination. Only treat it as a tunnel when it targets
	/// the proxy the system picked for that destination, which game code can't change.
	/// </summary>
	internal static bool IsProxyTunnel( HttpRequestMessage request, IWebProxy proxy )
	{
		if ( proxy is null || request.Method != HttpMethod.Connect ) return false;
		if ( request.RequestUri is not { } proxyUri || request.Headers.Host is not { } destination ) return false;

		// The tunnel carries both https and ws upgrades, and the system can pick a proxy per scheme
		foreach ( var scheme in new[] { "https", "http" } )
		{
			if ( !Uri.TryCreate( $"{scheme}://{destination}", UriKind.Absolute, out var target ) ) continue;
			if ( proxy.IsBypassed( target ) ) continue;

			var picked = proxy.GetProxy( target );
			if ( picked is not null && Uri.Compare( picked, proxyUri, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase ) == 0 )
				return true;
		}

		return false;
	}

	/// <summary>
	/// We shouldn't blindly let users opt into local http.
	/// But it's okay for editor, dedicated servers and standalone.
	/// </summary>
	internal static bool IsLocalAllowed => ((Application.IsEditor || Application.IsDedicatedServer) && CommandLine.HasSwitch( "-allowlocalhttp" )) || Application.IsStandalone;

	private static bool HasAllowedScheme( Uri uri ) =>
		uri.Scheme is "http" or "https" or "wss" or "ws";

	// Only obvious dev-server ports; nothing should conflict with these
	private static bool IsAllowedLoopbackPort( Uri uri ) =>
		uri.IsDefaultPort || uri.Port is 80 or 443 or 8080 or 8443;

	private static bool IsDirectIpAddress( Uri uri ) =>
		uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6;

	// Decides on the resolved addresses, never on the host text - a name can resolve to loopback,
	// or to "0.0.0.0", which reaches loopback on Linux.
	internal static bool IsResolvedAllowed( Uri uri, IPAddress[] addresses )
	{
		if ( addresses is null || addresses.Length == 0 ) return false;

		// Only the dev-server ports, and only when every address really is loopback.
		if ( uri.IsLoopback && addresses.All( IPAddress.IsLoopback ) )
			return IsAllowedLoopbackPort( uri );

		if ( IsDirectIpAddress( uri ) ) return false;

		// don't allow any domains that resolve to private or loopback ip addresses
		// shit routers and internet of shit devices are typically vulnerable
		// https://medium.com/@brannondorsey/attacking-private-networks-from-the-internet-with-dns-rebinding-ea7098a2d325
		if ( !addresses.Any( x => x.IsPrivate() ) ) return true;

		// Hosts-file proxies (common where Steam is blocked) point these at a local reverse proxy.
		// Nobody outside can make them resolve privately, so only the user's own setup does this.
		// Default ports only, so a game can't reach other local services through the mapping.
		return IsTrustedProxiedHost( uri ) && uri.Port is 80 or 443;
	}

	// Hosts we serve or Steam serves, matched on whole labels
	private static readonly string[] TrustedProxiedHosts =
	[
		"steamstatic.com",
		"steamusercontent.com",
		"steampowered.com",
		"steamcommunity.com",
		"steamcdn-a.akamaihd.net",
		"sbox.game",
		"facepunch.com",
	];

	private static bool IsTrustedProxiedHost( Uri uri )
	{
		var host = uri.IdnHost.TrimEnd( '.' );

		foreach ( var trusted in TrustedProxiedHosts )
		{
			if ( host.Equals( trusted, StringComparison.OrdinalIgnoreCase ) ) return true;
			if ( host.EndsWith( "." + trusted, StringComparison.OrdinalIgnoreCase ) ) return true;
		}

		return false;
	}

	/// <summary>
	/// Check if the given Uri matches the following requirements:
	/// 1. Scheme is https/http or wss/ws
	/// 2. If it resolves to loopback, only allow ports 80/443/8080/8443
	/// 3. Not an ip address
	/// 4. Doesn't resolve to a private range, unless it's a Steam or s&amp;box host on a default port
	/// </summary>
	/// <param name="uri">The Uri to check.</param>
	/// <returns>True if the Uri can be accessed, false if the Uri will be blocked.</returns>
	public static bool IsAllowed( Uri uri )
	{
		if ( !HasAllowedScheme( uri ) ) return false;
		if ( IsLocalAllowed ) return true;

		try
		{
			return IsResolvedAllowed( uri, uri.ResolveAddresses() );
		}
		catch ( SocketException )
		{
			return false;
		}
	}

	/// <inheritdoc cref="IsAllowed(Uri)"/>
	internal static async Task<bool> IsAllowedAsync( Uri uri )
	{
		if ( !HasAllowedScheme( uri ) ) return false;
		if ( IsLocalAllowed ) return true;

		try
		{
			return IsResolvedAllowed( uri, await uri.ResolveAddressesAsync() );
		}
		catch ( SocketException )
		{
			return false;
		}
	}

	// https://developer.mozilla.org/en-US/docs/Glossary/Forbidden_header_name
	private static readonly HashSet<string> ForbiddenHeaders = new( StringComparer.InvariantCultureIgnoreCase )
	{
		"Accept-Charset",
		"Accept-Encoding",
		"Access-Control-Request-Headers",
		"Access-Control-Request-Method",
		"Connection",
		"Content-Length",
		//"Cookie", // cookies are necessary for us
		//"Cookie2",
		"Date",
		"DNT",
		"Expect",
		"Feature-Policy",
		"Host",
		"Keep-Alive",
		"Origin", // we should set this (preferably with a way to identify the gamemode)
		"Referer",
		"TE",
		"Trailer",
		"Transfer-Encoding",
		"Upgrade",
		"Via",
		"User-Agent", // not forbidden officially but we'll be setting this to something s&box specific
	};

	/// <summary>
	/// Checks if a given header is allowed to be set.
	/// </summary>
	/// <param name="header">The header name to check.</param>
	/// <returns>True if the header is allowed to be set.</returns>
	public static bool IsHeaderAllowed( string header )
	{
		return !string.IsNullOrWhiteSpace( header ) &&
			   !ForbiddenHeaders.Contains( header ) &&
			   !header.StartsWith( "Proxy-", StringComparison.InvariantCultureIgnoreCase ) &&
			   !header.StartsWith( "Sec-", StringComparison.InvariantCultureIgnoreCase );
	}
}

internal sealed class SboxHttpHandler( HttpMessageHandler innerHandler, int maxBufferedDecodedBytes = Http.MaxBufferedDecodedBytes )
	: DelegatingHandler( innerHandler )
{
	// Match .NET's default redirect limit
	private const int MaxRedirects = 50;

	private static async Task HandleRequestAsync( HttpRequestMessage request )
	{
		if ( !await Http.IsAllowedAsync( request.RequestUri ) )
			throw new InvalidOperationException( $"Access to '{request.RequestUri}' is not allowed." );

		request.Headers.Remove( "User-Agent" );
		request.Headers.TryAddWithoutValidation( "User-Agent", Http.UserAgent );

		request.Headers.Remove( "Referer" );
		request.Headers.TryAddWithoutValidation( "Referer", Http.Referrer );

		// HEAD sizes must match range offsets, so negotiate encoding per request.
		request.Headers.Remove( "Accept-Encoding" );
		request.Headers.Add( "Accept-Encoding", WantsIdentity( request ) ? "identity" : "br, gzip" );
	}

	private static bool WantsIdentity( HttpRequestMessage request ) =>
		request.Method == HttpMethod.Head || request.Headers.Contains( "Range" );

	private static bool IsRedirectStatus( HttpStatusCode status ) => status is
		HttpStatusCode.MovedPermanently or
		HttpStatusCode.Found or
		HttpStatusCode.SeeOther or
		HttpStatusCode.TemporaryRedirect or
		HttpStatusCode.PermanentRedirect;

	// Mirrors dotnet/runtime RedirectHandler.RequestRequiresForceGet.
	private static HttpMethod RedirectMethod( HttpStatusCode status, HttpMethod original )
	{
		return status switch
		{
			HttpStatusCode.MovedPermanently or HttpStatusCode.Found
				=> original == HttpMethod.Post ? HttpMethod.Get : original,
			HttpStatusCode.SeeOther
				=> (original == HttpMethod.Get || original == HttpMethod.Head) ? original : HttpMethod.Get,
			_ => original, // 307/308: preserve
		};
	}

	protected override HttpResponseMessage Send( HttpRequestMessage request, CancellationToken cancellationToken )
	{
		throw new NotSupportedException( "Synchronous HTTP requests are not supported. Use async methods instead." );
	}

	protected override async Task<HttpResponseMessage> SendAsync( HttpRequestMessage request, CancellationToken cancellationToken )
	{
		await HandleRequestAsync( request );
		var response = await base.SendAsync( request, cancellationToken );

		for ( int i = 0; i < MaxRedirects && IsRedirectStatus( response.StatusCode ); i++ )
		{
			var location = ResolveRedirectLocation( response, request.RequestUri );
			if ( location is null ) break;
			var status = response.StatusCode;
			response.Dispose();

			ApplyRedirect( request, status, location );
			await HandleRequestAsync( request );
			response = await base.SendAsync( request, cancellationToken );
		}

		try
		{
			if ( !WantsIdentity( request ) &&
				response.StatusCode is not (HttpStatusCode.PartialContent or HttpStatusCode.NoContent or HttpStatusCode.NotModified) )
			{
				Decode( response );
			}

			return response;
		}
		catch
		{
			response.Dispose();
			throw;
		}
	}

	private void Decode( HttpResponseMessage response )
	{
		var content = response.Content;
		var encodings = content.Headers.ContentEncoding;
		if ( encodings.Count != 1 ) return;

		var encoding = encodings.First();
		bool brotli = encoding.Equals( "br", StringComparison.OrdinalIgnoreCase );
		if ( !brotli && !encoding.Equals( "gzip", StringComparison.OrdinalIgnoreCase ) ) return;

		var decoded = new DecodedContent( content, brotli, maxBufferedDecodedBytes );
		response.Content = decoded;

		foreach ( var header in content.Headers.NonValidated )
		{
			if ( header.Key.Equals( "Content-Length", StringComparison.OrdinalIgnoreCase ) ||
				header.Key.Equals( "Content-MD5", StringComparison.OrdinalIgnoreCase ) ||
				header.Key.Equals( "Content-Encoding", StringComparison.OrdinalIgnoreCase ) ) continue;

			decoded.Headers.TryAddWithoutValidation( header.Key, header.Value );
		}
	}

	internal sealed class DecodedContent( HttpContent encoded, bool brotli, int maxBufferedBytes ) : HttpContent
	{
		protected override bool TryComputeLength( out long length )
		{
			length = 0;
			return false;
		}

		protected override async Task<Stream> CreateContentReadStreamAsync( CancellationToken cancellationToken )
		{
			var stream = await encoded.ReadAsStreamAsync( cancellationToken ).ConfigureAwait( false );
			return brotli ? new BrotliStream( stream, CompressionMode.Decompress ) : new GZipStream( stream, CompressionMode.Decompress );
		}

		protected override Task SerializeToStreamAsync( Stream stream, TransportContext context )
			=> SerializeToStreamAsync( stream, context, default );

		protected override async Task SerializeToStreamAsync( Stream stream, TransportContext context, CancellationToken cancellationToken )
		{
			using var decoder = await CreateContentReadStreamAsync( cancellationToken ).ConfigureAwait( false );
			try
			{
				// Limit expansion here so plain downloads and incremental reads keep their existing limits.
				using var buffer = MemoryPool<byte>.Shared.Rent( 64 * 1024 );
				int remaining = maxBufferedBytes;
				while ( true )
				{
					int read = await decoder.ReadAsync( buffer.Memory, cancellationToken ).ConfigureAwait( false );
					if ( read == 0 ) break;
					if ( read > remaining )
						throw new HttpRequestException( $"Decoded HTTP response exceeds {maxBufferedBytes} bytes. Use Http.RequestStreamAsync for larger downloads." );

					remaining -= read;
					await stream.WriteAsync( buffer.Memory[..read], cancellationToken ).ConfigureAwait( false );
				}
			}
			catch ( Exception e ) when ( IsDecoderError( e ) )
			{
				throw new HttpRequestException( "Invalid compressed HTTP response.", e );
			}
		}

		// Brotli reports corrupt data as InvalidOperationException, gzip as InvalidDataException.
		internal static bool IsDecoderError( Exception e ) => e is InvalidDataException or (InvalidOperationException and not ObjectDisposedException);

		internal void Abort() => encoded.Dispose();

		protected override void Dispose( bool disposing )
		{
			if ( disposing ) encoded.Dispose();
			base.Dispose( disposing );
		}
	}

	/// <summary>
	/// Mutates <paramref name="request"/> in-place for the redirect, matching dotnet/runtime RedirectHandler:
	/// - Always clears Authorization (credentials must not follow redirects)
	/// - Coerces method to GET and clears Content for 301/302/303 POST requests
	/// - 307/308 preserve method and content
	/// </summary>
	private static void ApplyRedirect( HttpRequestMessage request, HttpStatusCode status, Uri location )
	{
		request.RequestUri = location;
		request.Headers.Authorization = null;

		var method = RedirectMethod( status, request.Method );
		if ( method != request.Method )
		{
			request.Method = method;
			request.Content = null;
			request.Headers.TransferEncodingChunked = false;
		}
	}

	// Returns null to silently stop: missing Location or https→http downgrade.
	private static Uri ResolveRedirectLocation( HttpResponseMessage response, Uri requestUri )
	{
		var location = response.Headers.Location;
		if ( location is null ) return null;

		if ( !location.IsAbsoluteUri )
			location = new Uri( requestUri, location );

		// Block https→http downgrade
		if ( requestUri.Scheme == Uri.UriSchemeHttps && location.Scheme == Uri.UriSchemeHttp )
			return null;

		// RFC 7231 §7.1.2: inherit fragment if redirect has none
		if ( !string.IsNullOrEmpty( requestUri.Fragment ) && string.IsNullOrEmpty( location.Fragment ) )
			location = new UriBuilder( location ) { Fragment = requestUri.Fragment }.Uri;

		return location;
	}
}
