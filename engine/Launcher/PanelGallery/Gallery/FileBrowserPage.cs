namespace Sandbox.PanelGallery;

sealed class FileBrowserPage : GalleryPage
{
	internal FileBrowserPage() : base( "File Browser", "Browse mounted files. Right-click the file pane to change its view, or hold Ctrl and scroll." )
	{
		var row = Case( "Mounted files" );
		row.Style.Set( "height: 440px; align-items: stretch; flex-wrap: nowrap;" );
		var browser = row.AddChild<FileBrowser>();
		browser.Grid.View = FileViewMode.Details;
		browser.Navigation.SetExtensions( "json", "txt", "vcfg" );
		browser.Source = new FileSystemBrowserSource( Sandbox.FileSystem.Mounted, "Mounted files" );
		browser.Navigation.Navigate( "cfg" );
		var output = Output();
		browser.OnFilePicked = path => output.Text = path;
	}
}
