using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

/// <summary>Keyboard-searchable palette. Only the visible results have panels.</summary>
[StyleSheet.Inline( "animgraph-choices", """
	.graph-choices { background-color: #27292e; flex-direction: column; padding: 8px; gap: 6px; }
	.graph-choices .result { width: 100%; align-items: center; gap: 6px; padding: 0 6px; cursor: pointer; }
	.graph-choices .result:hover { background-color: #42464d; }
	.graph-choices .result.chosen { background-color: #304c69; }
	.graph-choices .result .label { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
	.graph-choices .detail { margin-left: auto; max-width: 48%; font-size: 11px; opacity: 0.65; }
	""" )]
internal sealed class ChoicePopup : AnimationPopup
{
	internal sealed record Choice( string Title, string Icon, string Detail, Action Choose, string Documentation = null );
	private const int RowHeight = 28;
	private readonly VirtualList _list;
	private readonly UI.Label _empty;
	private readonly Func<string, IEnumerable<Choice>> _filter;
	private readonly Entry _search;
	private Choice[] _matches = [];
	private int _index;
	private readonly int _rows;

	internal ChoicePopup( Panel owner, string placeholder, IReadOnlyList<Choice> items )
		: this( owner, placeholder, query => items.Where( item =>
			item.Title.Contains( query, StringComparison.OrdinalIgnoreCase ) ||
			item.Detail?.Contains( query, StringComparison.OrdinalIgnoreCase ) == true ), items.Count ) { }

	internal ChoicePopup( Panel owner, string placeholder, Func<string, IEnumerable<Choice>> filter, int count,
		PositionMode position = PositionMode.UnderMouse )
		: base( owner, 440, position )
	{
		_filter = filter;
		_rows = Math.Clamp( count, 1, 14 );
		AddClass( "graph-choices" );
		_search = AddChild( new Entry( this ) { Icon = "search", Placeholder = placeholder, OnTextEdited = Refresh } );
		_list = AddChild( new VirtualList { ItemHeight = RowHeight, OnCreateCell = BuildRow } );
		_list.Style.Height = _rows * RowHeight;
		_list.Style.Overflow = OverflowMode.Scroll;
		_empty = _list.Add.Label( "No results" );
		Refresh( "" );
		_search.Focus();
	}

	private void BuildRow( Panel cell, object value )
	{
		var item = (Choice)value;
		var row = cell.Add.Panel( "result" );
		row.UserData = item;
		row.SetClass( "chosen", _matches[_index] == item );
		row.OnTooltip = View.DocumentationTooltip( item.Documentation );
		if ( row.OnTooltip is null ) row.Tooltip = item.Detail;
		row.Add.Icon( item.Icon );
		row.Add.Label( item.Title );
		row.Add.Label( ShortPath( item.Detail ), "detail" );
		row.AddEventListener( "onclick", () => Choose( item ) );
	}

	// The closest two levels distinguish repeated nodes. Keep the full path in the tooltip.
	private static string ShortPath( string path )
	{
		var last = path?.LastIndexOf( '›' ) ?? -1;
		if ( last <= 0 ) return path;

		var parent = path.LastIndexOf( '›', last - 1 );
		return parent > 0 ? $"… {path.AsSpan( parent )}" : path;
	}

	internal void Refresh() => Refresh( _search.Text );

	private void Refresh( string query )
	{
		_index = 0;
		_matches = _filter( query.Trim() ).ToArray();
		_list.ScrollOffset = Vector2.Zero;
		_list.SetItems( _matches );
		_empty.Style.Display = _matches.Length == 0 ? DisplayMode.Flex : DisplayMode.None;
	}

	private void Choose( Choice item )
	{
		Delete();
		item.Choose();
	}

	private void Step( int direction )
	{
		if ( _matches.Length == 0 ) return;
		_index = (_index + direction + _matches.Length) % _matches.Length;
		var height = RowHeight * ScaleToScreen;
		_list.ScrollOffset = new( 0, Math.Clamp( _list.ScrollOffset.y, Math.Max( 0, _index + 1 - _rows ) * height, _index * height ) );
		foreach ( var panel in _list.Descendants )
			if ( panel.UserData is Choice item ) panel.SetClass( "chosen", item == _matches[_index] );
	}

	private sealed class Entry( ChoicePopup popup ) : UI.TextEntry
	{
		public override void OnButtonTyped( ButtonEvent e )
		{
			switch ( e.Button )
			{
				case "escape": popup.Delete(); break;
				case "enter" or "pad_enter":
					if ( popup._matches.Length > 0 ) popup.Choose( popup._matches[popup._index] );
					break;
				case "up": popup.Step( -1 ); break;
				case "down": popup.Step( 1 ); break;
				default: base.OnButtonTyped( e ); return;
			}
			e.StopPropagation = true;
		}
	}
}
