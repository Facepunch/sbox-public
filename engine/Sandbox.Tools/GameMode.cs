using Sandbox.Engine;
using System;

namespace Editor;

/// <summary>
/// The editor's game widget: which one the game plays in, and its input and focus.
/// </summary>
public static class GameMode
{
	static SceneRenderingWidget _inPlay;
	internal static SceneRenderingWidget PlayWidget => _inPlay.IsValid() ? _inPlay : null;

	/// <summary>
	/// Is a render widget the active play widget
	/// </summary>
	internal static bool IsPlayWidget( SceneRenderingWidget widget ) => widget == _inPlay;

	/// <summary>
	/// Play the game in a widget
	/// </summary>
	/// <param name="widget"></param>
	public static void SetPlayWidget( SceneRenderingWidget widget )
	{
		if ( _inPlay == widget ) return;

		ClearPlayMode();

		widget.Blur();

		widget.Focused += WidgetFocused;
		widget.Blurred += WidgetBlurred;
		widget.MouseTracking = true;
		widget.MouseMove += OnPlayWidgetMouseMove;

		// It's part of a panel window, which passes its input on
		PlayWidgetInput.Attach( widget );

		_inPlay = widget;

		// Screen otherwise only refreshes in SimulateUI, after the first OnStart/OnUpdate have run
		Screen.UpdateFromEngine();

		// Starting play through automation must not activate a background or minimized editor.
		widget.Focus( activateWindow: false );
	}

	/// <summary>
	/// Releases the active play widget and its borrowed input and render targets.
	/// </summary>
	public static void ClearPlayMode()
	{
		if ( _inPlay is null )
			return;

		var widget = _inPlay;
		_inPlay = null;

		widget.Focused -= WidgetFocused;
		widget.Blurred -= WidgetBlurred;
		widget.MouseMove -= OnPlayWidgetMouseMove;
		if ( widget.IsValid() )
		{
			widget.Blur();
			widget.MouseTracking = false;
		}

		Sandbox.Engine.WindowInput.OnHostFocusChange( false );
		PlayWidgetInput.Detach();
	}

	/// <summary>
	/// When the editor gains focus of the game widget, tell the input system so it'll mouse capture (if it wants to)
	/// </summary>
	private static void WidgetFocused( FocusChangeReason reason )
	{
		if ( _inPlay is null )
			return;

		Sandbox.Engine.WindowInput.OnHostFocusChange( true );
	}

	/// <summary>
	/// When the editor loses focus of the game widget, tell the input system so it stops trying to do mouse capture.
	/// </summary>
	private static void WidgetBlurred( FocusChangeReason reason )
	{
		if ( _inPlay is null )
			return;

		Sandbox.Engine.WindowInput.OnHostFocusChange( false );
	}

	private static void OnPlayWidgetMouseMove( Vector2 local )
	{
		// SDL handles position when the widget is focused; only fill in the gap when unfocused.
		if ( _inPlay is null || _inPlay.IsFocused )
			return;

		var pixels = local * _inPlay.DpiScale;
		var pos = new Vector2( (int)pixels.x, (int)pixels.y );
		var delta = pos - InputRouter.MouseCursorPosition;

		InputRouter.OnMousePositionChange( pos.x, pos.y, delta.x, delta.y );
	}
}
