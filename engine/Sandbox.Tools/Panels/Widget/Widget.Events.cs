using System;

namespace Editor;

public partial class Widget
{
	#region mouse events

	internal static Widget CurrentlyPressedWidget
	{
		get;
		set
		{
			if ( field == value ) return;

			var old = field;
			field = value;

			foreach ( var widget in (ReadOnlySpan<Widget>)[old, value] )
			{
				if ( !widget.IsValid() ) continue;
				widget.Update();
				widget.RefreshStyleState();
			}
		}
	}

	/// <summary>
	/// Whether this widget is currently being pressed down or not.
	/// </summary>
	public bool IsPressed => CurrentlyPressedWidget == this;

	/// <summary>
	/// Whether the mouse is over this widget or something inside it.
	/// </summary>
	public bool IsUnderMouse { get; private set; }

	/// <summary>
	/// Hear about the mouse moving when no button is held, and not just when one is.
	/// </summary>
	public bool MouseTracking { get; set; }

	/// <summary>
	/// The mouse goes through this widget to what's behind, but not through the widgets in it.
	/// </summary>
	internal bool TransparentToMouseItself { get; set; }

	/// <summary>
	/// The mouse goes through this widget and everything in it, to what's behind.
	/// </summary>
	public bool TransparentForMouseEvents
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			SyncPanelPointer();
		}
	}

	/// <summary>
	/// Called every frame while a mouse button that was pressed on it is held.
	/// </summary>
	internal virtual void OnHeld() { }

	/// <summary>
	/// A button was held on it, and it won't hear the release: the window lost the mouse, or something else took it over.
	/// </summary>
	internal virtual void OnMouseLost() { }

	/// <summary>
	/// Enables or disables the context menu on this widget.
	/// </summary>
	public bool ContextMenuEnabled { get; set; } = true;

	bool canClick = false;
	bool canRightClick = false;
	Vector2 startClickPos;
	Vector2 startRightClickPos;


	/// <summary>
	/// Protect against calling OnDragStart multiple times
	/// </summary>
	bool _isDragStart;

	// An override that doesn't call the base handler does without what this kind of widget does with a press or release too
	bool _ranBaseHandler;

	/// <summary>
	/// What this kind of widget does by itself with a press that <see cref="OnMousePress"/> didn't take. Whether it took it.
	/// </summary>
	private protected virtual bool PressBase( in PointerState pointer, MouseButtons button, Vector2 position ) => false;

	/// <inheritdoc cref="PressBase"/>
	private protected virtual bool ReleaseBase( in PointerState pointer, MouseButtons button, Vector2 position ) => false;

	/// <summary>
	/// What this kind of widget does by itself with a double click that <see cref="OnDoubleClick"/> didn't take: another press.
	/// </summary>
	private protected virtual bool DoubleClickBase( in PointerState pointer, MouseButtons button, Vector2 position ) => SendMousePress( pointer, button, position );

	/// <summary>
	/// What this kind of widget does by itself when the mouse moves, after <see cref="OnMouseMove"/>.
	/// </summary>
	private protected virtual void MoveBase( in PointerState pointer, Vector2 position ) { }

	/// <summary>
	/// What this kind of widget does by itself when the mouse leaves, after <see cref="OnMouseLeave"/>.
	/// </summary>
	private protected virtual void LeaveBase() { }

	/// <summary>
	/// What this kind of widget does by itself with the wheel, if <see cref="OnMouseWheel"/> didn't take it. Whether it took it.
	/// </summary>
	private protected virtual bool WheelBase( Vector2 delta, in PointerState pointer, Vector2 position ) => false;

	/// <summary>
	/// What this kind of widget does by itself with a key its own handlers didn't take. Whether it took it.
	/// </summary>
	private protected virtual bool KeyBase( in KeyPress press, bool down ) => false;

	/// <summary>
	/// What this kind of widget does by itself with a right click that <see cref="OnContextMenu"/> didn't take. Whether it took it.
	/// </summary>
	private protected virtual bool ContextMenuBase( Vector2 position, Vector2 screenPosition ) => false;

	/// <summary>
	/// What this kind of widget does by itself when it takes or loses the keyboard, after its handlers.
	/// </summary>
	private protected virtual void FocusBase( bool focused, FocusChangeReason reason ) { }

	/// <summary>
	/// Send a press. Returns whether it was taken, or goes on to the parent.
	/// </summary>
	internal bool SendMousePress( in PointerState pointer, MouseButtons button, Vector2 position )
	{
		if ( button == MouseButtons.Left )
		{
			CurrentlyPressedWidget = this;
			canClick = true;
			startClickPos = position;
			_isDragStart = false;
		}

		if ( button == MouseButtons.Right )
		{
			canRightClick = true;
			startRightClickPos = position;
		}

		var accepted = false;
		_ranBaseHandler = false;

		try
		{
			OnMousePress( new MouseEvent( ref accepted, pointer, button, position ) );
			accepted = accepted || (_ranBaseHandler && IsValid && PressBase( pointer, button, position ));
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}

		return accepted;
	}

	/// <summary>
	/// Send the second press of a double click, which is a press as well if nothing takes it.
	/// </summary>
	internal bool SendDoubleClick( in PointerState pointer, MouseButtons button, Vector2 position )
	{
		var accepted = false;

		try
		{
			OnDoubleClick( new MouseEvent( ref accepted, pointer, button, position ) { IsDoubleClick = true } );
			accepted = accepted || (IsValid && DoubleClickBase( pointer, button, position ));
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}

		return accepted;
	}

	internal bool SendMouseRelease( in PointerState pointer, MouseButtons button, Vector2 position )
	{
		var accepted = false;
		_ranBaseHandler = false;

		try
		{
			OnMouseReleased( new MouseEvent( ref accepted, pointer, button, position ) );
			accepted = accepted || (_ranBaseHandler && IsValid && ReleaseBase( pointer, button, position ));
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}

		return accepted;
	}

	internal void SendMouseMove( in PointerState pointer, Vector2 position )
	{
		var accepted = false;

		try
		{
			OnMouseMove( new MouseEvent( ref accepted, pointer, MouseButtons.None, position ) );
			if ( IsValid ) MoveBase( pointer, position );
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}
	}

	internal bool SendMouseWheel( Vector2 delta, in PointerState pointer, Vector2 position )
	{
		var accepted = false;

		try
		{
			OnMouseWheel( new WheelEvent( ref accepted, delta, position, pointer.ScreenPosition, pointer.Modifiers ) );
			accepted = accepted || (IsValid && WheelBase( delta, pointer, position ));
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}

		return accepted;
	}

	internal bool SendContextMenu( Vector2 position, Vector2 screenPosition )
	{
		var accepted = false;

		try
		{
			OnContextMenu( new ContextMenuEvent( ref accepted, position, screenPosition ) );
			accepted = accepted || (IsValid && ContextMenuBase( position, screenPosition ));
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}

		return accepted;
	}

	internal void SendMouseEnter()
	{
		IsUnderMouse = true;
		RefreshStyleState();
		Guard.Run( this, static x => x.OnMouseEnter() );
	}

	internal void SendMouseLeave()
	{
		IsUnderMouse = false;
		RefreshStyleState();
		Guard.Run( this, static x => x.OnMouseLeave() );
		LeaveBase();
	}

	/// <summary>
	/// Mouse wheel was scrolled while the mouse cursor was over this widget.
	/// </summary>
	protected virtual void OnMouseWheel( WheelEvent e )
	{
#pragma warning disable CS0618 // Type or member is obsolete
		OnWheel( e );
#pragma warning restore CS0618 // Type or member is obsolete
	}

	/// <summary>
	/// Mouse wheel was scrolled while the mouse cursor was over this widget.
	/// </summary>
	[Obsolete( $"Use {nameof( OnMouseWheel )}" )]
	protected virtual void OnWheel( WheelEvent e )
	{

	}

	/// <inheritdoc cref="OnMouseReleased"/>
	public Action MouseRelease;

	/// <summary>
	/// Called when mouse is released over this widget.
	/// </summary>
	protected virtual void OnMouseReleased( MouseEvent e )
	{
		_ranBaseHandler = true;
		MouseRelease?.Invoke();

		if ( e.LeftMouseButton && canClick )
		{
			if ( !EndsClick( e.LocalPosition, startClickPos ) )
				return;

			if ( _isDragStart )
				return;

			Application.OnWidgetClicked?.Invoke( this, e );
			if ( e.Accepted ) return;

			OnMouseClick( e );
		}

		if ( e.RightMouseButton && canRightClick )
		{
			if ( !EndsClick( e.LocalPosition, startRightClickPos ) )
				return;

			OnMouseRightClick( e );
		}
	}

	/// <summary>
	/// It's a click if it ended in the widget, without having moved significantly.
	/// </summary>
	bool EndsClick( Vector2 position, Vector2 start ) => LocalRect.IsInside( position ) && start.Distance( position ) <= 6.0f;

	/// <inheritdoc cref="OnMouseClick"/>
	public Action MouseClick;

	/// <summary>
	/// Called when this widget is left clicked (on mouse release).
	/// </summary>
	protected virtual void OnMouseClick( MouseEvent e )
	{
		MouseClick?.Invoke();
	}

	/// <inheritdoc cref="OnMouseRightClick"/>
	public Action MouseRightClick;

	/// <summary>
	/// Called when this widget is right clicked (on mouse release).
	/// </summary>
	protected virtual void OnMouseRightClick( MouseEvent e )
	{
		MouseRightClick?.Invoke();
	}

	/// <summary>
	/// Called when this widget is left clicked (on mouse press).
	/// </summary>
	public Action MouseLeftPress;

	/// <summary>
	/// Called when this widget is right clicked (on mouse press).
	/// </summary>
	public Action MouseRightPress;

	/// <summary>
	/// Called when this widget is clicked with the mouse wheel (on mouse press).
	/// </summary>
	public Action MouseMiddlePress;

	/// <summary>
	/// Called when mouse is pressed over this widget.
	/// </summary>
	protected virtual void OnMousePress( MouseEvent e )
	{
		_ranBaseHandler = true;

		if ( e.LeftMouseButton && MouseLeftPress != null )
		{
			e.Accepted = true;
			MouseLeftPress?.Invoke();
		}

		if ( e.RightMouseButton && MouseRightPress != null )
		{
			e.Accepted = true;
			MouseRightPress?.Invoke();
		}

		if ( e.MiddleMouseButton && MouseMiddlePress != null )
		{
			e.Accepted = true;
			MouseMiddlePress?.Invoke();
		}
	}

	/// <summary>
	/// Whether this widget can be drag and dropped onto other widgets.
	/// </summary>
	public bool IsDraggable { get; set; }

	/// <inheritdoc cref="OnMouseMove"/>
	public Action<Vector2> MouseMove;

	/// <summary>
	/// Called when the mouse cursor is moved while being over this widget.
	/// </summary>
	protected virtual void OnMouseMove( MouseEvent e )
	{
		if ( IsDraggable && startClickPos.Distance( e.LocalPosition ) > 20 && (e.ButtonState & MouseButtons.Left) != 0 && !_isDragStart )
		{
			_isDragStart = true;
			OnDragStart();
		}

		MouseMove?.Invoke( e.LocalPosition );
	}

	/// <summary>
	/// Mouse cursor entered the bounds of this widget.
	/// </summary>
	protected virtual void OnMouseEnter()
	{
		Update();
	}

	/// <summary>
	/// Mouse cursor exited the bounds of this widget.
	/// </summary>
	protected virtual void OnMouseLeave()
	{
		Update();
	}

	/// <summary>
	/// Called after <see cref="OnMouseRightClick"/>, for the purposes of opening a context menu.
	/// </summary>
	protected virtual void OnContextMenu( ContextMenuEvent e )
	{
	}

	/// <summary>
	/// Called when the widget was double clicked with any mouse button.
	/// </summary>
	/// <param name="e"></param>
	protected virtual void OnDoubleClick( MouseEvent e )
	{
		e.IsDoubleClick = true;
		OnMousePress( e );
	}

	#endregion

	#region keyboard events

	/// <summary>
	/// Send a key going down or up. Returns whether it was taken, or goes on to the parent.
	/// </summary>
	internal bool SendKey( in KeyPress press, bool down )
	{
		var accepted = false;

		try
		{
			var e = new KeyEvent( ref accepted, press );
			if ( down ) OnKeyPress( e );
			else OnKeyRelease( e );
			accepted = accepted || (IsValid && KeyBase( press, down ));
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}

		return accepted;
	}

	/// <summary>
	/// Another widget has a key this one wants to hear about too.
	/// </summary>
	internal void ForwardKeyPress( KeyEvent e ) => OnKeyPress( e );

	internal bool SendShortcutPressed( in KeyPress press )
	{
		var accepted = false;

		try
		{
			OnShortcutPressed( new KeyEvent( ref accepted, press ) );
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}

		return accepted;
	}

	/// <summary>
	/// Press a key on this widget, once what's going on now is done.
	/// </summary>
	public void PostKeyEvent( KeyCode key ) => WidgetInput.PostKey( this, key );

	/// <summary>
	/// A key has been pressed. Your widget needs keyboard focus for this to be called - see FocusMode.
	/// </summary>
	protected virtual void OnKeyPress( KeyEvent e )
	{
		if ( ProvidesDebugMode && e.HasAlt && e.Key == KeyCode.Pause )
		{
			DebugModeEnabled = !DebugModeEnabled;
		}
	}

	/// <summary>
	/// A key has been released.
	/// </summary>
	protected virtual void OnKeyRelease( KeyEvent e )
	{

	}

	/// <summary>
	/// A shortcut has been activated. This is called on the focused control so they can override it.
	/// </summary>
	protected virtual void OnShortcutPressed( KeyEvent e )
	{

	}

	/// <summary>
	/// Called when the widget gains keyboard focus.
	/// </summary>
	internal event Action<FocusChangeReason> Focused;

	/// <summary>
	/// Called when the widget gains keyboard focus.
	/// </summary>
	protected virtual void OnFocus( FocusChangeReason reason )
	{
		Focused?.Invoke( reason );
	}

	/// <summary>
	/// Called when the widget loses keyboard focus.
	/// </summary>
	internal event Action<FocusChangeReason> Blurred;

	/// <summary>
	/// Called when the widget loses keyboard focus.
	/// </summary>
	protected virtual void OnBlur( FocusChangeReason reason )
	{
		Blurred?.Invoke( reason );
	}

	internal void SendFocusChanged( bool focused, FocusChangeReason reason )
	{
		RefreshStyleState();
		if ( FocusMode != FocusMode.None || !IsWindow ) Update();

		try
		{
			if ( focused ) OnFocus( reason );
			else OnBlur( reason );
			if ( IsValid ) FocusBase( focused, reason );
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}
	}

	/// <summary>
	/// Called when Tab is pressed to find the next widget to focus.
	/// Return true to prevent focusing.
	/// </summary>
	protected virtual bool FocusNext() => false;

	/// <summary>
	/// Called when Shift + Tab is pressed to find the next widget to focus.
	/// Return true to prevent focusing.
	/// </summary>
	protected virtual bool FocusPrevious() => false;

	internal bool KeepsFocus( bool next ) => next ? Guard.Run( this, static x => x.FocusNext() ) : Guard.Run( this, static x => x.FocusPrevious() );

	#endregion

	/// <summary>
	/// Called every frame while this widget has the keyboard.
	/// </summary>
	internal virtual void OnFocusedFrame() { }

	/// <summary>
	/// What an input method is composing changed. Empty when it's done. Returns whether it's shown here.
	/// </summary>
	internal virtual bool OnComposition( string text ) => false;

	/// <summary>
	/// Where the caret is, for an input method to open beside. Null if there isn't one.
	/// </summary>
	internal virtual Rect? CompositionRect => null;

	/// <summary>
	/// Called when the widgets' size was changed.
	/// </summary>
	protected virtual void OnResize()
	{

	}

	/// <summary>
	/// Called when the widget is moved to a new position relative to it's parent.
	/// </summary>
	public event Action Moved;

	/// <summary>
	/// Called when the widget was moved to a new position relative to it's parent.
	/// </summary>
	protected virtual void OnMoved()
	{
		Moved?.Invoke();
	}

	/// <summary>
	/// Called to make sure all child panels are in correct positions and have correct sizes.
	/// This is typically called when the size of this widget changes, but there are other cases as well.
	/// </summary>
	protected virtual void DoLayout()
	{

	}

	#region drag and drop events

	/// <summary>
	/// Accept things being dropped on this widget
	/// </summary>
	public bool AcceptDrops { get; set; }

	/// <summary>
	/// Whether something is being dragged over this widget.
	/// </summary>
	public bool IsBeingDroppedOn
	{
		get;

		private set
		{
			if ( field == value ) return;
			field = value;
			Update();
		}
	}

	/// <summary>
	/// Something is being dragged over this widget. Returns whether it takes part, even to refuse.
	/// </summary>
	internal bool SendDragMove( DragEvent e )
	{
		Update();
		Guard.Run( (this, e), static x => x.Item1.OnDragHover( x.e ) );

		IsBeingDroppedOn = e.Action != DropAction.Ignore;
		return IsBeingDroppedOn || AcceptDrops;
	}

	internal void SendDragLeave()
	{
		IsBeingDroppedOn = false;
		Guard.Run( this, static x => x.OnDragLeave() );
	}

	internal bool SendDrop( DragEvent e )
	{
		Update();
		IsBeingDroppedOn = false;

		Guard.Run( (this, e), static x => x.Item1.OnDragDrop( x.e ) );
		return e.Action != DropAction.Ignore;
	}

	/// <summary>
	/// Called when dragging. <see cref="IsDraggable"/> should be true.
	/// </summary>
	protected virtual void OnDragStart()
	{

	}

	/// <summary>
	/// Cursor with drag and drop data left the bounds of this widget.
	/// <para>Requires <see cref="AcceptDrops"/> to function.</para>
	/// </summary>
	public virtual void OnDragLeave()
	{

	}

	/// <summary>
	/// Cursor with drag and drop data moved on this widget.
	/// <para>Requires <see cref="AcceptDrops"/> to function.</para>
	/// </summary>
	/// <param name="ev">The drag event info.</param>
	public virtual void OnDragHover( DragEvent ev )
	{

	}

	/// <summary>
	/// Something was dragged and dropped on this widget. Apply the data here, if its valid.
	/// <para>Requires <see cref="AcceptDrops"/> to function.</para>
	/// </summary>
	/// <param name="ev">The drag event info.</param>
	public virtual void OnDragDrop( DragEvent ev )
	{

	}

	#endregion
}
