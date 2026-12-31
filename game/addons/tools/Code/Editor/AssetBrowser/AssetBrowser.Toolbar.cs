
using Sandbox;

namespace Editor;

public partial class AssetBrowser : Widget
{
	void BuildToolbar( Layout toolbar, Layout searchRow )
	{
		toolbar.Spacing = 4;
		toolbar.Margin = new Sandbox.UI.Margin( 6, 6, 6, 4 );

		var add = toolbar.Add( new ToolbarButton( "Add", "add_circle" ) { IconColor = Theme.Green, ToolTip = "Make a new asset or folder here" } );
		add.MouseLeftPress = () => OpenCreateMenu( add );
		add.Bind( "Enabled" ).ReadOnly().From( () => CanCreateHere, null );

		// A picker is for choosing something, not for managing files
		if ( FilterAssetTypes is null && this is LocalAssetBrowser )
		{
			var import = toolbar.Add( new ToolbarButton( "Import", "file_download" ) { ToolTip = "Copy files into this folder" } );
			import.MouseLeftPress = ImportFiles;
			import.Bind( "Enabled" ).ReadOnly().From( () => CanCreateHere, null );

			toolbar.Add( new ToolbarButton( "Save All", "save" ) { ToolTip = "Save everything that has changes", MouseLeftPress = EditorScene.SaveAllSessions } );
		}

		var history = toolbar.Add( new Widget() );
		history.Layout = Layout.Row();
		history.OnPaintOverride = () =>
		{
			Paint.ClearPen();
			Paint.SetBrush( Theme.ControlBackground );
			Paint.DrawRect( history.LocalRect, Theme.ControlRadius );
			return true;
		};

		var back = history.Layout.Add( new ToolButton( "Back", "arrow_back", this )
		{
			MouseLeftPress = GoBack,
			Enabled = false
		} );
		back.Bind( "Enabled" ).ReadOnly().From( History.CanGoBack, null );

		var fwd = history.Layout.Add( new ToolButton( "Forward", "arrow_forward", this )
		{
			MouseLeftPress = GoForward,
			Enabled = false
		} );
		fwd.Bind( "Enabled" ).ReadOnly().From( History.CanGoForward, null );

		history.Layout.Add( new ToolButton( "Recent locations", "expand_more", this )
		{
			MouseLeftPress = () =>
			{
				var menu = new ContextMenu();
				var history = History.TakeLast( 10 ).ToArray();
				for ( int i = history.Length - 1; i >= 0; --i )
				{
					var index = History.Count - history.Length + i;
					var item = history[i];
					var isCurrent = index == History.CurrentIndex;
					var option = menu.AddOption( new Option( $"{item}" ) { Checkable = true, Checked = isCurrent } );
					option.Triggered = () =>
					{
						NavigateTo( History.GoTo( index ), false );
					};
				}
				menu.OpenAtCursor();
			},
			FixedWidth = 8
		} );

		history.Layout.AddSpacingCell( 8.0f );

		var location = toolbar.Add( new Widget() );
		location.Layout = Layout.Row();
		location.OnPaintOverride = () =>
		{
			Paint.ClearPen();
			Paint.SetBrush( Theme.ControlBackground );
			Paint.DrawRect( location.LocalRect, Theme.ControlRadius );
			return true;
		};

		var up = location.Layout.Add( new ToolButton( "Parent folder", "arrow_upward", this ) );
		up.Bind( "Enabled" ).ReadOnly().From( () => CurrentLocation?.CanGoUp() ?? false, null );
		up.MouseLeftPress = OpenParentFolder;

		location.Layout.Add( Path );

		toolbar.Add( location, 1 );

		var settings = toolbar.Add( new ToolbarButton( "Settings", "settings" ) );
		settings.MouseLeftPress = () => OpenSettingsMenu( settings.ScreenRect );

		searchRow.Spacing = 4;
		searchRow.Margin = new Sandbox.UI.Margin( 6, 0, 6, 4 );
		searchRow.Add( Search, 1 );

		var filters = searchRow.Add( new Widget() );
		filters.Layout = Layout.Row();
		filters.OnPaintOverride = () =>
		{
			Paint.ClearPen();
			Paint.SetBrush( Theme.ControlBackground );
			Paint.DrawRect( filters.LocalRect, Theme.ControlRadius );
			return true;
		};

		var flat = filters.Layout.Add( new ToolButton( "Folder View / Flat View", "folder", this ) { IconChecked = "folder_copy" } );
		flat.IsToggle = true;
		flat.Bind( "Checked" ).From( this, nameof( ShowRecursiveFiles ) );
		flat.Bind( "Enabled" ).ReadOnly().From( () => CurrentLocation is DiskLocation or MountLocation && Search.IsEmpty, null );

		ViewMode = filters.Layout.Add( new ToolButton( "View Mode\n(ctrl + mouse wheel)", "grid_view", this ) );
		ViewMode.MouseLeftPress = () =>
		{
			var menu = new ContextMenu( this );

			menu.AddOption( "List View", "view_headline", () => ViewModeType = AssetListViewMode.List );
			menu.AddOption( "Small Icons", "apps", () => ViewModeType = AssetListViewMode.SmallIcons );
			menu.AddOption( "Medium Icons", "grid_on", () => ViewModeType = AssetListViewMode.MediumIcons );
			menu.AddOption( "Large Icons", "grid_view", () => ViewModeType = AssetListViewMode.LargeIcons );

			menu.OpenAt( ViewMode.ScreenRect.BottomLeft, false );
		};
	}

	private void UpdateViewModeIcon()
	{
		if ( AssetList.ViewMode == AssetListViewMode.List ) ViewMode.Icon = "view_headline";
		if ( AssetList.ViewMode == AssetListViewMode.SmallIcons ) ViewMode.Icon = "apps";
		if ( AssetList.ViewMode == AssetListViewMode.MediumIcons ) ViewMode.Icon = "grid_on";
		if ( AssetList.ViewMode == AssetListViewMode.LargeIcons ) ViewMode.Icon = "grid_view";

		ViewMode.Update();
	}

	void OpenCreateMenu( Widget anchor ) => CreateAsset.OpenPopup( this, CurrentLocation, anchor );

	/// <summary>
	/// Whether there's a folder open that files can be made in.
	/// </summary>
	bool CanCreateHere => CurrentLocation is DiskLocation && CurrentLocation.Type is LocationType.Assets or LocationType.Code;

	/// <summary>
	/// Choose files to copy into the folder that's open.
	/// </summary>
	void ImportFiles()
	{
		var folder = CurrentLocation.Path;

		var dialog = new FileDialog( null ) { Title = "Import" };
		dialog.SetFindExistingFiles();
		dialog.SetModeOpen();
		if ( !dialog.Execute() ) return;

		foreach ( var file in dialog.SelectedFiles )
		{
			DropFile( file, System.IO.Path.Combine( folder, System.IO.Path.GetFileName( file ) ), DropAction.Copy );
		}

		UpdateAssetList();
	}
}

/// <summary>
/// A button in the asset browser's toolbar, with an icon and what it does.
/// </summary>
file sealed class ToolbarButton : Widget
{
	const float IconSize = 16;

	// Icons have space of their own around them, so there's less before one than after the text
	const float Start = 6;
	const float AfterIcon = 5;
	const float End = 8;

	readonly string _icon;
	readonly string _text;

	public Color? IconColor { get; init; }

	public ToolbarButton( string text, string icon ) : base( null )
	{
		_icon = icon;
		_text = text;
		FixedHeight = Theme.ControlHeight;
	}

	protected override Vector2 SizeHint()
	{
		Paint.SetDefaultFont();
		return new Vector2( MathF.Ceiling( Paint.MeasureText( _text ).x ) + Start + IconSize + AfterIcon + End, Theme.ControlHeight );
	}

	protected override void OnPaint()
	{
		Paint.Antialiasing = true;
		Paint.ClearPen();
		Paint.SetBrush( Theme.ControlBackground );
		Paint.DrawRect( LocalRect, Theme.ControlRadius );

		if ( Enabled ) Theme.DrawHover( LocalRect );

		var rect = LocalRect.Shrink( Start, 0, End, 0 );
		Paint.SetPen( Enabled ? IconColor ?? Theme.TextControl : Theme.TextDisabled );
		Paint.DrawIcon( rect with { Width = IconSize }, _icon, IconSize, TextFlag.Center );

		rect.Left += IconSize + AfterIcon;
		Paint.SetPen( Enabled ? Theme.TextControl : Theme.TextDisabled );
		Paint.SetDefaultFont();
		Paint.DrawText( rect, _text, TextFlag.LeftCenter | TextFlag.SingleLine );
	}
}

/// <summary>
/// How many things are in the folder and how many are selected, along the bottom of the asset browser.
/// </summary>
sealed class AssetListFooter : Widget
{
	readonly AssetList _list;
	string _text = "";

	public AssetListFooter( AssetList list ) : base( null )
	{
		_list = list;
		FixedHeight = 22;
	}

	[EditorEvent.Frame]
	void Frame()
	{
		if ( !Visible || !_list.IsValid() ) return;

		var count = _list.Items.Count();
		var selected = _list.Selection.Count;
		if ( !SetContentHash( HashCode.Combine( count, selected ), 0 ) ) return;

		_text = count == 1 ? "1 item" : $"{count:n0} items";
		if ( selected > 0 ) _text += $" ({selected:n0} selected)";
	}

	protected override void OnPaint()
	{
		Paint.SetPen( Theme.TextLight );
		Paint.SetDefaultFont();
		Paint.DrawText( LocalRect.Shrink( 10, 0 ), _text, TextFlag.LeftCenter | TextFlag.SingleLine );
	}
}
