using Sentry;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;

namespace Sandbox.Utility;

internal static class Web
{
	// Attempts per download, including the first
	const int DownloadAttempts = 4;

	// Jittered so workers that failed together don't all come back at the same moment. Swallows the
	// cancel so we still reach the retry, where GetAsync throws and cleans up the temp file.
	static async Task RetryDelay( int tries, CancellationToken token )
	{
		try { await Task.Delay( 500 * tries + Random.Shared.Int( 0, 500 * tries ), token ); }
		catch ( OperationCanceledException ) { }
	}

	// A read that goes this long without a byte is a stalled edge. Retrying beats waiting out the client timeout.
	static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds( 15 );

	// h2 so downloads share connections, ALPN falls back to 1.1
	static readonly HttpClient client = CreateClient( DecompressionMethods.Brotli | DecompressionMethods.GZip );

	// File downloads count the response body before decoding it for the asset cache.
	static readonly HttpClient fileClient = CreateClient( DecompressionMethods.None );

	static Web()
	{
		fileClient.DefaultRequestHeaders.AcceptEncoding.ParseAdd( "gzip, br" );
	}

	[System.Diagnostics.CodeAnalysis.SuppressMessage( "Reliability", "CA2000", Justification = "The returned HttpClient owns and disposes the handler." )]
	static HttpClient CreateClient( DecompressionMethods decompression ) => new( new BackgroundHttpHandler( new SocketsHttpHandler
	{
		// Opens another connection if the server's stream limit is below MaxParallelDownloads
		EnableMultipleHttp2Connections = true,

		AutomaticDecompression = decompression,
	} ) )
	{
		Timeout = TimeSpan.FromMinutes( 120 ),
		DefaultRequestVersion = HttpVersion.Version20,
		DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
	};

	/// <summary>
	/// Download a file to a target filename
	/// </summary>
	public static async Task<bool> DownloadFile( string url, string targetFileName, CancellationToken cancelToken, Sandbox.Utility.DataProgress.Callback progress = null, Action<int> received = null )
	{
		Assert.NotNull( targetFileName );

		var tempName = targetFileName + $".{Random.Shared.Int( 10000, 99999 )}.tmp";

		// Don't leave a half written temp file behind
		bool Fail()
		{
			try { System.IO.File.Delete( tempName ); } catch ( System.Exception ) { }
			return false;
		}

		int tries = 0;
		retry:

		try
		{
			tries++;

			using var stall = CancellationTokenSource.CreateLinkedTokenSource( cancelToken );
			stall.CancelAfter( StallTimeout );

			// Headers only, so the body streams to disk instead of buffering in memory
			using var response = await fileClient.GetAsync( url, HttpCompletionOption.ResponseHeadersRead, stall.Token );

			if ( !response.IsSuccessStatusCode )
			{
				if ( tries < DownloadAttempts )
				{
					Log.Warning( $"Error downloading {url} (status was {response.StatusCode}) - retrying" );
					await RetryDelay( tries, cancelToken );
					goto retry;
				}

				Log.Warning( $"Error downloading {url} (status was {response.StatusCode})" );
				SentrySdk.AddBreadcrumb( $"Error downloading {url} (status was {response.StatusCode})", "download.failed" );
				return Fail();
			}

			DataProgress p = new DataProgress();
			p.TotalBytes = response.Content.Headers.ContentEncoding.Count == 0 ? response.Content.Headers.ContentLength ?? 0 : 0;
			progress?.Invoke( p );

			IOException transferError = null;
			try
			{
				var path = new DirectoryInfo( System.IO.Path.GetDirectoryName( tempName ) );
				if ( !path.Exists ) path.Create();

				using var fileStream = new FileStream( tempName, FileMode.Create );
				IOException writeError = null;
				try
				{
					using var bodyStream = await OpenDownloadStreamAsync( response.Content, received, stall.Token );

					// Not HttpContentStream: it's for request bodies, wants a seekable stream, and drops the token
					using var buffer = MemoryPool<byte>.Shared.Rent( 64 * 1024 );
					int read;
					long transferred = 0, reported = 0;

					void Report()
					{
						if ( progress is null || transferred == reported ) return;

						var tick = new DataProgress { TotalBytes = p.TotalBytes, ProgressBytes = transferred, DeltaBytes = transferred - reported };
						reported = transferred;
						MainThread.Queue( () => progress.Invoke( tick ) );
					}

					while ( true )
					{
						stall.CancelAfter( StallTimeout );
						read = await bodyStream.ReadAsync( buffer.Memory, stall.Token );
						if ( read <= 0 ) break;

						// Only the network counts towards a stall, not a slow disk
						stall.CancelAfter( Timeout.InfiniteTimeSpan );
						try
						{
							await fileStream.WriteAsync( buffer.Memory[..read], cancelToken );
						}
						catch ( IOException e )
						{
							writeError = e;
							throw;
						}

						transferred += read;

						// Reads come back around 20KB, so coalesce rather than marshalling one of these each
						if ( transferred - reported >= 256 * 1024 ) Report();
					}

					Report();
				}
				catch ( IOException e ) when ( e != writeError )
				{
					// Let the retry handler see this exception unless closing the file throws its own.
					transferError = e;
					throw;
				}
			}
			catch ( IOException e ) when ( e != transferError )
			{
				Fail();
				cancelToken.ThrowIfCancellationRequested();

				Log.Warning( $"Couldn't write '{targetFileName}': {e.Message}" );
				return false;
			}
		}
		catch ( OperationCanceledException ) when ( !cancelToken.IsCancellationRequested && tries < DownloadAttempts )
		{
			Log.Warning( $"Error downloading {url} (stalled for {StallTimeout.TotalSeconds}s) - retrying" );
			await RetryDelay( tries, cancelToken );
			goto retry;
		}
		catch ( OperationCanceledException ) when ( !cancelToken.IsCancellationRequested )
		{
			Log.Warning( $"Error downloading {url} (stalled for {StallTimeout.TotalSeconds}s)" );
			SentrySdk.AddBreadcrumb( $"Error downloading {url} (stalled)", "download.failed" );
			return Fail();
		}
		catch ( OperationCanceledException )
		{
			Fail();
			throw;
		}
		catch ( System.Net.Http.HttpRequestException e )
		{
			if ( tries < DownloadAttempts )
			{
				Log.Warning( $"Error downloading {url} ({e.Message}) - retrying" );
				await RetryDelay( tries, cancelToken );
				goto retry;
			}

			Log.Warning( e, $"Http Error downloading {url}" );
			SentrySdk.CaptureException( e, scope => scope.SetExtra( "url", url ) );
			return Fail();
		}
		catch ( System.IO.IOException ioe )
		{
			if ( tries < DownloadAttempts )
			{
				Log.Warning( $"Error downloading {url} ({ioe.Message}) - retrying" );
				await RetryDelay( tries, cancelToken );
				goto retry;
			}

			Log.Warning( ioe, $"IO Error downloading {url}" );
			SentrySdk.CaptureException( ioe, scope => scope.SetExtra( "url", url ) );
			return Fail();
		}
		catch ( Exception ex )
		{
			Log.Warning( ex, $"Error downloading {url}" );
			SentrySdk.CaptureException( ex, scope => scope.SetExtra( "url", url ) );
			return Fail();
		}

		if ( cancelToken.IsCancellationRequested )
		{
			Fail();
			cancelToken.ThrowIfCancellationRequested();
		}

		int imoveTries = 0;
		while ( true )
		{
			imoveTries++;

			try
			{
				System.IO.File.Move( tempName, targetFileName, true );
				return true;
			}
			catch ( System.Exception )
			{
				if ( imoveTries > 10 )
					return Fail();

				await Task.Delay( 100 * tries );
			}
		}
	}

	/// <summary>
	/// Count encoded bytes as they arrive, including partial reads before a retry. Disk writes
	/// and progress still use the decoded file size, as they do with automatic decompression.
	/// </summary>
	internal static async Task<Stream> OpenDownloadStreamAsync( HttpContent content, Action<int> received, CancellationToken token )
	{
		var body = new DownloadStream( await content.ReadAsStreamAsync( token ), received );

		return content.Headers.ContentEncoding.LastOrDefault()?.ToLowerInvariant() switch
		{
			"br" => new BrotliStream( body, CompressionMode.Decompress ),
			"gzip" => new GZipStream( body, CompressionMode.Decompress ),
			_ => body
		};
	}

	/// <summary>
	/// Download a file to a byte array
	/// </summary>
	public static async Task<byte[]> GrabFile( string url, CancellationToken cancelToken, Action<int> loader = null )
	{
		try
		{
			using ( var stream = await client.GetStreamAsync( url, cancelToken ) )
			{
				using ( var fileStream = new MemoryStream() )
				{
					var t = stream.CopyToAsync( fileStream, cancelToken );

					while ( !t.IsCompleted )
					{
						loader?.Invoke( (int)fileStream.Position );
						await Task.Delay( 16, cancelToken );
						cancelToken.ThrowIfCancellationRequested();
					}

					//await Task.Delay( 100 );

					loader?.Invoke( (int)fileStream.Position );
					return fileStream.ToArray();
				}
			}
		}
		catch ( OperationCanceledException )
		{
			throw;
		}
		catch ( Exception ex )
		{
			Log.Warning( ex, $"Error downloading {url}" );
			return null;
		}
	}

	/// <summary>
	/// Download a url to a string
	/// </summary>
	public static async Task<string> DownloadString( string url, CancellationToken cancelToken )
	{
		for ( int i = 0; i <= 3; i++ )
		{
			try
			{
				return await client.GetStringAsync( url, cancelToken );
			}
			catch ( HttpRequestException e )
			{
				if ( e.StatusCode == System.Net.HttpStatusCode.NotFound )
				{
					Log.Warning( e, $"Error downloading string '{url}' (not found)" );
					return null;
				}

				Log.Warning( e, $"Error downloading string '{url}' ({e.StatusCode}) ({i}/3)" );
				await Task.Delay( 500 );
				continue;
			}
			catch ( OperationCanceledException )
			{
				throw;
			}
			catch ( Exception ex )
			{
				Log.Warning( ex, $"Error downloading string '{url}'" );
				return null;
			}
		}

		return null;
	}

	// Limit time without data. Large manifests can take longer than this to transfer.
	internal static async Task<string> DownloadManifestText( HttpClient http, string url, TimeSpan timeout, CancellationToken token )
	{
		using var stall = CancellationTokenSource.CreateLinkedTokenSource( token );
		stall.CancelAfter( timeout );
		using var stream = await http.GetStreamAsync( url, stall.Token ).ConfigureAwait( false );
		return await ReadManifestText( stream, () => stall.CancelAfter( timeout ), stall.Token ).ConfigureAwait( false );
	}

	internal static async Task<string> ReadManifestText( Stream stream, Action resetTimeout, CancellationToken token )
	{
		using var reader = new StreamReader( stream );
		using var buffer = MemoryPool<char>.Shared.Rent( 8192 );
		var text = new System.Text.StringBuilder();
		while ( true )
		{
			resetTimeout();
			var count = await reader.ReadAsync( buffer.Memory, token ).ConfigureAwait( false );
			if ( count == 0 ) return text.ToString();
			text.Append( buffer.Memory.Span[..count] );
		}
	}

	public static async Task<T> DownloadJson<T>( string url, CancellationToken cancelToken = default )
	{
		for ( int attempt = 1; ; attempt++ )
		{
			try
			{
				var json = await DownloadManifestText( client, url, TimeSpan.FromSeconds( 8 ), cancelToken );
				return JsonSerializer.Deserialize<T>( json, new JsonSerializerOptions( JsonSerializerOptions.Default ) { PropertyNameCaseInsensitive = true } );
			}
			catch ( Exception e ) when ( attempt < 3 && !cancelToken.IsCancellationRequested &&
				e is IOException or OperationCanceledException or HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError } )
			{
				Log.Warning( $"Retrying manifest '{url}' after attempt {attempt}: {e.Message}" );
				await Task.Delay( Random.Shared.Next( 500, 1000 ) * attempt, cancelToken );
			}
		}
	}

	/// <summary>
	/// Download a file to a target filename (todo - progress)
	/// </summary>
	public static async Task<bool> PutAsync( Stream fileStream, string endpoint, CancellationToken cancelationToken, Sandbox.Utility.DataProgress.Callback progress )
	{
		DataProgress p = new DataProgress { TotalBytes = fileStream.Length };
		progress?.Invoke( p );

		using var content = new DataProgress.HttpContentStream( fileStream );
		content.Progress = p => MainThread.Queue( () => progress?.Invoke( p ) );

		// Assume azure
		content.Headers.Add( "x-ms-blob-type", "BlockBlob" );

		HttpResponseMessage r = default;

		await Task.Run( async () => r = await client.PutAsync( endpoint, content, cancelationToken ), cancelationToken );

		if ( r.StatusCode != System.Net.HttpStatusCode.Created )
		{
			Log.Warning( $"PutAsync failed status code: {r}" );
			return false;
		}

		p.ProgressBytes = p.TotalBytes;
		progress?.Invoke( p );

		cancelationToken.ThrowIfCancellationRequested();
		return true;
	}
}
