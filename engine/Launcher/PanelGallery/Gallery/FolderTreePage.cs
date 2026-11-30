namespace Sandbox.PanelGallery;

sealed class FolderTreePage : GalleryPage
{
	internal FolderTreePage() : base( "Folder Tree", "Expand independent roots and select a folder. Each root supplies its own icon and color." )
	{
		var row = Case( "Mounted directories" );
		row.Style.Set( "height: 360px; align-items: stretch; flex-wrap: nowrap;" );
		var tree = row.AddChild<FolderTree>();
		tree.Style.FlexGrow = 1;
		var mounted = Sandbox.FileSystem.Mounted;
		var models = new FileSystemBrowserSource( mounted.CreateSubSystem( "models" ), "Models" );
		var sounds = new FileSystemBrowserSource( mounted.CreateSubSystem( "sounds" ), "Sounds" );
		var materials = new FileSystemBrowserSource( mounted.CreateSubSystem( "materials" ), "Materials" );
		tree.GetFolderIcon = ( source, path ) =>
		{
			var (icon, tint) = source == models ? ("view_in_ar", Color.FromBytes( 106, 180, 246 ))
				: source == sounds ? ("volume_up", Color.FromBytes( 133, 205, 150 ))
				: ("layers", Color.FromBytes( 241, 192, 105 ));
			return (path.Length == 0 ? icon : "folder", tint);
		};
		tree.SetRoots( models, sounds, materials );
		var output = Output();
		tree.OnFolderSelected = path => output.Text = $"{tree.SelectedSource.RootName}/{path}";
		tree.SelectFolder( models, string.Empty );
	}
}
