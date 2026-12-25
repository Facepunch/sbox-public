using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using System.Collections.Generic;
using System.Linq;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

/// <summary>Keep focus on the query and reuse one screen of result buttons as the user scrolls.</summary>
internal sealed class GraphSearch : UI.TextEntry
{
	internal sealed record Result( string Title, string Icon, string Detail, string Help, Action Choose, bool Navigate = false );
	internal enum Mode { None, Parameters, Categories }

	private const int RowHeight = 27, VisibleRows = 14;
	private readonly GraphPopup popup;
	private readonly PopupRows<Result> list;
	private readonly UI.Label empty;
	private readonly UI.ButtonGroup modes;
	private readonly Mode mode;
	private readonly Func<string, bool, IEnumerable<Result>> filter;
	private List<Result> matches;
	private int selected;

	internal GraphSearch( GraphPopup popup, string placeholder, Func<string, bool, IEnumerable<Result>> filter, Mode mode = Mode.None, string emptyMessage = "No matching nodes" )
	{
		this.popup = popup;
		this.filter = filter;
		this.mode = mode;
		popup.AddClass( "dropdown graph-search" );
		popup.AddChild( this );
		Icon = "search";
		Placeholder = placeholder;
		Style.BackgroundColor = Color.FromBytes( 20, 23, 24 );
		Style.MarginBottom = 6;
		if ( mode != Mode.None )
		{
			const string key = "ShaderGraph.BrowseFolders";
			bool categories = mode == Mode.Categories;
			modes = popup.AddChild<UI.ButtonGroup>();
			modes.Style.MarginBottom = 6;
			modes.AddButton( "All nodes", null ).Value = false;
			modes.AddButton( categories ? "Folders" : "Parameters", null ).Value = true;
			modes.SelectedButton = categories && EditorCookie.Get( key, true ) ? modes.Children.Last() : modes.Children.First();
			modes.Tooltip = categories ? "Press Tab to switch views. Typing searches all folders." : "Press Tab to switch between nodes and parameters.";
			modes.ValueChanged = _ =>
			{
				if ( categories ) EditorCookie.Set( key, modes.Value is true );
				Refresh( Text );
				Focus();
			};
		}

		matches = filter( "", false ).ToList();
		list = popup.AddChild( new PopupRows<Result>( matches, VisibleRows, RowHeight, "row", Bind, Choose ) );
		empty = list.Add.Label( emptyMessage, "empty" );
		OnTextEdited = Refresh;
		if ( modes?.Value is true ) Refresh( "" );
		else SelectFirst();
		Focus();
	}

	private static void Bind( UI.Button row, Result item )
	{
		row.Text = item.Title;
		row.Icon = item.Icon;
		row.Help = item.Detail;
		row.Tooltip = item.Help;
	}

	internal void RefreshResults() => Refresh( Text );

	private void Refresh( string query )
	{
		matches = filter( query, modes?.Value is true ).ToList();
		list.SetItems( matches );
		SelectFirst();
	}

	private void SelectFirst()
	{
		selected = 0;
		if ( mode == Mode.Parameters ) empty.Text = modes.Value is true ? "No matching parameters" : "No matching nodes";
		empty.Style.Display = matches.Count == 0 ? DisplayMode.Flex : DisplayMode.None;
		list.Highlight( selected );
	}

	private void Choose( Result item )
	{
		if ( !popup.IsValid || item == null || !matches.Contains( item ) ) return;
		if ( item.Navigate )
		{
			item.Choose();
			Refresh( Text );
			Focus();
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
