using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using FileInfo = Sandbox.LargeNetworkFiles.LargeFileInfo;

namespace Sandbox.Network;

internal sealed class JoinTableCache
{
	const int MaxPacks = 16;

	readonly string path;
	readonly byte[][] entries = [];

	bool[] taken;

	internal byte[] Manifest { get; }
	internal NetworkAssetManifest LargeFiles { get; }

	JoinTableCache( string path, JoinTablePack pack )
	{
		this.path = path;

		if ( pack is null )
			return;

		entries = pack.Entries;
		Manifest = entries.Length > 0 ? pack.Digests : null;
		LargeFiles = pack.LargeFiles;
	}

	internal static Task<JoinTableCache> OpenAsync( Connection host )
	{
		if ( AssetDownloadCache.HostFolder is not { } root || HostAssetCache.ServerKey( host ) is not { } key )
			return Task.FromResult<JoinTableCache>( null );

		var path = Path.Combine( root, "tables", key + ".bin" );

		return Task.Run( () => new JoinTableCache( path, JoinTablePack.Read( path ) ) );
	}

	internal static bool Eligible( byte[] data ) =>
		data.Length is >= JoinTablePack.MinEntryBytes and <= StringTable.MaxEntryBytes;

	internal byte[] Take( int slot )
	{
		if ( (uint)slot >= entries.Length )
			return null;

		taken ??= new bool[entries.Length];
		if ( taken[slot] )
			return null;

		taken[slot] = true;
		return entries[slot];
	}

	internal void Save( List<StringTable> tables, StringTable largeFileTable )
	{
		var newEntries = CaptureEntries( tables );
		var newLargeFiles = CaptureLargeFiles( largeFileTable );
		var previousLargeManifest = LargeFiles?.Bytes;

		if ( newEntries.Count == 0 && newLargeFiles is null
			&& entries.Length == 0 && previousLargeManifest is null )
			return;

		_ = Task.Run( () =>
		{
			var largeManifest = newLargeFiles is null ? null : NetworkAssetManifest.Encode( newLargeFiles );
			var unchanged = largeManifest.AsSpan().SequenceEqual( previousLargeManifest )
				&& MatchesEntries( newEntries );

			Store( path, newEntries, largeManifest, unchanged );
		} );
	}

	bool MatchesEntries( List<byte[]> captured )
	{
		if ( captured.Count != entries.Length )
			return false;

		for ( int i = 0; i < entries.Length; i++ )
		{
			if ( !entries[i].AsSpan().SequenceEqual( captured[i] ) )
				return false;
		}

		return true;
	}

	static List<byte[]> CaptureEntries( List<StringTable> tables )
	{
		var captured = new List<byte[]>();
		var bytesLeft = JoinTablePack.MaxTotalBytes;

		foreach ( var table in tables )
		{
			if ( !table.CachedForRejoin )
				continue;

			foreach ( var entry in table.Entries.Values )
			{
				if ( !Eligible( entry.Data ) || entry.Data.Length > bytesLeft )
					continue;

				captured.Add( entry.Data );
				bytesLeft -= entry.Data.Length;

				if ( captured.Count == JoinTablePack.MaxEntries || bytesLeft < JoinTablePack.MinEntryBytes )
					return captured;
			}
		}

		return captured;
	}

	static Dictionary<string, FileInfo> CaptureLargeFiles( StringTable table )
	{
		if ( table is null || table.Entries.Count < 2 )
			return null;

		var capacity = Math.Min( JoinTablePack.MaxEntries, table.Entries.Count );
		var captured = new Dictionary<string, FileInfo>( capacity );

		var infoSize = Marshal.SizeOf<FileInfo>();
		var manifestBytesLeft = JoinTablePack.MaxLargeManifestBytes - sizeof( byte ) - sizeof( int );
		var precheckBytesLeft = JoinTablePack.MaxPrecheckBytes;

		foreach ( var entry in table.Entries.Values )
		{
			if ( entry.Data?.Length != infoSize || !NetworkAssetManifest.IsAsset( entry.Name ) )
				continue;

			var info = MemoryMarshal.Read<FileInfo>( entry.Data );

			if ( info.Size <= 0 || info.Size > precheckBytesLeft )
				continue;

			manifestBytesLeft -= sizeof( int ) + Encoding.UTF8.GetByteCount( entry.Name ) + infoSize;

			if ( manifestBytesLeft < 0 )
				break;

			precheckBytesLeft -= info.Size;
			captured.Add( entry.Name, info );

			if ( captured.Count == JoinTablePack.MaxEntries )
				break;
		}

		return captured.Count > 0 ? captured : null;
	}

	static void Store( string path, List<byte[]> entries, byte[] largeManifest, bool unchanged )
	{
		try
		{
			var directory = Path.GetDirectoryName( path );
			HostAssetCache.RemoveAbandonedWrites( directory );

			if ( unchanged && File.Exists( path ) )
			{
				File.SetLastWriteTimeUtc( path, DateTime.UtcNow );
				return;
			}

			var folder = Directory.CreateDirectory( directory );
			JoinTablePack.Write( path, entries, largeManifest );

			var oldPacks = folder.EnumerateFiles( "*.bin" )
				.OrderByDescending( file => file.LastWriteTimeUtc )
				.Skip( MaxPacks );

			foreach ( var oldPack in oldPacks )
			{
				oldPack.Delete();
			}
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			Log.Trace( $"Couldn't cache join tables: {e.Message}" );
		}
	}
}
