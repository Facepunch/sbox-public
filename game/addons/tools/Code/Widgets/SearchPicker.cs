using Sandbox.UI.Construct;
using PanelButton = Sandbox.UI.Button;
using PanelOption = Sandbox.UI.Option;

namespace Editor;

/// <summary>
/// A searchable option picker for editor panel windows. Options can have an icon, subtitle and typed payload.
/// </summary>
public sealed class SearchPicker : PickerDialog
{
	readonly PanelOption[] options;
	readonly Action<PanelOption> onSelect;
	readonly VirtualList list;
	readonly Sandbox.UI.Label empty;
	readonly Func<PanelOption, Texture> groupedIcon;
	int[] optionRows;
	PanelOption[] matches;
	int selected;

	/// <summary>
	/// Opens a picker over its parent and returns the chosen option through the callback.
	/// </summary>
	public SearchPicker( Panel parent, string title, IEnumerable<PanelOption> options, Action<PanelOption> onSelect ) : this( parent, title, options, onSelect, null ) { }

	internal SearchPicker( Panel parent, string title, IEnumerable<PanelOption> options, Action<PanelOption> onSelect,
		Func<PanelOption, Texture> groupedIcon ) : base( parent, title )
	{
		this.groupedIcon = groupedIcon;
		this.options = options.ToArray();
		this.onSelect = onSelect;
		list = Dialog.AddChild<VirtualList>();
		list.AddClass( "picker-results" );
		list.ItemHeight = 44;
		list.OnCreateCell = BuildRow;
		empty = Dialog.Add.Label( "No matches", "picker-empty" );
		Filter( "" );
	}

	void BuildRow( Panel cell, object data )
	{
		if ( data is string heading )
		{
			cell.Add.Label( heading, "picker-section" );
			return;
		}

		var option = (PanelOption)data;
		var row = cell.AddChild( new PanelButton( option.Title, option.Icon, "picker-row", () => Choose( option ) ) );
		row.IconTexture = groupedIcon?.Invoke( option );
		if ( optionRows is null )
			row.Help = option.Subtitle;
		row.Tooltip = option.Tooltip;
		row.UserData = option;
		row.SetClass( "selected", option == matches[selected] );
	}

	protected override void Filter( string query )
	{
		query = query.Trim();
		var compactQuery = query.Replace( " ", "" );
		matches = query.Length == 0 ? options : options
			.Select( option => (option, rank: Rank( option, query, compactQuery )) )
			.Where( x => x.rank >= 0 )
			.OrderBy( x => x.rank )
			.Select( x => x.option )
			.ToArray();
		selected = 0;
		list.ScrollOffset = Vector2.Zero;
		// Search results stay ranked and show the category on each row.
		optionRows = null;
		if ( groupedIcon is not null && query.Length == 0 )
		{
			var rows = new List<object>();
			optionRows = new int[matches.Length];
			for ( int i = 0; i < matches.Length; i++ )
			{
				if ( i == 0 || matches[i].Subtitle != matches[i - 1].Subtitle )
					rows.Add( matches[i].Subtitle );
				optionRows[i] = rows.Count;
				rows.Add( matches[i] );
			}
			list.SetItems( rows );
		}
		else
		{
			list.SetItems( matches );
		}
		HighlightSelection();
		empty.Style.Display = matches.Length == 0 ? DisplayMode.Flex : DisplayMode.None;
		list.Style.Display = matches.Length == 0 ? DisplayMode.None : DisplayMode.Flex;
	}

	static bool Contains( string value, string query ) => value?.Contains( query, StringComparison.OrdinalIgnoreCase ) == true;

	static int Rank( PanelOption option, string query, string compactQuery )
	{
		// A mapper can type either "Point Light" or its script spelling, "PointLight".
		var title = option.Title.Replace( " ", "" );
		if ( title.Equals( compactQuery, StringComparison.OrdinalIgnoreCase ) ) return 0;
		if ( title.StartsWith( compactQuery, StringComparison.OrdinalIgnoreCase ) ) return 1;
		if ( Contains( title, compactQuery ) ) return 2;
		return Contains( option.Subtitle, query ) || Contains( option.Tooltip, query ) ? 3 : -1;
	}

	void HighlightSelection()
	{
		var option = matches.Length == 0 ? null : matches[selected];
		foreach ( var row in list.Descendants.OfType<PanelButton>() )
			row.SetClass( "selected", row.UserData == option );
	}

	void MoveSelection( int step )
	{
		if ( matches.Length == 0 ) return;
		selected = Math.Clamp( selected + step, 0, matches.Length - 1 );
		var top = (optionRows?[selected] ?? selected) * list.ItemHeight * list.ScaleToScreen;
		var bottom = top + list.ItemHeight * list.ScaleToScreen;
		if ( top < list.ScrollOffset.y )
		{
			list.ScrollOffset = new Vector2( 0, top );
		}
		else if ( bottom > list.ScrollOffset.y + list.Box.Rect.Height )
		{
			list.ScrollOffset = new Vector2( 0, Math.Min( top, bottom - list.Box.Rect.Height ) );
		}
		HighlightSelection();
	}

	void Choose( PanelOption option )
	{
		Delete( true );
		onSelect( option );
	}

	protected override bool HandleSearchKey( ButtonEvent e )
	{
		switch ( e.Button )
		{
			case "up": MoveSelection( -1 ); return true;
			case "down": MoveSelection( 1 ); return true;
			case "enter":
			case "pad_enter":
				if ( matches.Length > 0 ) Choose( matches[selected] );
				return true;
			default: return false;
		}
	}

}
