using Editor;
using System;
using System.IO;

namespace Tools;

[TestClass, DoNotParallelize]
public class EditorUtilityCopyTests
{
	string directory;
	float suppression;

	[TestInitialize]
	public void Initialize()
	{
		directory = Path.Combine( Path.GetTempPath(), $"sbox-asset-copy-{Guid.NewGuid():N}" );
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
	[DataRow( "scene", false, false )]
	[DataRow( "scene", true, false )]
	[DataRow( "vmat", false, false )]
	[DataRow( "vmat", true, false )]
	[DataRow( "scene", false, true )]
	[DataRow( "scene", true, true )]
	[DataRow( "vmat", false, true )]
	[DataRow( "vmat", true, true )]
	public void SourceCopiesOnlyOmitCompiledOutputWhenRebuilding( string extension, bool overwrite, bool rebuildFromSource )
	{
		var source = Path.Combine( directory, $"original.{extension}" );
		var target = Path.Combine( directory, $"copy.{extension}" );
		File.WriteAllText( source, "source" );
		File.WriteAllBytes( source + "_d", [0, 127, 255] );
		File.WriteAllText( source + ".meta", "metadata" );
		File.WriteAllText( source + "_c", "original compiled output" );
		if ( overwrite )
		{
			File.WriteAllText( target, "previous source" );
			File.WriteAllText( target + "_d", "previous binary" );
			File.WriteAllText( target + ".meta", "previous metadata" );
			File.WriteAllText( target + "_c", "stale compiled output" );
		}

		var asset = new CopyAsset( source, true );
		Assert.IsTrue( rebuildFromSource
			? EditorUtility.CopyAsset( asset, target, overwrite, rebuildFromSource: true )
			: EditorUtility.CopyAsset( asset, target, overwrite ) );

		Assert.AreEqual( "source", File.ReadAllText( target ) );
		CollectionAssert.AreEqual( new byte[] { 0, 127, 255 }, File.ReadAllBytes( target + "_d" ) );
		Assert.AreEqual( "metadata", File.ReadAllText( target + ".meta" ) );
		if ( rebuildFromSource )
			Assert.IsFalse( File.Exists( target + "_c" ) );
		else
			Assert.AreEqual( "original compiled output", File.ReadAllText( target + "_c" ) );
		Assert.AreEqual( "original compiled output", File.ReadAllText( source + "_c" ) );
	}

	[TestMethod]
	[DataRow( "scene", false, false )]
	[DataRow( "scene", true, false )]
	[DataRow( "vmat", false, false )]
	[DataRow( "vmat", true, false )]
	[DataRow( "scene", false, true )]
	[DataRow( "scene", true, true )]
	[DataRow( "vmat", false, true )]
	[DataRow( "vmat", true, true )]
	public void CompiledOnlyCopiesRetainCompiledOutput( string extension, bool overwrite, bool rebuildFromSource )
	{
		var source = Path.Combine( directory, $"original.{extension}_c" );
		var target = Path.Combine( directory, $"copy.{extension}_c" );
		File.WriteAllBytes( source, [0, 127, 255] );
		if ( overwrite ) File.WriteAllText( target, "previous compiled output" );

		Assert.IsTrue( EditorUtility.CopyAsset( new CopyAsset( source, false ), target, overwrite, rebuildFromSource ) );

		CollectionAssert.AreEqual( File.ReadAllBytes( source ), File.ReadAllBytes( target ) );
		Assert.IsFalse( File.Exists( target[..^2] ) );
	}

	[TestMethod]
	[DataRow( "", false )]
	[DataRow( "_c", false )]
	[DataRow( "_d", false )]
	[DataRow( ".meta", false )]
	[DataRow( "", true )]
	[DataRow( "_c", true )]
	[DataRow( "_d", true )]
	[DataRow( ".meta", true )]
	public void RelatedFileCollisionDoesNotCreatePartialCopy( string suffix, bool rebuildFromSource )
	{
		var source = Path.Combine( directory, "original.scene" );
		var target = Path.Combine( directory, "copy.scene" );
		File.WriteAllText( source, "source" );
		File.WriteAllText( source + "_d", "binary" );
		File.WriteAllText( source + ".meta", "metadata" );
		File.WriteAllText( target + suffix, "existing data" );

		Assert.IsFalse( EditorUtility.CopyAsset( new CopyAsset( source, true ), target, overwrite: false, rebuildFromSource ) );

		Assert.AreEqual( "existing data", File.ReadAllText( target + suffix ) );
		CollectionAssert.AreEquivalent( new[] { target + suffix }, Directory.GetFiles( directory, "copy.*" ) );
	}

	/// <summary>A resource's data goes with it. What's baked for a scene stays, as scenes refer to it by its path.</summary>
	[TestMethod]
	[DataRow( "copy", false )]
	[DataRow( "copy", true )]
	[DataRow( "move", false )]
	[DataRow( "move", true )]
	[DataRow( "copy to folder", false )]
	[DataRow( "copy to folder", true )]
	[DataRow( "copy", true, "terrain" )]
	[DataRow( "move", true, "terrain" )]
	[DataRow( "copy to folder", true, "terrain" )]
	public void SourceDataGoesWithItsResource( string action, bool overwrite, string extension = "scene" )
	{
		string Data( string scene, string file ) => Path.Combine( $"{Path.ChangeExtension( scene, null )}_{extension}_data", file );
		void Create( string scene, string file, string text )
		{
			Directory.CreateDirectory( Path.GetDirectoryName( Data( scene, file ) ) );
			File.WriteAllText( Data( scene, file ), text );
		}

		var to = Directory.CreateDirectory( Path.Combine( directory, "to" ) ).FullName;
		var source = Path.Combine( directory, $"original.{extension}" );
		var target = Path.Combine( to, $"original.{extension}" );
		File.WriteAllText( source, "source" );
		Create( source, "source/terrain/ground.bin", "maps" );
		Create( source, "source/meshes.bin", "meshes" );
		Create( source, "envmap/baked.vtex_c", "baked" );
		if ( overwrite )
		{
			File.WriteAllText( target, "previous source" );
			Create( target, "source/meshes.bin", "previous meshes" );
			Create( target, "source/terrain/other.bin", "previous maps" );
		}

		var asset = new CopyAsset( source, true );
		if ( action == "copy" ) Assert.IsTrue( EditorUtility.CopyAsset( asset, target, overwrite ) );
		else if ( action == "move" ) Assert.IsTrue( EditorUtility.MoveAsset( asset, target, overwrite ) );
		else EditorUtility.CopyAssetToDirectory( asset, to );

		Assert.AreEqual( "source", File.ReadAllText( target ) );
		Assert.AreEqual( "maps", File.ReadAllText( Data( target, "source/terrain/ground.bin" ) ) );
		Assert.AreEqual( "meshes", File.ReadAllText( Data( target, "source/meshes.bin" ) ) );
		Assert.AreEqual( 3, Directory.GetFiles( to, "*", SearchOption.AllDirectories ).Length );
		Assert.IsTrue( File.Exists( Data( source, "envmap/baked.vtex_c" ) ) );
		Assert.AreEqual( action != "move", Directory.Exists( Data( source, "source" ) ) );
	}

	/// <summary>A save that was cut short leaves what it replaced, and the resource may still refer to that. It goes too, over another's data.</summary>
	[TestMethod]
	[DataRow( "copy", false )]
	[DataRow( "copy", true )]
	[DataRow( "move", false )]
	[DataRow( "move", true )]
	public void UnfinishedSavesGoWithTheirResource( string action, bool bothUnfinished )
	{
		string[] Data( string name ) => [.. new[] { "", ".last" }.Select( x => Path.Combine( Directory.CreateDirectory( Path.Combine( directory, $"{name}_terrain_data", "source" ) ).FullName, "x0_y0.bin" + x ) )];
		var (source, target) = (Path.Combine( directory, "original.terrain" ), Path.Combine( directory, "copy.terrain" ));
		File.WriteAllText( source, "source" );
		File.WriteAllText( target, "previous source" );
		File.WriteAllText( Data( "original" )[0], "newer" );
		File.WriteAllText( Data( "original" )[1], "what it refers to" );
		File.WriteAllText( Data( "copy" )[0], "previous" );
		if ( bothUnfinished ) File.WriteAllText( Data( "copy" )[1], "previous newer" );

		var asset = new CopyAsset( source, true );
		Assert.IsTrue( action == "copy" ? EditorUtility.CopyAsset( asset, target, overwrite: true ) : EditorUtility.MoveAsset( asset, target, overwrite: true ) );
		Assert.AreEqual( "newer", File.ReadAllText( Data( "copy" )[0] ) );
		Assert.AreEqual( "what it refers to", File.ReadAllText( Data( "copy" )[1] ) );
		Assert.AreEqual( 2, Directory.GetFiles( Path.GetDirectoryName( Data( "copy" )[0] ) ).Length );
	}

	[TestMethod]
	[DataRow( "copy" )]
	[DataRow( "move" )]
	public void SourceDataIsNotReplacedUnasked( string action )
	{
		var source = Path.Combine( directory, "original.scene" );
		var target = Path.Combine( directory, "copy.scene" );
		File.WriteAllText( source, "source" );
		var existing = Path.Combine( Directory.CreateDirectory( Path.Combine( directory, "copy_scene_data", "source" ) ).FullName, "meshes.bin" );
		File.WriteAllText( existing, "existing data" );

		var asset = new CopyAsset( source, true );
		Assert.IsFalse( action == "copy" ? EditorUtility.CopyAsset( asset, target ) : EditorUtility.MoveAsset( asset, target ) );
		Assert.AreEqual( "existing data", File.ReadAllText( existing ) );
		Assert.IsTrue( File.Exists( source ) );
		Assert.IsFalse( File.Exists( target ) );
	}

	/// <summary>Only game resources have data. A folder with a name like one of theirs is somebody's own.</summary>
	[TestMethod]
	[DataRow( "copy" )]
	[DataRow( "move" )]
	[DataRow( "copy to folder" )]
	public void OtherFoldersAreLeftAlone( string action )
	{
		static string Settings( string folder )
		{
			var path = Path.Combine( Directory.CreateDirectory( Path.Combine( folder, "icon_png_data", "source" ) ).FullName, "settings.bin" );
			File.WriteAllText( path, folder );
			return path;
		}

		var to = Directory.CreateDirectory( Path.Combine( directory, "to" ) ).FullName;
		var source = Path.Combine( directory, "icon.png" );
		var target = Path.Combine( to, "icon.png" );
		File.WriteAllText( source, "source" );
		string[] settings = [Settings( directory ), Settings( to )];

		var asset = new CopyAsset( source, true );
		if ( action == "copy" ) Assert.IsTrue( EditorUtility.CopyAsset( asset, target ) );
		else if ( action == "move" ) Assert.IsTrue( EditorUtility.MoveAsset( asset, target ) );
		else EditorUtility.CopyAssetToDirectory( asset, to );

		Assert.AreEqual( "source", File.ReadAllText( target ) );
		Assert.AreEqual( directory, File.ReadAllText( settings[0] ) );
		Assert.AreEqual( to, File.ReadAllText( settings[1] ) );
	}

	/// <summary>A resource and its data move together or not at all, and file watching goes on.</summary>
	[TestMethod]
	[DataRow( "original.scene" )]
	[DataRow( "original.scene.meta" )]
	[DataRow( "original_scene_data/source/meshes.bin" )]
	public void FailedMoveChangesNothing( string locked )
	{
		if ( !OperatingSystem.IsWindows() ) Assert.Inconclusive( "Open files can be replaced" );

		string[] files = ["original.scene", "original.scene.meta", "original_scene_data/source/a.bin", "original_scene_data/source/meshes.bin", "original_scene_data/source/terrain/ground.bin"];
		foreach ( var file in files )
		{
			Directory.CreateDirectory( Path.GetDirectoryName( Path.Combine( directory, file ) ) );
			File.WriteAllText( Path.Combine( directory, file ), file );
		}

		var asset = new CopyAsset( Path.Combine( directory, "original.scene" ), true );
		using ( new FileStream( Path.Combine( directory, locked ), FileMode.Open, FileAccess.Read, FileShare.Read ) )
			Assert.ThrowsException<IOException>( () => EditorUtility.MoveAsset( asset, Path.Combine( directory, "moved.scene" ) ) );

		CollectionAssert.AreEquivalent( files, Directory.GetFiles( directory, "*", SearchOption.AllDirectories ).Select( x => Path.GetRelativePath( directory, x ).Replace( '\\', '/' ) ).ToArray() );
		Assert.IsFalse( Directory.Exists( Path.Combine( directory, "moved_scene_data" ) ) );
		Assert.IsTrue( FileWatch.SuppressWatchers <= RealTime.Now );
	}

	/// <summary>What's being copied over is only gone once there's all of what replaces it.</summary>
	[TestMethod]
	public void FailedCopyKeepsWhatWasThere()
	{
		var to = Directory.CreateDirectory( Path.Combine( directory, "to" ) ).FullName;
		foreach ( var folder in new[] { directory, to } )
		{
			File.WriteAllText( Path.Combine( folder, "original.scene" ), folder );
			var data = Directory.CreateDirectory( Path.Combine( folder, "original_scene_data", "source" ) ).FullName;
			File.WriteAllText( Path.Combine( data, "data.bin" ), folder );
			File.WriteAllText( Path.Combine( data, "meshes.bin" ), folder );
		}

		using ( new FileStream( Path.Combine( directory, "original_scene_data", "source", "meshes.bin" ), FileMode.Open, FileAccess.Read, FileShare.None ) )
			Assert.ThrowsException<IOException>( () => EditorUtility.CopyAssetToDirectory( new CopyAsset( Path.Combine( directory, "original.scene" ), true ), to ) );

		var files = Directory.GetFiles( to, "*", SearchOption.AllDirectories );
		Assert.AreEqual( 3, files.Length );
		foreach ( var file in files ) Assert.AreEqual( to, File.ReadAllText( file ) );
	}

	/// <summary>Whatever stops an asset from going over another, both are as they were.</summary>
	[TestMethod]
	[DataRow( "copy", "original_scene_data/source/z.bin" )]
	[DataRow( "copy", "original.scene" )]
	[DataRow( "copy", "original.scene_c" )]
	[DataRow( "move", "original_scene_data/source/z.bin" )]
	[DataRow( "move", "original.scene" )]
	[DataRow( "move", "original.scene.meta" )]
	[DataRow( "copy to folder", "original_scene_data/source/z.bin" )]
	[DataRow( "copy to folder", "original.scene" )]
	public void FailedOverwriteChangesNothing( string action, string locked )
	{
		if ( !OperatingSystem.IsWindows() ) Assert.Inconclusive( "Open files can be replaced" );

		string[] files = ["original.scene", "original.scene_c", "original.scene.meta", "original_scene_data/source/data.bin", "original_scene_data/source/z.bin"];
		var to = Path.Combine( directory, "to" );
		foreach ( var folder in new[] { directory, to } )
		{
			foreach ( var file in files )
			{
				Directory.CreateDirectory( Path.GetDirectoryName( Path.Combine( folder, file ) ) );
				File.WriteAllText( Path.Combine( folder, file ), folder );
			}
		}

		var asset = new CopyAsset( Path.Combine( directory, "original.scene" ), true );
		using ( new FileStream( Path.Combine( to, locked ), FileMode.Open, FileAccess.Read, FileShare.Read ) )
			Assert.ThrowsException<IOException>( () => Transfer( asset, action, to ) );

		foreach ( var folder in new[] { directory, to } )
		{
			foreach ( var file in files )
				Assert.AreEqual( folder, File.ReadAllText( Path.Combine( folder, file ) ), file );
		}

		Assert.AreEqual( files.Length * 2, Directory.GetFiles( directory, "*", SearchOption.AllDirectories ).Length );

		Transfer( asset, action, to );
		foreach ( var file in files.Where( x => action != "copy to folder" || !(x.EndsWith( ".meta" ) || x.EndsWith( "_c" )) ) )
			Assert.AreEqual( directory, File.ReadAllText( Path.Combine( to, file ) ), file );
		var left = action switch { "move" => files.Length, "copy" => files.Length * 2, _ => files.Length * 2 - 1 };
		Assert.AreEqual( left, Directory.GetFiles( directory, "*", SearchOption.AllDirectories ).Length );
	}

	static void Transfer( Asset asset, string action, string to )
	{
		var target = Path.Combine( to, Path.GetFileName( asset.AbsolutePath ) );
		if ( action == "copy" ) EditorUtility.CopyAsset( asset, target, overwrite: true );
		else if ( action == "move" ) EditorUtility.MoveAsset( asset, target, overwrite: true );
		else EditorUtility.CopyAssetToDirectory( asset, to );
	}

	/// <summary>A folder where one of its files has to go. The rest of them are still with the resource, for another try.</summary>
	[TestMethod]
	public void MoveThatCantFinishLeavesTheResource()
	{
		var source = Path.Combine( directory, "original.scene" );
		File.WriteAllText( source, "source" );
		foreach ( var file in new[] { "data.bin", "z.bin" } )
		{
			Directory.CreateDirectory( Path.Combine( directory, "original_scene_data/source" ) );
			File.WriteAllText( Path.Combine( directory, "original_scene_data/source", file ), file );
		}

		var blocked = Directory.CreateDirectory( Path.Combine( directory, "moved_scene_data/source/z.bin" ) );
		File.WriteAllText( Path.Combine( blocked.FullName, "in the way" ), "" );
		var asset = new CopyAsset( source, true );
		for ( int i = 0; i < 2; i++ )
		{
			try
			{
				EditorUtility.MoveAsset( asset, Path.Combine( directory, "moved.scene" ), overwrite: true );
				Assert.Fail();
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { }

			Assert.AreEqual( "source", File.ReadAllText( source ) );
			CollectionAssert.AreEquivalent( new[] { "data.bin", "z.bin" }, SourceData.Files( source ).Select( File.ReadAllText ).ToArray() );
		}

		blocked.Delete( true );
		Assert.IsTrue( EditorUtility.MoveAsset( asset, Path.Combine( directory, "moved.scene" ), overwrite: true ) );
		CollectionAssert.AreEquivalent( new[] { "data.bin", "z.bin" }, SourceData.Files( Path.Combine( directory, "moved.scene" ) ).Select( File.ReadAllText ).ToArray() );
		Assert.IsFalse( Directory.Exists( Path.Combine( directory, "original_scene_data" ) ) );
	}

	/// <summary>Not allowed to replace anything, a copy doesn't replace just the data.</summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void CopyToFolderOnlyOverwritesWhenAsked( bool hasScene )
	{
		var to = Directory.CreateDirectory( Path.Combine( directory, "to" ) ).FullName;
		foreach ( var folder in new[] { directory, to } )
		{
			if ( folder == directory || hasScene ) File.WriteAllText( Path.Combine( folder, "original.scene" ), folder );
			File.WriteAllText( Path.Combine( Directory.CreateDirectory( Path.Combine( folder, "original_scene_data", "source" ) ).FullName, "data.bin" ), folder );
		}

		var asset = new CopyAsset( Path.Combine( directory, "original.scene" ), true );
		Assert.ThrowsException<IOException>( () => EditorUtility.CopyAssetToDirectory( asset, to, overwrite: false ) );
		var files = Directory.GetFiles( to, "*", SearchOption.AllDirectories );
		Assert.AreEqual( hasScene ? 2 : 1, files.Length );
		foreach ( var file in files ) Assert.AreEqual( to, File.ReadAllText( file ) );
	}

	/// <summary>
	/// What's compiled says it's from the original, so with it a copy would never be seen to change. Without a source it's all there is.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void CopyToFolderIsCompiledFromItsOwnSource( bool hasSource )
	{
		var to = Directory.CreateDirectory( Path.Combine( directory, "to" ) ).FullName;
		var source = Path.Combine( directory, "original.scene" );
		if ( hasSource ) File.WriteAllText( source, "source" );
		File.WriteAllText( source + "_c", "compiled" );
		File.WriteAllText( Path.Combine( to, "original.scene_c" ), "previous" );

		EditorUtility.CopyAssetToDirectory( new CopyAsset( hasSource ? source : source + "_c", hasSource ), to );
		var copied = Directory.GetFiles( to ).Single();
		Assert.AreEqual( hasSource ? "original.scene" : "original.scene_c", Path.GetFileName( copied ) );
		Assert.AreEqual( hasSource ? "source" : "compiled", File.ReadAllText( copied ) );
	}

	/// <summary>An asset can't go over itself, which mustn't be how it's lost.</summary>
	[TestMethod]
	[DataRow( "copy" )]
	[DataRow( "copy to folder" )]
	public void CopyOverItselfChangesNothing( string action )
	{
		var source = Path.Combine( directory, "original.scene" );
		var data = Path.Combine( Directory.CreateDirectory( Path.Combine( directory, "original_scene_data", "source" ) ).FullName, "data.bin" );
		File.WriteAllText( source, "source" );
		File.WriteAllText( data, "data" );
		Transfer( new CopyAsset( source, true ), action, directory );
		Assert.AreEqual( "source", File.ReadAllText( source ) );
		Assert.AreEqual( "data", File.ReadAllText( data ) );
		Assert.AreEqual( 2, Directory.GetFiles( directory, "*", SearchOption.AllDirectories ).Length );
	}

	/// <summary>Only the capitals changing is the same folder on Windows, and mustn't delete anything.</summary>
	[TestMethod]
	public void SourceDataIsKeptWhenRenamingToOtherCapitals()
	{
		var source = Path.Combine( directory, "original.scene" ).Replace( '\\', '/' );
		File.WriteAllText( source, "source" );
		File.WriteAllText( Path.Combine( Directory.CreateDirectory( Path.Combine( directory, "original_scene_data", "source" ) ).FullName, "meshes.bin" ), "meshes" );
		Assert.IsTrue( EditorUtility.RenameAsset( new CopyAsset( source, true ), "Original.scene" ) );
		Assert.AreEqual( "meshes", File.ReadAllText( Directory.GetFiles( directory, "meshes.bin", SearchOption.AllDirectories ).Single() ) );
	}

	[TestMethod]
	public void CopyFailureDoesNotLeaveFileWatchersSuppressed()
	{
		var source = Path.Combine( directory, "original.scene" );
		var target = Path.Combine( directory, "missing", "copy.scene" );
		File.WriteAllText( source, "source" );

		Assert.ThrowsException<DirectoryNotFoundException>( () => EditorUtility.CopyAsset( new CopyAsset( source, true ), target ) );

		Assert.IsTrue( FileWatch.SuppressWatchers <= RealTime.Now );
	}

	sealed class CopyAsset : MountAsset
	{
		public CopyAsset( string path, bool hasSource ) : base( 0, null, null )
		{
			AbsolutePath = path;
			HasSourceFile = hasSource;
			AssetType = new AssetType { IsGameResource = System.IO.Path.GetExtension( path ) is ".scene" or ".terrain" };
		}

		public override bool HasSourceFile { get; }
		public override string GetSourceFile( bool absolute = false ) => HasSourceFile ? AbsolutePath : null;
		public override string GetCompiledFile( bool absolute = false ) => HasSourceFile ? AbsolutePath + "_c" : AbsolutePath;
	}
}
