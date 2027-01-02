using Sandbox.UI.Construct;
using PanelButton = Sandbox.UI.Button;
using PanelSheet = Sandbox.UI.ControlSheet;

namespace Editor.TerrainEditor;

/// <summary>
/// The brush and the current tool's settings, beside the scene.
/// </summary>
sealed class TerrainSidebar : Panel
{
	readonly TerrainEditorTool _terrain;
	readonly BaseBrushTool _tool;
	readonly List<(Panel Cell, Brush Brush)> _brushes = new();
	readonly PanelButton _whole, _import;

	public TerrainSidebar( TerrainEditorTool terrain, BaseBrushTool tool )
	{
		_terrain = terrain;
		_tool = tool;
		AddClass( "editor-window terrain-panel" );

		var info = DisplayInfo.For( tool );
		var title = Add.Panel( "title" );
		title.Add.Icon( info.Icon );
		title.Add.Label( info.Name );

		if ( tool.UsesShape )
		{
			var shapes = Add.Panel( "brushes" );
			foreach ( var brush in TerrainEditorTool.BrushList.Brushes )
			{
				var cell = shapes.Add.Panel( "brush" );
				cell.Add.Panel( "shape" ).Style.BackgroundImage = brush.Texture;
				cell.AddEventListener( "onclick", () => TerrainEditorTool.BrushList.Selected = brush );
				_brushes.Add( (cell, brush) );
			}
		}

		AddSheet( terrain.BrushSettings.GetSerialized().Where( x => tool.Uses( x.Name ) ) );
		AddSheet( tool.GetSerialized().Where( x => x.HasAttribute<PropertyAttribute>() ) );

		_whole = AddChild( new PanelButton( "", null, "flatbutton whole", () =>
		{
			if ( tool.WholeTerrain is { } whole && Target is { } target ) whole.Run( target );
		} ) );

		if ( tool is PaintTextureTool )
		{
			_import = AddChild( new PanelButton( "Import Paint", null, "flatbutton whole", ImportPaint ) { Tooltip = "Paint the terrain from images of each material's weight. Holes stay." } );
			AddChild( new TerrainMaterialGrid( () => _terrain.Terrain ) );
		}

		var hints = Add.Panel( "hints" );
		if ( tool.CtrlAction is { } ctrl ) AddHint( hints, ctrl, "Ctrl" );
		if ( tool.Uses( nameof( BrushSettings.Size ) ) ) AddHint( hints, "Size", "Shift+MMB ↔" );
		if ( tool.Uses( nameof( BrushSettings.Opacity ) ) ) AddHint( hints, "Opacity", "Shift+MMB ↕" );
		if ( tool.Uses( nameof( BrushSettings.Rotation ) ) ) AddHint( hints, "Rotation", "Ctrl+MMB ↔" );
		if ( tool.Uses( nameof( BrushSettings.Outline ) ) ) AddHint( hints, "Outline only", "Caps Lock" );

		Refresh();
	}

	Terrain Target => _terrain.Terrain is { } terrain && terrain.IsValid() && terrain.Storage is not null ? terrain : null;

	async void ImportPaint()
	{
		if ( Target is { } terrain && await TerrainImportWindow.PickImages( null ) is { Length: > 0 } files && terrain.IsValid() && terrain.Storage is not null )
			TerrainPaintImport.Open( terrain, files );
	}

	void AddSheet( IEnumerable<SerializedProperty> properties )
	{
		var list = properties.ToList();
		if ( list.Count > 0 ) AddChild( new PanelSheet { Target = list } );
	}

	internal static void AddHint( Panel hints, string action, string keys )
	{
		var row = hints.Add.Panel( "row" );
		row.Add.Label( action, "action" );
		row.Add.Label( keys, "keys" );
	}

	SliderControl _size;

	public override void Tick()
	{
		base.Tick();
		Refresh();
	}

	void Refresh()
	{
		foreach ( var (cell, brush) in _brushes ) cell.SetClass( "selected", brush == TerrainEditorTool.Brush );

		// Big terrains want bigger brushes
		if ( !_size.IsValid() ) _size = Descendants.OfType<SliderControl>().FirstOrDefault( x => x.Property?.Name == nameof( BrushSettings.Size ) );
		var max = TerrainEditorTool.MaxBrushSize( Target );
		if ( _size.IsValid() && _size.Max != max ) _size.Max = max;

		var whole = _tool.WholeTerrain;
		_whole.SetClass( "hidden", whole is null );
		_whole.Disabled = Target is null;
		if ( _import is not null ) _import.Disabled = Target is null;
		if ( whole is not { } action || _whole.Text == action.Title ) return;
		_whole.Text = action.Title;
		_whole.Tooltip = action.Description;
	}
}
