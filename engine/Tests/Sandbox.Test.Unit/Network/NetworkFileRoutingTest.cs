using System.IO;

namespace NetworkTests;

// Issue #11195: small compiled shaders (.shader_c < 64KB) took the in-memory small-file path and
// failed to load on joining clients (ERROR_FILEOPEN). Native-loaded formats must always go large.
[TestClass]
public class NetworkFileRoutingTest
{
	[TestMethod]
	public void OptedInNetworkRulesExpandFoldersAndIgnoreCommentsAndExclusions()
	{
		var paths = GameInstanceDll.GetNetworkIncludePaths( "sounds/\n UI\\ \n# note\n!sounds/dev*\n// ignored\nfonts/*.ttf\n  ", true ).ToArray();
		CollectionAssert.AreEqual( new[] { "/resources/*", "/sounds/*", "/UI/*", "/fonts/*.ttf" }, paths, string.Join( ", ", paths ) );
		Assert.IsTrue( "/sounds/ambient/birds.wav".WildcardMatch( paths[1] ) );
	}

	[TestMethod]
	public void LegacyNetworkRulesKeepSpecialCharactersLiteral()
	{
		var paths = GameInstanceDll.GetNetworkIncludePaths( "sounds/\n#data.txt\n!data.txt\n// ignored", false ).ToArray();
		CollectionAssert.AreEqual( new[] { "/sounds/", "/#data.txt", "/!data.txt" }, paths );
	}

	[TestMethod]
	public void NetworkResourcesFolderRequiresOptIn()
	{
		Assert.AreEqual( 0, GameInstanceDll.GetNetworkIncludePaths( null, false ).Count() );
		CollectionAssert.AreEqual( new[] { "/resources/*" }, GameInstanceDll.GetNetworkIncludePaths( null, true ).ToArray() );
	}

	[TestMethod]
	public void CachedFilesFollowEditsSizeChangesAndRemoval()
	{
		var folder = Directory.CreateTempSubdirectory();
		var fs = new LocalFileSystem( folder.FullName );
		try
		{
			const string name = "style.scss";
			var cache = new GameInstanceDll.HostFileCache();
			GameInstanceDll.PreparedNetworkFile Read() => GameInstanceDll.ReadNetworkFile( fs, fs, name, cache );
			fs.WriteAllText( name, "old" );
			var first = Read();
			Assert.AreSame( first.Contents, Read().Contents );
			cache.Trim( [name.ToUpperInvariant()] );
			Assert.AreSame( first.Contents, Read().Contents );
			cache.Trim( [] );
			Assert.AreNotSame( first.Contents, Read().Contents );

			var path = fs.GetFullPath( name );
			var stamp = File.GetLastWriteTimeUtc( path );
			fs.WriteAllText( name, "new" );
			File.SetLastWriteTimeUtc( path, stamp );
			cache.Invalidate( "/STYLE.scss" );
			CollectionAssert.AreEqual( fs.ReadAllBytesArray( name ), Read().Contents );

			fs.WriteAllText( name, "xyz" );
			File.SetLastWriteTimeUtc( path, stamp.AddMinutes( 1 ) );
			CollectionAssert.AreEqual( fs.ReadAllBytesArray( name ), Read().Contents );
			fs.WriteAllBytes( name, new byte[65536] );
			Assert.AreEqual( 65536L, Read().Large.Value.Size );
			fs.DeleteFile( name );
			Assert.IsNull( Read().Name );
		}
		finally
		{
			fs.Dispose();
			folder.Delete( true );
		}
	}

	[TestMethod]
	public void CachedNativeDownloadUsesCurrentMountedWinnerAndRequiresSource()
	{
		var folder = Directory.CreateTempSubdirectory();
		var source = new LocalFileSystem( folder.CreateSubdirectory( "source" ).FullName );
		var other = new LocalFileSystem( folder.CreateSubdirectory( "other" ).FullName );
		var mounted = new AggregateFileSystem();
		try
		{
			const string name = "test.vphys_c";
			var cache = new GameInstanceDll.HostFileCache();
			GameInstanceDll.PreparedNetworkFile Read() => GameInstanceDll.ReadNetworkFile( source, mounted, name, cache );
			source.WriteAllText( name, "abc" );
			other.WriteAllText( name, "xyz" );
			File.SetLastWriteTimeUtc( other.GetFullPath( name ), File.GetLastWriteTimeUtc( source.GetFullPath( name ) ) );
			mounted.Mount( source );
			Assert.AreEqual( source.GetCrc( name ), Read().Large.Value.CRC );
			mounted.Mount( other );
			Assert.AreEqual( other.GetCrc( name ), Read().Large.Value.CRC );
			mounted.UnMount( other );
			Assert.AreEqual( source.GetCrc( name ), Read().Large.Value.CRC );
			mounted.Mount( other );
			source.DeleteFile( name );
			Assert.IsNull( Read().Name );
		}
		finally
		{
			mounted.Dispose();
			source.Dispose();
			other.Dispose();
			folder.Delete( true );
		}
	}

	[TestMethod]
	public void SmallShaderUsesLargeDownload()
	{
		Assert.IsTrue( GameInstanceDll.ShouldUseLargeDownload( "shaders/toon_postprocess.shader_c", 1024 ) );
	}

	[DataTestMethod]
	[DataRow( 0L )]
	[DataRow( 1695L )]
	[DataRow( 65535L )]
	public void SmallPhysicsUsesLargeDownload( long size )
	{
		Assert.IsTrue( GameInstanceDll.ShouldUseLargeDownload( "scenes/world_scene_data/compiled/generation/collision_0.vphys_c", size ) );
	}

	[TestMethod]
	public void SmallNonEngineFileUsesSmallDownload()
	{
		Assert.IsFalse( GameInstanceDll.ShouldUseLargeDownload( "styles/menu.scss", 1024 ) );
	}

	[TestMethod]
	public void LargeFileUsesLargeDownload()
	{
		Assert.IsTrue( GameInstanceDll.ShouldUseLargeDownload( "styles/menu.scss", 1024 * 64 ) );
	}
}
