using Editor;
using System;
using System.Collections.Generic;
using System.IO;

namespace ResourceTests;

/// <summary>
/// The binary data of resources, in a folder beside them.
/// </summary>
[TestClass]
public class SourceDataTests
{
	const string GroundA = "11111111-1111-4111-8111-111111111111", GroundB = "22222222-2222-4222-8222-222222222222", GroundInPrefab = "33333333-3333-4333-8333-333333333333";

	string folder, scene;

	[TestInitialize]
	public void Initialize()
	{
		folder = Directory.CreateTempSubdirectory( "sourcedata" ).FullName.Replace( '\\', '/' );
		scene = $"{folder}/hills.scene";
	}

	[TestCleanup]
	public void Cleanup() => Directory.Delete( folder, true );

	// Not what a blob's id is made from, but nothing here checks that
	static (Guid Id, byte[] Data) Blob( byte value ) => (new Guid( value, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 ), [1, 0, 0, 0, value, value]);
	static byte[] Table( params byte[] values ) => BlobDataSerializer.Pack( values.Select( Blob ) );
	static string Reference( byte value ) => $$"""{ "$blob": "{{Blob( value ).Id}}" }""";

	static string Terrain( string id, byte maps ) =>
		$$"""{ "__type": "Sandbox.Terrain", "__guid": "{{id}}", "Storage": { "$compiler": "embed", "data": { "Maps": {{Reference( maps )}} } } }""";

	static string Scene( params string[] components ) =>
		$$"""{ "GameObjects": [{ "__guid": "{{Guid.Empty}}", "Components": [{{string.Join( ", ", components )}}] }] }""";

	string[] Files( string path = null )
	{
		path ??= scene;
		return SourceData.Files( path ).Select( x => x.Replace( $"{SourceData.FolderOf( path )}/", "" ) ).ToArray();
	}

	byte[] Read() => SourceData.Read( scene, File.ReadAllText( scene ) );

	static string Maps( string id ) => $"terrain/{Guid.Parse( id ).ToShortHash()}.bin";

	[TestMethod]
	[DataRow( "maps/hills.scene", "maps/hills_scene_data/source" )]
	[DataRow( "maps\\my.hills.prefab", "maps/my.hills_prefab_data/source" )]
	[DataRow( "maps/hills.terrain", "maps/hills_terrain_data/source" )]
	[DataRow( "my_maps/big_hills.my_type", "my_maps/big_hills_my.type_data/source" )]
	[DataRow( "my_maps/big_hills_my.type", "my_maps/big_hills_my_type_data/source" )]
	public void EveryResourceHasAFolder( string path, string expected ) => Assert.AreEqual( expected, SourceData.FolderOf( path ) );

	[TestMethod]
	[DataRow( "maps/hills_scene_data/source/terrain/ground.bin", "scene" )]
	[DataRow( "maps\\big_hills_terrain_data\\source\\terrain.bin", "terrain" )]
	[DataRow( "a_scene_data/source/b_terrain_data/source/terrain.bin", "terrain" )]
	[DataRow( "maps/hills_my.type_data/source/data.bin", "my_type" )]
	[DataRow( "maps/hills_scene_data/compiled/1.vmdl_c", null )]
	[DataRow( "maps/my_maps/data/source/a.bin", null )]
	[DataRow( "maps_a/hills_data/source/a.bin", null )]
	[DataRow( "maps_a/data/source/a.bin", null )]
	[DataRow( "maps_a/b/_data/source/a.bin", null )]
	[DataRow( "_data/source/a.bin", null )]
	public void FilesTellWhatTheyreFor( string file, string expected ) => Assert.AreEqual( expected, SourceData.ExtensionFor( file ) );

	/// <summary>A terrain with a file of its own saves as one in a scene does, and so does any other resource.</summary>
	[TestMethod]
	[DataRow( "hills.terrain", "Maps", "terrain.bin" )]
	[DataRow( "hills.terrain", "Maps\": { \"x-1_y0", "x-1_y0.bin" )]
	[DataRow( "hills.custom", "Blob", "data.bin" )]
	public void OtherResourcesHaveAFolderToo( string name, string property, string expected )
	{
		string Resource( byte value ) => $$"""{ "{{property}}": {{Reference( value )}} }{{(property.Contains( '{' ) ? " }" : "")}}""";

		var path = $"{folder}/{name}";
		File.WriteAllText( path, Resource( 1 ) );
		File.WriteAllBytes( path + "_d", Table( 1 ) );
		CollectionAssert.AreEqual( Table( 1 ), SourceData.Read( path, Resource( 1 ) ) );

		SourceData.Write( path, Resource( 1 ), null );
		CollectionAssert.AreEqual( new[] { expected }, Files( path ) );
		CollectionAssert.AreEqual( Table( 1 ), SourceData.Read( path, Resource( 1 ) ) );

		SourceData.Write( path, Resource( 2 ), Table( 2 ) );
		CollectionAssert.AreEqual( new[] { expected }, Files( path ) );
		CollectionAssert.AreEqual( Table( 2 ), SourceData.Read( path, Resource( 2 ) ) );
	}

	/// <summary>Most resources don't have any data, and get nothing but their own file.</summary>
	[TestMethod]
	public void ResourcesWithoutDataHaveNoFolder()
	{
		SourceData.Write( $"{folder}/hills.sound", "{}", null );
		Assert.AreEqual( 1, Directory.GetFileSystemEntries( folder ).Length );
	}

	/// <summary>Each terrain has a file, so changing one leaves the rest alone. What's no longer used goes.</summary>
	[TestMethod]
	public void OnlyWhatChangedIsWritten()
	{
		SourceData.Write( scene, Scene( Terrain( GroundA, 1 ), Terrain( GroundB, 2 ) ), Table( 1, 2 ) );
		CollectionAssert.AreEquivalent( new[] { Maps( GroundA ), Maps( GroundB ) }, Files() );
		CollectionAssert.AreEqual( Table( 1, 2 ), Read() );

		var old = new DateTime( 2020, 1, 1, 0, 0, 0, DateTimeKind.Utc );
		foreach ( var file in SourceData.Files( scene ) ) File.SetLastWriteTimeUtc( file, old );
		SourceData.Write( scene, Scene( Terrain( GroundA, 1 ), Terrain( GroundB, 3 ) ), Table( 1, 3 ) );
		Assert.AreEqual( old, File.GetLastWriteTimeUtc( $"{SourceData.FolderOf( scene )}/{Maps( GroundA )}" ) );
		CollectionAssert.AreEqual( Table( 3 ), File.ReadAllBytes( $"{SourceData.FolderOf( scene )}/{Maps( GroundB )}" ) );
		CollectionAssert.AreEqual( Table( 1, 3 ), Read() );

		SourceData.Write( scene, Scene( Terrain( GroundB, 3 ) ), Table( 3 ) );
		CollectionAssert.AreEqual( new[] { Maps( GroundB ) }, Files() );

		// Nothing baked either, so there's no folder
		SourceData.Write( scene, Scene(), null );
		CollectionAssert.AreEqual( new[] { scene }, Directory.GetFileSystemEntries( folder ).Select( x => x.Replace( '\\', '/' ) ).ToArray() );
	}

	static string Regions( string id, params byte[] regions ) => $$"""
		{ "__type": "Sandbox.Terrain", "__guid": "{{id}}", "Storage": { "$compiler": "embed", "data": { "Maps": { {{string.Join( ", ", regions.Select( x => $"\"x{x}_y-1\": {Reference( x )}" ) )}} } } } }
		""";

	static string Named( string name, params string[] components ) =>
		$$"""{ "__guid": "{{Guid.NewGuid()}}", "Name": "{{name}}", "Components": [{{string.Join( ", ", components )}}] }""";

	/// <summary>
	/// A terrain's regions are named for where they are, in a folder named for the terrain's object. If two objects have the same name the
	/// first in the scene has it for its own.
	/// </summary>
	[TestMethod]
	public void RegionsHaveTheirOwnFiles()
	{
		static string Scene( params string[] objects ) => $$"""{ "GameObjects": [{{string.Join( ", ", objects )}}] }""";

		var other = Guid.Parse( GroundB ).ToShortHash();
		SourceData.Write( scene, Scene( Named( "North Hills", Regions( GroundA, 1, 2 ) ), Named( "north  hills", Regions( GroundB, 3 ) ) ), Table( 1, 2, 3 ) );
		CollectionAssert.AreEquivalent( new[] { "terrain/north-hills/x1_y-1.bin", "terrain/north-hills/x2_y-1.bin", $"terrain/north-hills-{other}/x3_y-1.bin" }, Files() );
		CollectionAssert.AreEqual( Table( 1, 2, 3 ), Read() );

		// Only what's changed is written, and the folder of one that's gone goes too
		var old = new DateTime( 2020, 1, 1, 0, 0, 0, DateTimeKind.Utc );
		var kept = $"{SourceData.FolderOf( scene )}/terrain/north-hills/x1_y-1.bin";
		File.SetLastWriteTimeUtc( kept, old );
		SourceData.Write( scene, Scene( Named( "North Hills", Regions( GroundA, 1, 4 ) ) ), Table( 1, 4 ) );
		Assert.AreEqual( old, File.GetLastWriteTimeUtc( kept ) );
		CollectionAssert.AreEquivalent( new[] { "terrain/north-hills/x1_y-1.bin", "terrain/north-hills/x4_y-1.bin" }, Files() );
		Assert.AreEqual( 1, Directory.GetDirectories( $"{SourceData.FolderOf( scene )}/terrain" ).Length );

		SourceData.Write( scene, Scene(), null );
		Assert.AreEqual( 1, Directory.GetFileSystemEntries( folder ).Length );
	}

	/// <summary>Whatever an object's called, its files have names that work on any system, and stay in the folder.</summary>
	[TestMethod]
	[DataRow( "../../Up", "up" )]
	[DataRow( "Terrain (1)", "terrain-1" )]
	[DataRow( "con", null )]
	[DataRow( "LPT1", null )]
	[DataRow( "山", null )]
	[DataRow( "", null )]
	[DataRow( "a very long name for a terrain that has too many words", "a-very-long-name-for-a-terrain-that-has" )]
	public void NamesAreSafe( string name, string expected )
	{
		expected ??= Guid.Parse( GroundA ).ToShortHash();
		SourceData.Write( scene, $$"""{ "GameObjects": [{{Named( name, Regions( GroundA, 1 ) )}}] }""", Table( 1 ) );
		CollectionAssert.AreEqual( new[] { $"terrain/{expected}/x1_y-1.bin" }, Files() );
	}

	/// <summary>A terrain in a prefab instance is named for the one in the scene, or two instances' would be the same file.</summary>
	[TestMethod]
	public void InstancesHaveTheirOwnFiles()
	{
		static string Instance( string id, byte maps ) => $$"""
			{ "__guid": "{{Guid.NewGuid()}}", "__Prefab": "hill.prefab",
			  "__PrefabInstancePatch": { "PropertyOverrides": [{ "Target": { "Type": "Component", "IdValue": "{{GroundInPrefab}}" }, "Property": "Storage", "Value": { "data": { "Maps": {{Reference( maps )}} } } }] },
			  "__PrefabIdToInstanceId": { "{{GroundInPrefab}}": "{{id}}" } }
			""";

		SourceData.Write( scene, $$"""{ "GameObjects": [{{Instance( GroundA, 1 )}}, {{Instance( GroundB, 2 )}}] }""", Table( 1, 2 ) );
		CollectionAssert.AreEquivalent( new[] { Maps( GroundA ), Maps( GroundB ) }, Files() );
	}

	/// <summary>Scenes from before there was a folder. Baked for them, they still are once their data has moved.</summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void MovesFromTheOldFile( bool opened )
	{
		File.WriteAllText( scene, Scene( Terrain( GroundA, 1 ), Terrain( GroundB, 2 ) ) );
		File.WriteAllBytes( scene + "_d", Table( 1, 2 ) );
		CollectionAssert.AreEqual( Table( 1, 2 ), Read() );
		var hash = SceneResourceCompiler.GetSourceHash( scene );

		// Without its data when it hasn't been opened, like for a change to its settings
		SourceData.Write( scene, File.ReadAllText( scene ), opened ? Table( 1, 2 ) : null );
		CollectionAssert.AreEquivalent( new[] { Maps( GroundA ), Maps( GroundB ) }, Files() );
		CollectionAssert.AreEqual( hash, SceneResourceCompiler.GetSourceHash( scene ) );

		SourceData.Write( scene, Scene( Terrain( GroundA, 1 ), Terrain( GroundB, 3 ) ), Table( 1, 3 ) );
		CollectionAssert.AreNotEqual( hash, SceneResourceCompiler.GetSourceHash( scene ) );
	}

	/// <summary>
	/// Old ids can't tell that what was moved is damaged. If the old file's been put back beside the folder, that's used and moved again. What's in
	/// the folder is kept while the resource refers to it, as nothing says which is right.
	/// </summary>
	[TestMethod]
	public void AnOldFileThatsPutBackIsUsed()
	{
		File.WriteAllText( scene, Scene( Terrain( GroundA, 1 ), Terrain( GroundB, 2 ) ) );
		File.WriteAllBytes( scene + "_d", BlobDataSerializer.Pack( [(Blob( 1 ).Id, [1, 0, 0, 0, 9, 9]), Blob( 2 )] ) );
		SourceData.Write( scene, File.ReadAllText( scene ), null );
		CollectionAssert.AreEquivalent( new[] { Maps( GroundA ), Maps( GroundB ) }, Files() );
		CollectionAssert.AreNotEqual( Table( 1, 2 ), Read() );

		File.WriteAllBytes( scene + "_d", Table( 1, 2 ) );
		CollectionAssert.AreEqual( Table( 1, 2 ), Read() );
		var mounted = new MemoryFileSystem();
		mounted.CreateDirectory( Path.GetDirectoryName( SourceData.FolderOf( "hills.scene" ) + "/terrain/" ) );
		foreach ( var (from, to) in SourceData.Files( scene, "hills.scene" ) ) mounted.WriteAllBytes( to, File.ReadAllBytes( from ) );
		CollectionAssert.AreEqual( Blob( 1 ).Data, SourceData.Read( mounted, "hills.scene" )[Blob( 1 ).Id] );

		for ( int saves = 0; saves < 2; saves++ )
		{
			SourceData.Write( scene, File.ReadAllText( scene ), null );
			CollectionAssert.AreEquivalent( new[] { Maps( GroundA ), Maps( GroundA ) + ".last", Maps( GroundB ) }, Files() );
			CollectionAssert.AreEqual( Table( 1, 2 ), Read() );
		}

		SourceData.Write( scene, Scene( Terrain( GroundA, 3 ), Terrain( GroundB, 2 ) ), Table( 2, 3 ) );
		CollectionAssert.AreEquivalent( new[] { Maps( GroundA ), Maps( GroundB ) }, Files() );
	}

	/// <summary>The one that's put back can be what's damaged. Then what was right is still there once it's saved.</summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void ADamagedFileThatsPutBackLosesNothing( bool opened )
	{
		var json = Scene( Terrain( GroundA, 1 ), Terrain( GroundB, 2 ) );
		SourceData.Write( scene, json, Table( 1, 2 ) );
		var damaged = BlobDataSerializer.Pack( [(Blob( 1 ).Id, [1, 0, 0, 0, 9, 9]), Blob( 2 )] );
		File.WriteAllBytes( scene + "_d", damaged );

		SourceData.Write( scene, json, opened ? damaged : null );
		CollectionAssert.AreEquivalent( new[] { Maps( GroundA ), Maps( GroundA ) + ".last", Maps( GroundB ) }, Files() );
		CollectionAssert.AreEqual( damaged, Read() );

		// Another file can change in the meantime
		SourceData.Write( scene, Scene( Terrain( GroundA, 1 ), Terrain( GroundB, 3 ) ), BlobDataSerializer.Pack( [(Blob( 1 ).Id, [1, 0, 0, 0, 9, 9]), Blob( 3 )] ) );
		CollectionAssert.AreEquivalent( new[] { Maps( GroundA ), Maps( GroundA ) + ".last", Maps( GroundB ) }, Files() );
		File.Delete( $"{SourceData.FolderOf( scene )}/{Maps( GroundA )}" );
		CollectionAssert.AreEqual( Table( 1, 3 ), Read() );

		// It can also be put back while the scene's open, which saves what it has
		File.WriteAllBytes( scene + "_d", damaged );
		SourceData.Write( scene, json, Table( 1, 2 ) );
		CollectionAssert.AreEquivalent( new[] { scene + "_d", Maps( GroundA ), Maps( GroundB ) }, Files() );
	}

	/// <summary>The same when something else is missing, and there's a backup from an earlier save like that already.</summary>
	[TestMethod]
	public void ADamagedFileLosesNothingWhenDataIsMissing()
	{
		SourceData.Write( scene, Scene( Terrain( GroundA, 1 ), Terrain( GroundB, 2 ) ), Table( 1, 2 ) );
		var json = Scene( Terrain( GroundA, 3 ), Terrain( GroundB, 9 ) );
		SourceData.Write( scene, json, Table( 3 ) );
		CollectionAssert.Contains( Files(), Maps( GroundA ) + ".last" );

		File.WriteAllBytes( scene + "_d", BlobDataSerializer.Pack( [(Blob( 3 ).Id, [1, 0, 0, 0, 9, 9])] ) );
		SourceData.Write( scene, json, null );
		foreach ( byte blob in new byte[] { 1, 2, 3 } )
			Assert.IsTrue( SourceData.Files( scene ).Any( x => BlobDataSerializer.ParseFile( File.ReadAllBytes( x ) ).TryGetValue( Blob( blob ).Id, out var data ) && data.AsSpan().SequenceEqual( Blob( blob ).Data ) ), $"{blob}" );
	}

	/// <summary>Something's missing, so anything might be what has it.</summary>
	[TestMethod]
	public void NothingIsRemovedWhenDataIsMissing()
	{
		SourceData.Write( scene, Scene( Terrain( GroundA, 1 ), Terrain( GroundB, 2 ) ), Table( 1, 2 ) );
		SourceData.Write( scene, Scene( Terrain( GroundA, 9 ) ), null );
		CollectionAssert.AreEquivalent( new[] { Blob( 1 ).Id, Blob( 2 ).Id }, SourceData.Read( scene ).Keys );
	}

	/// <summary>A save changes everything or nothing: the JSON names its data by ids, which only what was saved with it has.</summary>
	[TestMethod]
	[DataRow( "hills.scene" )]
	[DataRow( "maps" )]
	public void FailedSaveLeavesTheLastOne( string locked )
	{
		if ( !OperatingSystem.IsWindows() ) Assert.Inconclusive( "Open files can be replaced" );

		var json = Scene( Terrain( GroundA, 1 ), Terrain( GroundB, 2 ) );
		var changed = Scene( Terrain( GroundA, 3 ), Terrain( GroundB, 4 ), Terrain( GroundInPrefab, 5 ) );
		SourceData.Write( scene, json, Table( 1, 2 ) );
		var path = locked == "maps" ? $"{SourceData.FolderOf( scene )}/{Maps( GroundB )}" : scene;
		using ( new FileStream( path, FileMode.Open, FileAccess.Read, FileShare.Read ) )
			Assert.ThrowsException<IOException>( () => SourceData.Write( scene, changed, Table( 3, 4, 5 ) ) );

		Assert.AreEqual( json, File.ReadAllText( scene ) );
		CollectionAssert.AreEqual( Table( 1, 2 ), Read() );
		Assert.AreEqual( 3, Directory.GetFiles( folder, "*", SearchOption.AllDirectories ).Length );

		SourceData.Write( scene, changed, Table( 3, 4, 5 ) );
		CollectionAssert.AreEqual( Table( 3, 4, 5 ), Read() );
		Assert.AreEqual( 4, Directory.GetFiles( folder, "*", SearchOption.AllDirectories ).Length );
	}

	/// <summary>The same with a folder where one of the files has to go, at the start or half way through.</summary>
	[TestMethod]
	[DataRow( ".new" )]
	[DataRow( "maps" )]
	public void SaveThatCantFinishLeavesTheLastOne( string blocked )
	{
		var json = Scene( Terrain( GroundA, 1 ), Terrain( GroundB, 2 ) );
		SourceData.Write( scene, json, Table( 1, 2 ) );
		var path = blocked == "maps" ? $"{SourceData.FolderOf( scene )}/{Maps( GroundInPrefab )}" : scene + blocked;
		Directory.CreateDirectory( path );
		try
		{
			SourceData.Write( scene, Scene( Terrain( GroundA, 3 ), Terrain( GroundB, 4 ), Terrain( GroundInPrefab, 5 ) ), Table( 3, 4, 5 ) );
			Assert.Fail();
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { }

		Assert.AreEqual( json, File.ReadAllText( scene ) );
		CollectionAssert.AreEqual( Table( 1, 2 ), Read() );
		Assert.AreEqual( 3, Directory.GetFiles( folder, "*", SearchOption.AllDirectories ).Length );
	}

	/// <summary>If the editor stops between writing the data and the JSON that goes with it, the last save's data is still there.</summary>
	[TestMethod]
	public void ReadsWhatAnUnfinishedSaveReplaced()
	{
		SourceData.Write( scene, Scene( Terrain( GroundA, 1 ) ), Table( 1 ) );
		var maps = $"{SourceData.FolderOf( scene )}/{Maps( GroundA )}";
		File.Move( maps, maps + ".last" );
		File.WriteAllBytes( maps, Table( 2 ) );
		File.WriteAllBytes( maps + ".new", [1, 2, 3] );
		CollectionAssert.AreEqual( Table( 1 ), Read() );

		SourceData.Write( scene, File.ReadAllText( scene ), null );
		CollectionAssert.AreEqual( Table( 1 ), Read() );
		Assert.AreEqual( 2, Directory.GetFiles( folder, "*", SearchOption.AllDirectories ).Length );
	}

	/// <summary>That data isn't lost if the next save fails too. Nothing else has what the JSON refers to.</summary>
	[TestMethod]
	public void FailedSaveKeepsWhatAnUnfinishedOneReplaced()
	{
		if ( !OperatingSystem.IsWindows() ) Assert.Inconclusive( "Open files can be replaced" );

		SourceData.Write( scene, Scene( Terrain( GroundA, 1 ) ), Table( 1 ) );
		var maps = $"{SourceData.FolderOf( scene )}/{Maps( GroundA )}";
		File.Move( maps, maps + ".last" );
		File.WriteAllBytes( maps, Table( 2 ) );
		using ( new FileStream( scene, FileMode.Open, FileAccess.Read, FileShare.Read ) )
			Assert.ThrowsException<IOException>( () => SourceData.Write( scene, Scene( Terrain( GroundA, 3 ) ), Table( 3 ) ) );

		CollectionAssert.AreEqual( Table( 1 ), Read() );

		SourceData.Write( scene, Scene( Terrain( GroundA, 3 ) ), Table( 3 ) );
		CollectionAssert.AreEqual( Table( 3 ), Read() );
		Assert.AreEqual( 2, Directory.GetFiles( folder, "*", SearchOption.AllDirectories ).Length );
	}

	/// <summary>The JSON is swapped for the new one when that's all on disk, so stopping part way or a full disk can't leave half of it.</summary>
	[TestMethod]
	public void JsonIsReplacedWhole()
	{
		var json = Scene( Terrain( GroundA, 1 ) );
		SourceData.Write( scene, json, Table( 1 ) );

		// Still what the scene was, unless that's written over
		var last = Path.GetFullPath( $"{folder}/last" );
		File.CreateHardLink( last, Path.GetFullPath( scene ) );
		SourceData.Write( scene, Scene( Terrain( GroundA, 2 ) ), Table( 2 ) );
		Assert.AreEqual( json, File.ReadAllText( last ) );
		CollectionAssert.AreEqual( Table( 2 ), Read() );
		Assert.AreEqual( 3, Directory.GetFiles( folder, "*", SearchOption.AllDirectories ).Length );
	}

	/// <summary>
	/// Something else having the file open doesn't stop a save, if it lets it be written to. It can't be swapped then, so there's
	/// a copy of it to put back.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void SavesWhileTheJsonIsOpen( bool fails )
	{
		if ( !OperatingSystem.IsWindows() ) Assert.Inconclusive( "Open files can be replaced" );

		var json = Scene( Terrain( GroundA, 1 ) );
		SourceData.Write( scene, json, Table( 1 ) );
		using ( var open = new FileStream( scene, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ) )
		{
			// Part of the file can't be written to, like when the disk fills up
			if ( fails && OperatingSystem.IsWindows() ) open.Lock( json.Length, 1 );
			if ( fails ) Assert.ThrowsException<IOException>( () => SourceData.Write( scene, Scene( Terrain( GroundA, 2 ), Terrain( GroundB, 3 ) ), Table( 2, 3 ) ) );
			else SourceData.Write( scene, Scene( Terrain( GroundA, 2 ) ), Table( 2 ) );
		}

		if ( fails ) Assert.AreEqual( json, File.ReadAllText( scene ) );
		CollectionAssert.AreEqual( Table( fails ? (byte)1 : (byte)2 ), Read() );
		Assert.AreEqual( 2, Directory.GetFiles( folder, "*", SearchOption.AllDirectories ).Length );
	}

	/// <summary>Swapping files would get around a file being read-only on some systems, or leave a link pointing at the old one.</summary>
	[TestMethod]
	public void ReadOnlyFilesArentReplaced()
	{
		var json = Scene( Terrain( GroundA, 1 ) );
		SourceData.Write( scene, json, Table( 1 ) );
		File.SetAttributes( scene, FileAttributes.ReadOnly );
		Assert.ThrowsException<UnauthorizedAccessException>( () => SourceData.Write( scene, Scene( Terrain( GroundA, 2 ) ), Table( 2 ) ) );
		File.SetAttributes( scene, FileAttributes.Normal );
		Assert.AreEqual( json, File.ReadAllText( scene ) );
		CollectionAssert.AreEqual( Table( 1 ), Read() );
		Assert.AreEqual( 2, Directory.GetFiles( folder, "*", SearchOption.AllDirectories ).Length );
	}

	[TestMethod]
	public void LinksStayLinks()
	{
		var target = $"{folder}/shared.scene";
		File.WriteAllText( target, "{}" );
		try
		{
			File.CreateSymbolicLink( scene, target );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			Assert.Inconclusive( "Links can't be made here" );
		}

		SourceData.Write( scene, Scene( Terrain( GroundA, 1 ) ), Table( 1 ) );
		Assert.IsNotNull( new FileInfo( scene ).LinkTarget );
		Assert.AreEqual( Scene( Terrain( GroundA, 1 ) ), File.ReadAllText( target ) );
	}

	/// <summary>A table with an entry that can't be right still has the others.</summary>
	[TestMethod]
	[DataRow( -1L, 6 )]
	[DataRow( long.MinValue, 6 )]
	[DataRow( long.MaxValue, 6 )]
	[DataRow( 4294967296L, 6 )]
	[DataRow( 72L, -1 )]
	[DataRow( 72L, int.MinValue )]
	[DataRow( 72L, int.MaxValue )]
	[DataRow( 79L, 6 )]
	public void OnlyDamagedEntriesAreSkipped( long offset, int size )
	{
		// Each entry is an id, a version, an offset and a size, after 8 bytes
		var table = Table( 1, 2 );
		BitConverter.TryWriteBytes( table.AsSpan( 8 + 20 ), offset );
		BitConverter.TryWriteBytes( table.AsSpan( 8 + 28 ), size );
		var second = new Guid( table.AsSpan( 8 + 32, 16 ) );
		var read = BlobDataSerializer.ParseFile( table );
		CollectionAssert.AreEqual( new[] { second }, read.Keys );
		Assert.AreEqual( 6, read[second].Length );
	}

	/// <summary>A file that's been cut short doesn't have the data its table says, and mustn't be taken over a copy that does.</summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void DamagedDataIsntUsed( bool hasCopy )
	{
		SourceData.Write( scene, Scene( Terrain( GroundA, 1 ) ), Table( 1 ) );
		var maps = $"{SourceData.FolderOf( scene )}/{Maps( GroundA )}";
		if ( hasCopy ) File.Copy( maps, maps + ".last" );
		var damaged = File.ReadAllBytes( maps )[..^1];
		File.WriteAllBytes( maps, damaged );

		SourceData.Write( scene, File.ReadAllText( scene ), null );
		CollectionAssert.AreEqual( hasCopy ? Table( 1 ) : null, Read() );
		CollectionAssert.AreEqual( hasCopy ? Table( 1 ) : damaged, File.ReadAllBytes( maps ) );
	}

	/// <summary>A file can have the right size and still be damaged, which the id tells. A good copy is used before it, and saved in its place.</summary>
	[TestMethod]
	public void GoodCopyIsUsedOverADamagedOne()
	{
		byte[] data = [1, 0, 0, 0, 7, 8, 9];
		var id = BlobDataSerializer.DeriveContentGuid( data );
		var (good, damaged) = (BlobDataSerializer.Pack( [(id, data)] ), BlobDataSerializer.Pack( [(id, [1, 0, 0, 0, 7, 8, 8])] ));
		var json = Scene( Terrain( GroundA, 1 ) ).Replace( Blob( 1 ).Id.ToString(), id.ToString() );
		SourceData.Write( scene, json, good );

		var maps = $"{SourceData.FolderOf( scene )}/{Maps( GroundA )}";
		File.WriteAllBytes( maps, damaged );
		File.WriteAllBytes( maps + ".last", good );
		CollectionAssert.AreEqual( data, SourceData.Read( scene )[id] );

		SourceData.Write( scene, json, null );
		CollectionAssert.AreEqual( good, File.ReadAllBytes( maps ) );
		CollectionAssert.AreEqual( new[] { Maps( GroundA ) }, Files() );
	}

	/// <summary>
	/// Something that was opened when its data was damaged, and is saved after that's been repaired, has the repaired data. If there's
	/// no good copy, everything stays that might be one.
	/// </summary>
	[TestMethod]
	[DataRow( "repaired" )]
	[DataRow( "backup" )]
	[DataRow( "damaged" )]
	[DataRow( "gone" )]
	public void DamagedDataIsntSavedOverGoodData( string onDisk )
	{
		byte[] data = [1, 0, 0, 0, 7, 8, 9], wrong = [1, 0, 0, 0, 7, 8, 8];
		var id = BlobDataSerializer.DeriveContentGuid( data );
		var (good, damaged) = (BlobDataSerializer.Pack( [(id, data)] ), BlobDataSerializer.Pack( [(id, wrong)] ));
		var json = Scene( Terrain( GroundA, 1 ) ).Replace( Blob( 1 ).Id.ToString(), id.ToString() );
		SourceData.Write( scene, json, good );

		var maps = $"{SourceData.FolderOf( scene )}/{Maps( GroundA )}";
		if ( onDisk != "repaired" ) File.WriteAllBytes( maps, damaged );
		if ( onDisk == "backup" ) File.WriteAllBytes( maps + ".last", good );
		if ( onDisk == "gone" ) File.Delete( maps );
		var unused = $"{SourceData.FolderOf( scene )}/terrain/unused.bin";
		File.WriteAllBytes( unused, Table( 5 ) );

		SourceData.Write( scene, json, damaged );
		bool found = onDisk is "repaired" or "backup";
		CollectionAssert.AreEqual( found ? good : damaged, File.ReadAllBytes( maps ) );
		CollectionAssert.AreEqual( found ? data : wrong, SourceData.Read( scene )[id] );
		Assert.AreEqual( !found, File.Exists( unused ) );
		Assert.IsFalse( File.Exists( maps + ".last" ) );
	}

	/// <summary>A terrain that doesn't say which data its ground is could mean any of what's there, so it all stays until it's repaired.</summary>
	[TestMethod]
	[DataRow( """{ "x0_y0": { "$blob": "00000000-0000-0000-0000-000000000000" } }""" )]
	[DataRow( """{ "x0_y0": { "$blob": "x0_y0" } }""" )]
	[DataRow( """{ "x0_y0": {} }""" )]
	[DataRow( """{ "x0_y0": null, "x1_y0": GOOD }""" )]
	[DataRow( """{ "$blob": "00000000-0000-0000-0000-000000000000" }""" )]
	[DataRow( """[GOOD]""" )]
	[DataRow( "5" )]
	public void NothingIsRemovedForUnreadableGround( string maps )
	{
		static string Hills( string stored ) => Scene( Terrain( GroundA, 1 ).Replace( Reference( 1 ), stored ) );
		var whole = Hills( $$"""{ "x0_y0": {{Reference( 1 )}}, "x1_y0": {{Reference( 2 )}} }""" );
		SourceData.Write( scene, whole, Table( 1, 2 ) );
		Assert.AreEqual( 2, Files().Length );

		var broken = Hills( maps.Replace( "GOOD", Reference( 2 ) ) );
		foreach ( var data in new[] { null, Table( 2 ) } )
		{
			SourceData.Write( scene, broken, data );
			Assert.AreEqual( broken, File.ReadAllText( scene ) );
			CollectionAssert.AreEquivalent( new[] { Blob( 1 ).Id, Blob( 2 ).Id }, SourceData.Read( scene ).Keys );
		}

		SourceData.Write( scene, whole, null );
		CollectionAssert.AreEqual( Table( 1, 2 ), Read() );
		Assert.AreEqual( 2, Files().Length );

		// Other things can have maps of their own, of anything
		SourceData.Write( scene, broken.Replace( "Sandbox.Terrain", "MyGame.Atlas" ).Replace( Reference( 2 ), "7" ), null );
		Assert.AreEqual( 0, Files().Length );
	}

	/// <summary>A merge can leave a region with the ids of two people's data. Either could be the one to keep.</summary>
	[TestMethod]
	public void BothOfTwoIdsAreKept()
	{
		static string Hills( string stored ) => Scene( Terrain( GroundA, 1 ).Replace( Reference( 1 ), stored ) );
		SourceData.Write( scene, Hills( $$"""{ "x0_y0": {{Reference( 1 )}}, "x1_y0": {{Reference( 2 )}} }""" ), Table( 1, 2 ) );
		File.WriteAllBytes( $"{SourceData.FolderOf( scene )}/terrain/unused.bin", Table( 5 ) );

		var merged = Hills( $$"""{ "x0_y0": { "$blob": "{{Blob( 1 ).Id}}", "$blob": "{{Blob( 2 ).Id}}" } }""" );
		CollectionAssert.AreEquivalent( new[] { Blob( 1 ).Id, Blob( 2 ).Id }, SourceData.References( merged ).ToArray() );
		foreach ( var data in new[] { null, Table( 2 ) } )
		{
			SourceData.Write( scene, merged, data );
			CollectionAssert.AreEquivalent( new[] { Blob( 1 ).Id, Blob( 2 ).Id, Blob( 5 ).Id }, SourceData.Read( scene ).Keys );
		}
	}

	/// <summary>While something's missing, what might have it stays. What's been saved since then can't have.</summary>
	[TestMethod]
	public void SavesWithMissingDataDontPileUp()
	{
		SourceData.Write( scene, Scene( Terrain( GroundA, 1 ) ), Table( 1 ) );
		for ( byte maps = 2; maps < 6; maps++ )
			SourceData.Write( scene, Scene( Terrain( GroundA, maps ), Terrain( GroundB, 99 ) ), Table( maps ) );

		CollectionAssert.AreEqual( new[] { Maps( GroundA ), Maps( GroundA ) + ".last" }, Files() );
		CollectionAssert.AreEquivalent( new[] { Blob( 1 ).Id, Blob( 5 ).Id }, SourceData.Read( scene ).Keys );
	}

	/// <summary>Two files with the same size and one of them changed, to something that's still older than the other.</summary>
	[TestMethod]
	public void BakeIsOutdatedByAnyFile()
	{
		SourceData.Write( scene, Scene( Terrain( GroundA, 1 ), Terrain( GroundB, 2 ) ), Table( 1, 2 ) );
		File.WriteAllText( SceneResourceCompiler.GetBakePath( scene ), $"{Convert.ToHexString( SceneResourceCompiler.GetSourceHash( scene ) )} 0 0 0\n" );
		var file = $"{SourceData.FolderOf( scene )}/{Maps( GroundA )}";
		File.SetLastWriteTimeUtc( file, new DateTime( 2020, 1, 1, 0, 0, 0, DateTimeKind.Utc ) );
		var asset = new SceneAsset( scene );
		Assert.IsTrue( SceneCompileSession.HasCurrentBake( asset ) );

		var damaged = File.ReadAllBytes( file );
		damaged[^1]++;
		File.WriteAllBytes( file, damaged );
		File.SetLastWriteTimeUtc( file, new DateTime( 2021, 1, 1, 0, 0, 0, DateTimeKind.Utc ) );
		Assert.IsFalse( SceneCompileSession.HasCurrentBake( asset ) );
	}

	sealed class SceneAsset : MountAsset
	{
		public SceneAsset( string path ) : base( 0, null, null ) => AbsolutePath = path;
		public override string GetSourceFile( bool absolute = false ) => AbsolutePath;
	}

	/// <summary>Going back to an older scene in source control leaves files it doesn't use. It's still the scene that was baked.</summary>
	[TestMethod]
	public void UnusedFilesArentPartOfTheScene()
	{
		SourceData.Write( scene, Scene( Terrain( GroundA, 1 ) ), Table( 1 ) );
		var hash = SceneResourceCompiler.GetSourceHash( scene );
		File.WriteAllBytes( $"{SourceData.FolderOf( scene )}/{Maps( GroundB )}", Table( 2 ) );
		CollectionAssert.AreEqual( hash, SceneResourceCompiler.GetSourceHash( scene ) );
		CollectionAssert.AreEqual( Table( 1 ), Read() );
	}

	/// <summary>Whatever a component has in its JSON, choosing names for files doesn't stop a scene from saving.</summary>
	[TestMethod]
	[DataRow( """{ "$blob": 5 }""" )]
	[DataRow( """{ "$blob": null }""" )]
	[DataRow( """{ "__guid": 5, "__type": [], "Storage": MAPS }""" )]
	[DataRow( """{ "Target": { "IdValue": 5 }, "Property": 6, "Value": MAPS }""" )]
	[DataRow( """{ "Target": 5, "Property": 6, "Value": [[MAPS]] }""" )]
	[DataRow( """{ "Target": { "IdValue": "a" }, "Property": "Name", "Value": "x", "Payload": MAPS }""" )]
	[DataRow( """{ "$blob": 5, "Payload": MAPS }""" )]
	[DataRow( """{ "AsText": "{ \"Storage\": MAPS }", "Text": "$blob" }""" )]
	[DataRow( """{ "__PrefabIdToInstanceId": { "a": 5 }, "Target": { "IdValue": "a" }, "Property": null, "Value": MAPS }""" )]
	public void SavesWithAnyJson( string json )
	{
		var reference = json.Contains( "AsText" ) ? Reference( 1 ).Replace( "\"", "\\\"" ) : Reference( 1 );
		SourceData.Write( scene, $$"""{ "Custom": {{json.Replace( "MAPS", reference )}} }""", Table( 1 ) );
		CollectionAssert.AreEqual( json.Contains( "MAPS" ) ? new[] { "data.bin" } : [], Files() );
	}
}
