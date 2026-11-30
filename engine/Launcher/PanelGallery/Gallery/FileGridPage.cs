namespace Sandbox.PanelGallery;

sealed class FileGridPage : GalleryPage
{
	internal FileGridPage() : base( "File Grid", "Right-click to change the view, sort order, or grouping. In Details, click a heading to sort or drag it to move the column." )
	{
		var row = Case( "Files and folders" );
		row.Style.Set( "height: 360px; align-items: stretch; flex-wrap: nowrap;" );
		var grid = row.AddChild<FileGrid>();
		var source = new FileSystemBrowserSource( Sandbox.FileSystem.Mounted );
		grid.GetDetails = source.GetDetails;
		var output = Output();
		void Show( string path )
		{
			grid.SetEntries( source.GetFolders( path ).Order(), source.GetFiles( path, false ).Order() );
			output.Text = $"/{path}";
		}
		grid.OnFolderOpened = Show;
		grid.OnFilePicked = path => output.Text = path;
		grid.OnFileActivated = path => output.Text = $"Opened /{path}";
		var paths = Case( "Open a folder" );
		paths.AddChild( new Sandbox.UI.Button( "Configuration", () => Show( "cfg" ) ) );
		paths.AddChild( new Sandbox.UI.Button( "Fonts", () => Show( "fonts" ) ) );
		Show( "cfg" );
	}
}
