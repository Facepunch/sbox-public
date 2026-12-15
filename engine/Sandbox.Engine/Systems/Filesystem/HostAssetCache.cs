using Sandbox.Network;
using System.IO;
using System.Net;
using System.Threading;
using FileInfo = Sandbox.LargeNetworkFiles.LargeFileInfo;

namespace Sandbox;

/// <summary>
/// Untrusted host bytes live outside the package cache. Each session pins the blobs it uses
/// until its redirects have been removed. Last write time records the last successful use.
/// </summary>
internal sealed class HostAssetCache( string root, string server ) : IDisposable
{
	// Use the peer we connected to. The server can choose the IDs in its handshake.
	internal HostAssetCache( Connection host ) : this( AssetDownloadCache.HostFolder, host switch
	{
		SteamLobbyConnection lobby => $"lobby-{lobby.Friend.Id}",
		SteamNetwork.IdConnection => $"steam-{host.Address}",
		SteamNetwork.IpConnection => $"ip-{Utility.Crc64.FromBytes( System.Text.Encoding.UTF8.GetBytes( host.Address.ToLowerInvariant() ) ):X16}",
		_ when IPEndPoint.TryParse( host.Address, out var endpoint ) => $"{host.GetType().Name}-{endpoint}".Replace( ':', '_' ),
		_ => Guid.NewGuid().ToString( "N" )
	} )
	{ }

	[ConVar( "net_download_cache", ConVarFlags.Protected, Min = 0, Help = "Host asset cache size in MiB. Active files are retained until disconnect." )]
	internal static int MaxMiB { get; set; } = 2048;

	readonly string folder = root is null ? null : Path.GetFullPath( root );
	static readonly Dictionary<string, int> pins = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<string> used = new( StringComparer.OrdinalIgnoreCase );
	bool disposed;

	// Publish or claim a verified blob atomically with respect to eviction.
	bool Pin( string path, string temp = null )
	{
		lock ( pins )
		{
			if ( disposed ) throw new TaskCanceledException();
			if ( temp is not null ) File.Move( temp, path, overwrite: true );
			else if ( !File.Exists( path ) ) return false;

			if ( used.Add( path ) ) pins[path] = pins.GetValueOrDefault( path ) + 1;
			return true;
		}
	}

	string BlobPath( FileInfo info ) => Path.Combine( folder, $"{server}-{info.Size:X}-{info.CRC:X16}.bin" );

	internal string Resolve( FileInfo info, CancellationToken token = default )
	{
		if ( folder is null ) return null;
		var path = BlobPath( info );
		if ( !File.Exists( path ) ) return null;
		// A verified, pinned blob is immutable for this session.
		lock ( pins )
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

	// Run on a worker. Never delete a newly pinned or recently touched file from an older scan.
	internal void Trim( long limit )
	{
		if ( folder is null || !Directory.Exists( folder ) ) return;
		try
		{
			// Include abandoned partial writes. An active write holds the file open exclusively.
			var cutoff = DateTime.UtcNow.AddDays( -1 );
			var files = new DirectoryInfo( folder ).EnumerateFiles( "*.bin*" )
				.Where( f => f.Extension == ".bin" || f.LastWriteTimeUtc < cutoff )
				.OrderBy( f => f.LastWriteTimeUtc ).ToArray();
			var total = files.Sum( f => f.Length );
			foreach ( var file in files )
			{
				if ( total <= limit ) break;
				lock ( pins )
				{
					if ( pins.ContainsKey( file.FullName ) || File.GetLastWriteTimeUtc( file.FullName ) != file.LastWriteTimeUtc ) continue;
					var length = file.Length;
					try
					{
						file.Delete();
						total -= length;
					}
					catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { continue; }
				}
			}
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			Log.Warning( $"Could not trim host asset cache: {e.Message}" );
		}
	}

	internal void ScheduleTrim()
	{
		var limit = Math.Max( 0, MaxMiB ) * 1024L * 1024;
		_ = Task.Run( () => Trim( limit ) );
	}

	public void Dispose()
	{
		lock ( pins )
		{
			if ( disposed ) return;
			disposed = true;
			foreach ( var path in used )
				if ( --pins[path] == 0 ) pins.Remove( path );
		}
		if ( used.Count > 0 ) ScheduleTrim();
	}
}
