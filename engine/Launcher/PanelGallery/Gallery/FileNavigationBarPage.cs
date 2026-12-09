namespace Sandbox.PanelGallery;

sealed class FileNavigationBarPage : GalleryPage
{
	internal FileNavigationBarPage() : base( "File Navigation Bar", "Follow a breadcrumb, move through history, or change the search and file type." )
	{
		var bar = Case( "Address, search and filter", true ).AddChild<FileNavigationBar>();
		bar.Style.Width = Length.Percent( 100 );
		bar.Reset( "Project" );
		bar.SetExtensions( "json", "txt", "cs" );
		var paths = Case( "Open a folder" );
		paths.AddChild( new Sandbox.UI.Button( "UI controls", () => bar.Navigate( "src/ui/controls" ) ) );
		paths.AddChild( new Sandbox.UI.Button( "Settings", () => bar.Navigate( "config/settings" ) ) );
		var output = Output();
		void Report() => output.Text = $"Folder: /{bar.Folder}    Search: {bar.SearchText}    Extension: {bar.Extension}";
		bar.OnFolderChanged = _ => Report();
		bar.OnFilterChanged = Report;
		bar.Navigate( "src/ui/controls" );
	}
}
