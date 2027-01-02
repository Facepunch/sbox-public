namespace Editor.TerrainEditor;

/// <summary>
/// Edits a terrain's material list. The ground names its materials by their place in it, so taking one out or moving it
/// renumbers the ground too.
/// </summary>
static class TerrainMaterials
{
	/// <summary>Add materials it doesn't have yet.</summary>
	public static void Add( Terrain terrain, IEnumerable<TerrainMaterial> materials )
	{
		var list = terrain.Storage.Materials;
		var added = materials.Where( x => x is not null && !list.Contains( x ) ).Distinct().ToList();
		var room = Math.Max( 0, TerrainMaps.MaxMaterials - list.Count );
		if ( added.Count > room )
		{
			Log.Warning( $"A terrain can have {TerrainMaps.MaxMaterials} materials. {added.Count - room} weren't added." );
			added.RemoveRange( room, added.Count - room );
		}

		if ( added.Count == 0 ) return;
		TerrainUndo.Change( terrain, "Add Terrain Material", Terrain.SyncFlags.Control, x => x.Materials.AddRange( added ), replaces: true );
		PaintTextureTool.SplatChannel = list.IndexOf( added[^1] );
	}

	public static void Remove( Terrain terrain, int index )
	{
		var removed = TerrainUndo.Change( terrain, "Remove Terrain Material", Terrain.SyncFlags.Control, x =>
		{
			TerrainMaps.Set( x, control: TerrainMaps.RemapMaterials( TerrainMaps.Control( x ), TerrainMaps.IndicesWithout( x.Materials.Count, index ) ) );
			x.Materials.RemoveAt( index );
		}, removesMaterial: true );

		if ( !removed ) return;
		if ( PaintTextureTool.SplatChannel > index || PaintTextureTool.SplatChannel == terrain.Storage.Materials.Count )
			PaintTextureTool.SplatChannel = Math.Max( 0, PaintTextureTool.SplatChannel - 1 );
	}

	public static void Move( Terrain terrain, int from, int to )
	{
		if ( from == to ) return;

		// A merge can leave it with more, and ground could be of one that it couldn't have after
		if ( terrain.Storage.Materials.Count > TerrainMaps.MaxMaterials )
		{
			Log.Warning( $"A terrain can have {TerrainMaps.MaxMaterials} materials. Remove some before moving them." );
			return;
		}

		var indices = TerrainMaps.IndicesMoved( terrain.Storage.Materials.Count, from, to );
		var moved = TerrainUndo.Change( terrain, "Reorder Terrain Materials", Terrain.SyncFlags.Control, x =>
		{
			TerrainMaps.Set( x, control: TerrainMaps.RemapMaterials( TerrainMaps.Control( x ), indices ) );
			var material = x.Materials[from];
			x.Materials.RemoveAt( from );
			x.Materials.Insert( to, material );
		} );

		if ( moved && PaintTextureTool.SplatChannel < indices.Length ) PaintTextureTool.SplatChannel = indices[PaintTextureTool.SplatChannel];
	}

	/// <summary>Pick materials to add, from the project or the cloud.</summary>
	public static void Browse( Terrain terrain )
	{
		var picker = AssetPicker.Create( null, AssetType.FromExtension( "tmat" ) );
		picker.OnAssetPicked = assets =>
		{
			if ( terrain.IsValid() ) Add( terrain, assets.Select( x => x.LoadResource<TerrainMaterial>() ) );
		};
		picker.Show();
	}

	/// <summary>Make a new material asset and add it.</summary>
	public static void CreateNew( Terrain terrain )
	{
		var filepath = EditorUtility.SaveFileDialog( "Create Terrain Material", "tmat", $"{Project.Current.GetAssetsPath()}/" );
		if ( filepath is null ) return;

		var asset = AssetSystem.CreateResource( "tmat", filepath );
		if ( !asset.TryLoadResource<TerrainMaterial>( out var material ) ) return;

		asset.Compile( true );
		MainAssetBrowser.Instance?.Local.UpdateAssetList();
		Add( terrain, [material] );
		asset.OpenInEditor();
	}
}
