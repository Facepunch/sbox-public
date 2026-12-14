using System;
using System.IO;
using System.Threading.Tasks;

namespace FilesystemTests;

[TestClass]
public class AssetDownloadCacheTests
{
	[TestMethod]
	public async Task EvictLeastRecentlyUsedUnpinnedBlobs()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"blobs_{Guid.NewGuid():N}" );
		try
		{
			using var cache = new HostAssetCache( folder, "active" );
			byte[] data = [1, 2, 3, 4];
			var info = new LargeNetworkFiles.LargeFileInfo( data.Length, Sandbox.Utility.Crc64.FromBytes( data ) );
			var active = await cache.Store( info, _ => Task.FromResult( data ) );
			string older, newer;
			using ( var first = new HostAssetCache( folder, "first" ) )
			using ( var second = new HostAssetCache( folder, "second" ) )
			{
				older = await first.Store( info, _ => Task.FromResult( data ) );
				newer = await second.Store( info, _ => Task.FromResult( data ) );
			}
			File.SetLastWriteTimeUtc( active, DateTime.UtcNow.AddDays( -3 ) );
			File.SetLastWriteTimeUtc( older, DateTime.UtcNow.AddDays( -1 ) );
			cache.Trim( 8 );
			Assert.IsFalse( File.Exists( older ) );
			Assert.IsTrue( File.Exists( newer ) );
			Assert.IsTrue( File.Exists( active ) );
			File.WriteAllBytes( active, [4, 3, 2, 1] );
			using var reconnect = new HostAssetCache( folder, "active" );
			Assert.IsNull( reconnect.Resolve( info ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A crc can be forged to match, so what a game server sends never lands where package downloads look.
	/// </summary>
	[TestMethod]
	public async Task HostFilesAreKeptApartFromPackageFiles()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"assetcache_{Guid.NewGuid():N}" );
		AssetDownloadCache.Initialize( folder );

		try
		{
			byte[] data = [1, 2, 3, 4];
			var crc = Sandbox.Utility.Crc64.FromBytes( data );

			using var cache = new HostAssetCache( AssetDownloadCache.HostFolder, "host" );
			using var other = new HostAssetCache( AssetDownloadCache.HostFolder, "other" );
			var info = new LargeNetworkFiles.LargeFileInfo( data.Length, crc );
			var stored = await cache.Store( info, _ => Task.FromResult( data ) );
			Assert.AreEqual( stored, cache.Resolve( info ) );
			Assert.IsNull( other.Resolve( info ) );
			Assert.IsNull( await other.Store( info, _ => Task.FromResult<byte[]>( [4, 3, 2, 1] ) ) );

			Assert.IsTrue( File.Exists( stored ) );
			Assert.IsFalse( File.Exists( AssetDownloadCache.GetAbsolutePath( "maps/popular.vpk", crc ) ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
