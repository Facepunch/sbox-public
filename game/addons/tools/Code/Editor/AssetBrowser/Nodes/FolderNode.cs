using System.IO;

namespace Editor;

partial class FolderNode : TreeNode<LocalAssetBrowser.Location>
{
	public override string Name => Value.Name;
	public string Icon { get; set; }
	public bool TitleCase { get; set; } = false;

	public bool IsPresent { get; private set; } = true;

	FolderMetadata Metadata;

	public FolderNode( LocalAssetBrowser.Location location ) : base( location )
	{
		Icon = location.Icon;

		IsPresent = Value.IsValid();

		if ( location is DiskLocation && IsPresent )
		{
			Metadata = FolderMetadata.Load( location.Path );

			// Watched for as long as this node is alive - DirectoryWatcher holds us weakly, so
			// there's nothing here to keep hold of or clean up
			DirectoryWatcher.Watch( location.Path, this );
		}
	}

	[Event( "folder.metadata.changed" )]
	void OnMetadataChanged( string directory )
	{
		var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
		if ( Value is not DiskLocation || !string.Equals( Value.Path, directory, comparison ) ) return;

		Metadata = FolderMetadata.Load( directory );
		TreeView?.Update();
	}

	protected override void BuildChildren()
	{
		Clear();

		foreach ( var dir in Value.GetDirectories().OrderBy( x => x.Name ) )
		{
			AddItem( CreateChildFor( dir ) );
		}
	}

	protected virtual TreeNode CreateChildFor( LocalAssetBrowser.Location dir ) => new FolderNode( dir );

	public override void OnPaint( VirtualWidget item )
	{
		PaintSelection( item );

		var rect = item.Rect;

		Paint.SetPen( Metadata?.Color ?? Theme.Yellow );
		var iconRect = Paint.DrawIcon( rect, Icon, 18, TextFlag.LeftCenter );

		var contentsIcon = string.IsNullOrEmpty( Metadata?.Icon ) ? Value.ContentsIcon : Metadata.Icon;
		if ( contentsIcon is not null )
		{
			Paint.SetPen( Metadata?.Color ?? Theme.Yellow );
			Paint.DrawIcon( iconRect.Shrink( 0, 1, 0, 0 ), contentsIcon, 9, TextFlag.Center );
		}

		rect.Left += 24;

		Paint.SetPen( IsPresent ? Theme.Text : Theme.TextDisabled );
		Paint.SetDefaultFont();
		Paint.DrawText( rect, TitleCase ? Name.ToTitleCase() : Name, TextFlag.LeftCenter );
	}

	public System.Action OnContextMenuOpen;

	public override bool OnContextMenu()
	{
		if ( OnContextMenuOpen != null )
		{
			OnContextMenuOpen.Invoke();
			return true;
		}

		if ( Value is DiskLocation diskLocation )
		{
			var fcm = new FolderContextMenu
			{
				Target = new DirectoryInfo( diskLocation.Path ),
				ScreenPosition = Application.CursorPosition,
				Menu = new ContextMenu( null ),
				ThisFolder = false,
				Context = this
			};

			if ( AssetLocations.CanModifyFolder( diskLocation ) )
			{
				fcm.Menu.AddOption( "Delete", "delete", () => (TreeView as AssetLocations)?.DeleteFolder( diskLocation ), "editor.delete" );
				fcm.Menu.AddOption( "Rename", "edit", () => AssetList.OpenRenameFlyout( fcm.Target, fcm.ScreenPosition ) );
				fcm.Menu.AddSeparator();
			}

			EditorEvent.Run( "folder.contextmenu", fcm );

			if ( !fcm.Menu.HasOptions )
				return true;

			fcm.Menu.OpenAt( fcm.ScreenPosition );
		}

		return true;
	}

	public override void OnDragHover( Widget.DragEvent ev )
	{

	}

	public override bool OnDragStart()
	{
		if ( Parent is null ) return false;

		var drag = new Drag( TreeView );
		drag.Data.Text = Value.Path;

		// Aggregate locations (Recents, Everything) aren't disk paths
		if ( Uri.TryCreate( Value.Path, UriKind.Absolute, out var url ) && url.IsFile )
			drag.Data.Url = url;

		drag.Execute();

		return true;
	}

	public override DropAction OnDragDrop( BaseItemWidget.ItemDragEvent e )
	{
		var dropAction = e.HasCtrl ? DropAction.Copy : DropAction.Move;
		if ( !e.IsDrop ) return dropAction;

		foreach ( var file in e.Data.Files )
		{
			if ( file.ToLowerInvariant() == Value.Path.ToLowerInvariant() ) continue;
			var asset = AssetSystem.FindByPath( file );

			if ( asset is null )
			{
				if ( !System.IO.Path.Exists( file ) ) continue;

				// This isn't an asset so just copy the file in directly
				var destinationFile = System.IO.Path.Combine( Value.Path, System.IO.Path.GetFileName( file ) );

				if ( System.IO.Directory.Exists( file ) )
				{
					// Move Directory
					EditorUtility.RenameDirectory( file, destinationFile );
				}
				else
				{
					// Move File
					if ( System.IO.Path.GetFullPath( file ) == System.IO.Path.GetFullPath( destinationFile ) )
						continue;

					if ( dropAction == DropAction.Copy )
						System.IO.File.Copy( file, destinationFile );
					else
						System.IO.File.Move( file, destinationFile );
				}
			}
			else
			{
				if ( asset.IsDeleted ) continue;
				if ( dropAction == DropAction.Copy )
					EditorUtility.CopyAssetToDirectory( asset, Value.Path );
				else
					EditorUtility.MoveAssetToDirectory( asset, Value.Path );
			}
		}

		var rootParent = Parent;
		rootParent.Dirty();

		return dropAction;
	}
}


class PinnedFolderNode : FolderNode
{
	public PinnedFolderNode( LocalAssetBrowser.Location location ) : base( location )
	{
	}

	protected override void BuildChildren()
	{
	}
}
