using Sandbox.Engine;
using System.IO;

namespace Sandbox.Network;

internal sealed class JoinTableCache( string path, JoinTablePack pack )
{
	const int MaxPacks = 16;

	bool[] taken;

	internal byte[] Manifest => pack?.Manifest;

	internal static Task<JoinTableCache> OpenAsync( Connection host )
	{
		if ( IGameInstanceDll.Current is null || AssetDownloadCache.HostFolder is not { } root || HostAssetCache.ServerKey( host ) is not { } key )
			return Task.FromResult<JoinTableCache>( null );

		var path = Path.Combine( root, "tables", key + ".bin" );

		return Task.Run( () => new JoinTableCache( path, JoinTablePack.Read( path ) ) );
	}

	internal byte[] Take( int slot )
	{
		if ( pack is null || (uint)slot >= pack.Entries.Length || taken?[slot] == true )
			throw new DisconnectException( "Invalid cached network file reference." );

		taken ??= new bool[pack.Entries.Length];
		taken[slot] = true;
		return pack.Entries[slot];
	}

	internal void Save( List<StringTable> tables )
	{
		var captured = JoinTablePack.CaptureEntries( tables );
		if ( captured.Count == 0 && pack is null )
			return;

		_ = Task.Run( () => Store( captured ) );
	}

	void Store( List<byte[]> captured )
	{
		try
		{
			var directory = Path.GetDirectoryName( path );
			HostAssetCache.RemoveAbandonedWrites( directory );

			if ( captured.Count == 0 )
			{
				File.Delete( path );
				return;
			}

			if ( pack?.MatchesEntries( captured ) == true && File.Exists( path ) )
			{
				File.SetLastWriteTimeUtc( path, DateTime.UtcNow );
				return;
			}

			var folder = Directory.CreateDirectory( directory );
			JoinTablePack.Write( path, captured );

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
