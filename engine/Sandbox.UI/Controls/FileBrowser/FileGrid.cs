using Sandbox.UI.Construct;
using System.IO;

namespace Sandbox.UI;

/// <summary>
/// File layouts offered by the View context menu, in shortcut order.
/// </summary>
public enum FileViewMode
{
	/// <summary>
	/// Largest thumbnails.
	/// </summary>
	ExtraLargeIcons,
	/// <summary>
	/// Large thumbnails.
	/// </summary>
	LargeIcons,
	/// <summary>
	/// Standard thumbnails.
	/// </summary>
	MediumIcons,
	/// <summary>
	/// Small icons beside their filenames.
	/// </summary>
	SmallIcons,
	/// <summary>
	/// Compact rows of names and icons.
	/// </summary>
	List,
	/// <summary>
	/// Full-width rows with name, modification date, type and size columns.
	/// </summary>
	Details,
	/// <summary>
	/// Tiles with a filename and file type beside each icon.
	/// </summary>
	Tiles,
	/// <summary>
	/// Full-width entries with file type, modification date and size.
	/// </summary>
	Content
}

/// <summary>
/// A virtualized file view. Right-click for layouts or use Ctrl and the mouse wheel to change density.
/// </summary>
[StyleSheet.Inline( "filegrid", Styles )]
public sealed partial class FileGrid : Panel
{
	const string Styles = """
		.filegrid { flex-grow: 1; flex-direction: column; min-height: 0; min-width: 0; position: relative; pointer-events: all; }
		.filegrid > .files { flex-grow: 1; min-height: 0; gap: 4px; pointer-events: all; }
		.filegrid > .rows { gap: 0px; }
		.filegrid .filetile { width: 100%; height: 100%; flex-direction: column; align-items: stretch; padding: 4px; border-radius: 3px; cursor: default; pointer-events: all; overflow: hidden; }
		.filegrid .filetile:hover { background-color: #8883; }
		.filegrid .filetile.selected { background-color: #3977b766; }
		.filegrid .picture { flex-grow: 1; min-height: 0; justify-content: center; align-items: center; }
		.filegrid .picture image { width: 100%; height: 100%; object-fit: contain; background-repeat: no-repeat; background-position: center; }
		.filegrid .picture .folder-icon { color: #edc373; }
		.filegrid .picture .file-icon { color: #acb6c3; }
		.filegrid .filename, .filegrid .file-detail { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; font-family: Roboto; font-size: 12px; }
		.filegrid .filename { flex-shrink: 0; }
		.filegrid .icon-tile { align-items: center; justify-content: flex-start; gap: 2px; }
		.filegrid .icon-tile .picture { flex-grow: 0; flex-shrink: 0; }
		.filegrid .icon-tile .filename { width: 100%; text-align: center; }
		.filegrid .horizontal { flex-direction: row; align-items: center; gap: 5px; }
		.filegrid .horizontal .picture { flex-grow: 0; flex-shrink: 0; }
		.filegrid .horizontal .filename { flex-shrink: 1; }
		.filegrid .caption { flex-direction: column; min-width: 0; overflow: hidden; }
		.filegrid .muted { opacity: 0.7; }
		.filegrid .columnview .filetile { flex-direction: row; align-items: stretch; gap: 0; padding: 0 8px; }
		.filegrid .columnview td { gap: 5px; }
		.filegrid .empty { padding: 10px; opacity: 0.6; position: absolute; bottom: 0; left: 0; right: 0; top: 26px; pointer-events: none; }
		""";

	sealed record Entry( string Path, bool IsFolder );

	static readonly string[] ViewNames = ["Extra large icons", "Large icons", "Medium icons", "Small icons", "List", "Details", "Tiles", "Content"];
	static readonly FileViewMode[] WheelOrder = [FileViewMode.Content, FileViewMode.Tiles, FileViewMode.Details, FileViewMode.List, FileViewMode.SmallIcons, FileViewMode.MediumIcons, FileViewMode.LargeIcons, FileViewMode.ExtraLargeIcons];

	readonly ColumnView details;
	readonly Label empty;
	BaseVirtualPanel viewport;
	Entry[] entries = [];
	Menu menu;
	float wheelRemainder;
	int selectedIndex = -1;
	string pickedFile;
	bool revealSelection;

	/// <summary>
	/// Supplies a thumbnail when a file becomes visible. Return null to use its file icon.
	/// </summary>
	public Func<string, Texture> GetThumbnail { get; set; }

	/// <summary>
	/// Supplies size in bytes and modification time when displaying or sorting entries by these fields.
	/// </summary>
	public Func<string, bool, (long? Size, DateTime? Modified)> GetDetails
	{
		get;
		set
		{
			field = value;
			metadata.Clear();
			ApplyOrder();
		}
	}

	/// <summary>
	/// Layout used for files and folders.
	/// </summary>
	public FileViewMode View
	{
		get;
		set
		{
			if ( field == value ) return;
			if ( !Enum.IsDefined( value ) ) throw new ArgumentOutOfRangeException( nameof( value ) );
			field = value;
			CreateViewport();
		}
	} = FileViewMode.MediumIcons;

	/// <summary>
	/// Called when a folder is opened.
	/// </summary>
	public Action<string> OnFolderOpened { get; set; }

	/// <summary>
	/// Called when the user picks a file.
	/// </summary>
	public Action<string> OnFilePicked { get; set; }

	/// <summary>
	/// Called when the user double-clicks a file or presses Enter on it.
	/// </summary>
	public Action<string> OnFileActivated { get; set; }

	/// <summary>
	/// Last picked file. Selecting a folder moves the highlight and keeps the picked path.
	/// </summary>
	public string SelectedFile
	{
		get => pickedFile;
		set
		{
			pickedFile = value;
			Highlight( FindPickedFile() );
		}
	}

	int FindPickedFile() => pickedFile is null ? -1 : Array.FindIndex( entries, e => !e.IsFolder && e.Path == pickedFile );

	void Highlight( int index )
	{
		selectedIndex = index;
		var selected = index < 0 ? null : entries[index];
		foreach ( var cell in viewport.Children )
		{
			if ( cell.GetChild( 0 ) is FileTile tile )
				tile.SetClass( "selected", tile.Entry == selected );
		}
	}

	/// <summary>
	/// Creates an empty file view in medium icon mode.
	/// </summary>
	public FileGrid()
	{
		AddClass( "filegrid" );
		AcceptsFocus = true;
		details = AddChild<ColumnView>();
		details.Rows.ItemHeight = 26;
		details.CreateRow = ( cell, value ) => MakeTile( cell, (Entry)value );
		details.AddColumn( "Name", "Name", "1fr", ( cell, value ) =>
		{
			var entry = (Entry)value;
			AddPicture( cell, entry );
			cell.Add.Label( Path.GetFileName( entry.Path ), "filename" );
		} );
		details.AddColumn( "Modified", "Date modified", "25%", ( cell, value ) => cell.Add.Label( DetailsFor( (Entry)value ).Modified?.ToString( "g" ), "file-detail" ) );
		details.AddColumn( "Type", "Type", "16%", ( cell, value ) => cell.Add.Label( TypeName( (Entry)value ), "file-detail" ) );
		details.AddColumn( "Size", "Size", "12%", ( cell, value ) => cell.Add.Label( DetailsFor( (Entry)value ).Size?.FormatBytes(), "file-detail" ), "right" );
		details.AddEventListener( "onsort", e =>
		{
			if ( e.Value is TableSort sort ) SetSort( Enum.Parse<FileSortColumn>( sort.Column ), sort.Descending );
		} );
		empty = Add.Label( "No matching files", "empty" );
		CreateViewport();
	}

	void CreateViewport()
	{
		if ( viewport == details.Rows )
		{
			viewport.Clear();
		}
		else
		{
			viewport?.Delete( true );
		}
		details.Style.Display = View == FileViewMode.Details ? DisplayMode.Flex : DisplayMode.None;
		if ( View == FileViewMode.Details )
		{
			viewport = details.Rows;
		}
		else if ( View == FileViewMode.Content )
		{
			viewport = AddChild( new VirtualList { ItemHeight = 54 } );
			viewport.AddClass( "rows" );
		}
		else
		{
			var size = View switch
			{
				FileViewMode.ExtraLargeIcons => new Vector2( 170, 156 ),
				FileViewMode.LargeIcons => new Vector2( 116, 100 ),
				FileViewMode.MediumIcons => new Vector2( 90, 76 ),
				FileViewMode.SmallIcons => new Vector2( 130, 30 ),
				FileViewMode.List => new Vector2( 184, 24 ),
				_ => new Vector2( 200, 56 )
			};
			if ( ShowGroups )
			{
				viewport = AddChild( new GroupedTileView { ItemSize = size } );
			}
			else
			{
				var grid = AddChild( new VirtualGrid { ItemSize = size } );
				grid.Layout.ScaleUp = false;
				viewport = grid;
			}
		}

		viewport.AddClass( "files" );
		if ( viewport != details.Rows ) viewport.OnCreateCell = CreateTile;
		viewport.HandleWheel = ChangeViewWithWheel;
		ApplyOrder();
	}

	/// <summary>
	/// Replaces the entries while preserving the picked file.
	/// </summary>
	public void SetEntries( IEnumerable<string> folders, IEnumerable<string> files )
	{
		var previous = selectedIndex < 0 ? null : entries[selectedIndex];
		metadata.Clear();
		entries = folders.Select( path => new Entry( path, true ) ).Concat( files.Select( path => new Entry( path, false ) ) ).ToArray();
		ApplyOrder( previous, true );
		empty.Style.Display = entries.Length == 0 ? DisplayMode.Flex : DisplayMode.None;
	}

	readonly Dictionary<Entry, (long? Size, DateTime? Modified)> metadata = new();

	(long? Size, DateTime? Modified) DetailsFor( Entry entry )
	{
		if ( !metadata.TryGetValue( entry, out var result ) )
			metadata[entry] = result = GetDetails?.Invoke( entry.Path, entry.IsFolder ) ?? default;
		return result;
	}

	FileTile MakeTile( Panel cell, Entry entry )
	{
		var tile = cell.AddChild( new FileTile( entry ) );
		tile.SetClass( "selected", selectedIndex >= 0 && entry == entries[selectedIndex] );
		bool horizontal = View >= FileViewMode.SmallIcons;
		tile.SetClass( "horizontal", horizontal );
		tile.SetClass( "icon-tile", !horizontal );
		return tile;
	}

	void AddPicture( Panel parent, Entry entry )
	{
		var picture = parent.Add.Panel( "picture" );
		var iconSize = View switch
		{
			FileViewMode.ExtraLargeIcons => 128,
			FileViewMode.LargeIcons => 72,
			FileViewMode.MediumIcons => 48,
			FileViewMode.Tiles or FileViewMode.Content => 36,
			FileViewMode.SmallIcons => 22,
			_ => 16
		};
		picture.Style.Width = iconSize;
		picture.Style.Height = iconSize;

		var texture = entry.IsFolder ? null : GetThumbnail?.Invoke( entry.Path );
		if ( texture.IsValid() )
		{
			picture.AddChild( new Image { Texture = texture } );
		}
		else
		{
			var icon = picture.Add.Icon( entry.IsFolder ? "folder" : "description", entry.IsFolder ? "folder-icon" : "file-icon" );
			icon.Style.FontSize = iconSize;
		}
	}

	void CreateTile( Panel cell, object value )
	{
		var entry = (Entry)value;
		var tile = MakeTile( cell, entry );
		AddPicture( tile, entry );
		var caption = View is FileViewMode.Tiles or FileViewMode.Content ? tile.Add.Panel( "caption" ) : tile;
		caption.Add.Label( Path.GetFileName( entry.Path ), "filename" );
		if ( View == FileViewMode.Tiles )
		{
			caption.Add.Label( TypeName( entry ), "filename muted" );
		}
		else if ( View == FileViewMode.Content )
		{
			var (size, modified) = DetailsFor( entry );
			caption.Add.Label( string.Join( "   ·   ", new[] { TypeName( entry ), modified?.ToString( "g" ), size?.FormatBytes() }.Where( s => !string.IsNullOrEmpty( s ) ) ), "filename muted" );
		}
	}

	void SelectItem( int index )
	{
		if ( index == selectedIndex ) return;
		Highlight( index );
		if ( index < 0 || entries[index].IsFolder ) return;
		pickedFile = entries[index].Path;
		OnFilePicked?.Invoke( pickedFile );
	}

	void Activate( Entry entry )
	{
		if ( entry.IsFolder )
		{
			OnFolderOpened?.Invoke( entry.Path );
		}
		else
		{
			OnFileActivated?.Invoke( entry.Path );
		}
	}

	static FileTile TileAt( MousePanelEvent e ) => e.Target.AncestorsAndSelf.OfType<FileTile>().FirstOrDefault();

	protected override void OnClick( MousePanelEvent e )
	{
		if ( e.Button != "mouseleft" || e.Target.AncestorsAndSelf.OfType<TableHead>().Any() ) return;
		Focus();
		SelectItem( Array.IndexOf( entries, TileAt( e )?.Entry ) );
		e.StopPropagation();
	}

	protected override void OnDoubleClick( MousePanelEvent e )
	{
		if ( e.Button != "mouseleft" || TileAt( e ) is not { } tile ) return;
		e.StopPropagation();
		Activate( tile.Entry );
	}

	protected override void OnRightClick( MousePanelEvent e )
	{
		e.StopPropagation();
		Focus();
		if ( TileAt( e ) is { } tile ) SelectItem( Array.IndexOf( entries, tile.Entry ) );
		menu?.Close();
		menu = new Menu();
		var views = menu.AddMenu( "View", "grid_view" );
		foreach ( var mode in Enum.GetValues<FileViewMode>() )
		{
			var option = views.AddOption( ViewNames[(int)mode], () => View = mode );
			option.Checked = View == mode;
			option.Shortcut = $"Ctrl+Shift+{(int)mode + 1}";
		}

		AddOrderingMenus( menu );
		menu.Closed += closed =>
		{
			if ( menu == closed ) menu = null;
			closed.Delete( true );
		};
		menu.Open( this, Popup.PositionMode.UnderMouse );
	}

	bool ChangeViewWithWheel( Vector2 delta )
	{
		if ( delta.y == 0 || UISystem?.Input.WheelModifiers.Contains( KeyboardModifiers.Ctrl ) != true ) return false;
		wheelRemainder -= delta.y;
		var steps = (int)wheelRemainder;
		wheelRemainder -= steps;
		var index = Array.IndexOf( WheelOrder, View );
		View = WheelOrder[Math.Clamp( index + steps, 0, WheelOrder.Length - 1 )];
		return true;
	}

	/// <summary>
	/// Changes layout with Ctrl and the mouse wheel over the header or background.
	/// </summary>
	public override void OnMouseWheel( Vector2 value )
	{
		if ( !ChangeViewWithWheel( value ) ) base.OnMouseWheel( value );
	}

	/// <summary>
	/// Arrow keys, Home and End select entries. Enter opens the selection.
	/// Ctrl+Shift+1 through Ctrl+Shift+8 choose a layout.
	/// </summary>
	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( e.HasCtrl && e.HasShift && !e.HasAlt && e.Button is [>= '1' and <= '8'] )
		{
			Focus();
			View = (FileViewMode)(e.Button[0] - '1');
			e.StopPropagation = true;
			return;
		}
		if ( !e.HasCtrl && !e.HasAlt && !e.HasShift && entries.Length > 0 )
		{
			if ( e.Button == "enter" && selectedIndex >= 0 )
			{
				e.StopPropagation = true;
				Activate( entries[selectedIndex] );
				return;
			}

			var columns = viewport is VirtualGrid grid ? Math.Max( 1, grid.Layout.Columns ) : 1;
			int target = e.Button switch
			{
				"home" => 0,
				"end" => entries.Length - 1,
				"left" => selectedIndex - 1,
				"right" => selectedIndex + 1,
				"up" when viewport is GroupedTileView groups => groups.AdjacentRow( selectedIndex, -1 ),
				"down" when viewport is GroupedTileView groups => groups.AdjacentRow( selectedIndex, 1 ),
				"up" => selectedIndex - columns,
				"down" => selectedIndex < 0 ? 0 : selectedIndex + columns,
				_ => int.MinValue
			};
			if ( target != int.MinValue )
			{
				e.StopPropagation = true;
				SelectItem( Math.Clamp( target, 0, entries.Length - 1 ) );
				revealSelection = true;
				return;
			}
		}
		base.OnButtonTyped( e );
	}

	/// <summary>
	/// Scrolls keyboard selections into view once the current layout has measured its cells.
	/// </summary>
	public override void Tick()
	{
		base.Tick();
		if ( !revealSelection || selectedIndex < 0 || viewport.NeedsRebuild || viewport.Box.RectInner.Height <= 0 ) return;
		revealSelection = false;
		var rect = viewport switch
		{
			GroupedTileView groups => groups.TileRect( selectedIndex ),
			VirtualGrid grid => grid.Layout.GetPosition( selectedIndex ),
			_ => ((VirtualList)viewport).Layout.GetPosition( selectedIndex )
		};
		var top = viewport.ScrollOffset.y;
		var height = viewport.Box.RectInner.Height;
		var y = Math.Min( rect.Top * viewport.ScaleToScreen, Math.Max( top, rect.Bottom * viewport.ScaleToScreen - height ) );
		viewport.ScrollTo( viewport.ScrollOffset.WithY( y ) );
	}

	/// <summary>
	/// Closes an open context menu when its file view is removed.
	/// </summary>
	public override void OnDeleted()
	{
		menu?.Close();
		base.OnDeleted();
	}

	sealed class FileTile : TableRow
	{
		internal Entry Entry { get; }

		internal FileTile( Entry entry )
		{
			Entry = entry;
			Tooltip = entry.Path;
			AddClass( "filetile" );
		}
	}
}
