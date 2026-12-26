using System;
using System.IO;
using System.Threading.Tasks;

namespace FilesystemTests;

[TestClass]
public class AssetDownloadCacheTests
{
	[TestMethod]
	public async Task OldBlobsAreKeptAndAbandonedWritesAreRemoved()
	{
		// Arrange
		var folder = Path.Combine( Path.GetTempPath(), $"blobs_{Guid.NewGuid():N}" );
		try
		{
			using var cache = new HostAssetCache( folder, "active" );
			byte[] data = [1, 2, 3, 4];
			var info = new LargeNetworkFiles.LargeFileInfo( data.Length, Sandbox.Utility.Crc64.FromBytes( data ) );
			var active = await cache.Store( info, _ => Task.FromResult( data ) );
			string older;
			using ( var first = new HostAssetCache( folder, "first" ) )
				older = await first.Store( info, _ => Task.FromResult( data ) );
			var abandoned = older + ".partial";
			File.WriteAllBytes( abandoned, data );
			var recent = active + ".partial";
			File.WriteAllBytes( recent, data );
			File.SetLastWriteTimeUtc( older, DateTime.UtcNow.AddDays( -30 ) );
			File.SetLastWriteTimeUtc( abandoned, DateTime.UtcNow.AddDays( -2 ) );

			// Act
			cache.RemoveAbandonedWrites();

			// Assert
			Assert.IsTrue( File.Exists( older ) );
			Assert.IsTrue( File.Exists( active ) );
			Assert.IsTrue( File.Exists( recent ) );
			Assert.IsFalse( File.Exists( abandoned ) );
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

	[TestMethod]
	public async Task HostCachePreservesCompiledExtensionsAndCleansAbandonedWrites()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"hostblobs_{Guid.NewGuid():N}" );
		try
		{
			using var cache = new HostAssetCache( folder, "server" );
			byte[] shaderBytes = [1, 2, 3, 4, 5];
			var shaderInfo = new LargeNetworkFiles.LargeFileInfo( shaderBytes.Length, Sandbox.Utility.Crc64.FromBytes( shaderBytes ) );

			var storedShader = await cache.Store( shaderInfo, _ => Task.FromResult( shaderBytes ), "shaders/custom.shader_c" );
			Assert.IsNotNull( storedShader );
			Assert.IsTrue( storedShader.EndsWith( ".shader_c", StringComparison.OrdinalIgnoreCase ), $"Expected .shader_c suffix, got {storedShader}" );
			Assert.AreEqual( storedShader, cache.Resolve( shaderInfo, "shaders/custom.shader_c" ) );

			// Non-compiled and blocked extensions stay neutral .bin blobs.
			byte[] otherBytes = [6, 7, 8, 9];
			var otherInfo = new LargeNetworkFiles.LargeFileInfo( otherBytes.Length, Sandbox.Utility.Crc64.FromBytes( otherBytes ) );
			var storedConfig = await cache.Store( otherInfo, _ => Task.FromResult( otherBytes ), "config/settings.json" );
			Assert.IsTrue( storedConfig.EndsWith( ".bin", StringComparison.OrdinalIgnoreCase ), $"Expected .bin suffix for json, got {storedConfig}" );
			Assert.AreEqual( ".bin", HostAssetCache.ExtensionOf( "scripts/evil.dll" ) );
			Assert.AreEqual( ".bin", HostAssetCache.ExtensionOf( "../escape.shader_c" ) );

			// Abandoned partial writes beside a .shader_c blob are removed while the blob itself stays.
			var abandoned = storedShader + ".partial";
			File.WriteAllBytes( abandoned, shaderBytes );
			File.SetLastWriteTimeUtc( storedShader, DateTime.UtcNow.AddDays( -30 ) );
			File.SetLastWriteTimeUtc( abandoned, DateTime.UtcNow.AddDays( -2 ) );

			cache.RemoveAbandonedWrites();

			Assert.IsTrue( File.Exists( storedShader ) );
			Assert.IsFalse( File.Exists( abandoned ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
