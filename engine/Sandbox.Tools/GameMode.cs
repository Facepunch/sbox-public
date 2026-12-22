using Sandbox.Engine;
using System;

namespace Editor;

/// <summary>
/// Registers a widget with the input system to use SDL and manages
/// inputs and focus as it relates to the editor's game widget.
/// </summary>
public static class GameMode
{
	static SceneRenderingWidget _inPlay;
#if !PANEL_WIDGETS
	static IntPtr _playWindow;
#endif
	internal static IntPtr PlayWindow { get; private set; }
	internal static SceneRenderingWidget PlayWidget => _inPlay.IsValid() ? _inPlay : null;

	/// <summary>
	/// Is a render widget the active play widget
	/// </summary>
	internal static bool IsPlayWidget( SceneRenderingWidget widget ) => widget == _inPlay;

	/// <summary>
	/// Given a widget, register it for SDL input, and tell the engine this is the swapchain we have
	/// </summary>
	/// <param name="widget"></param>
	public static void SetPlayWidget( SceneRenderingWidget widget )
	{
		if ( _inPlay == widget ) return;

		ClearPlayMode();

		// Blur before registering so SDL's fresh wrapper can't snapshot this widget as its
		// keyboard focus window - relative mouse mode is driven from the main editor window
		widget.Blur();

		widget.Focused += WidgetFocused;
		widget.Blurred += WidgetBlurred;
		widget.MouseTracking = true;
		widget.MouseMove += OnPlayWidgetMouseMove;

#if PANEL_WIDGETS
		// It's part of a panel window, which passes its input on
		PlayWidgetInput.Attach( widget );
#else
		_playWindow = widget._widget.winId();
		PlayWindow = Sandbox.Engine.QtSdlBridge.Register( _playWindow );
#endif
		NativeEngine.GameWindowNative.SetRenderTarget( PlayWindow, default );

#if !PANEL_WIDGETS
		// No SDL window wraps Qt's here: Qt owns the widget's input, and passes it on
		if ( PlayWindow == IntPtr.Zero ) PlayWidgetInput.Attach( widget );
#endif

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

		// Teardown also runs after Qt destroys the widget, when winId() is no longer safe.
		Sandbox.Engine.WindowInput.OnEditorGameFocusChange( PlayWindow, false );
		PlayWidgetInput.Detach();
		NativeEngine.GameWindowNative.SetRenderTarget( IntPtr.Zero, default );
#if !PANEL_WIDGETS
		Sandbox.Engine.QtSdlBridge.Unregister( _playWindow );
		_playWindow = default;
#endif
		PlayWindow = default;
	}

	/// <summary>
	/// When the editor gains focus of the game widget, tell the input system so it'll mouse capture (if it wants to)
	/// </summary>
	private static void WidgetFocused( FocusChangeReason reason )
	{
		if ( _inPlay is null )
			return;

		Sandbox.Engine.WindowInput.OnEditorGameFocusChange( PlayWindow, true );
	}

	/// <summary>
	/// When the editor loses focus of the game widget, tell the input system so it stops trying to do mouse capture.
	/// </summary>
	private static void WidgetBlurred( FocusChangeReason reason )
	{
		if ( _inPlay is null )
			return;

		Sandbox.Engine.WindowInput.OnEditorGameFocusChange( PlayWindow, false );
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
