using NativeEngine;
using Sandbox.Engine;
using Sandbox.UI;
using System;
using Sdl = Borealis.Sdl.SdlApi;

namespace Editor;

/// <summary>
/// The window on the desktop that a widget is shown in. It hands its input to <see cref="WidgetInput"/> before its panels
/// see it, and draws the widget's panel.
/// </summary>
internal sealed class WidgetWindow : PanelWindow, IWidgetWindow, ISurfaceInputHandler
{
	const float DefaultResizeBorder = 6;

	// Set before the base constructor runs, which asks what kind of window it is
	readonly WidgetHost _host;

	readonly TickPanel _tick;
	readonly Action<string> _setCursor;

	Vector2 _mouse;
	string _panelCursor;
	string _cursor;
	float _scale;
	bool _disposed;

	// The geometry is being set, so what the system says about it on the way isn't news
	bool _applying;

	public WidgetWindow( WidgetHost host )
		: base( host.Window.WindowTitle, WindowSize( host.Window ), ScreenUnits.ToDesktop( host.Window.Position ), !HasSystemFrame( host.Window ), vsync: false, CreationFlags( host.Window ) )
	{
		_host = host;

		var widget = host.Window;
		var isFloating = IsFloating( widget );

		BackgroundColor = Theme.WindowBackground;
		ShowInTaskbar = !isFloating && widget.WindowType is not (WindowFlags.Tool or WindowFlags.SplashScreen);
		KeepOnTop = isFloating || widget.HasWindowFlag( WindowFlags.WindowStaysOnTopHint );
		DropShadow = widget.WindowType == WindowFlags.Popup || !widget.HasWindowFlag( WindowFlags.NoDropShadowWindowHint );

		// Windows aren't see-through, so where a floating one leaves its corners empty the compositor cuts them off
		RoundedCorners = isFloating && (widget.TranslucentBackground || widget.WindowType == WindowFlags.Popup);
		Core.ActivateWhenShown = !isFloating && !widget.ShowWithoutActivating && !widget.RefusesActivation;
		Owner = OwnerOf( widget )?.Host?.Native as WidgetWindow;

		_scale = Surface.DpiScale;
		Core.DrawsLater = () => SceneRenderingWidget.DrawsLater( this );
		Surface.InputHandler = this;
		Surface.Tooltips.Delay = 0.7f;
		_setCursor = Surface.OnCursorChanged;
		Surface.OnCursorChanged = name => _panelCursor = name;

		OnCloseRequested = CloseRequested;
		OnMoved = ReadGeometry;
		OnResized = ReadGeometry;
		OnDisplayChanged = ReadGeometry;
		OnMinimized = ReadState;
		OnMaximized = ReadState;
		OnRestored = ReadState;

		UpdateIcon();

		_tick = new TickPanel( this ) { Parent = Root };
		widget.AttachPanel( Root );

		// The UI Panels dock lists the game's panels and picks from them, not the editor's own
		lock ( Sandbox.Internal.IPanel.InspectablePanels ) Sandbox.Internal.IPanel.InspectablePanels.Remove( Root );
	}

	internal Widget Widget => _host.Window;

	/// <summary>
	/// It's over other windows and never has the keyboard: what's typed goes to the active window, and from there to the popup.
	/// </summary>
	static bool IsFloating( Widget widget ) => widget.WindowType is WindowFlags.Popup or WindowFlags.ToolTip;

	/// <summary>
	/// The window this one stays in front of. A modal one that wasn't given any goes in front of the editor's.
	/// </summary>
	static Widget OwnerOf( Widget widget )
	{
		if ( widget.Parent is { } parent ) return parent.GetWindow();
		return widget.IsModal() && EditorWindow.IsValid() && EditorWindow != widget ? EditorWindow : null;
	}

	static bool HasSystemFrame( Widget widget ) => !IsFloating( widget ) && !widget.HasWindowFlag( WindowFlags.FramelessWindowHint ) && !widget.DrawsWindowFrame;

	static Vector2 WindowSize( Widget widget ) => new( MathF.Max( widget.Width, 1 ), MathF.Max( widget.Height, 1 ) );

	static Sdl.WindowFlags CreationFlags( Widget widget )
		=> IsFloating( widget ) || widget.HasWindowFlag( WindowFlags.WindowDoesNotAcceptFocus ) || widget.RefusesActivation ? Sdl.WindowFlags.NotFocusable : 0;

	/// <summary>
	/// The mouse goes through it to what's behind.
	/// </summary>
	public override bool IgnoresInput => _host?.Window.HasWindowFlag( WindowFlags.WindowTransparentForInput ) ?? false;

	private protected override void OnFirstShow()
	{
		if ( IgnoresInput ) Sdl.SetWindowMouseTransparent( Handle, true );
	}

	//
	// IWidgetWindow
	//

	public bool HasAppeared => IsShown;

	public float Scale => IsOpen ? Surface.DpiScale : 1;

	public LayoutRect Geometry
	{
		get
		{
			var position = ScreenUnits.ToUnits( Position );
			var size = Size;

			// A size in units is rounded up to pixels, so it's rounded down coming back
			return new LayoutRect( (int)MathF.Round( position.x ), (int)MathF.Round( position.y ), (int)(size.x + 0.01f), (int)(size.y + 0.01f) );
		}
		set
		{
			if ( IsMaximized ) return;

			_applying = true;

			var current = Geometry;
			if ( current.Size != value.Size ) Size = WindowSize( Widget ) with { x = MathF.Max( value.Width, 1 ), y = MathF.Max( value.Height, 1 ) };

			if ( current.X != value.X || current.Y != value.Y )
			{
				var position = ScreenUnits.ToDesktop( new Vector2( value.X, value.Y ) );
				Position = new Vector2( MathF.Round( position.x ), MathF.Round( position.y ) );
			}

			_applying = false;
		}
	}

	public WidgetWindowState State
	{
		get => IsMinimized ? WidgetWindowState.Minimized : IsMaximized ? WidgetWindowState.Maximized : WidgetWindowState.Normal;
		set
		{
			switch ( value )
			{
				case WidgetWindowState.Minimized: Minimize(); break;
				case WidgetWindowState.Maximized: Maximize(); break;
				default: Sdl.RestoreWindow( Handle ); break;
			}
		}
	}

	public void SetSizeLimits( LayoutSize min, LayoutSize max )
	{
		var applying = _applying;
		_applying = true;

		// The system refuses a smallest size over the largest, which it could be until both are set
		if ( MaxSize != 0 ) MaxSize = 0;
		MinSize = min;
		MaxSize = new Vector2(
			max.Width >= LayoutSize.WidgetUnlimited ? 0 : max.Width,
			max.Height >= LayoutSize.WidgetUnlimited ? 0 : max.Height );

		_applying = applying;

		// With no frame, or only one size, there's no edge to take hold of
		Resizable = !IsFloating( Widget ) && min != max;
		ResizeBorder = Resizable && !Widget.HasWindowFlag( WindowFlags.FramelessWindowHint ) ? DefaultResizeBorder : -1;
	}

	public void UpdateIcon()
	{
		using var icon = LoadIcon();
		if ( icon is not null ) SetIcon( icon );
	}

	Bitmap LoadIcon()
	{
		if ( Widget.WindowIcon is { } pixmap ) return Bitmap.CreateFromBytes( pixmap.GetPng() );
		if ( string.IsNullOrEmpty( Widget.WindowIconName ) ) return null;

		foreach ( var folder in (ReadOnlySpan<string>)["/core/tools/images/", "/addons/tools/assets/"] )
		{
			var path = folder + Widget.WindowIconName;
			if ( FileSystem.Root.FileExists( path ) ) return Bitmap.CreateFromBytes( FileSystem.Root.ReadAllBytes( path ).ToArray() );
		}

		return null;
	}

	public void Show( bool activate )
	{
		Core.ActivateWhenShown = activate;
		Core.MaxFramesPerSecond = 0;
		FadeIn();

		// The first time, it shows itself once it has drawn. After that it still has what was in it when it was hidden.
		if ( !IsShown ) return;

		PostedEvents.Flush();
		Frame();
		if ( !_disposed ) Core.Show();
	}

	const float FadeTime = 0.09f;

	bool _fadingIn;
	RealTimeSince _sinceShown;

	void FadeIn()
	{
		if ( _fadingIn || !IsFloating( Widget ) || !Widget.FadesIn || !EditorPreferences.Animations ) return;

		_fadingIn = true;
		_sinceShown = 0;
		Opacity = 0;
	}

	void ContinueFadeIn()
	{
		if ( !_fadingIn ) return;
		if ( !IsShown ) _sinceShown = 0;

		var shown = MathF.Min( _sinceShown / FadeTime, 1 );
		Opacity = shown * Widget.WindowOpacity;
		_fadingIn = shown < 1;
	}

	void IWidgetWindow.Hide()
	{
		Hide();

		// Nobody can see it, so there's no hurry to draw it
		Core.MaxFramesPerSecond = 1;
	}

	void IWidgetWindow.Activate() => Focus();
	void IWidgetWindow.Raise() => BringToFront();
	void IWidgetWindow.Lower() => SendToBack();

	public void CaptureMouse( bool capture ) => Sdl.CaptureMouse( capture );

	void IDisposable.Dispose()
	{
		_disposed = true;
		Dispose();
	}

	/// <summary>
	/// The system closes a window with the one it belongs to.
	/// </summary>
	private protected override void OnClosing()
	{
		// The render thread may be drawing it
		BorealisVulkanRenderBackend.JoinRenderThread();
		PlayWidgetInput.OnWindowClosing( this );

		// Null if the window couldn't be opened at all
		if ( _disposed || _host is null ) return;
		_disposed = true;
		_host.OnNativeClosed();
	}

	//
	// What happens to it
	//

	/// <summary>
	/// The widget decides, and it's what closes the window.
	/// </summary>
	bool CloseRequested()
	{
		if ( !WidgetInput.IsBlocked( Widget ) ) Widget.Close();
		PostedEvents.Flush();
		return false;
	}

	void ReadGeometry()
	{
		if ( _applying || _disposed || IsMinimized ) return;

		_host.OnGeometryChanged( Geometry );
		PostedEvents.Flush();
	}

	void ReadState()
	{
		if ( _disposed ) return;

		_host.OnStateChanged( State );
		ReadGeometry();
	}

	/// <summary>
	/// Once a frame, before the panels are laid out.
	/// </summary>
	void Tick()
	{
		// A window being resized draws outside the editor's frame, when the render thread may still be drawing it
		BorealisVulkanRenderBackend.JoinRenderThread();

		WidgetInput.Frame();
		if ( _disposed ) return;

		Widget.AnimateAll();
		ContinueFadeIn();

		if ( _scale != Surface.DpiScale )
		{
			_scale = Surface.DpiScale;
			ReadGeometry();
			Widget.UpdateTree();
		}

		var cursor = CurrentCursor( out var custom );
		if ( cursor == _cursor ) return;
		_cursor = cursor;
		Core.HasCustomCursor = custom;
		_setCursor( cursor );
	}

	string CurrentCursor( out bool custom )
	{
		if ( WidgetInput.DragCursor is { } drag ) return Cursors.GetName( drag, null, out custom );

		custom = false;
		var widget = WidgetInput.Grabbed ?? WidgetInput.Hovered;
		if ( widget is not { IsValid: true } || widget.GetWindow() != Widget ) return null;

		if ( widget.HostsPanels && _panelCursor is not null ) return _panelCursor;
		return Cursors.GetName( widget.GetEffectiveCursor( out var image ), image, out custom );
	}

	//
	// ISurfaceInputHandler
	//

	/// <summary>
	/// How many times in a row the last button was clicked.
	/// </summary>
	public static int Clicks { get; private set; } = 1;

	bool ISurfaceInputHandler.OwnsCursor => PlayWidgetInput.OwnsCursor( this );

	static KeyboardModifiers Modifiers => DesktopEvents.Modifiers( Sdl.GetModState() );

	void ISurfaceInputHandler.MouseMoved( Vector2 position )
	{
		_mouse = position / Surface.DpiScale;
		WidgetInput.MouseMoved( Widget, _mouse, Modifiers );
	}

	void ISurfaceInputHandler.MouseLeft() => WidgetInput.MouseLeft( Widget );

	bool ISurfaceInputHandler.MouseButton( ButtonCode button, bool down, int clicks, KeyboardModifiers modifiers )
	{
		if ( ToMouseButton( button ) is not { } mouseButton ) return false;
		Clicks = clicks;

		if ( down ) WidgetInput.MousePressed( Widget, mouseButton, _mouse, modifiers, doubleClick: clicks > 0 && clicks % 2 == 0 );
		else WidgetInput.MouseReleased( Widget, mouseButton, _mouse, modifiers );

		if ( WidgetInput.PassToPanels ) return false;

		// Clicking away from a panel's menu closes it, whatever was clicked
		if ( down ) BasePopup.CloseAll();
		return true;
	}

	bool ISurfaceInputHandler.MouseWheel( Vector2 delta, KeyboardModifiers modifiers )
	{
		WidgetInput.MouseWheel( Widget, delta * 120, modifiers );
		return !WidgetInput.PassToPanels;
	}

	bool ISurfaceInputHandler.Key( in SurfaceKey key )
	{
		if ( key is { Button: ButtonCode.KEY_APP, Down: true } )
		{
			WidgetInput.ContextMenuKey( Widget );
			return true;
		}

		WidgetInput.Key( Widget, KeyMap.Translate( key ), key.Down );
		return !WidgetInput.PassToPanels;
	}

	bool ISurfaceInputHandler.Text( string text )
	{
		WidgetInput.Text( Widget, text );
		return !WidgetInput.PassToPanels;
	}

	bool ISurfaceInputHandler.IsBlocked => WidgetInput.IsBlocked( Widget );

	bool ISurfaceInputHandler.Composition( string text ) => WidgetInput.Composition( Widget, text );

	Rect? ISurfaceInputHandler.CaretRect => WidgetInput.CaretRect( Widget ) is { } rect ? rect * Surface.DpiScale : null;

	void ISurfaceInputHandler.FocusChanged( bool focused )
	{
		if ( focused )
		{
			WidgetInput.SetActiveWindow( Widget );
			if ( WidgetInput.IsBlocked( Widget ) ) WidgetInput.ActivateModal( Widget );
		}
		else if ( WidgetInput.ActiveWindow == Widget )
		{
			WidgetInput.CloseAllPopups();
			WidgetInput.ReleaseGrab();
			WidgetInput.SetActiveWindow( null );
		}

		PostedEvents.Flush();
	}

	// What the system is dragging over the window
	DragData _dragged;

	bool ISurfaceInputHandler.DragEnter( IReadOnlyList<string> files, string text )
	{
		// Something of ours that went out and came back is still what it was
		_dragged = DragData.Current ?? new DragData( files, text );
		return true;
	}

	Sandbox.UI.DropAction? ISurfaceInputHandler.DragOver( Vector2 position )
	{
		if ( _dragged is null ) return Sandbox.UI.DropAction.None;
		return ToPanels( WidgetInput.SystemDragMove( Widget, position / Surface.DpiScale, _dragged, WidgetInput.SystemModifiers ) );
	}

	void ISurfaceInputHandler.DragLeave()
	{
		if ( _dragged is null ) return;
		WidgetInput.DragLeave();
		ForgetDragged();
	}

	Sandbox.UI.DropAction? ISurfaceInputHandler.Drop( Vector2 position )
	{
		if ( _dragged is not { } data ) return Sandbox.UI.DropAction.None;

		var action = WidgetInput.SystemDrop( Widget, position / Surface.DpiScale, data, WidgetInput.SystemModifiers );
		ForgetDragged();
		return ToPanels( action );
	}

	void ForgetDragged()
	{
		if ( _dragged != DragData.Current ) _dragged.Destroy();
		_dragged = null;
	}

	/// <summary>
	/// Panels have no links. What's linked to stays where it is, as when it's copied.
	/// </summary>
	static Sandbox.UI.DropAction ToPanels( DropAction action ) => action switch
	{
		DropAction.Ignore => Sandbox.UI.DropAction.None,
		DropAction.Move => Sandbox.UI.DropAction.Move,
		_ => Sandbox.UI.DropAction.Copy
	};

	static MouseButtons? ToMouseButton( ButtonCode button ) => button switch
	{
		ButtonCode.MouseLeft => MouseButtons.Left,
		ButtonCode.MouseRight => MouseButtons.Right,
		ButtonCode.MouseMiddle => MouseButtons.Middle,
		ButtonCode.MouseBack => MouseButtons.Back,
		ButtonCode.MouseForward => MouseButtons.Forward,
		_ => null
	};

	/// <summary>
	/// Hears when the window's panels start a frame.
	/// </summary>
	sealed class TickPanel : Panel
	{
		readonly WidgetWindow _window;

		public TickPanel( WidgetWindow window )
		{
			_window = window;
			Style.Position = PositionMode.Absolute;
			Style.Width = 0;
			Style.Height = 0;
			Style.PointerEvents = PointerEvents.None;
		}

		public override void Tick() => _window.Tick();
	}
}
