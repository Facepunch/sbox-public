using System;

namespace Editor;

public partial class Widget
{
	WindowFlags _windowFlags;

	WidgetHost _host;

	/// <summary>
	/// What makes this a window on screen. Only a window has one, once something needs it.
	/// </summary>
	internal WidgetHost Host => _host;

	/// <summary>
	/// What kind of window this is, if it is one, and what it has around it.
	/// </summary>
	public WindowFlags WindowFlags
	{
		get => _windowFlags;
		set
		{
			if ( _windowFlags == value ) return;

			if ( ((_windowFlags | value) & WindowFlags.Window) == 0 )
			{
				_windowFlags = value;
				return;
			}

			// Becoming a window, or a different one, takes it off screen until it's shown again
			var keepPosition = ((_windowFlags ^ value) & WindowFlags.Window) == 0 && (_visible || _moved);
			var position = Position;

			Reparent( _parent, value );
			if ( keepPosition ) Position = position;
		}
	}

	internal WindowFlags WindowType => _windowFlags & WindowFlags.WindowType_Mask;

	// Setting one keeps only that one. Callers depend on what this leaves them with.
	internal void SetWindowFlag( WindowFlags f, bool b ) => WindowFlags = b ? (_windowFlags & f) : (_windowFlags & ~f);
	internal bool HasWindowFlag( WindowFlags f ) => _windowFlags.Contains( f );

	/// <summary>
	/// A window with no title bar or border.
	/// </summary>
	public bool IsFramelessWindow
	{
		get => HasWindowFlag( WindowFlags.Window | WindowFlags.FramelessWindowHint );
		set => WindowFlags = value ? WindowFlags.Window | WindowFlags.FramelessWindowHint : WindowFlags.Widget;
	}

	/// <summary>
	/// A window that floats over the rest and never takes the keyboard.
	/// </summary>
	public bool IsTooltip
	{
		get => HasWindowFlag( WindowFlags.ToolTip );
		set => WindowFlags = value ? WindowFlags.ToolTip | WindowFlags.FramelessWindowHint | WindowFlags.NoDropShadowWindowHint : WindowFlags.Widget;
	}

	/// <summary>
	/// A window that has the mouse and keyboard while it's up, and goes away with a press anywhere else.
	/// </summary>
	public bool IsPopup
	{
		get => HasWindowFlag( WindowFlags.Popup );
		set => WindowFlags = value ? WindowFlags.Popup | WindowFlags.FramelessWindowHint | WindowFlags.NoDropShadowWindowHint : WindowFlags.Widget;
	}

	/// <summary>
	/// Whether this is a window of its own, not part of its parent.
	/// </summary>
	public bool IsWindow
	{
		get => HasWindowFlag( WindowFlags.Window );
		set => SetWindowFlag( WindowFlags.Window, value );
	}

	/// <summary>
	/// Whether the title bar has a button to maximize the window.
	/// </summary>
	public bool HasMaximizeButton
	{
		set
		{
			SetWindowFlag( WindowFlags.Customized, value );
			SetWindowFlag( WindowFlags.MaximizeButton, value );
		}

		get => !HasWindowFlag( WindowFlags.MaximizeButton );
	}

	/// <summary>
	/// Delete this widget when close is pressed
	/// </summary>
	public bool DeleteOnClose { get; set; }

	/// <summary>
	/// Showing this window leaves the keyboard where it is.
	/// </summary>
	public bool ShowWithoutActivating { get; set; }

	internal bool RefusesActivation { get; private set; }

	/// <summary>
	/// Calling this will stop the window taking focus away from other windows.
	/// </summary>
	public void DisableWindowActivation() => RefusesActivation = true;

	/// <summary>
	/// The scale this widget is using (multiplying Size by this value gives the actual native size)
	/// </summary>
	public float DpiScale => GetWindow()._host?.Native?.Scale ?? ScreenUnits.ScreenAt( this ).Scale;

	void OpenHost()
	{
		_host ??= new WidgetHost( this );
		_host.Show();
	}

	void HideHost() => _host?.Hide();

	void CloseHost()
	{
		_host?.Dispose();
		_host = null;
	}

	WidgetHost EnsureHost() => _host ??= new WidgetHost( this );

	/// <summary>
	/// If a window - will close
	/// </summary>
	public virtual void Close() => TryClose();

	/// <summary>
	/// Ask to close, then hide or destroy it. False if it wouldn't.
	/// </summary>
	internal bool TryClose()
	{
		if ( !IsValid || _closing ) return true;
		_closing = true;

		using var _ = PostedEvents.Dispatch();

		try
		{
			if ( !Guard.Run( this, static x => x.OnClose(), true ) ) return false;

			Guard.Run( this, static x => x.OnClosed() );
			if ( !IsValid ) return true;

			if ( !_hidden ) SetVisible( false );
			if ( DeleteOnClose ) Destroy();
			return true;
		}
		finally
		{
			_closing = false;
		}
	}

	bool _closing;

	/// <summary>
	/// Called when a window is about to be closed.
	/// </summary>
	protected virtual bool OnClose() => true;

	/// <summary>
	/// Called when a window is closed.
	/// </summary>
	protected virtual void OnClosed()
	{

	}

	//
	// State
	//

	/// <summary>
	/// Show the window minimized.
	/// </summary>
	public void MakeMinimized()
	{
		if ( !IsWindow ) return;
		EnsureHost().State = WidgetWindowState.Minimized;
		SetVisible( true );
	}

	/// <summary>
	/// The window was minimized, maximized or put back.
	/// </summary>
	internal virtual void OnWindowStateChanged() { }

	/// <summary>
	/// The window got or lost the keyboard.
	/// </summary>
	internal virtual void OnWindowActiveChanged( bool active ) => RefreshStyleState();

	/// <summary>
	/// Whether the window is minimized.
	/// </summary>
	public bool IsMinimized => _host?.State == WidgetWindowState.Minimized;

	/// <summary>
	/// Show the window maximized.
	/// </summary>
	public void MakeMaximized()
	{
		if ( !IsWindow ) return;
		EnsureHost().State = WidgetWindowState.Maximized;
		SetVisible( true );
	}

	/// <summary>
	/// Whether the window is maximized.
	/// </summary>
	public bool IsMaximized => _host?.State == WidgetWindowState.Maximized;

	/// <summary>
	/// Set the maximized window state without showing the window, unlike <see cref="MakeMaximized"/>.
	/// </summary>
	public void SetMaximized( bool maximized )
	{
		if ( !IsWindow || IsMaximized == maximized ) return;
		EnsureHost().State = maximized ? WidgetWindowState.Maximized : WidgetWindowState.Normal;
	}

	/// <summary>
	/// Show the window neither minimized nor maximized.
	/// </summary>
	public void MakeWindowed()
	{
		if ( !IsWindow ) return;
		EnsureHost().State = WidgetWindowState.Normal;
		SetVisible( true );
	}

	internal WindowModality Modality { get; private set; }

	/// <summary>
	/// Set this window to be modal. This means it will appear on top of everything and block input to everything else.
	/// </summary>
	public void SetModal( bool on, bool application = false )
	{
		Modality = !on ? WindowModality.None : application ? WindowModality.Application : WindowModality.Window;
	}

	/// <summary>
	/// Returns true if this is a modal window. This means it will appear on top of everything and block input to everything else.
	/// </summary>
	public bool IsModal() => Modality != WindowModality.None;

	/// <summary>
	/// The text on the window's title bar and in the taskbar.
	/// </summary>
	public virtual string WindowTitle
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value ?? "";
			if ( _host?.Native is { } native ) native.Title = field;
		}
	} = "";

	/// <summary>
	/// Set the window's icon from an image in the tools assets.
	/// </summary>
	public virtual void SetWindowIcon( string name )
	{
		WindowIconName = name;
		_host?.Native?.UpdateIcon();
	}

	/// <summary>
	/// Set the window's icon.
	/// </summary>
	public virtual void SetWindowIcon( Pixmap icon )
	{
		WindowIcon = icon;
		WindowIconName = null;
		_host?.Native?.UpdateIcon();
	}

	internal string WindowIconName { get; private set; }
	internal Pixmap WindowIcon { get; private set; }

	/// <summary>
	/// How opaque the window is, from 0 to 1.
	/// </summary>
	public float WindowOpacity
	{
		get;
		set
		{
			field = Math.Clamp( value, 0, 1 );
			if ( _host?.Native is { } native ) native.Opacity = field;
		}
	} = 1;

	/// <summary>
	/// Fade in when it's shown, if it's a popup.
	/// </summary>
	internal bool FadesIn { get; set; } = true;

	/// <summary>
	/// Centre this window. Visible windows stay on their current screen;
	/// windows not yet shown open centred over the main editor window.
	/// </summary>
	internal void CenterWindow() => CenterOver( !Visible && EditorWindow.IsValid() && EditorWindow != this ? EditorWindow : null );

	/// <summary>
	/// Nobody said where this window goes: over the one it belongs to, unless it's too big for the screen.
	/// </summary>
	void PlaceWindow()
	{
		var over = _parent?.GetWindow() is { Visible: true } parent ? parent : EditorWindow is { IsValid: true, Visible: true } editor && editor != this ? editor : null;
		var room = (LayoutSize)ScreenUnits.ScreenAt( over ?? this ).WorkArea.Size;
		if ( _rect.Size != _rect.Size.AtMost( room ) ) return;

		var resized = _resized;
		CenterOver( over );
		_resized = resized;
	}

	/// <summary>
	/// Centre this window over another, or on its screen.
	/// </summary>
	void CenterOver( Widget relativeTo )
	{
		// It may not have been measured yet
		if ( !_visible && !_resized )
		{
			_layout?.Activate();
			FitContents();
		}

		var screen = ScreenUnits.ScreenAt( relativeTo ?? this );
		var size = _rect.Size.AtMost( (LayoutSize)screen.WorkArea.Size );
		var around = relativeTo?.ScreenRect ?? screen.WorkArea;

		var x = Math.Clamp( around.Center.x - size.Width * 0.5f, screen.WorkArea.Left, screen.WorkArea.Right - size.Width );
		var y = Math.Clamp( around.Center.y - size.Height * 0.5f, screen.WorkArea.Top, screen.WorkArea.Bottom - size.Height );

		SetGeometry( new LayoutRect( LayoutSize.ToUnit( x ), LayoutSize.ToUnit( y ), size.Width, size.Height ) );
	}

	/// <summary>
	/// Put the window where it was, unless that's somewhere there's no screen any more.
	/// </summary>
	internal bool TryRestoreGeometry( Rect rect )
	{
		if ( !(rect.Width > 0 && rect.Height > 0) ) return false;

		if ( ScreenUnits.ScreenContaining( rect.Center ) is null )
		{
			// Most of it is off the side of a screen, so move it there
			if ( ScreenUnits.Screens.FirstOrDefault( x => x.Bounds.Overlaps( rect ) ) is not { WorkArea: var screen } ) return false;

			rect.Position = new Vector2(
				MathF.Max( MathF.Min( rect.Left, screen.Right - rect.Width ), screen.Left ),
				MathF.Max( MathF.Min( rect.Top, screen.Bottom - rect.Height ), screen.Top ) );
		}

		SetGeometry( new LayoutRect( LayoutSize.ToUnit( rect.Left ), LayoutSize.ToUnit( rect.Top ), LayoutSize.ToUnit( rect.Width ), LayoutSize.ToUnit( rect.Height ) ) );
		return true;
	}

	/// <summary>
	/// Serialize position and size of this widget to a string, which can then be passed to <see cref="RestoreGeometry"/>.
	/// </summary>
	/// <returns></returns>
	public string SaveGeometry()
	{
		var normal = _host?.NormalGeometry ?? _rect;
		return Convert.ToBase64String( System.Text.Encoding.UTF8.GetBytes( FormattableString.Invariant(
			$"rect {normal.X} {normal.Y} {normal.Width} {normal.Height} {(IsMaximized ? 1 : 0)}" ) ) );
	}

	/// <summary>
	/// Restore position and size previously stored via <see cref="SaveGeometry"/>.
	/// Returns false if the state is empty or no longer valid, e.g. after monitor or DPI changes.
	/// </summary>
	/// <param name="state"></param>
	public bool RestoreGeometry( string state )
	{
		var parts = System.Text.Encoding.UTF8.GetString( DecodeLayoutState( state ) ).Split( ' ' );
		if ( parts.Length != 6 || parts[0] != "rect" ) return false;

		Span<int> values = stackalloc int[5];
		for ( var i = 0; i < 5; i++ )
		{
			if ( !int.TryParse( parts[i + 1], System.Globalization.CultureInfo.InvariantCulture, out values[i] ) ) return false;
		}

		var rect = new LayoutRect( values[0], values[1], values[2], values[3] );
		if ( !IsWindow )
		{
			SetGeometry( rect );
			return true;
		}

		if ( !TryRestoreGeometry( rect ) ) return false;
		SetMaximized( values[4] != 0 );
		return true;
	}

	/// <summary>
	/// Decode a persisted layout or geometry. Missing or malformed state restores as empty.
	/// </summary>
	private protected static byte[] DecodeLayoutState( string state )
	{
		if ( string.IsNullOrEmpty( state ) )
			return [];

		try
		{
			return Convert.FromBase64String( state );
		}
		catch ( FormatException )
		{
			return [];
		}
	}
}
