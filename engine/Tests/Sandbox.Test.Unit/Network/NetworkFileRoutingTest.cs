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
			other.WriteAllText( "map.vpk", "unlisted" );
			mounted.Mount( other );
			using var mapListing = cache.ListFiles( source, mounted );
			Assert.IsNull( mapListing.Read( "map.vpk" ).Name );
			Assert.AreEqual( other.GetCrc( name ), Read().Large.Value.CRC );
			mounted.UnMount( other );
			Assert.AreEqual( source.GetCrc( name ), Read().Large.Value.CRC );
			mounted.Mount( other );
			using var listing = cache.ListFiles( source, mounted );
			source.DeleteFile( name );
			Assert.IsNull( listing.Read( name ).Name );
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
	public void WarmListingMatchesSourceOrderAndFollowsNestedPackageAndMountedChanges()
	{
		var folder = Directory.CreateTempSubdirectory();
		var project = new LocalFileSystem( folder.CreateSubdirectory( "project" ).FullName );
		var extra = new LocalFileSystem( folder.CreateSubdirectory( "extra" ).FullName );
		project.CreateDirectory( "Code" );
		project.CreateDirectory( "Assets" );
		var code = project.CreateSubSystem( "Code" );
		var assets = project.CreateSubSystem( "Assets" );
		var package = new AggregateFileSystem();
		var source = new AggregateFileSystem();
		var mounted = new AggregateFileSystem();
		try
		{
			package.Mount( code );
			package.Mount( assets );
			source.Mount( package );
			mounted.Mount( package );
			using var mounts = BaseFileSystem.KeepMountsStable();
			var cache = new GameInstanceDll.HostFileCache();

			const string native = "models/a.vphys_c";
			const string small = "data/small.txt";
			code.CreateDirectory( "Mixed" );
			assets.CreateDirectory( "unicode" );
			assets.CreateDirectory( "models" );
			assets.CreateDirectory( "data" );
			extra.CreateDirectory( "models" );
			extra.CreateDirectory( "data" );
			code.WriteAllText( "dup.txt", "code" );
			assets.WriteAllText( "dup.txt", "assets" );
			code.WriteAllText( ".hidden.txt", "hidden" );
			code.WriteAllText( "Mixed/CaSe.TXT", "case" );
			assets.WriteAllText( "unicode/é-Ünï.txt", "unicode" );
			assets.WriteAllText( native, "abc" );
			assets.WriteAllText( small, "small" );
			extra.WriteAllText( native, "xyz" );
			extra.WriteAllText( small, "winner" );
			File.SetLastWriteTimeUtc( extra.GetFullPath( native ), File.GetLastWriteTimeUtc( assets.GetFullPath( native ) ) );

			using var first = cache.ListFiles( source, mounted );
			CollectionAssert.AreEqual( source.FindFiles( "/", "*", true ), first.Names );
			cache.Trim( first.Names.ToArray() );
			CollectionAssert.AreEqual( assets.ReadAllBytesArray( "dup.txt" ), first.Read( "dup.txt" ).Contents );
			var bytes = first.Read( small ).Contents;
			var crc = first.Read( native ).Large.Value.CRC;
			if ( System.OperatingSystem.IsWindows() )
			{
				// A second open would fail. Both unchanged files must come from the directory snapshot.
				using var locked = File.Open( assets.GetFullPath( small ), FileMode.Open, FileAccess.Read, FileShare.None );
				using var lockedNative = File.Open( assets.GetFullPath( native ), FileMode.Open, FileAccess.Read, FileShare.None );
				using var warm = cache.ListFiles( source, mounted );
				Assert.AreSame( bytes, warm.Read( small ).Contents );
				Assert.AreEqual( crc, warm.Read( native ).Large.Value.CRC );
			}

			using var beforeRemoval = cache.ListFiles( source, mounted );
			assets.DeleteFile( small );
			Assert.IsNull( beforeRemoval.Read( small ).Name );
			assets.WriteAllText( small, "small" );

			var nativePath = assets.GetFullPath( native );
			var nativeStamp = File.GetLastWriteTimeUtc( nativePath );
			assets.WriteAllText( native, "new" );
			File.SetLastWriteTimeUtc( nativePath, nativeStamp );
			cache.Invalidate( "/MODELS" );
			ulong ListedCrc( string name )
			{
				using var current = cache.ListFiles( source, mounted );
				return current.Read( name ).Large.Value.CRC;
			}
			Assert.AreEqual( assets.GetCrc( native ), ListedCrc( native ) );

			mounted.Mount( extra );
			using var shadowed = cache.ListFiles( source, mounted );
			Assert.AreEqual( extra.GetCrc( native ), shadowed.Read( native ).Large.Value.CRC );
			CollectionAssert.AreEqual( bytes, shadowed.Read( small ).Contents );

			code.WriteAllText( "added.txt", "new" );
			assets.DeleteFile( small );
			extra.DeleteFile( small );
			var path = assets.GetFullPath( "dup.txt" );
			var stamp = File.GetLastWriteTimeUtc( path );
			assets.WriteAllText( "dup.txt", "ASSETS" );
			File.SetLastWriteTimeUtc( path, stamp );
			cache.Invalidate( "/dup.txt" );
			using var after = cache.ListFiles( source, mounted );
			CollectionAssert.AreEqual( source.FindFiles( "/", "*", true ), after.Names );
			Assert.IsTrue( after.Names.Contains( "added.txt" ) );
			Assert.IsFalse( after.Names.Contains( small ) );
			CollectionAssert.AreEqual( assets.ReadAllBytesArray( "dup.txt" ), after.Read( "dup.txt" ).Contents );

			assets.WriteAllBytes( small, new byte[65536] );
			extra.WriteAllText( small, "winner" );
			Assert.AreEqual( extra.GetCrc( small ), ListedCrc( small ) );
			extra.DeleteFile( small );
			using var unshadowed = cache.ListFiles( source, mounted );
			Assert.AreEqual( 65536L, unshadowed.Read( small ).Large.Value.Size );
		}
		finally
		{
			mounted.Dispose();
			source.Dispose();
			package.Dispose();
			code.Dispose();
			assets.Dispose();
			project.Dispose();
			extra.Dispose();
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
