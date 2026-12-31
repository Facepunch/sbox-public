using System;

namespace Editor;

/// <summary>
/// Puts a widget that's a window on screen, and passes on what happens to it there.
/// </summary>
internal sealed class WidgetHost : IDisposable
{
	/// <summary>
	/// Makes the operating system's window. Null runs widgets with no windows at all, as tests do.
	/// </summary>
	internal static Func<WidgetHost, IWidgetWindow> CreateWindow { get; set; } = static host => new WidgetWindow( host );

	static readonly List<WidgetHost> _all = new();

	readonly Widget _window;

	WidgetWindowState _state;

	public WidgetHost( Widget window )
	{
		_window = window;
		_all.Add( this );
	}

	/// <summary>
	/// The stylesheet every widget has was replaced.
	/// </summary>
	public static void RefreshStyles()
	{
		foreach ( var host in _all.ToArray() )
			host._window.RefreshStyle();
	}

	/// <summary>
	/// The window in front at a position on screen, as far as we can tell: the last one used, or one that belongs to it.
	/// Null if there are none of ours there.
	/// </summary>
	public static Widget WindowAt( Vector2 screenPosition )
	{
		Widget found = null;

		for ( var i = _all.Count - 1; i >= 0; i-- )
		{
			var window = _all[i]._window;
			if ( !window.Visible || _all[i]._state == WidgetWindowState.Minimized || window.HasWindowFlag( WindowFlags.WindowTransparentForInput ) ) continue;
			if ( !window.ScreenRect.IsInside( screenPosition ) ) continue;

			if ( found is null || WidgetInput.IsOwnedBy( window, found ) ) found = window;
		}

		return found;
	}

	/// <summary>
	/// It's the window in use, so it's in front of the others.
	/// </summary>
	public void BroughtToFront()
	{
		if ( _all[^1] == this || !_all.Remove( this ) ) return;
		_all.Add( this );
	}

	public Widget Window => _window;

	/// <summary>
	/// The operating system's window, once it has been shown.
	/// </summary>
	public IWidgetWindow Native { get; private set; }

	/// <summary>
	/// Where the window was before it was maximized or minimized.
	/// </summary>
	public LayoutRect NormalGeometry { get; private set; }

	public WidgetWindowState State
	{
		get => _state;
		set
		{
			if ( _state == value ) return;
			OnStateChanged( value );
			if ( Native is { } native ) native.State = value;
		}
	}

	public void Show()
	{
		var activate = !_window.ShowWithoutActivating && !_window.RefusesActivation && _window.WindowType is not (WindowFlags.ToolTip or WindowFlags.Popup);

		if ( Native is null && CreateWindow is { } create )
		{
			Native = create( this );
			Native.Title = _window.WindowTitle;
			Native.SetSizeLimits( _window.MinSizeLimit, _window.MaxSizeLimit );
			if ( _window.WindowOpacity < 1 ) Native.Opacity = _window.WindowOpacity;
			if ( _state != WidgetWindowState.Normal ) Native.State = _state;
		}

		if ( _state == WidgetWindowState.Normal ) NormalGeometry = _window.Geometry;

		Native?.Show( activate );

		BroughtToFront();

		if ( _window.WindowType == WindowFlags.Popup ) WidgetInput.OpenPopup( _window );
		else if ( activate && Native is null ) WidgetInput.SetActiveWindow( _window );
	}

	public void Hide()
	{
		WidgetInput.ClosePopup( _window );

		// It appears by itself once it has drawn something, so one that hasn't yet can't be hidden
		if ( Native is { HasAppeared: false } ) CloseNative();
		else Native?.Hide();

		if ( Native is null && WidgetInput.ActiveWindow == _window ) WidgetInput.SetActiveWindow( null );
	}

	public void Activate()
	{
		if ( _window.RefusesActivation ) return;

		if ( Native is { } native ) native.Activate();
		else if ( _window.Visible ) WidgetInput.SetActiveWindow( _window );
	}

	/// <summary>
	/// The window was moved or resized by the user, or by the system.
	/// </summary>
	public void OnGeometryChanged( LayoutRect rect )
	{
		if ( _state == WidgetWindowState.Minimized ) return;
		if ( _state == WidgetWindowState.Normal ) NormalGeometry = rect;

		_window.OnWindowGeometry( rect );
	}

	public void OnStateChanged( WidgetWindowState state )
	{
		if ( _state == state ) return;

		if ( _state == WidgetWindowState.Normal ) NormalGeometry = _window.Geometry;
		_state = state;

		_window.OnWindowStateChanged();
	}

	/// <summary>
	/// The window went away by itself, as one does with the window it belongs to. The next time the widget's shown it
	/// gets another.
	/// </summary>
	public void OnNativeClosed()
	{
		Native = null;
		_window.DetachPanel();
	}

	void CloseNative()
	{
		var native = Native;
		if ( native is null ) return;

		OnNativeClosed();
		native.Dispose();
	}

	public void Dispose()
	{
		_all.Remove( this );
		Hide();

		if ( WidgetInput.ActiveWindow == _window ) WidgetInput.SetActiveWindow( null );
		CloseNative();
	}
}
