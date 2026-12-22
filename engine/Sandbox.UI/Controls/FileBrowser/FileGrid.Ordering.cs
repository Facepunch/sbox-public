using System.Globalization;
using System.IO;

namespace Sandbox.UI;

/// <summary>
/// Fields available in File Grid's Sort by menu and Details header.
/// </summary>
public enum FileSortColumn
{
	/// <summary>
	/// Filename, including its extension.
	/// </summary>
	Name,
	/// <summary>
	/// Last modification time.
	/// </summary>
	Modified,
	/// <summary>
	/// File type inferred from the extension.
	/// </summary>
	Type,
	/// <summary>
	/// File size in bytes.
	/// </summary>
	Size
}

/// <summary>
/// Group headings to display in tiled file views.
/// </summary>
public enum FileGrouping
{
	/// <summary>
	/// Show a single grid.
	/// </summary>
	None,
	/// <summary>
	/// Group files by type.
	/// </summary>
	Type,
	/// <summary>
	/// Use headings returned by FileGrid.GetGroupTitle.
	/// </summary>
	Custom
}

public sealed partial class FileGrid
{
	static readonly StringComparer NameComparer = StringComparer.Create( CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering );

	/// <summary>
	/// Current ordering field. Use SetSort to change it and its direction together.
	/// </summary>
	public FileSortColumn SortColumn { get; private set; }

	/// <summary>
	/// Whether the current sort runs from highest to lowest.
	/// </summary>
	public bool SortDescending { get; private set; }

	/// <summary>
	/// Supplies custom group titles for files and folders in tiled views.
	/// </summary>
	public Func<string, bool, string> GetGroupTitle
	{
		get;
		set
		{
			field = value;
			if ( Grouping == FileGrouping.Custom )
			{
				if ( value is null )
				{
					Grouping = FileGrouping.None;
				}
				else
				{
					ApplyOrder();
				}
			}
		}
	}

	/// <summary>
	/// Grouping used by icon and Tiles views.
	/// </summary>
	public FileGrouping Grouping
	{
		get;
		set
		{
			if ( field == value ) return;
			if ( value == FileGrouping.Custom && GetGroupTitle is null ) throw new InvalidOperationException( "Supply GetGroupTitle before enabling custom grouping." );
			field = value;
			CreateViewport();
		}
	}

	bool ShowGroups => Grouping != FileGrouping.None && View is not (FileViewMode.List or FileViewMode.Details or FileViewMode.Content);

	static string ColumnTitle( FileSortColumn column ) => column == FileSortColumn.Modified ? "Date modified" : column.ToString();

	static string TypeName( Entry entry )
	{
		if ( entry.IsFolder ) return "File folder";
		var ext = Path.GetExtension( entry.Path ).TrimStart( '.' );
		return ext.Length == 0 ? "File" : $"{ext.ToUpperInvariant()} file";
	}

	/// <summary>
	/// Sorts the current entries and future listings. Folders precede files in both directions.
	/// </summary>
	public void SetSort( FileSortColumn column, bool descending )
	{
		if ( !Enum.IsDefined( column ) ) throw new ArgumentOutOfRangeException( nameof( column ) );
		SortColumn = column;
		SortDescending = descending;
		ApplyOrder();
	}

	void ApplyOrder( Entry previous = null, bool newListing = false )
	{
		if ( !newListing && selectedIndex >= 0 ) previous = entries[selectedIndex];
		details.SortColumn = SortColumn.ToString();
		details.SortDescending = SortDescending;
		var ordered = entries.OrderByDescending( e => e.IsFolder );
		ordered = SortColumn switch
		{
			FileSortColumn.Modified => By( e => DetailsFor( e ).Modified ),
			FileSortColumn.Size => By( e => DetailsFor( e ).Size ),
			FileSortColumn.Type => By( TypeName, NameComparer ),
			_ => By( e => Path.GetFileName( e.Path ), NameComparer )
		};
		IOrderedEnumerable<Entry> By<T>( Func<Entry, T> key, IComparer<T> comparer = null ) =>
			SortDescending ? ordered.ThenByDescending( key, comparer ) : ordered.ThenBy( key, comparer );

		var sorted = ordered.ThenBy( e => Path.GetFileName( e.Path ), NameComparer ).ThenBy( e => e.Path, StringComparer.Ordinal );
		viewport.Clear();
		if ( ShowGroups )
		{
			var groups = sorted.GroupBy( e => Grouping == FileGrouping.Type ? TypeName( e ) : GetGroupTitle( e.Path, e.IsFolder ) ?? string.Empty )
				.OrderBy( group => group.Key, NameComparer ).ToArray();
			entries = groups.SelectMany( group => group ).ToArray();
			viewport.Items = groups.SelectMany( group => group.Cast<object>().Prepend( new TileGroupHeading( group.Key ) ) );
		}
		else
		{
			entries = sorted.ToArray();
			viewport.Items = entries;
		}
		selectedIndex = Array.IndexOf( entries, previous );
		if ( selectedIndex < 0 ) selectedIndex = FindPickedFile();
		revealSelection = !newListing && selectedIndex >= 0;
		viewport.ScrollOffset = 0;
	}

	void AddOrderingMenus( Menu menu )
	{
		var sort = menu.AddMenu( "Sort by", "sort" );
		foreach ( var column in Enum.GetValues<FileSortColumn>() )
			sort.AddOption( ColumnTitle( column ), () => SetSort( column, column == SortColumn && SortDescending ) ).Checked = SortColumn == column;
		sort.AddSeparator();
		sort.AddOption( "Ascending", () => SetSort( SortColumn, false ) ).Checked = !SortDescending;
		sort.AddOption( "Descending", () => SetSort( SortColumn, true ) ).Checked = SortDescending;

		if ( View is FileViewMode.Details or FileViewMode.Content or FileViewMode.List ) return;
		var group = menu.AddMenu( "Group by", "segment" );
		group.AddOption( "None", () => Grouping = FileGrouping.None ).Checked = Grouping == FileGrouping.None;
		group.AddOption( "Type", () => Grouping = FileGrouping.Type ).Checked = Grouping == FileGrouping.Type;
		if ( GetGroupTitle is not null )
			group.AddOption( "Category", () => Grouping = FileGrouping.Custom ).Checked = Grouping == FileGrouping.Custom;
	}
}
