using System.IO;
using Sandbox.UI.Construct;
using PanelButton = Sandbox.UI.Button;
using PanelLabel = Sandbox.UI.Label;
using PanelSheet = Sandbox.UI.ControlSheet;
using Tasks = System.Threading.Tasks.Task;

namespace Editor.TerrainEditor;

/// <summary>
/// A terrain as a whole, beside the scene while the region tool's in use: how big its regions are and what they come to, how finely
/// it's made of texels, and ground from a preset or a file.
/// </summary>
sealed class TerrainRegionSidebar : Panel
{
	sealed class Size
	{
		/// <summary>How wide and long each region is, in units. Changing it stretches the whole terrain.</summary>
		[Property] public float RegionSize { get; set; }

		/// <summary>How high the ground can go, in units. Changing it stretches the ground it has.</summary>
		[Property] public float MaxHeight { get; set; }
	}

	readonly TerrainEditorTool _terrain;
	readonly PanelLabel _count, _across;
	readonly PanelSheet _sheet;
	readonly Size _size = new();
	readonly DropDown _resolution;
	readonly PanelButton[] _buttons;
	List<TerrainDetail.Option> _options = [];
	Terrain _resizing;
	bool _exporting;

	public TerrainRegionSidebar( TerrainEditorTool terrain )
	{
		_terrain = terrain;
		AddClass( "editor-window terrain-panel" );

		var info = DisplayInfo.ForType( typeof( RegionTool ) );
		var title = Add.Panel( "title" );
		title.Add.Icon( info.Icon );
		title.Add.Label( info.Name );

		var facts = Add.Panel( "facts" );
		_count = AddFact( facts, "Regions" );
		_across = AddFact( facts, "Across" );

		_sheet = AddChild( new PanelSheet { Target = _size.GetSerialized().Where( x => x.HasAttribute<PropertyAttribute>() ).ToList() } );

		var resolution = Add.Panel( "resolution" );
		resolution.Tooltip = "How many texels all of the terrain's regions span, and how far apart they are. Changing it resamples the terrain, which stays where it is.";
		resolution.Add.Label( "Resolution" );
		_resolution = resolution.AddChild( new DropDown { ValueChanged = Resample } );

		var buttons = Add.Panel( "buttons" );
		var generate = buttons.AddChild( new PanelButton( "Generate", "auto_awesome", "flatbutton", () => { if ( Target is { } x ) TerrainGenerateWindow.Open( x ); } ) { Tooltip = "Replace the ground with hills, mountains, an island and so on" } );
		var import = buttons.AddChild( new PanelButton( "Import Heights", "terrain", "flatbutton", ImportHeights ) { Tooltip = "Replace the heights with an image or a raw file. The paint and holes stay." } );

		PanelButton export = null;
		export = buttons.AddChild( new PanelButton( "Export Heights", "save", "flatbutton", () =>
		{
			var menu = new Sandbox.UI.Menu();
			menu.AddOption( "16-bit PNG", null, () => Export( "png", TerrainHeightFile.WritePng ) );
			menu.AddOption( "16-bit Raw", null, () => Export( "r16", ( heights, _ ) => TerrainHeightFile.WriteRaw( heights ) ) );
			menu.Closed += _ => menu.Delete( true );
			menu.Open( export, Popup.PositionMode.BelowLeft );
		} )
		{ Tooltip = "Save the heights for another program" } );
		_buttons = [generate, import, export];

		var hints = Add.Panel( "hints" );
		TerrainSidebar.AddHint( hints, "Add", "Click a square" );
		TerrainSidebar.AddHint( hints, "Add several", "Drag" );
		TerrainSidebar.AddHint( hints, "Remove", "Ctrl" );

		Refresh();
	}

	Terrain Target => _terrain.Terrain is { } terrain && terrain.IsValid() && terrain.Storage is not null ? terrain : null;

	static PanelLabel AddFact( Panel facts, string name )
	{
		var row = facts.Add.Panel( "row" );
		row.Add.Label( name, "name" );
		return row.Add.Label( "", "value" );
	}

	public override void Tick()
	{
		base.Tick();
		Refresh();
	}

	public override void OnDeleted()
	{
		Resize();
		base.OnDeleted();
	}

	void Refresh()
	{
		// What's typed or dragged is for the terrain once it's all there
		if ( _sheet.Descendants.Any( x => x.HasFocus || x.HasMouseCapture ) ) _resizing ??= Target;
		else Resize();

		var storage = Target?.Storage;
		_count.Text = storage is null ? "" : $"{storage.Regions.Count}";
		_across.Text = storage is null ? "" : $"{storage.TerrainSize:n0} units";
		_sheet.SetClass( "hidden", storage is null );
		_resolution.Disabled = storage is null;
		foreach ( var button in _buttons ) button.Disabled = storage is null;

		var options = storage is null ? [] : TerrainDetail.Options( storage );
		if ( !options.SequenceEqual( _options ) )
		{
			_options = options;
			_resolution.Options = [.. options.Select( ( x, i ) => new Sandbox.UI.Option( $"{x.Resolution} × {x.Resolution}, {x.UnitsPerTexel:0.##} units apart", $"{i}" ) )];
		}

		// Picking another only asks
		if ( storage is not null && !_resolution.HasClass( "open" ) ) _resolution.Value = $"{options.FindIndex( x => x.UnitsPerTexel == UnitsPerTexel( storage ) )}";
	}

	void Resize()
	{
		if ( _resizing is { Storage: { } resized } terrain && terrain.IsValid() )
		{
			var (region, height) = (MathF.Max( 1, _size.RegionSize ), MathF.Max( 1, _size.MaxHeight ));
			if ( region != RegionSize( resized ) || height != resized.TerrainHeight ) TerrainUndo.Resize( terrain, region / TerrainRegion.Size, height );
		}

		_resizing = null;
		if ( Target is { } target ) (_size.RegionSize, _size.MaxHeight) = (RegionSize( target.Storage ), target.Storage.TerrainHeight);
	}

	static float RegionSize( TerrainStorage storage ) => UnitsPerTexel( storage ) * TerrainRegion.Size;
	static float UnitsPerTexel( TerrainStorage storage ) => storage.TerrainSize / storage.Resolution;

	void Resample( string value )
	{
		if ( !int.TryParse( value, out var index ) || index < 0 || index >= _options.Count || Target is not { } terrain ) return;

		var option = _options[index];
		var now = UnitsPerTexel( terrain.Storage );
		if ( option.UnitsPerTexel == now ) return;

		Dialog.AskConfirm( () =>
		{
			if ( !terrain.IsValid() || terrain.Storage is null || !TerrainDetail.Options( terrain.Storage ).Contains( option ) ) return;
			TerrainUndo.Change( terrain, "Change Terrain Resolution", Terrain.SyncFlags.Height | Terrain.SyncFlags.Control, storage => TerrainDetail.Resample( storage, option ) );
		}, $"Resample the terrain to {option.Resolution}×{option.Resolution}, so its texels are {option.UnitsPerTexel:0.##} units apart instead of {now:0.##}?", "Change Resolution" );
	}

	async void ImportHeights()
	{
		if ( Target is { } terrain && await TerrainImportWindow.PickHeights( null ) is { } file && terrain.IsValid() && terrain.Storage is not null )
			TerrainHeightImport.Open( terrain, file );
	}

	delegate byte[] Encode( ReadOnlySpan<ushort> heights, int size );

	async void Export( string extension, Encode encode )
	{
		if ( _exporting || Target is not { } terrain ) return;

		var path = EditorUtility.SaveFileDialog( "Export Heights", extension, $"{Project.Current.GetRootPath()}/{terrain.GameObject.Name}.{extension}" );
		if ( path is null ) return;

		var size = terrain.Storage.Resolution;
		var heights = TerrainMaps.Heights( terrain.Storage );
		_exporting = true;
		try
		{
			await Tasks.Run( () => File.WriteAllBytes( path, encode( heights, size ) ) );
			Log.Info( $"Exported {size}x{size} heights to {path}" );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			Log.Warning( $"Couldn't export the heights: {e.Message}" );
		}
		finally
		{
			_exporting = false;
		}
	}
}
