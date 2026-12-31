using System;

namespace Editor;

/// <summary>
/// Identical to Menu except DeleteOnClose defaults to true.
/// Can optionally be made searchable by setting <see cref="Searchable"/> to true before opening.
/// </summary>
/// <example>
/// <code>
/// var menu = new ContextMenu { Searchable = true };
/// menu.AddOption( "Option 1", action: () => {} );
/// menu.OpenAtCursor();
/// </code>
/// </example>
public class ContextMenu : Menu
{
	private record struct CachedItem( Option Option, string FullPath );

	private CachedItem[] _cachedOptions;
	private Menu[] _cachedMenus;
	private Option[] _cachedItems;
	private Option[] _directOptions;

	private LineEdit _searchBox;

	/// <summary>
	/// Adds a search bar in the context menu. Useful for big menus
	/// </summary>
	public bool Searchable { get; set; }

	public ContextMenu( Widget parent = null ) : base( parent )
	{
		DeleteOnClose = true;
	}

	protected override void OnAboutToShow()
	{
		base.OnAboutToShow();

		if ( Searchable && _searchBox == null )
		{
			_searchBox = new LineEdit( this )
			{
				PlaceholderText = "⌕  Search",
				MinimumWidth = 200,
				ContextMenuEnabled = false
			};
			_searchBox.SetStyles( "font-size: 8pt; padding: 2px 16px; margin: 0px 4px 4px 4px;" );
			_searchBox.TextEdited += Search;

			InsertWidgetAt( _searchBox, 0 );

			_searchBox.Focus();
		}
	}

	/// <summary>
	/// Show only what has some text in its name or in the menus it's in, or everything if there's no text.
	/// </summary>
	internal void Search( string searchText )
	{
		if ( _cachedItems is null )
		{
			_cachedItems = Items();
			_directOptions = [.. Options];
			_cachedOptions = [.. GetAllOptionsRecursive().Select( x => new CachedItem( x.Option, x.FullPath ) )];
			_cachedMenus = [.. Menus];
		}

		if ( string.IsNullOrWhiteSpace( searchText ) )
		{
			ShowItems( _cachedItems );
			Options = [.. _directOptions];
			Menus = [.. _cachedMenus];
			return;
		}

		Options = [.. _cachedOptions.Where( x => x.FullPath.Contains( searchText, StringComparison.OrdinalIgnoreCase ) ).Select( x => x.Option )];
		Menus = [.. _cachedMenus.Where( x => x.Title.Contains( searchText, StringComparison.OrdinalIgnoreCase ) )];

		// The search box and other widgets stay where they are
		ShowItems( [.. _cachedItems.Where( x => x.Hosted is not null ), .. Options, .. Menus.Select( x => x.Item )] );
	}
}
