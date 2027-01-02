using Sandbox.Engine;
using Sandbox.UI;
using System;
using Sdl = Borealis.Sdl.SdlApi;

namespace Editor;

/// <summary>
/// The mouse, keyboard and styles, for the whole editor.
/// </summary>
public static class Application
{
	/// <summary>
	/// Called when any widget is clicked. Can set MouseEvent.Accepted to true to prevent the Widget's OnMouseClick from firing.
	/// </summary>
	public static Action<Widget, MouseEvent> OnWidgetClicked { get; set; }

	/// <inheritdoc cref="Widget.SetStyles"/>.
	public static void SetStyles( string style ) => Widget.SetApplicationStyles( style );

	internal static void ReloadStyles()
	{
		var sheet = "";

		foreach ( var file in FileSystem.Root.FindFile( "/addons/tools/assets/styles/", "*.css" ) )
		{
			var txt = FileSystem.Root.ReadAllText( $"/addons/tools/assets/styles/{file}" );
			txt = Theme.ParseVariables( txt );

			sheet += $"\n{txt}\n";
		}

		SetStyles( sheet );
	}

	/// <summary>
	/// Will process all of the UI events - allowing the UI to stay responsive during a blocking call.
	/// </summary>
	public static void Spin()
	{
		if ( !IsInFrame ) NestedLoop.Spin();
		EditorSplashScreen.Pump();
	}

	/// <summary>
	/// The editor is in the middle of its frame, so <see cref="Spin"/> mustn't process events inside it.
	/// </summary>
	internal static bool IsInFrame { get; set; }

	/// <summary>
	/// How many pixels a UI unit is on the primary display.
	/// </summary>
	public static float DpiScale => ScreenUnits.Screens[0].Scale;

	/// <summary>
	/// Get/Set cursor position.
	/// </summary>
	public static Vector2 CursorPosition
	{
		get => ScreenUnits.ToUnits( UnscaledCursorPosition );
		set => UnscaledCursorPosition = ScreenUnits.ToDesktop( value );
	}

	/// <summary>
	/// The cursor position, not scaled for DPI
	/// </summary>
	public static Vector2 UnscaledCursorPosition
	{
		get
		{
			Sdl.GetGlobalMouseState( out var x, out var y );
			return new Vector2( x, y );
		}
		set
		{
			// The cursor can only be put somewhere in a window
			if ( (WidgetInput.ActiveWindow ?? WidgetInput.Hovered?.GetWindow())?.Host?.Native is not WidgetWindow window ) return;

			WarpCursor( window, value );
		}
	}

	static void WarpCursor( WidgetWindow window, Vector2 desktop )
	{
		var position = desktop - window.Position;
		Sdl.WarpMouseInWindow( window.Handle, position.x, position.y );

		// The OS can still report the old position until the warp lands.
		_lastCursorPosition = _lastMovePosition = desktop;
	}

	/// <summary>
	/// Wrap the cursor inside a widget's margin in UI units. Returns true if a move was requested.
	/// </summary>
	public static bool WrapCursor( Widget widget, int margin )
	{
		if ( widget.GetWindow().Host?.Native is not WidgetWindow window ) return false;

		// Use the window's scale even when the cursor has crossed onto another display.
		var scale = window.PixelsToWindow( new Vector2( window.Scale ) );
		var bounds = (widget.LocalRect.Shrink( margin ) + widget.WindowOffset) * scale + window.Position;
		if ( CursorWrapTarget( UnscaledCursorPosition, bounds ) is not { } target ) return false;

		WarpCursor( window, target );
		return true;
	}

	internal static Vector2? CursorWrapTarget( Vector2 position, Rect bounds )
	{
		// Round inward so the cursor can't land outside and immediately wrap back.
		var min = bounds.Ceiling().TopLeft;
		var max = bounds.Floor().BottomRight;
		if ( min.x >= max.x || min.y >= max.y ) return null;

		static float Wrap( float value, float min, float max ) => value < min ? max : value > max ? min : value;
		var target = new Vector2( Wrap( position.x, min.x, max.x ), Wrap( position.y, min.y, max.y ) );

		if ( target == position || !ScreenUnits.ScreenAtDesktop( target ).Desktop.IsInside( target ) ) return null;
		return target;
	}

	/// <summary>
	/// Whether setting <see cref="CursorPosition"/> or <see cref="UnscaledCursorPosition"/> only moves the cursor while
	/// it's hidden (<see cref="CursorShape.Blank"/>) over the widget it's in. True under XWayland, which otherwise leaves
	/// it where the compositor has it: hide the cursor for as long as you keep moving it back.
	/// </summary>
	public static bool CursorMovesOnlyWhenHidden => XWayland.IsRunning;

	/// <summary>
	/// The cursor delta between this and previous frame. In a widget's mouse move handler, how far it moved since the last
	/// one, or since it was put somewhere.
	/// </summary>
	public static Vector2 CursorDelta { get; private set; }

	/// <summary>
	/// The mouse wheel delta between this and previous frame
	/// </summary>
	public static Vector2 MouseWheelDelta { get; private set; }

	static Vector2 _lastCursorPosition;
	static Vector2 _lastMovePosition;
	internal static Vector2 accumulatedCursorDelta = Vector2.Zero;

	/// <summary>
	/// Widgets are about to hear that the mouse moved. That's before the frame starts, so what it measures there would miss
	/// most of the movement. Returns the frame's delta, for <see cref="EndMove"/>.
	/// </summary>
	internal static Vector2 StartMove( Vector2 position )
	{
		var frameDelta = CursorDelta;
		CursorDelta = (position - _lastMovePosition) / DpiScale;
		_lastMovePosition = position;
		return frameDelta;
	}

	internal static void EndMove( Vector2 frameDelta ) => CursorDelta = frameDelta;

	internal static void StartFrame()
	{
		WidgetInput.Frame();

		var position = UnscaledCursorPosition;
		CursorDelta = (position - _lastCursorPosition) / DpiScale;
		_lastCursorPosition = position;

		MouseWheelDelta = accumulatedCursorDelta;
		accumulatedCursorDelta = Vector2.Zero;
	}

	/// <summary>
	/// Returns which keyboard modified keys are held down right at this point.
	/// </summary>
	public static KeyboardModifiers KeyboardModifiers => DesktopEvents.Modifiers( Sdl.GetModState() );

	/// <summary>
	/// Returns the current state of the mouse buttons.
	/// </summary>
	public static MouseButtons MouseButtons => WidgetInput.Buttons;

	/// <summary>
	/// Returns whether or not a key is currently being held down.
	/// </summary>
	public static bool IsKeyDown( KeyCode code ) => WidgetInput.IsKeyDown( code );

	/// <summary>
	/// Converts an editor keycode to a string used by the game
	/// </summary>
	public static string KeyCodeToString( KeyCode code ) => KeyTranslation.CodeToString( KeyMap.ToButton( code ) );

	/// <summary>
	/// The <see cref="Widget"/> that has the keyboard input focus, or <c>null</c>if no widget in this application has the focus.
	/// </summary>
	public static Widget FocusWidget => WidgetInput.FocusWidget;

	/// <summary>
	/// The Widget that is currently hovered
	/// </summary>
	public static Widget HoveredWidget => WidgetInput.Hovered;

	/// <summary>
	/// Get the current editor if any. Will return null if we're not in the editor, or there is no active editor session.
	/// </summary>
	public static EditorSystem Editor => IToolsDll.Current?.ActiveEditor;
}
