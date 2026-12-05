using Editor;
using System;
using System.IO;

namespace Tools;

[TestClass, DoNotParallelize]
public class EditorUtilityMoveTests
{
	string directory;
	float suppression;

	[TestInitialize]
	public void Initialize()
	{
		directory = Path.Combine( Path.GetTempPath(), $"sbox-Asset-Move-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( directory );
		suppression = FileWatch.SuppressWatchers;
	}

	[TestCleanup]
	public void Cleanup()
	{
		FileWatch.SuppressWatchers = suppression;
		Directory.Delete( directory, true );
	}

	[TestMethod]
	public void MoveAssetPreservesMixedCaseDirectoryAndFilename()
	{
		var sourceDir = Path.Combine( directory, "Assets", "DirA" );
		var targetDir = Path.Combine( directory, "Assets", "DirB" );
		Directory.CreateDirectory( sourceDir );
		Directory.CreateDirectory( targetDir );

		var source = Path.Combine( sourceDir, "Original.vmat" );
		var target = Path.Combine( targetDir, "Renamed.vmat" );
		File.WriteAllText( source, "source" );
		File.WriteAllBytes( source + "_d", [0, 127, 255] );
		File.WriteAllText( source + ".meta", "metadata" );
		File.WriteAllText( source + "_c", "compiled" );

		Assert.IsTrue( EditorUtility.MoveAsset( new MoveAssetStub( source ), target ) );

		Assert.AreEqual( "source", File.ReadAllText( target ) );
		CollectionAssert.AreEqual( new byte[] { 0, 127, 255 }, File.ReadAllBytes( target + "_d" ) );
		Assert.AreEqual( "metadata", File.ReadAllText( target + ".meta" ) );
		Assert.AreEqual( "compiled", File.ReadAllText( target + "_c" ) );
		Assert.IsFalse( File.Exists( source ) );
		Assert.IsFalse( File.Exists( source + "_c" ) );
	}

	[TestMethod]
	public void MoveAssetToDirectoryPreservesRootAndMixedCase()
	{
		var sourceDir = Path.Combine( directory, "Assets", "SourceDir" );
		var targetDir = Path.Combine( directory, "Assets", "TargetDir" );
		Directory.CreateDirectory( sourceDir );
		Directory.CreateDirectory( targetDir );

		var source = Path.Combine( sourceDir, "MyMaterial.vmat" );
		var expectedTarget = Path.Combine( targetDir, "MyMaterial.vmat" );
		File.WriteAllText( source, "source" );
		File.WriteAllText( source + ".meta", "metadata" );

		EditorUtility.MoveAssetToDirectory( new MoveAssetStub( source ), sourceDir + Path.DirectorySeparatorChar );
		Assert.IsTrue( File.Exists( source ) );

		EditorUtility.MoveAssetToDirectory( new MoveAssetStub( source ), targetDir );

		Assert.AreEqual( "source", File.ReadAllText( expectedTarget ) );
		Assert.AreEqual( "metadata", File.ReadAllText( expectedTarget + ".meta" ) );
		Assert.IsFalse( File.Exists( source ) );
	}

	[TestMethod]
	public void RenameAssetPreservesMixedCaseDirectoryAndCasing()
	{
		var dir = Path.Combine( directory, "Assets", "MyMaterials" );
		Directory.CreateDirectory( dir );

		var source = Path.Combine( dir, "foo.vmat" );
		var renamed = Path.Combine( dir, "Foo.vmat" );
		File.WriteAllText( source, "source" );

		Assert.IsTrue( EditorUtility.RenameAsset( new MoveAssetStub( source ), "Foo.vmat" ) );

		Assert.IsTrue( File.Exists( renamed ) );
		var actualName = Path.GetFileName( Directory.GetFiles( dir, "*.vmat" )[0] );
		Assert.AreEqual( "Foo.vmat", actualName );
	}

	[TestMethod]
	public void MoveFailureDoesNotLeaveFileWatchersSuppressed()
	{
		var source = Path.Combine( directory, "original.vmat" );
		var target = Path.Combine( directory, "missing", "moved.vmat" );
		File.WriteAllText( source, "source" );

		Assert.ThrowsException<DirectoryNotFoundException>( () => EditorUtility.MoveAsset( new MoveAssetStub( source ), target ) );

		Assert.IsTrue( FileWatch.SuppressWatchers <= RealTime.Now );
	}

	sealed class MoveAssetStub : MountAsset
	{
		public MoveAssetStub( string path ) : base( 0, null, null )
		{
			AbsolutePath = path;
		}
	}
}
