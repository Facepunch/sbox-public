using System.IO;

namespace Sandbox.UI;

/// <summary>
/// Browses a supplied hierarchy with a folder tree, breadcrumbs, search, and a file grid.
/// Opening another folder keeps the last picked file.
/// </summary>
[StyleSheet.Inline( "filebrowser", Styles )]
public sealed class FileBrowser : Panel
{
	const string Styles = """
		.filebrowser { flex-direction: column; flex-grow: 1; min-height: 0; min-width: 0; }
		.filebrowser > .splitcontainer { flex: 1; min-width: 0; min-height: 0; }
		.filebrowser > .splitcontainer > .split-left, .filebrowser > .splitcontainer > .split-right { flex-direction: column; min-width: 0; overflow: hidden; }
		.filebrowser .foldertree { flex-grow: 1; }
		.filebrowser .filenavigation { margin-bottom: 5px; }
		""";

	bool filterPending;
	RealTimeSince sinceFilter;
	IFileBrowserSource selectionSource;
	string selectionPath;
	IFileBrowserSource currentSource;

	/// <summary>
	/// Folder rail on the left side of the browser.
	/// </summary>
	public FolderTree Tree { get; }

	/// <summary>
	/// Location, history, search, and file-type selector.
	/// </summary>
	public FileNavigationBar Navigation { get; }

	/// <summary>
	/// File results. Supply thumbnails through its GetThumbnail callback.
	/// </summary>
	public FileGrid Grid { get; }

	/// <summary>
	/// Called when the current folder changes.
	/// </summary>
	public Action<string> OnFolderChanged { get; set; }

	/// <summary>
	/// Called when the user picks a file. Navigating folders does not pick a file.
	/// </summary>
	public Action<string> OnFilePicked { get; set; }

	/// <summary>
	/// Optional predicate applied to files before the user-selected extension filter.
	/// </summary>
	public Func<string, bool> IncludeFile { get; set; }

	/// <summary>
	/// Source to browse. Changing it starts a new history and clears the previous file selection.
	/// </summary>
	public IFileBrowserSource Source
	{
		get => Tree.Roots.ElementAtOrDefault( Navigation.RootIndex );
		set
		{
			if ( Tree.Roots.Count == 1 && ReferenceEquals( Source, value ) ) return;
			SetSources( value is null ? [] : [value] );
		}
	}

	/// <summary>
	/// Opens independent roots in the folder rail. Back and Forward can cross between them.
	/// </summary>
	public void SetSources( params IFileBrowserSource[] sources )
	{
		Tree.SetRoots( sources );
		Grid.SelectedFile = null;
		currentSource = null;
		selectionSource = null;
		selectionPath = null;
		Navigation.ResetRoots( Tree.Roots.Select( root => root.RootName ).ToArray() );
	}

	/// <summary>
	/// Creates the browser. Set Source to show folders and files.
	/// </summary>
	public FileBrowser()
	{
		AddClass( "filebrowser" );
		Navigation = AddChild<FileNavigationBar>();

		var split = AddChild<SplitContainer>();
		split.UpdateSplitFraction( 0.26f );
		Tree = split.Left.AddChild<FolderTree>();
		Tree.AddClass( "foldertree" );
		Grid = split.Right.AddChild<FileGrid>();

		Tree.OnFolderSelected = folder => Navigation.Navigate( Tree.Roots.IndexOf( Tree.SelectedSource ), folder );
		Grid.OnFolderOpened = Navigation.Navigate;
		Grid.GetDetails = ( path, folder ) => Source?.GetDetails( path, folder ) ?? default;
		Grid.OnFilePicked = path => OnFilePicked?.Invoke( path );
		Navigation.OnFolderChanged = folder =>
		{
			Tree.SelectFolder( Source, folder );
			if ( Source != currentSource )
			{
				if ( Grid.SelectedFile is not null )
				{
					selectionSource = currentSource;
					selectionPath = Grid.SelectedFile;
				}
				currentSource = Source;
				Grid.SelectedFile = Source == selectionSource ? selectionPath : null;
			}
			UpdateResults();
			OnFolderChanged?.Invoke( folder );
		};
		Navigation.OnFilterChanged = () =>
		{
			filterPending = true;
			sinceFilter = 0;
		};
	}

	/// <summary>
	/// Reads the current folder and its visible branches again.
	/// </summary>
	public void Refresh()
	{
		Tree.Refresh();
		UpdateResults();
	}

	/// <summary>
	/// Updates search results after typing settles.
	/// </summary>
	public override void Tick()
	{
		base.Tick();
		if ( filterPending && sinceFilter > 0.18f ) UpdateResults();
	}

	void UpdateResults()
	{
		filterPending = false;
		if ( Source is null )
		{
			Grid.SetEntries( [], [] );
			return;
		}

		var folder = Navigation.Folder;
		var query = Navigation.SearchText.Trim();
		var extension = Navigation.Extension;
		IEnumerable<string> folders = query.Length > 0 ? [] : Source.GetFolders( folder ).Order( StringComparer.OrdinalIgnoreCase );
		var files = Source.GetFiles( folder, query.Length > 0 )
			.Where( path => IncludeFile?.Invoke( path ) ?? true )
			.Where( path => extension.Length == 0 || Path.GetExtension( path ).Equals( extension, StringComparison.OrdinalIgnoreCase ) )
			.Where( path => Path.GetFileName( path ).Contains( query, StringComparison.OrdinalIgnoreCase ) )
			.Order( StringComparer.OrdinalIgnoreCase );

		Grid.SetEntries( folders, files );
	}
}
