using System;

namespace Editor;

/// <summary>
/// Sends the mouse and keyboard to widgets: who's hovered, who has the mouse while a button is held, who has the
/// keyboard, and which windows are in the way. One for the whole editor, as there's one of each.
/// </summary>
internal static partial class WidgetInput
{
	static readonly List<Widget> _popups = new();
	static readonly List<Widget> _entered = new();

	// Has every mouse event while a button is held, wherever the mouse goes
	static Widget _grab;

	// The widget right under the mouse, as last seen by enter and leave
	static Widget _hovered;

	// Asked for the keyboard while hidden: it gets it when it's shown
	static Widget _focusWhenShown;

	static PointerState _pointer;
	static Widget _pointerWindow;

	/// <summary>
	/// The window that has the keyboard, not counting popups, which only borrow it.
	/// </summary>
	public static Widget ActiveWindow { get; private set; }

	/// <summary>
	/// The widget that has the keyboard.
	/// </summary>
	public static Widget FocusWidget { get; private set; }

	/// <summary>
	/// The widget right under the mouse.
	/// </summary>
	public static Widget Hovered => _hovered;

	/// <summary>
	/// The widget that has the mouse because a button was pressed on it, until every button is up.
	/// </summary>
	public static Widget Grabbed => _grab;

	public static MouseButtons Buttons => _pointer.Buttons;

	/// <summary>
	/// Where the mouse was on the screen when it was last heard of.
	/// </summary>
	public static Vector2 ScreenPosition => _pointer.ScreenPosition;

	/// <summary>
	/// How many times a button has been pressed, to tell whether two things happened in the same press.
	/// </summary>
	public static int PressCount { get; private set; }

	/// <summary>
	/// A widget that hosts panels had the event being sent and left it to them. Set by its handlers.
	/// </summary>
	public static bool PassToPanels { get; set; }

	/// <summary>
	/// While something's being dragged, what Escape does instead of what it would.
	/// </summary>
	public static Action OnEscape { get; set; }

	/// <summary>
	/// Whether a key is down, as far as our windows have heard.
	/// </summary>
	public static bool IsKeyDown( KeyCode key ) => _keysDown.Contains( key );

	static readonly HashSet<KeyCode> _keysDown = new();

	/// <summary>
	/// The game has the keyboard now, so we won't hear of the keys that are down being let go.
	/// </summary>
	public static void ForgetKeys() => _keysDown.Clear();

	/// <summary>
	/// The top popup. Popups open from each other, so it's the one in use.
	/// </summary>
	public static Widget ActivePopup => _popups.Count > 0 ? _popups[^1] : null;

	/// <summary>
	/// Back to nothing hovered, focused or pressed, for tests.
	/// </summary>
	internal static void Reset()
	{
		_popups.Clear();
		_modals.Clear();
		_entered.Clear();
		_statusTipShown = null;
		_dragTarget = null;
		ResetDrag();
		_dragPosition = default;
		_dragModifiers = 0;
		PassToPanels = false;
		OnEscape = null;
		_grab = null;
		_hovered = null;
		_focusWhenShown = null;
		_pointer = default;
		_pointerWindow = null;
		_heldKey = null;
		_swallowText = false;
		_postedKeys.Clear();
		ActiveWindow = null;
		FocusWidget = null;
		_keysDown.Clear();
		Widget.CurrentlyPressedWidget = null;
	}

	/// <summary>
	/// The widget is gone: nothing here can point at it.
	/// </summary>
	public static void Forget( Widget widget )
	{
		if ( FocusWidget == widget ) FocusWidget = null;
		if ( _focusWhenShown == widget ) _focusWhenShown = null;
		if ( ActiveWindow == widget ) ActiveWindow = null;
		if ( _grab == widget ) _grab = null;
		if ( _hovered == widget ) _hovered = null;
		if ( _pointerWindow == widget ) _pointerWindow = null;
		if ( _statusTipShown == widget ) _statusTipShown = null;
		if ( _dragTarget == widget ) _dragTarget = null;
		if ( _dragWindow == widget ) CancelDrag( _drag );
		_modals.Remove( widget );
		if ( Widget.CurrentlyPressedWidget == widget ) Widget.CurrentlyPressedWidget = null;

		_entered.Remove( widget );
		_popups.Remove( widget );
		_postedKeys.RemoveAll( x => x.Widget == widget );
	}

	//
	// Windows
	//

	/// <summary>
	/// Whether a window has the keyboard. A popup does while it's up, and so does what's behind it.
	/// </summary>
	public static bool IsActive( Widget window )
	{
		if ( window == ActiveWindow ) return window is not null;
		return window.Visible && window.WindowType == WindowFlags.Popup;
	}

	/// <summary>
	/// A click can move OS focus between a window and its popups. They share the same active window
	/// until focus leaves them all, so the popup still gets the release that chooses the item.
	/// </summary>
	public static void WindowFocusChanged( Widget window, bool focused )
	{
		if ( focused )
		{
			if ( window.WindowType == WindowFlags.Popup ) return;

			SetActiveWindow( window );
			if ( IsBlocked( window ) ) ActivateModal( window );
			return;
		}

		if ( HasKeyboard( ActiveWindow ) || _popups.Exists( HasKeyboard ) ) return;

		CloseAllPopups();
		ReleaseGrab();
		SetActiveWindow( null );
	}

	static bool HasKeyboard( Widget window ) => window?.Host?.Native is { IsFocused: true };

	/// <summary>
	/// A window took the keyboard, or with null none of ours has it.
	/// </summary>
	public static void SetActiveWindow( Widget window )
	{
		if ( ActiveWindow == window ) return;

		using var _ = PostedEvents.Dispatch();

		var old = ActiveWindow;
		ActiveWindow = window;
		old?.OnWindowActiveChanged( false );

		if ( window is null )
		{
			// Whoever has the keyboard now gets the releases
			_keysDown.Clear();

			// The window remembers who had it
			SetFocus( null, FocusChangeReason.ActiveWindow );
			return;
		}

		window.Host?.BroughtToFront();
		window.OnWindowActiveChanged( true );
		if ( ActiveWindow != window ) return;

		var focus = window.FocusChild is { Visible: true } last ? last : window.FindNextFocus( true );
		if ( focus is not null ) focus.SetFocus( FocusChangeReason.ActiveWindow );
		else if ( window.FocusMode != FocusMode.None ) SetFocus( window, FocusChangeReason.ActiveWindow );
		else SetFocus( null, FocusChangeReason.ActiveWindow );
	}

	/// <summary>
	/// Whether something modal is in front of this window, so it can't be used until that's gone.
	/// </summary>
	public static bool IsBlocked( Widget window )
	{
		foreach ( var modal in _modals )
		{
			if ( modal == window || IsOwnedBy( window, modal ) ) return false;
			if ( modal.Modality == WindowModality.Application || IsOwnedBy( modal, window ) ) return true;
		}

		return false;
	}

	// The last one shown first: it's in front of the others
	static readonly List<Widget> _modals = new();

	internal static bool IsOwnedBy( Widget window, Widget owner )
	{
		for ( var parent = window.Parent; parent is not null; parent = parent.Parent )
		{
			if ( parent == owner ) return true;
		}

		return false;
	}

	public static void OnShown( Widget widget )
	{
		if ( widget.IsWindow && widget.IsModal() && !_modals.Contains( widget ) ) _modals.Insert( 0, widget );

		if ( _focusWhenShown == widget )
		{
			_focusWhenShown = null;
			widget.SetFocus( FocusChangeReason.Other );
		}

		RefreshHover();
	}

	public static void OnHidden( Widget widget )
	{
		_modals.Remove( widget );
		if ( _focusWhenShown == widget ) _focusWhenShown = null;

		// Something around it hiding might only be for a moment, while a list is rebuilt
		if ( _grab is not null && (widget.IsWindow ? _grab.GetWindow() == widget : _grab == widget && widget.Hidden) ) ReleaseGrab();
		RefreshHover();
	}

	//
	// Popups
	//

	public static void OpenPopup( Widget popup )
	{
		if ( _popups.Contains( popup ) ) return;
		_popups.Add( popup );

		ReleaseGrab();
		SetHovered( null );

		if ( popup.FocusChild is { } focus )
		{
			focus.SetFocus( FocusChangeReason.Popup );
			if ( FocusWidget != focus ) SetFocus( focus, FocusChangeReason.Popup );
		}
		else if ( _popups.Count == 1 )
		{
			// It keeps its place, but what's typed goes to the popup
			FocusWidget?.SendFocusChanged( false, FocusChangeReason.Popup );
		}
	}

	public static void ClosePopup( Widget popup )
	{
		if ( !_popups.Remove( popup ) ) return;

		var focus = (ActivePopup ?? ActiveWindow)?.FocusChild;

		if ( focus is null )
		{
			if ( FocusWidget is { } inside && inside.GetWindow() == popup ) SetFocus( null, FocusChangeReason.Popup );
		}
		else if ( focus != FocusWidget )
		{
			SetFocus( focus, FocusChangeReason.Popup );
		}
		else if ( _popups.Count == 0 )
		{
			focus.SendFocusChanged( true, FocusChangeReason.Popup );
		}

		RefreshHover();
	}

	/// <summary>
	/// Close popups until one covers the position, or there are none.
	/// </summary>
	static void ClosePopupsNotAt( Vector2 screenPosition )
	{
		while ( ActivePopup is { } popup && !popup.ScreenRect.IsInside( screenPosition ) )
		{
			if ( popup is Menu menu && menu.IsOpenedFrom( screenPosition ) ) return;

			popup.Close();

			// It said no, but it can't stay: it would have the mouse forever
			if ( ActivePopup == popup )
			{
				popup.Visible = false;
				_popups.Remove( popup );
			}
		}
	}

	/// <summary>
	/// The keyboard went to another application: menus don't stay up without it.
	/// </summary>
	public static void CloseAllPopups()
	{
		using ( PostedEvents.Dispatch() ) ClosePopupsNotAt( new Vector2( float.NegativeInfinity, float.NegativeInfinity ) );
		PostedEvents.Flush();
	}

	//
	// Mouse
	//

	/// <summary>
	/// The mouse moved to a position in a window. While a button is held that can be anywhere.
	/// </summary>
	public static void MouseMoved( Widget window, Vector2 position, KeyboardModifiers modifiers )
	{
		using ( PostedEvents.Dispatch() )
		{
			FlushHeldKey();
			SetPointer( window, position, _pointer.Buttons, modifiers );

			if ( Dragging )
			{
				if ( !_draggingOut ) UpdateDrag();
				return;
			}

			var target = _grab ?? WidgetAt( window, position );
			if ( _grab is null ) SetHovered( target );

			var frameDelta = Application.StartMove( DesktopPosition( window ) );

			if ( target is not null && !IsBlocked( target.GetWindow() ) )
				SendMove( target );

			Application.EndMove( frameDelta );

			Menu.PointerMoved( _pointer.ScreenPosition );
		}

		PostedEvents.Flush();
	}

	/// <summary>
	/// The mouse left a window without going to another of ours.
	/// </summary>
	public static void MouseLeft( Widget window )
	{
		if ( _grab is not null || Dragging || _pointerWindow != window ) return;

		using ( PostedEvents.Dispatch() )
		{
			_pointerWindow = null;
			SetHovered( null );
		}

		PostedEvents.Flush();
	}

	/// <summary>
	/// A button went down. Returns the widget it went to first, or null if it went nowhere.
	/// </summary>
	public static Widget MousePressed( Widget window, MouseButtons button, Vector2 position, KeyboardModifiers modifiers, bool doubleClick = false )
	{
		Widget target;

		using ( PostedEvents.Dispatch() )
		{
			FlushHeldKey();
			PassToPanels = false;
			PressCount++;
			SetPointer( window, position, _pointer.Buttons | button, modifiers );
			if ( Dragging ) return null;

			ManagedTools.GlobalMousePressed( (int)button );

			ClosePopupsNotAt( _pointer.ScreenPosition );

			if ( _grab is not { IsValid: true } )
			{
				if ( !window.IsValid || !window.Visible )
				{
					// The window went with the popups: nobody will hear the release
					_pointer = _pointer with { Buttons = MouseButtons.None };
					return null;
				}

				target = WidgetAt( window, position );
				if ( IsBlocked( window ) )
				{
					ActivateModal( window );
					return null;
				}

				SetGrab( target );
				SetHovered( target );
			}

			target = _grab;
			if ( target is null ) return null;

			GiveFocus( target, FocusMode.Click );
			SendPress( target, button, doubleClick );
		}

		PostedEvents.Flush();
		return target;
	}

	/// <summary>
	/// A button came up. Returns the widget it went to first.
	/// </summary>
	public static Widget MouseReleased( Widget window, MouseButtons button, Vector2 position, KeyboardModifiers modifiers )
	{
		Widget target;

		using ( PostedEvents.Dispatch() )
		{
			FlushHeldKey();
			PassToPanels = false;
			SetPointer( window, position, _pointer.Buttons & ~button, modifiers );

			if ( Dragging )
			{
				// The system says when it's dropped, if it has it
				if ( (_pointer.Buttons & DragButtons) == 0 && !_draggingOut ) DropDrag();
				return null;
			}

			ManagedTools.GlobalMouseReleased( (int)button );

			// Pressed somewhere else, or on something that's gone
			target = _grab;

			if ( target is not null )
			{
				var release = target;
				if ( _pointer.Buttons == MouseButtons.None ) EndGrab();

				SendRelease( release, button );

				if ( button == MouseButtons.Right && release.IsValid && release.GetWindow().LocalRect.IsInside( LocalPosition( release.GetWindow() ) ) )
					SendContextMenu( release, _pointer.ScreenPosition );
			}
			else
			{
				Menu.PointerReleased( _pointer.ScreenPosition );
			}

			if ( _grab is null ) RefreshHover();
		}

		PostedEvents.Flush();
		return target;
	}

	/// <summary>
	/// The wheel turned: 120 a notch. Returns the widget that took it.
	/// </summary>
	public static Widget MouseWheel( Widget window, Vector2 delta, KeyboardModifiers modifiers )
	{
		Widget taken = null;

		using ( PostedEvents.Dispatch() )
		{
			FlushHeldKey();
			PassToPanels = false;
			_pointer = _pointer with { Modifiers = modifiers };
			if ( Dragging ) return null;

			ManagedTools.HandleWheel( delta, modifiers );

			var target = _grab ?? WidgetAt( _pointerWindow ?? window, _pointer.WindowPosition );
			if ( target is not null && !IsBlocked( target.GetWindow() ) )
			{
				GiveFocus( target, FocusMode.TabOrClickOrWheel );
				taken = SendWheel( target, delta );
			}
		}

		PostedEvents.Flush();
		return taken;
	}

	/// <summary>
	/// All buttons are up, whatever we thought: the window lost the mouse, or something else took it over.
	/// </summary>
	public static void ReleaseGrab()
	{
		var lost = _grab;
		EndGrab();
		if ( lost is { IsValid: true } ) Guard.Run( lost, static x => x.OnMouseLost() );
	}

	static void EndGrab()
	{
		if ( _grab is null ) return;

		_grab.GetWindow().Host?.Native?.CaptureMouse( false );
		_grab = null;
		_pointer = _pointer with { Buttons = MouseButtons.None };
	}

	static void SetGrab( Widget widget )
	{
		_grab = widget;
		widget?.GetWindow().Host?.Native?.CaptureMouse( true );
	}

	static void SetPointer( Widget window, Vector2 position, MouseButtons buttons, KeyboardModifiers modifiers )
	{
		_pointerWindow = window;
		_pointer = new PointerState( position, position + window.Position, buttons, modifiers );
	}

	/// <summary>
	/// Where the mouse is now, which can be further than it was when a window heard of it. Tests have no desktop, so there
	/// it's where they said.
	/// </summary>
	static Vector2 DesktopPosition( Widget window ) => window?.Host?.Native is WidgetWindow ? Application.UnscaledCursorPosition : _pointer.ScreenPosition;

	/// <summary>
	/// Where the mouse is in a widget, whichever window it's in.
	/// </summary>
	static Vector2 LocalPosition( Widget widget )
	{
		var window = widget.GetWindow();
		var inWindow = window == _pointerWindow ? _pointer.WindowPosition : _pointer.ScreenPosition - window.Position;
		return widget.FromWindow( inWindow );
	}

	/// <summary>
	/// The pointer as a widget's window sees it.
	/// </summary>
	static PointerState PointerFor( Widget widget )
	{
		var window = widget.GetWindow();
		return window == _pointerWindow ? _pointer : _pointer with { WindowPosition = _pointer.ScreenPosition - window.Position };
	}

	/// <summary>
	/// Whether the mouse does anything in a window. While a popup is up it only does in popups.
	/// </summary>
	public static bool HasMouse( Widget window ) => _popups.Count == 0 || _popups.Contains( window );

	/// <summary>
	/// The widget in front at a position in a window. The window itself if there's nothing else, or null outside it.
	/// </summary>
	public static Widget WidgetAt( Widget window, Vector2 position, bool behindPopups = false )
	{
		if ( window is not { IsValid: true, Visible: true } || !window.LocalRect.IsInside( position ) ) return null;

		// While a popup is up nothing else has the mouse
		if ( !behindPopups && !HasMouse( window ) ) return null;

		var widget = window;

		while ( ChildAt( widget, position ) is { } child )
		{
			position = child.FromParent( position );
			widget = child;
		}

		return widget;
	}

	static Widget ChildAt( Widget widget, Vector2 position )
	{
		var children = widget.ChildList;

		for ( var i = children.Count - 1; i >= 0; i-- )
		{
			var child = children[i];
			if ( !child.Visible || child.IsWindow || child.TransparentForMouseEvents ) continue;

			var local = child.FromParent( position );
			var size = child.Geometry.Size;
			if ( local.x < 0 || local.y < 0 || local.x >= size.Width || local.y >= size.Height ) continue;
			if ( child.TransparentToMouseItself && ChildAt( child, local ) is null ) continue;

			return child;
		}

		return null;
	}

	/// <summary>
	/// The parent an event goes on to when a widget didn't take it. Events stay in their window.
	/// </summary>
	static Widget NextUp( Widget widget ) => widget.IsWindow ? null : widget.Parent;

	static void SendPress( Widget target, MouseButtons button, bool doubleClick )
	{
		for ( var widget = target; widget is { IsValid: true }; widget = NextUp( widget ) )
		{
			if ( !widget.Enabled ) continue;

			var position = LocalPosition( widget );
			var pointer = PointerFor( widget );

			if ( doubleClick ? widget.SendDoubleClick( pointer, button, position ) : widget.SendMousePress( pointer, button, position ) ) return;
		}
	}

	static void SendRelease( Widget target, MouseButtons button )
	{
		for ( var widget = target; widget is { IsValid: true }; widget = NextUp( widget ) )
		{
			if ( widget.Enabled && widget.SendMouseRelease( PointerFor( widget ), button, LocalPosition( widget ) ) ) return;
		}
	}

	static void SendMove( Widget target )
	{
		for ( var widget = target; widget is { IsValid: true }; widget = NextUp( widget ) )
		{
			// It doesn't want to know unless a button is held, and nor does what it's in
			if ( _pointer.Buttons == MouseButtons.None && !widget.MouseTracking ) return;

			if ( widget.Enabled ) widget.SendMouseMove( PointerFor( widget ), LocalPosition( widget ) );
		}
	}

	static Widget SendWheel( Widget target, Vector2 delta )
	{
		for ( var widget = target; widget is { IsValid: true }; widget = NextUp( widget ) )
		{
			if ( widget.Enabled && widget.SendMouseWheel( delta, PointerFor( widget ), LocalPosition( widget ) ) ) return widget;
		}

		return null;
	}

	static void SendContextMenu( Widget target, Vector2 screenPosition )
	{
		for ( var widget = target; widget is { IsValid: true }; widget = NextUp( widget ) )
		{
			if ( !widget.ContextMenuEnabled ) return;
			if ( widget.Enabled && widget.SendContextMenu( widget.FromScreen( screenPosition ), screenPosition ) ) return;
		}
	}

	/// <summary>
	/// Something moved, appeared or went away under the mouse.
	/// </summary>
	static void RefreshHover()
	{
		if ( _grab is not null || Dragging || _pointerWindow is null ) return;
		SetHovered( WidgetAt( _pointerWindow, _pointer.WindowPosition ) );
	}

	static void SetHovered( Widget widget )
	{
		if ( widget is not null && IsBlocked( widget.GetWindow() ) ) widget = null;
		if ( _hovered == widget ) return;
		_hovered = widget;

		// Everything the widget is in is under the mouse too. Leave from the inside out, then enter from the outside in.
		for ( var i = _entered.Count - 1; i >= 0; i-- )
		{
			var old = _entered[i];
			if ( widget is not null && (old == widget || (old.IsValid && IsInWindowAncestor( old, widget ))) ) continue;

			_entered.RemoveAt( i );
			if ( old.IsValid ) old.SendMouseLeave();
			i = Math.Min( i, _entered.Count );
		}

		if ( widget is not null && _hovered == widget ) Enter( widget );

		ShowStatusTip( widget );
	}

	static void Enter( Widget widget )
	{
		if ( NextUp( widget ) is { } parent ) Enter( parent );

		if ( _entered.Contains( widget ) || !widget.IsValid ) return;
		_entered.Add( widget );
		widget.SendMouseEnter();
	}

	static bool IsInWindowAncestor( Widget ancestor, Widget widget )
	{
		for ( var parent = NextUp( widget ); parent is not null; parent = NextUp( parent ) )
		{
			if ( parent == ancestor ) return true;
		}

		return false;
	}

	static Widget _statusTipShown;

	static void ShowStatusTip( Widget widget )
	{
		while ( widget is not null && string.IsNullOrEmpty( widget.StatusTip ) ) widget = NextUp( widget );
		if ( widget == _statusTipShown ) return;

		if ( _statusTipShown is { IsValid: true } old ) old.ShowStatusTip( "" );
		_statusTipShown = widget;
		widget?.ShowStatusTip( widget.StatusTip );
	}

	/// <summary>
	/// Bring the modal window that's blocking this one to the front.
	/// </summary>
	public static void ActivateModal( Widget window )
	{
		foreach ( var modal in _modals )
		{
			if ( modal != window && !IsOwnedBy( window, modal ) )
			{
				modal.Host?.Activate();
				modal.Raise();
				break;
			}
		}

		_pointer = _pointer with { Buttons = MouseButtons.None };
	}

	//
	// Drag and drop
	//

	static Widget _dragTarget;

	/// <summary>
	/// Something is being dragged over a window. It goes to the first widget there that accepts drops, and up from it.
	/// </summary>
	public static DropAction DragMove( Widget window, Vector2 position, Widget.DragEvent e )
	{
		using var _ = PostedEvents.Dispatch();

		var target = IsBlocked( window ) ? null : WidgetAt( window, position, behindPopups: true );
		while ( target is not null )
		{
			if ( target.AcceptDrops && target.Enabled )
			{
				e.LocalPosition = target.FromWindow( position );
				if ( target.SendDragMove( e ) ) break;
			}

			target = NextUp( target );
		}

		SetDragTarget( target );
		return target is null ? DropAction.Ignore : e.Action;
	}

	/// <summary>
	/// The drag left the window, or was called off.
	/// </summary>
	public static void DragLeave()
	{
		using var _ = PostedEvents.Dispatch();
		SetDragTarget( null );
	}

	/// <summary>
	/// It was dropped. Returns what was done with it.
	/// </summary>
	public static DropAction Drop( Widget window, Vector2 position, Widget.DragEvent e )
	{
		DropAction action;

		using ( PostedEvents.Dispatch() )
		{
			action = DragMove( window, position, e );
			var target = _dragTarget;
			_dragTarget = null;

			// Hovering can change the event's position to one in an item
			if ( target is { IsValid: true } ) e.LocalPosition = target.FromWindow( position );

			if ( target is not { IsValid: true } || !target.SendDrop( e ) ) action = DropAction.Ignore;
			else action = e.Action;
		}

		PostedEvents.Flush();
		return action;
	}

	static void SetDragTarget( Widget target )
	{
		if ( _dragTarget == target ) return;

		if ( _dragTarget is { IsValid: true } old ) old.SendDragLeave();
		_dragTarget = target;
	}

	//
	// Focus
	//

	/// <summary>
	/// Give a widget the keyboard. Its window is the active one, or a popup.
	/// </summary>
	public static void SetFocus( Widget widget, FocusChangeReason reason )
	{
		if ( widget is { Hidden: true } )
		{
			_focusWhenShown = widget;
			return;
		}

		_focusWhenShown = null;
		if ( FocusWidget == widget ) return;

		using var _ = PostedEvents.Dispatch();

		var old = FocusWidget;
		FocusWidget = widget;
		DockWidget.OnFocusMoved( widget );

		if ( old is { IsValid: true } ) old.SendFocusChanged( false, reason );
		if ( widget is not null && FocusWidget == widget ) widget.SendFocusChanged( true, reason );
	}

	/// <summary>
	/// Give the keyboard to the next widget along in the window, or the one before. False if the widget asked to be left
	/// alone, or there's nowhere to go.
	/// </summary>
	public static bool FocusNextPrevious( Widget widget, bool next )
	{
		if ( widget.KeepsFocus( next ) ) return false;

		if ( widget.GetWindow().FindNextFocus( next ) is not { } target ) return false;

		target.SetFocus( next ? FocusChangeReason.Tab : FocusChangeReason.Backtab );
		return true;
	}

	/// <summary>
	/// The mouse was used on a widget: the first one up from there that takes the keyboard that way gets it.
	/// </summary>
	static void GiveFocus( Widget target, FocusMode how )
	{
		for ( var widget = target; widget is { IsValid: true }; widget = NextUp( widget ) )
		{
			var receiver = widget.DeepestFocusProxy;

			if ( widget.Enabled && (receiver.FocusMode & how) == how )
			{
				if ( FocusWidget != receiver ) widget.SetFocus( FocusChangeReason.Mouse );
				return;
			}
		}
	}

	//
	// Keyboard
	//

	readonly record struct PostedKey( Widget Widget, KeyCode Key );
	static readonly List<PostedKey> _postedKeys = new();

	// A key that types something, waiting to be told what
	static KeyPress? _heldKey;
	static Widget _heldKeyWindow;

	// The key was a shortcut, so what it types isn't wanted
	static bool _swallowText;

	/// <summary>
	/// A key went down or up in a window. Returns whether it was used.
	/// </summary>
	public static bool Key( Widget window, in KeyPress press, bool down )
	{
		bool used;

		using ( PostedEvents.Dispatch() )
		{
			FlushHeldKey();
			_swallowText = false;
			PassToPanels = false;

			if ( down ) _keysDown.Add( press.Key );
			else _keysDown.Remove( press.Key );

			if ( Dragging )
			{
				DragKey( press, down );
				return true;
			}

			if ( down && press.Key == KeyCode.Escape && OnEscape is { } escape )
			{
				escape();
				return true;
			}

			used = down ? KeyDown( window, press ) : KeyUp( window, press );
		}

		PostedEvents.Flush();
		return used;
	}

	/// <summary>
	/// Text was typed. It belongs to the key that just went down, or came from an input method.
	/// </summary>
	public static bool Text( Widget window, string text )
	{
		if ( string.IsNullOrEmpty( text ) ) return false;
		if ( Dragging ) return true;

		if ( _swallowText )
		{
			_swallowText = false;
			return true;
		}

		if ( KeyTarget( window ) is { HostsPanels: true } )
		{
			PassToPanels = true;
			return false;
		}

		PassToPanels = false;
		bool used;

		using ( PostedEvents.Dispatch() )
		{
			var press = (_heldKey ?? new KeyPress { Modifiers = _pointer.Modifiers }) with { Text = text };
			_heldKey = null;
			used = SendKeyPress( window, press );
		}

		PostedEvents.Flush();
		return used;
	}

	/// <summary>
	/// What an input method is composing in a window changed. Empty when it's done.
	/// </summary>
	public static bool Composition( Widget window, string text )
	{
		bool used;
		using ( PostedEvents.Dispatch() )
			used = KeyTarget( window ) is { HostsPanels: false } target && Guard.Run( (target, text), static x => x.target.OnComposition( x.text ), false );

		PostedEvents.Flush();
		return used;
	}

	/// <summary>
	/// The caret of whatever has the keyboard in a window, in the window. Null if it has none.
	/// </summary>
	public static Rect? CaretRect( Widget window )
	{
		if ( FocusWidget is not { IsValid: true } focus || focus.GetWindow() != window || focus.CompositionRect is not { } rect ) return null;

		rect.Position += focus.WindowOffset;
		return rect;
	}

	static bool KeyDown( Widget window, in KeyPress press )
	{
		// An open menu has the keys it uses, and any other shortcut closes it
		var menu = ActivePopup is Menu open && open.Uses( press );

		// The focus widget hears first and can act on it, but a shortcut still happens
		for ( var widget = KeyTarget( window ); widget is { IsValid: true }; widget = NextUp( widget ) )
		{
			if ( widget.Enabled && widget.SendShortcutPressed( press ) ) break;
		}

		if ( !menu && !IsBlocked( window ) && HandleShortcut( press, true ) )
		{
			_swallowText = true;
			return true;
		}

		// Panels hear about the key and the text separately, so there's nothing to wait for
		if ( Types( press ) && KeyTarget( window ) is not { HostsPanels: true } )
		{
			_heldKey = press;
			_heldKeyWindow = window;
			return true;
		}

		if ( SendKeyPress( window, WithControlText( press ) ) ) return true;
		return ActivePopup is null && !IsBlocked( window ) && MenuBar.OpenByMnemonic( window, press );
	}

	static bool HandleShortcut( in KeyPress press, bool down )
	{
		var accepted = false;
		return ManagedTools.HandleKey( down, new KeyEvent( ref accepted, press ) );
	}

	static bool KeyUp( Widget window, in KeyPress press )
	{
		HandleShortcut( press, false );

		for ( var widget = KeyTarget( window ); widget is { IsValid: true }; widget = NextUp( widget ) )
		{
			if ( widget.Enabled && widget.SendKey( press, false ) ) return true;
		}

		return false;
	}

	/// <summary>
	/// A key that types something is followed by what it types. Nothing else is worth waiting for.
	/// </summary>
	static bool Types( in KeyPress press )
	{
		if ( press.Key is >= (KeyCode)0x01000000 or 0 ) return press.Key == 0;

		// Together they're AltGr, which types
		var chord = press.Modifiers & (KeyboardModifiers.Ctrl | KeyboardModifiers.Alt);
		return chord is KeyboardModifiers.None or (KeyboardModifiers.Ctrl | KeyboardModifiers.Alt);
	}

	static KeyPress WithControlText( in KeyPress press ) => press.Key switch
	{
		KeyCode.Return or KeyCode.Enter => press with { Text = "\r" },
		KeyCode.Tab or KeyCode.Backtab => press with { Text = "\t" },
		_ => press
	};

	/// <summary>
	/// The key went down and nothing was typed: it's a key like any other.
	/// </summary>
	internal static void FlushHeldKey()
	{
		if ( _heldKey is not { } press ) return;
		_heldKey = null;

		if ( _heldKeyWindow is { IsValid: true } window ) SendKeyPress( window, press );
	}

	/// <summary>
	/// Whoever keys in a window go to: the popup's focus widget if there is a popup, or this window's.
	/// </summary>
	static Widget KeyTarget( Widget window )
	{
		if ( ActivePopup is { } popup ) window = popup;
		else if ( FocusWidget is { IsValid: true } focus && focus.GetWindow() == window ) return focus;

		if ( IsBlocked( window ) ) return null;
		return window.FocusChild ?? window;
	}

	static bool SendKeyPress( Widget window, in KeyPress press )
	{
		for ( var widget = KeyTarget( window ); widget is { IsValid: true }; widget = NextUp( widget ) )
		{
			if ( !widget.Enabled ) continue;

			if ( press.Key is KeyCode.Tab or KeyCode.Backtab && (press.Modifiers & (KeyboardModifiers.Ctrl | KeyboardModifiers.Alt)) == 0 )
			{
				if ( FocusNextPrevious( widget, press.Key == KeyCode.Tab ) ) return true;
			}

			if ( widget.SendKey( press, true ) ) return true;

			if ( widget.WindowType == WindowFlags.Popup && press.Key == KeyCode.Escape )
			{
				widget.Close();
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// The menu key: open the context menu of whatever has the keyboard.
	/// </summary>
	public static void ContextMenuKey( Widget window )
	{
		if ( Dragging ) return;

		using ( PostedEvents.Dispatch() )
		{
			FlushHeldKey();
			if ( KeyTarget( window ) is { } target ) SendContextMenu( target, target.ToScreen( target.LocalRect.Center ) );
		}

		PostedEvents.Flush();
	}

	/// <summary>
	/// Press a key on a widget and let go of it, before the next frame.
	/// </summary>
	public static void PostKey( Widget widget, KeyCode key ) => _postedKeys.Add( new PostedKey( widget, key ) );

	/// <summary>
	/// Once a frame: send anything that was waiting.
	/// </summary>
	public static void Frame()
	{
		if ( _grab is { IsValid: true, Visible: false } ) ReleaseGrab();

		if ( _grab is { IsValid: true } held )
		{
			using ( PostedEvents.Dispatch() ) held.OnHeld();
		}

		if ( FocusWidget is { IsValid: true } focus )
		{
			using ( PostedEvents.Dispatch() ) focus.OnFocusedFrame();
		}

		if ( ActivePopup is Menu menu )
		{
			using ( PostedEvents.Dispatch() ) Menu.Tick( menu );
		}

		using ( PostedEvents.Dispatch() ) FrameDrag();

		if ( _heldKey is null && _postedKeys.Count == 0 )
		{
			PostedEvents.Flush();
			return;
		}

		using ( PostedEvents.Dispatch() )
		{
			FlushHeldKey();

			// Only what's here now. A key can post another.
			for ( var remaining = _postedKeys.Count; remaining > 0 && _postedKeys.Count > 0; remaining-- )
			{
				var posted = _postedKeys[0];
				_postedKeys.RemoveAt( 0 );

				var press = WithControlText( new KeyPress { Key = posted.Key } );
				SendPostedKey( posted.Widget, press, true );
				SendPostedKey( posted.Widget, press, false );
			}
		}

		PostedEvents.Flush();
	}

	static void SendPostedKey( Widget target, in KeyPress press, bool down )
	{
		for ( var widget = target; widget is { IsValid: true }; widget = NextUp( widget ) )
		{
			if ( widget.Enabled && widget.SendKey( press, down ) ) return;
		}
	}
}
