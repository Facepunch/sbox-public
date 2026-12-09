using Sandbox.UI.Construct;

namespace Sandbox.UI;

/// <summary>
/// Folder breadcrumbs, back and forward history, filename search and an optional extension filter.
/// </summary>
[StyleSheet.Inline( "filenavigationbar", Styles )]
public sealed class FileNavigationBar : Panel
{
	const string Styles = """
		.filenavigation { flex-direction: column; flex-shrink: 0; gap: 4px; }
		.filenavigation .toolbar { gap: 4px; align-items: center; min-height: 27px; }
		.filenavigation .crumbs { flex-grow: 1; flex-shrink: 1; min-width: 40px; align-items: center; gap: 3px; overflow-x: scroll; overflow-y: hidden; }
		.filenavigation .crumbs > * { flex-shrink: 0; }
		.filenavigation .textentry.search { width: 160px; min-width: 75px; flex-grow: 0; flex-shrink: 1; }
		.filenavigation .dropdown { flex-grow: 0; min-width: 90px; }
		""";

	record struct Location( int Root, string Path );
	readonly List<Location> history = [new( 0, string.Empty )];
	readonly Button back;
	readonly Button forward;
	readonly Panel crumbs;
	readonly TextEntry search;
	readonly DropDown filter;
	int position;
	string[] rootNames = ["Files"];
	internal int RootIndex => history[position].Root;

	/// <summary>
	/// Current root-relative folder.
	/// </summary>
	public string Folder => history[position].Path;

	/// <summary>
	/// Text entered in the search field.
	/// </summary>
	public string SearchText => search.Text ?? string.Empty;

	/// <summary>
	/// Selected extension including the leading dot, or an empty string for all files.
	/// </summary>
	public string Extension => filter.Value as string ?? string.Empty;

	/// <summary>
	/// Called when navigation changes the current folder.
	/// </summary>
	public Action<string> OnFolderChanged { get; set; }

	/// <summary>
	/// Called when the search text or file type changes.
	/// </summary>
	public Action OnFilterChanged { get; set; }

	/// <summary>
	/// Creates an empty navigation history at the root.
	/// </summary>
	public FileNavigationBar()
	{
		AddClass( "filenavigation" );
		var path = AddChild<Toolbar>();
		back = path.AddButton( null, "arrow_back", () => Move( -1 ) );
		back.Tooltip = "Back";
		forward = path.AddButton( null, "arrow_forward", () => Move( 1 ) );
		forward.Tooltip = "Forward";
		crumbs = path.Add.Panel( "crumbs" );

		search = path.AddChild( new TextEntry { Placeholder = "Search this folder", Icon = "search" } );
		search.AddClass( "search" );
		search.OnTextEdited = _ => OnFilterChanged?.Invoke();
		filter = path.AddChild<DropDown>();
		filter.ValueChanged = _ => OnFilterChanged?.Invoke();
		SetExtensions();
		UpdatePath();
	}

	/// <summary>
	/// Sets the available extension filters and returns to All files. An empty list hides the selector.
	/// </summary>
	public void SetExtensions( params string[] extensions )
	{
		var options = new List<Option> { new( "All files", string.Empty ) };
		var names = extensions.Select( extension => extension?.Trim().TrimStart( '.' ) )
			.Where( extension => !string.IsNullOrEmpty( extension ) )
			.Distinct( StringComparer.OrdinalIgnoreCase );

		foreach ( var extension in names )
		{
			options.Add( new Option( extension.ToUpperInvariant(), $".{extension}" ) );
		}

		filter.Options = options;
		filter.Value = string.Empty;
		filter.Style.Display = options.Count > 1 ? DisplayMode.Flex : DisplayMode.None;
	}

	/// <summary>
	/// Starts a new history at the named root and clears the search text.
	/// </summary>
	public void Reset( string name ) => ResetRoots( [name] );

	internal void ResetRoots( string[] names )
	{
		history.Clear();
		history.Add( new( 0, string.Empty ) );
		position = 0;
		rootNames = names.Length == 0 ? ["Files"] : names;
		LocationChanged();
	}

	/// <summary>
	/// Opens a root-relative folder and adds it to the history.
	/// </summary>
	public void Navigate( string folder ) => Navigate( RootIndex, folder );

	internal void Navigate( int root, string folder )
	{
		ArgumentNullException.ThrowIfNull( folder );
		folder = folder.Replace( '\\', '/' ).Trim( '/' );
		var target = new Location( root, folder );
		if ( history[position] == target ) return;

		history.RemoveRange( position + 1, history.Count - position - 1 );
		history.Add( target );
		position++;
		LocationChanged();
	}

	void Move( int offset )
	{
		var next = position + offset;
		if ( next < 0 || next >= history.Count ) return;

		position = next;
		LocationChanged();
	}

	void LocationChanged()
	{
		search.Text = string.Empty;
		UpdatePath();
		OnFolderChanged?.Invoke( Folder );
	}

	void UpdatePath()
	{
		back.Disabled = position == 0;
		forward.Disabled = position + 1 == history.Count;
		crumbs.DeleteChildren( true );
		crumbs.AddChild( new Button( rootNames[RootIndex], () => Navigate( string.Empty ) ) );

		var path = string.Empty;
		foreach ( var part in Folder.Split( '/', StringSplitOptions.RemoveEmptyEntries ) )
		{
			path = path.Length == 0 ? part : $"{path}/{part}";
			var target = path;
			crumbs.Add.Label( "›" );
			crumbs.AddChild( new Button( part, () => Navigate( target ) ) );
		}
	}
}
