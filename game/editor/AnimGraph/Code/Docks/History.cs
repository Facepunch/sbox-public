using Sandbox.Helpers;
using Sandbox.UI;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

/// <summary>Undo and redo to any point in this document's history.</summary>
internal sealed class History : Panel
{
	private readonly Window _window;
	private readonly UndoSystem _undo;
	private readonly UI.TreeView<int> _rows;
	private readonly UI.Button _back, _forward, _clear;
	private string[] _names = [];
	private int _level = -1;

	internal History( Window window )
	{
		_window = window;
		_undo = window.UndoSystem;
		Style.FlexDirection = FlexDirection.Column;
		var tools = AddChild<UI.Toolbar>();
		_back = tools.AddButton( "", "undo", () => window.Undo() );
		_forward = tools.AddButton( "", "redo", () => window.Redo() );
		_clear = tools.AddButton( "", "playlist_remove", window.ClearHistory );
		_clear.Tooltip = "Clear history";
		_rows = AddChild( new UI.TreeView<int>
		{
			OnRow = (row, i) =>
			{
				row.Text = _names[i];
				row.IconName = i == _level ? "arrow_forward" : null;
				row.Style.Opacity = i > _level ? 0.45f : 1;
			},
			OnSelect = JumpTo
		} );
		_rows.Style.FlexGrow = 1;
	}

	private void JumpTo( int target )
	{
		while ( _undo.Back.Count > target && _window.Undo() ) { }
		while ( _undo.Back.Count < target && _window.Redo() ) { }
	}

	public override void Tick()
	{
		base.Tick();
		if ( !IsVisible || (_level == _undo.Back.Count && _names.Length == _level + _undo.Forward.Count + 1) ) return;

		_level = _undo.Back.Count;
		_names = ["Opened", .. _undo.Back.Reverse().Select( x => x.Name ), .. _undo.Forward.Select( x => x.Name )];
		_rows.Roots = Enumerable.Range( 0, _names.Length );
		_rows.Select( _level );
		_rows.ScrollTo( _level );
		_back.Disabled = !_undo.Back.TryPeek( out var undo );
		_forward.Disabled = !_undo.Forward.TryPeek( out var redo );
		_back.Tooltip = _back.Disabled ? "Undo" : $"Undo {undo.Name}";
		_forward.Tooltip = _forward.Disabled ? "Redo" : $"Redo {redo.Name}";
		_clear.Disabled = _back.Disabled && _forward.Disabled;
	}
}
