using Sandbox.Network;
using System.IO;
using System.Net.Http;
using System.Threading;

namespace Sandbox;

internal partial class LargeNetworkFiles
{
	// A web server that's down or struggling shouldn't cost a timeout for every file.
	const int MaxUrlFailures = 10;

	// Opens a file on the web server. Goes through the same checks as a game's own requests.
	internal Func<string, CancellationToken, Task<Stream>> OpenUrl = ( url, token ) => Http.RequestStreamAsync( url, cancellationToken: token );
	internal TimeSpan UrlStallTimeout = TimeSpan.FromSeconds( 15 );

	/// <summary>
	/// Where <see cref="Networking.DownloadUrl"/> should have this file, or null if we can't use that address.
	/// The checksum is only there so a cache in between can't answer with an older version of the file.
	/// </summary>
	internal static string GetDownloadUrl( string address, string fileName, LargeFileInfo info )
	{
		if ( !Uri.TryCreate( address, UriKind.Absolute, out var uri ) ) return null;
		if ( uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback) ) return null;

		var path = string.Join( '/', NormalizeFileName( fileName ).Split( '/' ).Select( Uri.EscapeDataString ) );
		return $"{uri.GetLeftPart( UriPartial.Path ).TrimEnd( '/' )}/{path}?crc={info.CRC:x16}";
	}

	/// <summary>
	/// Download what we can from the server's web address. Returns the files the server has to send us itself.
	/// </summary>
	async Task<IReadOnlyCollection<Download>> DownloadFromUrl( IReadOnlyCollection<Download> files, Join owner, Action<Download> onDownloaded )
	{
		// Anyone can host a lobby. Only a server gets to send players to an address.
		var address = Networking.IsDedicatedServer ? Networking.DownloadUrl : null;
		if ( string.IsNullOrWhiteSpace( address ) ) return files;

		var queue = new Queue<Download>( files );
		if ( GetDownloadUrl( address, "file", default ) is null )
		{
			Log.Warning( $"Can't download from '{address}', net_download_url has to be a https address" );
			return files;
		}

		var missing = new List<Download>();
		var failures = 0;

		void OnFailure( string message )
		{
			if ( failures++ == 0 ) Log.Warning( message );
		}

		async Task DownloadNext()
		{
			while ( failures < MaxUrlFailures && queue.TryDequeue( out var download ) )
			{
				if ( await DownloadFileFromUrl( address, download, owner, OnFailure ) ) onDownloaded( download );
				else missing.Add( download );
			}
		}

		await Task.WhenAll( Enumerable.Range( 0, Math.Min( MaxRequests, files.Count ) ).Select( _ => DownloadNext() ) );
		owner.Check();
		missing.AddRange( queue );

		Log.Info( $"Got {files.Count - missing.Count} of {files.Count} files from {address}" );
		return missing;
	}

	async Task<bool> DownloadFileFromUrl( string address, Download download, Join owner, Action<string> onFailure )
	{
		var info = download.Info;
		var url = GetDownloadUrl( address, download.Targets[0].Name, info );

		using var stall = CancellationTokenSource.CreateLinkedTokenSource( owner.Token );
		stall.CancelAfter( UrlStallTimeout );
		try
		{
			using var stream = await OpenUrl( url, stall.Token );
			var buffer = new byte[256 * 1024];

			var path = await owner.Cache.Store( info, async offset =>
			{
				var wanted = (int)Math.Min( buffer.Length, info.Size - offset );
				var count = 0;
				while ( count < wanted )
				{
					stall.CancelAfter( UrlStallTimeout );
					var read = await stream.ReadAsync( buffer.AsMemory( count, wanted - count ), stall.Token );
					owner.Check();
					if ( read == 0 ) return null;
					count += read;
				}

				// Only the network counts towards a stall, not a slow disk
				stall.CancelAfter( Timeout.InfiniteTimeSpan );
				return count == buffer.Length ? buffer : buffer[..count];
			}, owner.Token );
			owner.Check();

			if ( path is null )
			{
				if ( AssetDownloadCache.DebugNetworkFiles ) Log.Info( $"{url} isn't the server's version of the file" );
				return false;
			}

			UseDownload( download, path, owner );
			return true;
		}
		catch ( Exception e ) when ( owner.IsCurrent )
		{
			// Not every file has to be there
			if ( e is not HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } )
				onFailure( $"Couldn't download {url}: {(e is OperationCanceledException ? "no answer" : e.Message)}" );

			return false;
		}
	}
}
