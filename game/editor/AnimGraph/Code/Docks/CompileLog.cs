using Sandbox.UI;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

/// <summary>
/// Compile log dock - shows the warnings from the last compile. Clicking a
/// warning jumps to the offending node, wherever it is in the graph.
/// </summary>
internal sealed class CompileLog : Panel
{
	private readonly Window _window;
	private readonly UI.TreeView<int> _list;
	private object[] _entries = [];

	internal CompileLog( Window window )
	{
		_window = window;
		_list = AddChild( new UI.TreeView<int>
		{
			OnRow = BindRow,
			OnSelect = index =>
			{
				if ( _entries[index] is Compiler.Warning { Node: {} node } ) window.NavigateToNode( node.Identifier );
			},
			OnContextMenu = _ =>
			{
				var menu = new UI.Menu();
				menu.AddOption( "Copy selected messages", "content_copy", CopySelection ).Shortcut = "Ctrl+C";
				menu.AddOption( "Copy all", "select_all", () => Copy( _entries ) );
				menu.Open( this, UI.Popup.PositionMode.UnderMouse );
			}
		} );
		_list.Style.FlexGrow = 1;
		_list.AddEventListener( "copy", e => { e.StopPropagation(); CopySelection(); } );
	}

	private void BindRow( TreeRow row, int index )
	{
		var item = _entries[index];
		row.Text = row.Tooltip = item.ToString();
		if ( item is Compiler.Warning warning )
		{
			row.IconName = warning.IsError ? "error" : "warning";
			row.Icon.Style.FontColor = warning.IsError ? Color.Red : Color.Yellow;
			return;
		}
		var clean = _window is { IsPreviewCompiling: false, CompileTime: not null, CompileWarnings.Count: 0 };
		row.IconName = clean ? "check_circle" : "schedule";
		row.Icon.Style.FontColor = clean ? Color.Green : Color.White;
	}

	private void CopySelection() => Copy( _list.Selection.Order().Select( index => _entries[index] ) );
	private static void Copy( IEnumerable<object> messages ) => UI.Clipboard.SetText( string.Join( Environment.NewLine, messages ) );

	internal void Refresh()
	{
		var warnings = _window.CompileWarnings;
		var errorCount = warnings.Count( warning => warning.IsError );
		var warningCount = warnings.Count - errorCount;

		var summary = _window.IsPreviewCompiling
			? "Compiling preview..."
			: _window.CompileTime is { } ms
			? $"Compiled in {ms:0.0} ms" + (errorCount, warningCount) switch
			{
				(0, 0) => ", no warnings",
				(0, 1) => ", 1 warning",
				(0, var w) => $", {w} warnings",
				(1, 0) => ", 1 error",
				(var e, 0) => $", {e} errors",
				(var e, var w) => $", {e} error{(e == 1 ? "" : "s")}, {w} warning{(w == 1 ? "" : "s")}",
			}
			: "Not compiled yet";

		_list.ClearSelection();
		_entries = _window.IsPreviewCompiling
			? [summary]
			: [summary, .. warnings.OrderByDescending( warning => warning.IsError )];
		_list.Roots = Enumerable.Range( 0, _entries.Length );
	}
}
