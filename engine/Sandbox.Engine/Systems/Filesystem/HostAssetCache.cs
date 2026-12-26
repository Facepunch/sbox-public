using Sandbox.Network;
using System.IO;
using System.Net;
using System.Threading;
using FileInfo = Sandbox.LargeNetworkFiles.LargeFileInfo;

namespace Sandbox;

/// <summary>
/// Untrusted host bytes live outside the package cache. Verified blobs stay on disk for later joins.
/// Last write time records the last successful use.
/// </summary>
internal sealed class HostAssetCache( string root, string server ) : IDisposable
{
	// Use the peer we connected to. The server can choose the IDs in its handshake.
	internal HostAssetCache( Connection host )
		: this( AssetDownloadCache.HostFolder, ServerKey( host ) ?? Guid.NewGuid().ToString( "N" ) )
	{
	}

	internal static string ServerKey( Connection host ) => host switch
	{
		SteamLobbyConnection lobby => $"lobby-{lobby.Friend.Id}",
		SteamNetwork.IdConnection => $"steam-{host.Address}",
		SteamNetwork.IpConnection => $"ip-{Utility.Crc64.FromBytes( System.Text.Encoding.UTF8.GetBytes( host.Address.ToLowerInvariant() ) ):X16}",
		_ when IPEndPoint.TryParse( host.Address, out var endpoint ) => $"{host.GetType().Name}-{endpoint}".Replace( ':', '_' ),
		_ => null
	};

	readonly string folder = root is null ? null : Path.GetFullPath( root );
	readonly HashSet<string> used = new( StringComparer.OrdinalIgnoreCase );
	bool disposed;

	// Publish or claim a verified blob for this session.
	bool Pin( string path, string temp = null )
	{
		lock ( used )
		{
			if ( disposed ) throw new TaskCanceledException();
			if ( temp is not null ) File.Move( temp, path, overwrite: true );
			else if ( !File.Exists( path ) ) return false;

			used.Add( path );
			return true;
		}
	}

	string BlobPath( FileInfo info ) => Path.Combine( folder, $"{server}-{info.Size:X}-{info.CRC:X16}.bin" );

	internal string Resolve( FileInfo info, CancellationToken token = default )
	{
		if ( folder is null ) return null;
		var path = BlobPath( info );
		if ( !File.Exists( path ) ) return null;
		// A verified blob is immutable for this session.
		lock ( used )
			if ( used.Contains( path ) ) return path;
		try
		{
			using ( var stream = File.OpenRead( path ) )
			{
				if ( stream.Length != info.Size || Utility.Crc64.FromStream( stream, token ) != info.CRC ) return null;
				if ( !Pin( path ) ) return null;
			}
			try { File.SetLastWriteTimeUtc( path, DateTime.UtcNow ); }
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { }
			return path;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { return null; }
	}

	// Keep one part in memory. Only publish the completed file after verifying its CRC.
	internal async Task<string> Store( FileInfo info, Func<long, Task<byte[]>> read, CancellationToken token = default )
	{
		if ( folder is null ) throw new IOException( "Asset download cache is unavailable." );
		var path = BlobPath( info );
		Directory.CreateDirectory( folder );
		var temp = path + "." + Guid.NewGuid().ToString( "N" );
		try
		{
			ulong crc = 0;
			using ( var stream = File.Create( temp ) )
			{
				while ( stream.Position < info.Size )
				{
					var part = await read( stream.Position );
					if ( part is not { Length: > 0 } || part.Length > info.Size - stream.Position ) return null;
					crc = await Task.Run( () =>
					{
						stream.Write( part );
						return Utility.Crc64.FromBytes( part, part.Length, crc );
					}, token );
				}
			}

			if ( crc != info.CRC ) return null;
			token.ThrowIfCancellationRequested();
			try { Pin( path, temp ); }
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
				if ( await Task.Run( () => Resolve( info, token ), token ) is null ) throw;
			}
			return path;
		}
		finally
		{
			File.Delete( temp );
		}
	}

	// Partial writes abandoned by a crash. An active write holds its file open exclusively.
	internal static void RemoveAbandonedWrites( string folder )
	{
		if ( folder is null || !Directory.Exists( folder ) ) return;
		try
		{
			var cutoff = DateTime.UtcNow.AddDays( -1 );
			foreach ( var file in new DirectoryInfo( folder ).EnumerateFiles( "*.bin*" ) )
			{
				if ( file.Extension == ".bin" || file.LastWriteTimeUtc >= cutoff ) continue;
				try { file.Delete(); }
				catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { }
			}
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			Log.Warning( $"Could not clean host asset cache: {e.Message}" );
		}
	}

	public void Dispose()
	{
		lock ( used )
		{
			if ( disposed ) return;
			disposed = true;
		}

		if ( used.Count > 0 )
			_ = Task.Run( () => RemoveAbandonedWrites( folder ) );
	}
}
