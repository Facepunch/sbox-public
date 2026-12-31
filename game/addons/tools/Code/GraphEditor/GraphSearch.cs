using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using System.Collections.Generic;
using System.Linq;
using UI = Sandbox.UI;

namespace Editor.Graphs;

/// <summary>Keep focus on the query and reuse one screen of result buttons as the user scrolls.</summary>
public sealed class GraphSearch : UI.TextEntry
{
	/// <summary>In folder view, Detail is the category. Pinned actions stay at the top level.</summary>
	public sealed record Result( string Title, string Icon, string Detail, string Help, Action Choose, bool Pinned = false )
	{
		public Action<Panel> OnTooltip { get; init; }
		internal bool Navigate { get; init; }
		internal string Category => Pinned ? null : string.IsNullOrWhiteSpace( Detail ) ? "Other" : Detail;
	}

	private const int RowHeight = 27, VisibleRows = 14;
	private readonly UI.Popup popup;
	private readonly PopupRows<Result> list;
	private readonly UI.Label empty;
	private readonly UI.ButtonGroup modes;
	private readonly bool parameters;
	private readonly bool folders;
	private ILookup<string, Result> categories;
	private string folder;
	private readonly Func<string, bool, IEnumerable<Result>> filter;
	private List<Result> matches;
	private int selected;

	public GraphSearch( UI.Popup popup, string placeholder, Func<string, bool, IEnumerable<Result>> filter,
		bool parameters = false, string emptyMessage = "No matching nodes", string folderCookie = null )
	{
		this.popup = popup;
		this.filter = filter;
		this.parameters = parameters;
		folders = folderCookie != null;
		popup.AddClass( "dropdown graph-search" );
		popup.StyleSheet.AddInline( """
			.graph-search.dropdown { background-color: #292d2e; transition: none; }
			.graph-search .textentry .content-label.placeholder { color: #a7aeb8; opacity: 1; }
			.graph-search .buttongroup .button { flex-grow: 1; flex-basis: 0; transition: none; }
			.graph-search .empty { flex-grow: 1; align-items: center; text-align: center; color: #b3bab7; }
			.graph-search .row { overflow: hidden; transition: none; }
			.graph-search .row.chosen:not(:hover) { background-color: #304c69; }
			.graph-search .button-right-column { flex-shrink: 1; min-width: 0; }
			.graph-search .row .button-right-column { flex-direction: row; flex-grow: 1; align-items: center; }
			.graph-search .button-text, .graph-search .button-help { white-space: nowrap; text-overflow: ellipsis; overflow: hidden; }
			.graph-search .button-help { margin-left: auto; padding-left: 8px; font-size: 10px; opacity: 0.72; max-width: 44%; }
			""", "graph-search" );
		popup.AddChild( this );
		Icon = "search";
		Placeholder = placeholder;
		Style.BackgroundColor = Color.FromBytes( 20, 23, 24 );
		Style.MarginBottom = 6;
		if ( parameters || folders )
		{
			modes = popup.AddChild<UI.ButtonGroup>();
			modes.Style.MarginBottom = 6;
			modes.AddButton( "All nodes", null ).Value = false;
			modes.AddButton( parameters ? "Parameters" : "Folders", null ).Value = true;
			modes.SelectedButton = !parameters && EditorCookie.Get( folderCookie, true ) ? modes.Children.Last() : modes.Children.First();
			modes.Tooltip = parameters ? "Press Tab to switch between nodes and parameters." : "Press Tab to switch views. Typing searches all folders.";
			modes.ValueChanged = _ =>
			{
				if ( !parameters ) EditorCookie.Set( folderCookie, modes.Value is true );
				Refresh( Text );
				Focus();
			};
		}

		matches = filter( "", false ).ToList();
		list = popup.AddChild( new PopupRows<Result>( matches, VisibleRows, RowHeight, "row", Bind, Choose ) );
		empty = list.Add.Label( emptyMessage, "empty" );
		OnTextEdited = Refresh;
		if ( folders && modes.Value is true ) Show( Browse( matches ) );
		else SelectFirst();
		Focus();
	}

	private static void Bind( UI.Button row, Result item )
	{
		row.Text = item.Title;
		row.Icon = item.Icon;
		row.Help = item.Detail == item.Title ? null : item.Detail;
		row.Tooltip = item.Help;
		row.OnTooltip = item.OnTooltip;
	}

	public void RefreshResults()
	{
		categories = null;
		Refresh( Text );
	}

	private void Refresh( string query )
	{
		if ( folders && modes.Value is true && string.IsNullOrWhiteSpace( query ) )
		{
			Show( Browse() );
			return;
		}

		folder = null;
		Show( filter( query, parameters && modes.Value is true ) );
	}

	private void Show( IEnumerable<Result> items )
	{
		matches = items.ToList();
		list.SetItems( matches );
		SelectFirst();
	}

	// Group the compatible nodes once per menu, including any functions loaded after opening.
	private IEnumerable<Result> Browse( IEnumerable<Result> items = null )
	{
		categories ??= (items ?? filter( "", false )).ToLookup( item => item.Category );
		if ( folder != null && categories.Contains( folder ) )
		{
			yield return new Result( folder, "arrow_back", "Back", "Return to folders (Left arrow)", null ) { Navigate = true };
			foreach ( var item in categories[folder] ) yield return item with { Detail = null };
			yield break;
		}

		folder = null;
		foreach ( var item in categories[null] ) yield return item;
		foreach ( var group in categories.Where( g => g.Key != null ).OrderBy( g => g.Key ) )
			yield return new Result( group.Key, "folder", group.Count().ToString(), $"Browse {group.Key} nodes.", null ) { Navigate = true };
	}

	private void SelectFirst()
	{
		selected = folder == null ? 0 : 1;
		if ( parameters ) empty.Text = modes.Value is true ? "No matching parameters" : "No matching nodes";
		empty.Style.Display = matches.Count == 0 ? DisplayMode.Flex : DisplayMode.None;
		list.Highlight( selected );
	}

	private void Navigate( string destination )
	{
		var previous = folder;
		folder = destination;
		Show( Browse() );
		if ( previous != null )
		{
			selected = Math.Max( 0, matches.FindIndex( item => item.Navigate && item.Title == previous ) );
			list.Highlight( selected );
		}
		Focus();
	}

	private void Choose( Result item )
	{
		if ( !popup.IsValid || item == null || !matches.Contains( item ) ) return;
		if ( item.Navigate )
		{
			Navigate( folder == null ? item.Title : null );
			return;
		}
		popup.Delete();
		item.Choose();
	}

	public override void OnButtonTyped( ButtonEvent e )
	{
		switch ( e.Button )
		{
			case "escape": popup.Delete(); break;
			case "left" or "backspace" when folder != null && TextLength == 0:
				Navigate( null );
				break;
			case "right" when TextLength == 0 && folder == null && selected < matches.Count && matches[selected].Navigate:
				Navigate( matches[selected].Title );
				break;
			case "tab" when modes != null:
				modes.SelectedButton = modes.Value is true ? modes.Children.First() : modes.Children.Last();
				break;
			case "enter" or "pad_enter":
				if ( selected < matches.Count ) Choose( matches[selected] );
				break;
			case "up" or "down":
				if ( matches.Count == 0 ) break;
				selected = (selected + (e.Button == "up" ? -1 : 1) + matches.Count) % matches.Count;
				list.Highlight( selected );
				break;
			default: base.OnButtonTyped( e ); return;
		}
		e.StopPropagation = true;
	}
}
