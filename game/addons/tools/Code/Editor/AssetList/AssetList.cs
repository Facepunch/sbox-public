using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace Editor;

/// <summary>
/// Displays a list of assets, set by <see cref="BaseItemWidget.SetItems"/>. They should be either <see cref="Asset"/> or <see cref="DirectoryInfo"/>.
/// </summary>
public partial class AssetList : ListView, AssetSystem.IEventListener
{
	/// <summary>
	/// Link to the owning browser, if we have one.
	/// </summary>
	public IBrowser Browser { get; set; }

	internal bool SingleColumnMode { get; set; }
	internal bool FullPathMode
	{
		get => _fullPathMode;
		set
		{
			_fullPathMode = value;
			ParentListHeader.SetColumnVisible( "Path", _fullPathMode );
		}
	}

	private bool _fullPathMode = false;
	private ListHeader ParentListHeader;

	/// <summary>
	/// Selection has been changed
	/// </summary>
	public Action<IEnumerable<IAssetListEntry>> OnHighlight;

	/// <summary>
	/// Called when the viewmode has been modified via user input
	/// </summary>
	public Action OnViewModeChanged;

	/// <summary>
	/// What to say when there's nothing in it. Null says nothing.
	/// </summary>
	internal Func<string> GetEmptyNote { get; set; }

	protected override void OnPaint()
	{
		base.OnPaint();

		if ( GetEmptyNote is null || Items.Any() ) return;
		if ( GetEmptyNote() is { } note ) EmptyNote.Paint( LocalRect, note );
	}

	public AssetList( Widget parent ) : base( parent )
	{
		ItemSelected = ( a ) =>
		{
			if ( a is not IAssetListEntry entry )
				return;

			entry.OnClicked( this );
		};

		OnSelectionChanged = ( object[] a ) =>
		{
			OnHighlight?.Invoke( a.OfType<IAssetListEntry>() );
		};

		ItemActivated = ( a ) =>
		{
			if ( a is not IAssetListEntry entry )
				return;

			entry.OnDoubleClicked( this );
		};

		ItemDrag = ( a ) =>
		{
			if ( a is PackageEntry pe )
			{
				var package = pe.Package;

				a = AssetSystem.GetCloudDragPath( package.FullIdent ) is { } path
					? AssetSystem.FindByPath( path )
					: null;

				if ( a == null )
				{
					var drag = new Drag( this );
					drag.Data.Url = new Uri( package.Url );
					drag.Execute();
					return true;
				}
				else if ( a is Asset asset )
				{
					var drag = new Drag( this );
					drag.Data.Text = asset.RelativePath;
					drag.Data.Url = new System.Uri( asset.AbsolutePath );
					drag.Execute();
					return true;
				}
			}

			if ( a is AssetEntry ae )
			{
				var asset = ae.Asset;
				var drag = new Drag( this );

				if ( asset == null )
				{
					drag.Data.Text = ae.FileInfo.FullName;
					drag.Data.Url = new System.Uri( ae.FileInfo.FullName );
				}
				else
				{
					drag.Data.Text = asset.RelativePath;
					drag.Data.Url = new System.Uri( asset.AbsolutePath );
				}

				// Add the other selected assets too..
				foreach ( var item in SelectedItems.OfType<AssetEntry>() )
				{
					if ( string.Equals( ae.AbsolutePath, item.AbsolutePath, StringComparison.OrdinalIgnoreCase ) )
						continue;

					drag.Data.Text += "\n" + item.FileInfo.FullName;
				}

				drag.Execute();

				return true;
			}

			if ( a is DirectoryEntry de )
			{
				var directory = de.DirectoryInfo;

				var drag = new Drag( this );
				drag.Data.Url = new Uri( directory.FullName );
				drag.Execute();

				return true;
			}

			return false;
		};

		ItemContextMenu = OpenItemContextMenu;
		BodyContextMenu = () =>
		{
			if ( Browser?.CurrentLocation != null )
				OpenFolderContextMenu( Browser.CurrentLocation.Path, true );
		};

		ItemScrollEnter = OnItemScrollEnter;
		ItemScrollExit = OnItemScrollExit;

		ItemHoverEnter = OnItemHoverEnter;
		ItemHoverLeave = OnItemHoverExit;

		SetListMode();

		MultiSelect = true;
		FocusMode = FocusMode.TabOrClick;
		Margin = new Margin( 4 );

		ParentListHeader = Parent.GetDescendants<ListHeader>().FirstOrDefault();
	}

	protected override void OnShortcutPressed( KeyEvent e )
	{
	}

	/// <summary>
	/// Switch the asset list to show icons.
	/// </summary>
	/// <param name="iconWidth">Size of the icons. Good values are 64,128,196.</param>
	/// <param name="iconHeight">Size of the icons. Good values are 64,128,196.</param>
	public void SetIconMode( int iconWidth, int iconHeight )
	{
		ItemSize = new Vector2( iconWidth, iconHeight );
		ItemPaint = PaintIconMode;
		ItemSpacing = 8;
		ItemAlign = Align.FlexStart;
		Margin = new Margin( 10, 10, 16, 10 );
	}

	/// <summary>
	/// Switch the asset list to list mode.
	/// </summary>
	public void SetListMode()
	{
		ItemSize = new Vector2( 0, Theme.RowHeight );
		ItemPaint = PaintListItem;
		ItemSpacing = 0;
		ItemAlign = Align.Stretch;
		Margin = new Margin( 4 );
	}

	void SetStatusText( string msg )
	{
		Widget window = GetWindow();
		if ( window is Window win && win.StatusBar.IsValid() )
		{
			win.StatusBar.ShowMessage( msg, 0 );
		}
	}
	protected override void OnScrollChanged()
	{
		base.OnScrollChanged();
		if ( VerticalScrollbar.Value == VerticalScrollbar.Maximum )
		{
			Browser?.LoadMore();
		}
	}

	private void OnItemHoverEnter( object item )
	{
		if ( item is not IAssetListEntry entry )
			return;

		SetStatusText( entry.GetStatusText() );
	}

	private void OnItemHoverExit( object item )
	{
		SetStatusText( "" );
	}

	private void OnItemScrollEnter( object item )
	{
		if ( item is not IAssetListEntry entry )
			return;

		if ( ViewMode is AssetListViewMode.List )
			return;

		entry.OnScrollEnter();
	}
	private void OnItemScrollExit( object item )
	{
		if ( item is not IAssetListEntry entry )
			return;

		if ( ViewMode is AssetListViewMode.List )
			return;

		entry.OnScrollExit();
	}

	void SetIconMode( int width ) => SetIconMode( width, (int)AssetTile.HeightOf( width ) );

	private void PaintIconMode( VirtualWidget item )
	{
		if ( item.Object is not IAssetListEntry entry )
			return;

		var tile = item.Rect;
		var selected = Paint.HasSelected || Paint.HasPressed;
		var hovered = !selected && (Paint.HasMouseOver || item.Dropping);

		Paint.Antialiasing = true;

		// A folder has nothing behind it until it's pointed at
		var folder = entry is DirectoryEntry;
		if ( !folder ) AssetTile.DrawBody( tile, selected, hovered );
		else if ( selected || hovered )
		{
			Paint.ClearPen();
			Paint.SetBrush( selected ? Theme.SelectedBackground : Theme.HeaderBackground );
			Paint.DrawRect( tile, Theme.ControlRadius );
		}

		entry.DrawBackground( tile );
		entry.DrawIcon( AssetTile.ThumbnailRect( tile ) );
		entry.DrawText( AssetTile.TextRect( tile ) );
		entry.DrawOverlay( tile );

		if ( !folder ) AssetTile.DrawOutline( tile, selected, hovered );
	}

	public void PaintListItem( VirtualWidget item )
	{
		if ( item.Object is Action action )
		{
			action();
			return;
		}

		DrawItemBackground( item );
		SetPenColor( item );

		Paint.SetDefaultFont( 8 );

		if ( item.Object is IAssetListEntry entry )
		{
			if ( Paint.HasMouseOver ) SetStatusText( entry.GetStatusText() );
		}

		switch ( item.Object )
		{
			case DirectoryEntry directory:
				DrawDirectoryEntry( item, directory );
				break;
			case AssetEntry asset:
				DrawAssetEntry( item, asset );
				break;
			case PackageEntry package:
				DrawPackageEntry( item, package );
				break;
			case string path:
				Paint.Pen = Theme.Folder;
				DrawDefaultEntry( item, path );
				break;
			default:
				DrawDefaultEntry( item, "Untitled Entry" );
				break;
		}
	}

	private void DrawItemBackground( VirtualWidget item )
	{
		if ( Paint.HasSelected || Paint.HasPressed )
		{
			DrawSelectedBackground( item );
		}
		else if ( Paint.HasMouseOver || item.Dropping )
		{
			DrawHoverBackground( item );
		}
	}

	private void DrawSelectedBackground( VirtualWidget item )
	{
		Paint.Antialiasing = true;
		Paint.SetPen( Theme.Focus.WithAlpha( Paint.HasPressed ? 1 : 0.6f ), 1 );
		Paint.SetBrush( Theme.SelectedBackground );
		Paint.DrawRect( item.Rect.Shrink( 0.5f ), Theme.ControlRadius );
	}

	private void DrawHoverBackground( VirtualWidget item )
	{
		Paint.ClearPen();
		Paint.SetBrush( Color.White.WithAlpha( 0.06f ) );
		Paint.DrawRect( item.Rect, Theme.ControlRadius );
	}

	private void SetPenColor( VirtualWidget item )
	{
		Paint.SetPen( Paint.HasSelected || Paint.HasPressed ? Color.White : Color.White.Darken( 0.2f ) );
	}

	private void DrawDirectoryEntry( VirtualWidget item, DirectoryEntry directory )
	{
		Paint.DrawText( item.Rect.Shrink( 32, 0, 0, 0 ), directory.Name, TextFlag.LeftCenter | TextFlag.SingleLine );

		Paint.SetPen( directory.Metadata.Color );
		var icon = Paint.DrawIcon( item.Rect.Shrink( 4, 3 ), "folder", 18, TextFlag.LeftCenter );
		FolderMark.Paint( icon.Shrink( 0, 1, 0, 0 ), directory.Mark, 9 );
	}

	private void DrawAssetEntry( VirtualWidget item, AssetEntry asset )
	{
		var columns = new Dictionary<string, string>
		{
			{ "Name", FullPathMode ? asset.Asset?.RelativePath : asset.Name },
			{ "Date", FormatDateTime( asset.LastModified ) },
			{ "Type", asset.TypeName },
			{ "Size", asset.Size?.SizeFormat() },
			{ "Path", asset.Asset?.RelativePath }
		};

		if ( FullPathMode )
		{
			columns["Name"] = asset.Name;
			columns["Path"] = Path.GetDirectoryName( asset.Asset?.RelativePath );
		}

		DrawColumns( item, columns );
		DrawAssetIcon( item, asset );
	}

	private static string _dateTimeFormat;

	/// <summary>
	/// Get normalised DateTime string that keeps the system date format
	/// </summary>
	private static string FormatDateTime( DateTime? timestamp )
	{
		if ( timestamp is not DateTime dt )
			return "";

		CultureInfo culture = CultureInfo.CurrentCulture;
		if ( _dateTimeFormat is null )
		{
			string datePattern = culture.DateTimeFormat.ShortDatePattern;
			datePattern = Regex.Replace( datePattern, @"(?<!d)d(?!d)", "dd" );
			datePattern = Regex.Replace( datePattern, @"(?<!M)M(?!M)", "MM" );
			datePattern = Regex.Replace( datePattern, @"(?<!y)y{1,2}(?!y)", "yyyy" );

			string timePattern = culture.DateTimeFormat.ShortTimePattern;
			timePattern = Regex.Replace( timePattern, @"(?<!h)h(?!h)", "hh" );
			timePattern = Regex.Replace( timePattern, @"(?<!H)H(?!H)", "HH" );
			timePattern = Regex.Replace( timePattern, @"(?<!m)m(?!m)", "mm" );

			_dateTimeFormat = $"{datePattern} {timePattern}";
		}

		return dt.ToString( _dateTimeFormat, culture );
	}

	private void DrawColumns( VirtualWidget item, Dictionary<string, string> columns )
	{
		int columnCount = SingleColumnMode ? 1 : columns.Count();

		var defaultColWidth = item.Rect.Width / columnCount;
		var textRect = item.Rect;
		int i = 0;
		foreach ( var col in columns )
		{
			// Hide the column if we have a header and the column isn't visible
			if ( ParentListHeader is not null && !ParentListHeader.IsColumnVisible( col.Key ) )
				continue;

			// Get the width of the column from the header if we have one, otherwise split equally
			string text = col.Value;
			var colWidth = ParentListHeader?.GetColumnWidth( col.Key ) ?? defaultColWidth;
			textRect.Right = textRect.Left + colWidth;
			if ( col.Key == "Name" )
			{
				// Leave space for the icon
				textRect.Left += 32;
				colWidth -= 32;
			}

			Paint.DrawText( textRect, text, TextFlag.LeftCenter | TextFlag.SingleLine );
			textRect.Left += colWidth + 4;
			i++;
		}
	}

	private void DrawAssetIcon( VirtualWidget item, AssetEntry asset )
	{
		var iconRect = item.Rect.Shrink( 4, 4 );
		iconRect.Width = iconRect.Height = 16;
		Paint.Draw( iconRect, asset.IconSmall );
	}

	private void DrawPackageIcon( VirtualWidget item, PackageEntry package )
	{
		var iconRect = item.Rect.Shrink( 4, 4 );
		iconRect.Width = iconRect.Height = 16;
		Paint.Draw( iconRect, package.Thumb, borderRadius: 2 );
	}

	private void DrawPackageEntry( VirtualWidget item, PackageEntry package )
	{
		var columns = new Dictionary<string, string>
		{
			{ "Name", package.Name },
			{ "Author", package.Author },
			{ "Date", package.Date },
			{ "Type", package.TypeName }
		};

		DrawColumns( item, columns );
		DrawPackageIcon( item, package );
	}

	private void DrawWarningIcon( VirtualWidget item )
	{
		var warningRect = item.Rect.Shrink( 3 );
		warningRect.Left += 13;
		warningRect.Size = 16;
		Paint.DrawIcon( warningRect, "warning", 16 );
	}

	private void DrawDefaultEntry( VirtualWidget item, string name )
	{
		Paint.SetDefaultFont( 8 );
		Paint.DrawText( item.Rect.Shrink( 42, 0 ), name, TextFlag.LeftCenter | TextFlag.SingleLine );
	}

	private AssetListViewMode _viewMode;

	/// <summary>
	/// Current view mode.
	/// </summary>
	public AssetListViewMode ViewMode
	{
		set
		{
			_viewMode = value;

			if ( ParentListHeader is not null )
			{
				ParentListHeader.Visible = _viewMode == AssetListViewMode.List;
			}

			switch ( _viewMode )
			{
				case AssetListViewMode.List:
					SetListMode();
					return;
				case AssetListViewMode.SmallIcons:
					SetIconMode( 72 );
					return;
				case AssetListViewMode.MediumIcons:
					SetIconMode( 104 );
					return;
				case AssetListViewMode.LargeIcons:
					SetIconMode( 136 );
					return;
			}
		}
		get => _viewMode;
	}

	protected override void OnMouseWheel( WheelEvent e )
	{
		if ( e.HasCtrl )
		{
			var d = e.Delta > 0 ? 1 : -1;
			var lastViewMode = ViewMode;

			if ( d == 1 && ViewMode == AssetListViewMode.LargeIcons )
				ViewMode = AssetListViewMode.List;
			else if ( d == -1 && ViewMode == AssetListViewMode.List )
				ViewMode = AssetListViewMode.LargeIcons;
			else
				ViewMode += d;

			e.Accept();
			OnViewModeChanged?.Invoke();
			return;
		}

		base.OnMouseWheel( e );
	}

	protected override void OnMousePress( MouseEvent e )
	{
		if ( e.LeftMouseButton && GetItemAt( e.LocalPosition ) is null )
		{
			UnselectAll();
			Update();
		}

		base.OnMousePress( e );
	}

	void BuildAllIcons()
	{
		foreach ( var item in Items.OfType<Asset>() )
		{
			item.GetAssetThumb();
		}
	}

	void RecompileAllAssets()
	{
		foreach ( var item in Items.OfType<Asset>() )
		{
			item.Compile( true );
		}
	}


	[Shortcut( "editor.rename", "F2" )]
	public void RenameAsset()
	{
		if ( SelectedItems.FirstOrDefault() is IAssetListEntry entry )
		{
			OpenRenameFlyout( entry );
		}
	}

	[Shortcut( "editor.delete", "DEL" )]
	void DeleteAsset()
	{
		var items = SelectedItems.ToList();
		if ( items.Count() < 1 )
			return;

		var deleteMessage = "these items";
		if ( items.Count == 1 )
		{
			var firstItem = items.First();
			if ( firstItem is AssetEntry assetEntry )
			{
				// Get only the file name + extension, no folders
				var fileName = assetEntry.AbsolutePath ?? assetEntry.FileInfo.Name;

				deleteMessage = $"\"{fileName.Substring( fileName.LastIndexOf( '/' ) + 1 )}\"";
			}
			else if ( firstItem is DirectoryEntry directoryEntry )
			{
				deleteMessage = $"folder \"{directoryEntry.DirectoryInfo.Name}\"";
			}
		}
		var confirm = new PopupWindow(
			$"Deleting {items.Count()} items...",
			$"Are you sure you wish to delete {deleteMessage}?\nEVERYTHING including recursive directories and files will be moved to your Recycle Bin.", "No",
			new Dictionary<string, Action>() { { "Yes", () => {
				foreach ( var item in items )
				{
					if ( item is DirectoryEntry directoryEntry )
					{
						DeleteDirectory( directoryEntry.DirectoryInfo.FullName );
					}
					else if ( item is AssetEntry entry )
					{
						entry.Delete();
					}
				}

				Refresh();
		} } }
		);

		confirm.Show();
	}

	/// <summary>
	/// Ask for confirmation, then delete a folder and everything in it.
	/// </summary>
	internal static void ConfirmDeleteFolder( DirectoryInfo directory, Action onDeleted = null )
	{
		var destination = OperatingSystem.IsWindows() ? "moved to your Recycle Bin" : "permanently deleted";

		var confirm = new PopupWindow(
			"Deleting 1 items...",
			$"Are you sure you wish to delete folder \"{directory.Name}\"?\nEVERYTHING including recursive directories and files will be {destination}.", "No",
			new Dictionary<string, Action>() { { "Yes", () => {
				if ( DeleteDirectory( directory.FullName ) )
					onDeleted?.Invoke();
			} } }
		);

		confirm.Show();
	}

	/// <summary>
	/// Sends a folder to the Recycle Bin on Windows, other platforms don't have one so it's deleted outright.
	/// </summary>
	static bool DeleteDirectory( string path )
	{
		if ( OperatingSystem.IsWindows() )
			EditorUtility.SendToRecycleBin( path );
		else
			System.IO.Directory.Delete( path, true );

		if ( System.IO.Directory.Exists( path ) )
		{
			Log.Warning( $"Couldn't delete folder {path}" );
			return false;
		}

		return true;
	}

	[Shortcut( "editor.duplicate", "CTRL+D" )]
	void DuplicateAsset()
	{
		foreach ( var item in SelectedItems )
		{
			if ( item is IAssetListEntry entry )
				entry.Duplicate();
		}
	}

	public static void Duplicate( Asset asset )
	{
		Action<string> CreateNew = ( string s ) =>
		{
			EditorUtility.CopyAsset( asset, s, overwrite: true, rebuildFromSource: true );

			var copy = AssetSystem.RegisterFile( s );
			MainAssetBrowser.Instance?.Local.UpdateAssetList();
			MainAssetBrowser.Instance?.Local.FocusOnAsset( copy );
			EditorUtility.InspectorObject = copy;
		};

		var fd = new FileDialog( null );
		fd.Title = $"Duplicate {asset.Name}";
		fd.Directory = Path.GetDirectoryName( asset.AbsolutePath );
		fd.DefaultSuffix = $".{asset.AssetType.FileExtension}";
		fd.SelectFile( $"untitled.{asset.AssetType.FileExtension}" );
		fd.SetFindFile();
		fd.SetModeSave();
		fd.SetNameFilter( $"{asset.AssetType.FriendlyName} (*.{asset.AssetType.FileExtension})" );

		if ( !fd.Execute() )
			return;

		CreateNew( fd.SelectedFile );
	}

	void AssetSystem.IEventListener.OnAssetThumbGenerated( Asset asset )
	{
		Rebuild();
	}


	[Event( "folder.metadata.changed" )]
	void OnFolderMetadataChanged( string directory )
	{
		var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		if ( Browser?.CurrentLocation is DiskLocation location && string.Equals( Directory.GetParent( directory )?.FullName, location.Path, comparison ) )
			Refresh();
	}

	[Event( "assetsystem.newfolder" )]
	void Refresh()
	{
		Browser?.UpdateAssetList();
	}

	public override void OnDragHover( DragEvent ev )
	{
		base.OnDragHover( ev );

		ev.Action = DropAction.Ignore;

		if ( Browser.CurrentLocation == null )
			return;

		if ( !Directory.Exists( Browser.CurrentLocation.Path ) )
			return;

		if ( ev.HasCtrl )
			ev.Action = DropAction.Copy;
		else
			ev.Action = DropAction.Move;
	}

	bool hasJustMoved = false;

	private void OnDrop( DragEvent ev, string directory )
	{
		ev.Action = ev.HasCtrl ? DropAction.Copy : DropAction.Move;
		if ( ev.Action == DropAction.Move && Browser.ShowRecursiveFiles )
			return;

		foreach ( var file in ev.Data.Files )
		{
			if ( directory.ToLowerInvariant() == file.ToLowerInvariant() ) continue;

			var asset = AssetSystem.FindByPath( file );

			if ( asset == null )
			{
				if ( !System.IO.Path.Exists( file ) ) continue;
				// This isn't an asset so just copy the file in directly
				var destinationFile = System.IO.Path.Combine( directory, System.IO.Path.GetFileName( file ) );

				if ( System.IO.Directory.Exists( file ) )
				{
					if ( Browser.CurrentLocation.Path == directory ) continue;
					// Move Directory
					EditorUtility.RenameDirectory( file, destinationFile );
				}
				else
				{
					AssetBrowser.DropFile( file, destinationFile, ev.Action );
				}
			}
			else
			{
				if ( asset.IsDeleted ) continue;
				if ( ev.HasCtrl ) EditorUtility.CopyAssetToDirectory( asset, directory );
				else EditorUtility.MoveAssetToDirectory( asset, directory );
			}
		}

		Refresh();
	}

	private void OnDropGameObject( DragEvent ev )
	{
		if ( Browser?.CurrentLocation == null ) return;
		if ( ev.Data.Object is not GameObject[] gos ) return;

		bool assetListRequiresRefresh = false;

		foreach ( GameObject target in gos )
		{
			var location = Path.Combine( Browser.CurrentLocation.Path, $"{target.Name}.prefab" );

			if ( AssetSystem.FindByPath( location ) != null )
			{
				Log.Warning( "A prefab already exists at " + location );
				continue;
			}

			GameObject prefabRoot;
			if ( SceneEditorSession.Resolve( target ) is SceneEditorSession session )
			{
				prefabRoot = session.ConvertToPrefab( [target], location );
			}
			else
			{
				using var scene = target.Scene.Push();
				prefabRoot = EditorUtility.Prefabs.ConvertGameObjectToPrefab( target, location );
			}

			if ( prefabRoot is not null )
				EditorUtility.InspectorObject = prefabRoot;

			assetListRequiresRefresh = true;
		}

		if ( !assetListRequiresRefresh ) return;

		Refresh();
	}

	public override void OnDragDrop( DragEvent ev )
	{
		base.OnDragDrop( ev );

		if ( ev.Data.Object is GameObject[] )
		{
			OnDropGameObject( ev );
			return;
		}

		if ( !ev.Data.HasFileOrFolder )
			return;

		if ( hasJustMoved )
		{
			hasJustMoved = false;
			return;
		}

		if ( Browser.CurrentLocation != null && Directory.Exists( Browser.CurrentLocation.Path ) )
		{
			OnDrop( ev, Browser.CurrentLocation.Path );
		}
	}

	protected override void OnDropOnItem( DragEvent ev, VirtualWidget item )
	{
		if ( !ev.Data.HasFileOrFolder )
			return;

		if ( item.Object is not DirectoryEntry dirInfo )
			return;

		// User dropped onto a folder, so we want to move into that instead
		var directory = dirInfo.DirectoryInfo.FullName;
		OnDrop( ev, directory );

		// Prevent OnDragDrop from trying to move the files again
		hasJustMoved = true;
		return;
	}

	protected override void OnDragHoverItem( DragEvent ev, VirtualWidget item )
	{
		ev.Action = DropAction.Ignore;

		if ( !ev.Data.HasFileOrFolder )
			return;

		if ( item.Object is not DirectoryEntry )
			return;

		ev.Action = ev.HasCtrl ? DropAction.Copy : DropAction.Move;
	}

	[Shortcut( "editor.select-all", "CTRL+A" )]
	void ShortcutSelectAll()
	{
		SelectAll();
	}

	protected override IEnumerable<object> FindItemsThatStartWith( string text )
	{
		var entries = Items.OfType<IAssetListEntry>();
		return entries.Where( x => x.Name.StartsWith( text, StringComparison.OrdinalIgnoreCase ) );
	}
}
