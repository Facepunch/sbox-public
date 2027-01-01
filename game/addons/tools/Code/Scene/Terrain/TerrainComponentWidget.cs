namespace Editor.TerrainEditor;

[CustomEditor( typeof( Terrain ) )]
class TerrainComponentWidget : ComponentEditorWidget
{
	readonly Terrain _terrain;
	TerrainStorage _storage;

	public TerrainComponentWidget( SerializedObject obj ) : base( obj )
	{
		SetSizeMode( SizeMode.Default, SizeMode.Default );

		_terrain = obj.Targets.FirstOrDefault() as Terrain;
		Layout = Layout.Column();
		BuildUI();
	}

	[EditorEvent.Frame]
	void CheckStorage()
	{
		// It's all bound to the storage object, which undo can take away or bring back another of
		if ( Visible && _terrain.IsValid() && _storage != _terrain.Storage )
			BuildUI();
	}

	void BuildUI()
	{
		Layout.Clear( true );

		var terrain = _terrain;
		if ( !terrain.IsValid() ) return;

		_storage = terrain.Storage;
		if ( terrain.Storage is null )
		{
			var create = Layout.AddRow();
			create.Margin = 16;
			create.Add( new Button( "Create Terrain", "landscape" ) { Clicked = Create, ToolTip = "Give it ground, saved with the scene. Or set Storage to a terrain asset." } );
			create.AddStretchCell();
		}

		// The inspector builds this again when it changes
		var advanced = terrain.Flags.Contains( ComponentFlags.ShowAdvancedProperties );
		bool Shown( SerializedProperty x ) => advanced || !x.HasAttribute<AdvancedAttribute>();

		var sheet = new ControlSheet();
		sheet.AddObject( SerializedObject, x => Shown( x ) && FilterProperties( x ) );
		if ( terrain.Storage is not null )
		{
			var settings = terrain.Storage.MaterialSettings.GetSerialized();
			TerrainUndo.Follow( terrain, settings );
			sheet.AddObject( settings, Shown );
		}

		Layout.Add( sheet );
	}

	void Create()
	{
		var terrain = _terrain;
		var session = SceneEditorSession.Resolve( terrain.Scene ) ?? SceneEditorSession.Active;
		using ( session.Scene.Push() )
		using ( session.UndoScope( "Create Terrain" ).WithGameObjectChanges( terrain.GameObject, GameObjectUndoFlags.Properties | GameObjectUndoFlags.Components ).Push() )
		{
			NewTerrain.Create( terrain );
		}
	}

	static bool FilterProperties( SerializedProperty o )
	{
		if ( o.PropertyType.IsAssignableTo( typeof( Delegate ) ) ) return false;
		if ( !o.HasAttribute<PropertyAttribute>() ) return false;

		// Stupid stuff, we shouldn't be forced to inherit this on Terrain @layla
		// But just hide it since it's useless and confusing right now
		if ( o.Name == nameof( Collider.Static ) ) return false;
		if ( o.Name == nameof( Collider.Surface ) ) return false;
		if ( o.Name == nameof( Collider.IsTrigger ) ) return false;

		return true;
	}
}
