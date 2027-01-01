using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace SceneTests.Prefab;

/// <summary>Terrains in prefabs that aren't terrain files of their own: their maps are the prefab's to keep.</summary>
public partial class InstancesTest
{
	static GameObject CreateTerrain( ushort height )
	{
		var storage = new TerrainStorage();
		storage.SetResolution( 64 );
		storage.HeightMap.AsSpan().Fill( height );
		storage.ControlMap[5] = new CompactTerrainMaterial( 3 ).Packed;
		storage.MapsChanged();
		storage.EmbeddedResource = new Sandbox.Resources.EmbeddedResource { ResourceCompiler = "embed" };

		var go = new GameObject( "Ground" );
		go.Components.Create<Terrain>( false ).Storage = storage;
		return go;
	}

	static TerrainStorage StorageOf( GameObject go ) => go.GetComponentInChildren<Terrain>( true ).Storage;

	static void AssertMaps( GameObject go, ushort height, string message )
	{
		var storage = StorageOf( go );
		Assert.IsTrue( storage.HeightMap.Length == 64 * 64 && storage.HeightMap.All( x => x == height ), $"{message}: {storage.HeightMap[0]}, not {height}" );
		Assert.AreEqual( 3, new CompactTerrainMaterial( storage.ControlMap[5] ).BaseTextureId, message );
	}

	// What the editor writes to a file, and the files beside it that have the same data as it does
	static string Save( GameResource file )
	{
		var json = file.SerializeForFile().ToJsonString();
		Assert.IsFalse( json.Contains( "$data" ), "the data isn't in the JSON" );
		Assert.IsNotNull( file.BinaryData, "there's data for files" );

		var folder = Directory.CreateTempSubdirectory( "prefabterrain" ).FullName;
		try
		{
			var path = Path.Combine( folder, file is SceneFile ? "test.scene" : "test.prefab" );
			SourceData.Write( path, json, file.BinaryData );
			CollectionAssert.AreEqual( file.BinaryData, SourceData.Read( path, json ) );
			Assert.IsTrue( SourceData.Files( path ).All( x => x.Contains( "_data/source/terrain/" ) ), string.Join( ", ", SourceData.Files( path ) ) );
		}
		finally
		{
			Directory.Delete( folder, true );
		}

		return json;
	}

	static PrefabFile Reload( PrefabFile file )
	{
		var json = Save( file );
		var loaded = new PrefabFile { BinaryData = file.BinaryData };
		loaded.LoadFromJson( json );
		return loaded;
	}

	// In the editor, where each copy of an embedded resource is its own
	static void InEditor( Action<Scene> test )
	{
		var isEditor = typeof( Application ).GetProperty( nameof( Application.IsEditor ) );
		var wasEditor = Application.IsEditor;
		var scene = Scene.CreateEditorScene();
		using var scope = scene.Push();
		try
		{
			isEditor.SetValue( null, true );
			test( scene );
		}
		finally
		{
			isEditor.SetValue( null, wasEditor );
			scene.Destroy();
		}
	}

	static PrefabFile Register( PrefabFile file, string path )
	{
		file.RegisterWeakResourceId( path );
		file.Register( path );
		return file;
	}

	/// <summary>So can one where both changed a setting, or made the terrain bigger. The last is used.</summary>
	[TestMethod]
	public void SettingsThatAreThereTwiceAreRead()
	{
		InEditor( scene =>
		{
			CreateTerrain( 5 );
			var file = scene.CreateSceneFile();
			var json = file.SerializeForFile().ToJsonString();
			Assert.IsTrue( json.Contains( "\"Resolution\":64" ) );
			var loaded = new SceneFile();
			loaded.LoadFromJson( json.Replace( "\"Resolution\":64", "\"Resolution\":512,\"Resolution\":64" ) );
			loaded.BinaryData = file.BinaryData;
			var other = Scene.CreateEditorScene();
			using ( other.Push() )
			{
				other.Load( loaded );
				AssertMaps( other.Children.Single( x => x.Name == "Ground" ), 5, "loaded" );
			}

			other.Destroy();
		} );
	}

	/// <summary>
	/// A merge where both changed a region can leave it in the file twice, which most JSON isn't read with. Neither is lost when a scene or a
	/// prefab like that is saved again.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void RegionsThatAreThereTwiceAreKept( bool isScene )
	{
		InEditor( scene =>
		{
			var go = CreateTerrain( 5 );
			GameResource file = isScene ? scene.CreateSceneFile() : new PrefabFile { RootObject = go.Serialize() };
			var json = file.SerializeForFile().ToJsonString();
			int start = json.IndexOf( "\"x0_y0\"" ), end = json.IndexOf( '}', start ) + 1;
			var twice = $"{json[..end]},\"x0_y0\":{{\"$blob\":\"{Guid.NewGuid()}\"}}{json[end..]}";
			var maps = twice[start..twice.IndexOf( "}}", start )];

			var folder = Directory.CreateTempSubdirectory( "twice" ).FullName;
			try
			{
				var path = Path.Combine( folder, isScene ? "test.scene" : "test.prefab" );
				SourceData.Write( path, json, file.BinaryData );
				var data = SourceData.Files( path ).ToDictionary( x => x, File.ReadAllBytes );

				GameResource loaded = isScene ? new SceneFile() : new PrefabFile();
				loaded.BinaryData = file.BinaryData;
				loaded.LoadFromJson( twice );
				GameResource again = loaded;
				if ( isScene )
				{
					loaded.BinaryData = file.BinaryData;
					var other = Scene.CreateEditorScene();
					using ( other.Push() )
					{
						other.Load( loaded );
						Assert.IsFalse( StorageOf( other.Children.Single( x => x.Name == "Ground" ) ).IsComplete );
						again = other.CreateSceneFile();
					}

					other.Destroy();
				}

				var saved = again.SerializeForFile().ToJsonString();
				Assert.IsTrue( saved.Contains( maps ), saved );
				SourceData.Write( path, saved, again.BinaryData );
				foreach ( var (name, bytes) in data ) CollectionAssert.AreEqual( bytes, File.ReadAllBytes( name ) );
			}
			finally
			{
				Directory.Delete( folder, true );
			}
		} );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void PrefabKeepsTerrainMapsInItsDataFolder( bool ambientCapture ) => InEditor( _ =>
	{
		var editor = PrefabScene.CreateForEditing();
		var reopened = PrefabScene.CreateForEditing();
		PrefabFile file = null;
		try
		{
			using ( editor.Push() )
			using ( var capture = ambientCapture ? BlobDataSerializer.Capture() : null )
			{
				CreateTerrain( 1234 );
				file = Reload( editor.ToPrefabFile() );
			}

			Register( file, "___prefab_terrain.prefab" );
			Assert.IsTrue( reopened.Load( file ) );
			AssertMaps( reopened, 1234, "reopened" );

			// What's read from the prefab later on, long after it was loaded
			var cached = (PrefabCacheScene)SceneUtility.GetPrefabScene( file );
			for ( int i = 0; i < 2; i++ )
			{
				AssertMaps( cached.Clone(), 1234, $"clone {i}" );
				cached.Refresh( file );
			}

			// Edited, and saved again
			StorageOf( reopened ).HeightMap.AsSpan().Fill( 77 );
			StorageOf( reopened ).MapsChanged();
			AssertMaps( Register( Reload( reopened.ToPrefabFile() ), "___prefab_terrain2.prefab" ).GetScene().Clone(), 77, "saved again" );

			// Saved without having been opened, as for a change to the prefab's own settings
			AssertMaps( Register( Reload( Reload( file ) ), "___prefab_terrain3.prefab" ).GetScene().Clone(), 77, "saved unopened" );
		}
		finally
		{
			foreach ( var path in new[] { "___prefab_terrain.prefab", "___prefab_terrain2.prefab", "___prefab_terrain3.prefab" } )
				if ( ResourceLibrary.Get<PrefabFile>( path ) is { } registered ) Game.Resources.Unregister( registered );
			editor.Destroy();
			reopened.Destroy();
		}
	} );

	/// <summary>Each thing in a scene that has data has a file, named for it, except for meshes. Nothing that's empty does.</summary>
	[TestMethod]
	public void SceneDataFilesAreNamedForWhatTheyHave() => InEditor( scene =>
	{
		const string path = "___prefab_terrain_files.prefab";
		var folder = Directory.CreateTempSubdirectory( "scenedata" ).FullName;
		PrefabFile file = null;
		try
		{
			var saved = Path.Combine( folder, "test.scene" );
			string[] Write()
			{
				var source = scene.CreateSceneFile();
				SourceData.Write( saved, source.SerializeForFile().ToJsonString(), source.BinaryData );
				return SourceData.Files( saved ).Select( x => Path.GetRelativePath( SourceData.FolderOf( saved ), x ).Replace( '\\', '/' ) ).ToArray();
			}

			Sandbox.Clutter.ClutterComponent CreateClutter() => new GameObject( "Clutter" ).Components.Create<Sandbox.Clutter.ClutterComponent>( false );
			static string Name( Component component ) => component.Id.ToShortHash();

			CreateClutter();
			Assert.AreEqual( 0, Write().Length, "nothing but empty clutter" );

			CreateMeshBlock( "Block" );
			CreateMeshBlock( "Block 2" );
			var ground = CreateTerrain( 1000 ).Components.Get<Terrain>( true );
			var clutter = CreateClutter();
			clutter.Storage.AddInstance( "models/dev/box.vmdl", Vector3.Zero, Rotation.Identity );
			scene.GetSystem<Sandbox.Clutter.ClutterGridSystem>().Storage.AddInstance( "models/dev/box.vmdl", Vector3.One, Rotation.Identity );
			Editor.EditorUtility.Prefabs.ConvertGameObjectToPrefab( CreateTerrain( 2000 ), path, true );
			file = ResourceLibrary.Get<PrefabFile>( path );
			var copies = new[] { 3000, 4000 }.Select( height =>
			{
				var copy = GameObject.GetPrefab( path ).Clone();
				StorageOf( copy ).HeightMap.AsSpan().Fill( (ushort)height );
				StorageOf( copy ).MapsChanged();
				copy.PrefabInstance.RefreshPatch();
				return copy.GetComponentInChildren<Terrain>( true );
			} ).ToArray();

			var all = new[] { "meshes.bin", "clutter/painted.bin", "clutter/clutter.bin", "terrain/ground/x0_y0.bin", $"terrain/{Name( copies[0] )}/x0_y0.bin", $"terrain/{Name( copies[1] )}/x0_y0.bin" };
			CollectionAssert.AreEquivalent( all, Write() );

			var reopened = Scene.CreateEditorScene();
			try
			{
				using ( reopened.Push() )
				{
					Assert.IsTrue( reopened.Load( SceneFile.FromSource( "___prefab_terrain_files.scene", Guid.NewGuid(), File.ReadAllText( saved ), SourceData.Read( saved, File.ReadAllText( saved ) ) ) ) );
					Assert.AreEqual( 1, reopened.GetSystem<Sandbox.Clutter.ClutterGridSystem>().Storage.TotalCount );
					CollectionAssert.AreEqual( new[] { 0, 1 }, reopened.GetAllObjects( false ).SelectMany( x => x.Components.GetAll<Sandbox.Clutter.ClutterComponent>( FindMode.EverythingInSelf ) ).Select( x => x.Storage.TotalCount ).ToArray() );
					AssertMaps( reopened.Directory.FindComponentByGuid( ground.Id ).GameObject, 1000, "the terrain" );
					AssertMaps( reopened.Directory.FindComponentByGuid( copies[1].Id ).GameObject, 4000, "the instance's" );
				}
			}
			finally
			{
				reopened.Destroy();
			}

			clutter.Storage.ClearAll();
			copies[0].GameObject.DestroyImmediate();
			CollectionAssert.AreEquivalent( all.Where( x => x != "clutter/clutter.bin" && !x.Contains( Name( copies[0] ) ) ).ToArray(), Write() );
		}
		finally
		{
			Directory.Delete( folder, true );
			if ( file is not null ) Game.Resources.Unregister( file );
		}
	} );

	/// <summary>Prefabs with nothing for a data folder don't get one. Clutter is placed in the world, not where a prefab's instances are.</summary>
	[TestMethod]
	public void PrefabsWithoutTerrainHaveNoData() => InEditor( _ =>
	{
		var editor = PrefabScene.CreateForEditing();
		try
		{
			using ( editor.Push() )
			{
				CreateMeshBlock( "Block" );
				var clutter = new GameObject( "Clutter" ).Components.Create<Sandbox.Clutter.ClutterComponent>( false );
				clutter.Storage.AddInstance( "models/dev/box.vmdl", Vector3.Zero, Rotation.Identity );
				var file = editor.ToPrefabFile();
				file.SerializeForFile();
				Assert.IsNull( file.BinaryData );
			}
		}
		finally
		{
			editor.Destroy();
		}
	} );

	[TestMethod]
	public void PrefabInstanceKeepsItsOwnTerrainMaps() => InEditor( scene =>
	{
		const string path = "___prefab_terrain_instance.prefab", outerPath = "___prefab_terrain_outer.prefab";
		var instance = CreateTerrain( 1000 );
		Editor.EditorUtility.Prefabs.ConvertGameObjectToPrefab( instance, path, true );
		var file = ResourceLibrary.Get<PrefabFile>( path );
		PrefabFile outer = null;
		try
		{
			AssertMaps( GameObject.GetPrefab( path ), 1000, "the prefab" );
			instance.PrefabInstance.RefreshPatch();
			Assert.IsFalse( Editor.EditorUtility.Prefabs.IsInstanceModified( instance ), "as the prefab has it" );
			instance.UpdateFromPrefab();
			AssertMaps( instance, 1000, "updated from the prefab" );

			// Another copy, with other ground
			var edited = GameObject.GetPrefab( path ).Clone();
			StorageOf( edited ).HeightMap.AsSpan().Fill( 2000 );
			StorageOf( edited ).MapsChanged();
			edited.PrefabInstance.RefreshPatch();
			Assert.IsTrue( Editor.EditorUtility.Prefabs.IsInstanceModified( edited ) );
			edited.UpdateFromPrefab();
			AssertMaps( edited, 2000, "its own maps, updated from the prefab" );
			AssertMaps( instance, 1000, "the other copy" );

			// Saved with the scene, and read again
			var saved = scene.CreateSceneFile();
			saved = SceneFile.FromSource( "___prefab_terrain_instance.scene", Guid.NewGuid(), Save( saved ), saved.BinaryData );
			var reopened = Scene.CreateEditorScene();
			try
			{
				using ( reopened.Push() )
				{
					Assert.IsTrue( reopened.Load( saved ) );
					AssertMaps( reopened.Children[0], 1000, "in the saved scene" );
					AssertMaps( reopened.Children[1], 2000, "its own maps in the saved scene" );
					reopened.Children[1].UpdateFromPrefab();
					AssertMaps( reopened.Children[1], 2000, "and updated from the prefab there" );
				}
			}
			finally
			{
				reopened.Destroy();
			}

			// Both in a prefab themselves
			var parent = new GameObject( "Outer" );
			instance.Parent = parent;
			edited.Parent = parent;
			Editor.EditorUtility.Prefabs.ConvertGameObjectToPrefab( parent, outerPath, true );
			outer = ResourceLibrary.Get<PrefabFile>( outerPath );
			outer.RootObject = Reload( outer ).RootObject;
			outer.CachedScene.Refresh( outer );
			var nested = GameObject.GetPrefab( outerPath ).Clone();
			AssertMaps( nested.Children[0], 1000, "nested" );
			AssertMaps( nested.Children[1], 2000, "its own maps, nested" );

			// Changing the inner prefab reaches the one that has it, but not over its own maps
			var source = PrefabScene.CreateForEditing();
			Assert.IsTrue( source.Load( file ) );
			StorageOf( source ).HeightMap.AsSpan().Fill( 3000 );
			StorageOf( source ).MapsChanged();
			source.ToPrefabFile();
			source.Destroy();
			nested.UpdateFromPrefab();
			AssertMaps( nested.Children[0], 3000, "nested, from the changed prefab" );
			AssertMaps( nested.Children[1], 2000, "its own maps still" );
		}
		finally
		{
			Game.Resources.Unregister( file );
			if ( outer is not null ) Game.Resources.Unregister( outer );
		}
	} );

	[TestMethod]
	[DataRow( "instance" )]
	[DataRow( "component" )]
	[DataRow( "property" )]
	[DataRow( "object" )]
	public void TerrainMapsAreAppliedToThePrefab( string what ) => InEditor( _ =>
	{
		const string path = "___prefab_terrain_apply.prefab";
		var instance = CreateTerrain( 1000 );
		Editor.EditorUtility.Prefabs.ConvertGameObjectToPrefab( instance, path, true );
		var file = ResourceLibrary.Get<PrefabFile>( path );
		try
		{
			var other = GameObject.GetPrefab( path ).Clone();
			var terrain = instance.Components.Get<Terrain>( true );
			terrain.Storage.HeightMap.AsSpan().Fill( 2000 );
			terrain.Storage.MapsChanged();
			instance.PrefabInstance.RefreshPatch();
			Assert.IsTrue( Editor.EditorUtility.Prefabs.IsInstanceModified( instance ) );

			if ( what == "instance" ) Editor.EditorUtility.Prefabs.WriteInstanceToPrefab( instance, skipDiskWrite: true );
			else if ( what == "component" ) instance.PrefabInstance.ApplyComponentChangesToPrefab( terrain );
			else if ( what == "property" ) instance.PrefabInstance.ApplyPropertyChangeToPrefab( terrain, nameof( Terrain.Storage ) );
			else instance.PrefabInstance.ApplyGameObjectChangesToPrefab( instance );

			AssertMaps( GameObject.GetPrefab( path ), 2000, "the prefab" );
			AssertMaps( instance, 2000, "what was applied" );
			Assert.IsFalse( Editor.EditorUtility.Prefabs.IsInstanceModified( instance ), "nothing left to apply" );
			other.UpdateFromPrefab();
			AssertMaps( other, 2000, "another copy" );
			AssertMaps( Register( Reload( file ), "___prefab_terrain_applied.prefab" ).GetScene(), 2000, "saved" );
		}
		finally
		{
			Game.Resources.Unregister( file );
			if ( ResourceLibrary.Get<PrefabFile>( "___prefab_terrain_applied.prefab" ) is { } applied ) Game.Resources.Unregister( applied );
		}
	} );

	/// <summary>The terrain tools add their own undo steps. The prefab can change before the scene is next saved.</summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void SculptingAPrefabInstanceIsKeptWhenThePrefabChanges( bool addedToAnother ) => InEditor( scene =>
	{
		const string path = "___prefab_terrain_sculpt.prefab", outerPath = "___prefab_terrain_sculpt_outer.prefab";
		var instance = CreateTerrain( 1000 );
		Editor.EditorUtility.Prefabs.ConvertGameObjectToPrefab( instance, path, true );
		var file = ResourceLibrary.Get<PrefabFile>( path );
		var session = new Editor.GameEditorSession( null, scene );
		PrefabFile outer = null;
		try
		{
			var root = instance;
			if ( addedToAnother )
			{
				root = new GameObject( "Outer" );
				Editor.EditorUtility.Prefabs.ConvertGameObjectToPrefab( root, outerPath, true );
				outer = ResourceLibrary.Get<PrefabFile>( outerPath );
				instance.Parent = root;
				root.PrefabInstance.RefreshPatch();
			}

			var id = instance.Id;
			Terrain Ground() => scene.Directory.FindByGuid( id ).Components.Get<Terrain>( true );
			void Sculpt( ushort height )
			{
				Ground().Storage.HeightMap.AsSpan().Fill( height );
				Ground().Storage.MapsChanged();
			}

			void Update( string message, ushort height )
			{
				Assert.IsTrue( session.HasUnsavedChanges, message );
				session.HasUnsavedChanges = false;
				Ground().GameObject.UpdateFromPrefab();
				AssertMaps( Ground().GameObject, height, message );
				root.UpdateFromPrefab();
				AssertMaps( Ground().GameObject, height, $"{message}, the outer one updated" );
			}

			session.HasUnsavedChanges = false;
			Sculpt( 2000 );
			session.AddUndo( "Sculpt", Ground(), () => Sculpt( 1000 ), () => Sculpt( 2000 ) );
			Update( "sculpted", 2000 );
			Assert.IsTrue( session.UndoSystem.Undo() );
			Update( "undone", 1000 );
			Assert.IsTrue( session.UndoSystem.Redo() );
			Update( "redone", 2000 );
		}
		finally
		{
			session.Destroy();
			Game.Resources.Unregister( file );
			if ( outer is not null ) Game.Resources.Unregister( outer );
		}
	} );

	/// <summary>Generating a terrain gives it children to scatter clutter, in the same undo step.</summary>
	[TestMethod]
	public void ChildrenAddedWithAnUndoStepAreKeptWhenThePrefabChanges() => InEditor( scene =>
	{
		const string path = "___prefab_terrain_children.prefab";
		var instance = CreateTerrain( 1000 );
		Editor.EditorUtility.Prefabs.ConvertGameObjectToPrefab( instance, path, true );
		var file = ResourceLibrary.Get<PrefabFile>( path );
		var session = new Editor.GameEditorSession( null, scene );
		try
		{
			var child = new GameObject( instance, true, "Grass" );
			var (id, json) = (child.Id, child.Serialize());
			session.AddUndo( "Generate", instance.Components.Get<Terrain>( true ),
				() => scene.Directory.FindByGuid( id ).DestroyImmediate(),
				() => new GameObject( instance ).Deserialize( json ) );

			void Update( string message, int children )
			{
				instance.UpdateFromPrefab();
				Assert.AreEqual( children, instance.Children.Count, message );
				Assert.AreEqual( children > 0, scene.Directory.FindByGuid( id ).IsValid(), message );
			}

			Update( "added", 1 );
			Assert.IsTrue( session.UndoSystem.Undo() );
			Update( "undone", 0 );
			Assert.IsTrue( session.UndoSystem.Redo() );
			Update( "redone", 1 );
		}
		finally
		{
			session.Destroy();
			Game.Resources.Unregister( file );
		}
	} );

	[TestMethod]
	public void UndoingInAPrefabInstanceBringsBackItsTerrainMaps() => InEditor( scene =>
	{
		const string path = "___prefab_terrain_undo.prefab";
		var instance = CreateTerrain( 1000 );
		Editor.EditorUtility.Prefabs.ConvertGameObjectToPrefab( instance, path, true );
		var file = ResourceLibrary.Get<PrefabFile>( path );
		var session = new Editor.GameEditorSession( null, scene );
		try
		{
			using ( session.UndoScope( "Sculpt" ).WithComponentChanges( instance.Components.Get<Terrain>( true ) ).Push() )
			{
				StorageOf( instance ).HeightMap.AsSpan().Fill( 2000 );
				StorageOf( instance ).MapsChanged();
			}

			Assert.IsTrue( session.UndoSystem.Undo() );
			AssertMaps( instance, 1000, "undone" );
			Assert.IsTrue( session.UndoSystem.Redo() );
			AssertMaps( instance, 2000, "redone" );
			instance.UpdateFromPrefab();
			AssertMaps( instance, 2000, "updated from the prefab" );
		}
		finally
		{
			session.Destroy();
			Game.Resources.Unregister( file );
		}
	} );
}
