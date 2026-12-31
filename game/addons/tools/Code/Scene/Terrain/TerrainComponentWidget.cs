namespace Editor.TerrainEditor;

[CustomEditor( typeof( Terrain ) )]
partial class TerrainComponentWidget : ComponentEditorWidget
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
		// Both tabs bind to the storage object itself, including its material settings.
		if ( Visible && _terrain.IsValid() && _storage != _terrain.Storage )
			BuildUI();
	}

	void BuildUI()
	{
		Layout.Clear( true );

		var terrain = _terrain;
		if ( !terrain.IsValid() ) return;

		if ( terrain.Storage is null )
		{
			var storage = new TerrainStorage();
			storage.EmbeddedResource = new Sandbox.Resources.EmbeddedResource { ResourceCompiler = "embed" };
			terrain.Storage = storage;
			terrain.UpdateMaterialsBuffer();
		}

		_storage = terrain.Storage;
		Layout.Add( SettingsPage() );
	}
}
