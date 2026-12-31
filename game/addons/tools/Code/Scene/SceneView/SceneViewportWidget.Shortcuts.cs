using System.Globalization;
using Editor.MeshEditor;

namespace Editor;

public partial class SceneViewportWidget : Widget
{
	protected override void OnKeyPress( KeyEvent e )
	{
		if ( !e.HasCtrl && !e.HasShift && !e.HasAlt && e.Name.StartsWith( "KP_" )
			&& e.Key is >= KeyCode.Num0 and <= KeyCode.Num9
			&& Tools.CurrentSubTool is SelectionTool { Tool.MoveMode: { } mode } selection && mode.CanAdjust( selection ) )
		{
			e.Accepted = true;
			var popup = new PopupWidget( this ) { FixedWidth = 170, Layout = Layout.Column() };
			popup.Layout.Margin = 8;
			popup.Layout.Spacing = 4;
			popup.Layout.Add( new Label.Small( mode.AdjustmentLabel ) );
			var input = popup.Layout.Add( new LineEdit( popup ) { Value = e.Text } );
			input.ReturnPressed += () =>
			{
				var text = input.Value;
				if ( !float.TryParse( text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value )
					&& !float.TryParse( text, NumberStyles.Float, CultureInfo.InvariantCulture, out value ) ) return;
				if ( !float.IsFinite( value ) || (mode is MeshEditor.ScaleMode && value <= 0) ) return;
				mode.Repeat( selection, value );
				popup.Close();
				Renderer.Focus();
			};
			popup.OpenAtCursor();
			input.Focus();
			input.CursorPosition = input.Value.Length;
			return;
		}

		base.OnKeyPress( e );
	}

	[Shortcut( "grid.toggle-grid", "CTRL+ALT+G" )]
	void ToggleGrid()
	{
		State.ShowGrid = !State.ShowGrid;
	}

	// TODO: Need a better way to register these... Maybe a codegen attribute on a bool { get; } property?
	// This works well for now though since it's a non-static void on the viewport widget itself, meaning 
	// this empty function will eat the shortcut when focused so no other shortcuts with the same keys get called.

	// Only consume when right-click is held (camera navigation mode)
	// Otherwise, pass the shortcut so gizmo tool shortcuts (W/E/R) can be invoked
	[Shortcut( "scene.move-forward", "W" )]
	void shortcutMoveForward()
	{
		if ( !Application.MouseButtons.HasFlag( MouseButtons.Right ) )
			EditorShortcuts.PassShortcut = true;
	}

	[Shortcut( "scene.move-backward", "S" )] void shortcutMoveBackward() { }
	[Shortcut( "scene.move-left", "A" )] void shortcutMoveLeft() { }
	[Shortcut( "scene.move-right", "D" )] void shortcutMoveRight() { }

	[Shortcut( "scene.move-up", "E" )]
	void shortcutMoveUp()
	{
		if ( !Application.MouseButtons.HasFlag( MouseButtons.Right ) )
			EditorShortcuts.PassShortcut = true;
	}

	[Shortcut( "scene.move-down", "Q" )] void shortcutMoveDown() { }
	[Shortcut( "scene.movement-quick", "SHIFT" )] void shortcutMoveFaster() { }
	[Shortcut( "scene.movement-slow", "CTRL" )] void shortcutMoveSlower() { }
}
