using System;

namespace Editor;

public abstract partial class GraphicsItem
{
	/// <summary>
	/// The user can drag it with the left mouse button, along with everything else selected.
	/// </summary>
	public bool Movable { get; set; }

	/// <summary>
	/// The user can select it by clicking it.
	/// </summary>
	public bool Selectable
	{
		get;
		set
		{
			field = value;
			if ( !value ) Selected = false;
		}
	}

	/// <summary>
	/// Gets keyboard input
	/// </summary>
	public bool Focusable
	{
		get;
		set
		{
			field = value;
			if ( !value ) GraphicsView?.ClearItemFocus( this );
		}
	}

	/// <summary>
	/// Hears about the mouse being over it, with <see cref="OnHoverEnter"/> and the rest.
	/// </summary>
	public bool HoverEvents
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			Scene?.OnItemsChanged();
		}
	}

	/// <inheritdoc cref="ToolTip"/>
	[Obsolete( $"Use {nameof( ToolTip )}" )]
	public string Tooltip
	{
		get => ToolTip;
		set => ToolTip = value;
	}

	/// <summary>
	/// Shown after the mouse has rested on this for a while.
	/// </summary>
	public string ToolTip { get; set; }

	/// <summary>
	/// The cursor over this. None leaves it to what's under it, and then the view.
	/// </summary>
	public CursorShape Cursor { get; set; } = CursorShape.None;

	/// <summary>
	/// Whether a position in this item's coordinates is on it. Only asked about ones in its bounds.
	/// </summary>
	public virtual bool Contains( Vector2 localPos )
	{
		return true;
	}

	/// <summary>
	/// Whether the mouse can hit this at a position in its coordinates.
	/// </summary>
	internal bool IsHit( Vector2 position )
	{
		var bounds = BoundingRect;
		if ( bounds.Width <= 0 || bounds.Height <= 0 || !bounds.IsInside( position ) ) return false;
		return IsOnShape( position ) && Guard.Run( (this, position), static x => x.Item1.Contains( x.position ) );
	}

	/// <summary>
	/// Whether a position in the bounds is on what's drawn there.
	/// </summary>
	private protected virtual bool IsOnShape( Vector2 position ) => true;

	/// <summary>
	/// Whether a convex area in this item's coordinates touches it.
	/// </summary>
	internal virtual bool Touches( ReadOnlySpan<Vector2> area )
	{
		var bounds = BoundingRect;
		return bounds.Width > 0 && bounds.Height > 0 && SceneMath.Overlaps( area, bounds );
	}

	//
	// Selection
	//

	bool _selected;

	/// <summary>
	/// The last time an area was selected that this was in.
	/// </summary>
	internal long SelectMark { get; set; }

	/// <summary>
	/// Whether this is selected. It has to be <see cref="Selectable"/> to be.
	/// </summary>
	public bool Selected
	{
		get => _selected;
		set
		{
			value &= Selectable && IsValid;
			if ( _selected == value ) return;

			_selected = value;
			Update();
			OnSelectionChanged();
		}
	}

	/// <summary>
	/// Called when this was selected, or isn't any more. The base tells the view.
	/// </summary>
	protected virtual void OnSelectionChanged()
	{
		Scene?.OnItemSelectionChanged( this, _selected );
	}

	//
	// Mouse
	//

	/// <summary>
	/// Called when a mouse button is released, if this has the mouse because a press on it was accepted.
	/// </summary>
	protected virtual void OnMouseReleased( GraphicsMouseEvent e )
	{

	}

	/// <summary>
	/// Called when a mouse button is pressed on this. Unless it's accepted, or this can be selected or moved, what's under
	/// it gets it instead.
	/// </summary>
	protected virtual void OnMousePressed( GraphicsMouseEvent e )
	{

	}

	/// <summary>
	/// Called when the mouse moves while this has it, because a press on it was accepted.
	/// </summary>
	protected virtual void OnMouseMove( GraphicsMouseEvent e )
	{

	}

	/// <summary>
	/// Whether the mouse is over this, or something in it. Only known with <see cref="HoverEvents"/>.
	/// </summary>
	public bool Hovered { get; internal set; }

	/// <summary>
	/// Called when the mouse comes over this, if it has <see cref="HoverEvents"/>.
	/// </summary>
	protected virtual void OnHoverEnter( GraphicsHoverEvent e )
	{

	}

	/// <summary>
	/// Called when the mouse moves over this, if it has <see cref="HoverEvents"/>.
	/// </summary>
	protected virtual void OnHoverMove( GraphicsHoverEvent e )
	{

	}

	/// <summary>
	/// Called when the mouse isn't over this any more, if it has <see cref="HoverEvents"/>.
	/// </summary>
	protected virtual void OnHoverLeave( GraphicsHoverEvent e )
	{

	}

	/// <summary>
	/// Item has been moved by the user dragging it
	/// </summary>
	protected virtual void OnMoved()
	{

	}

	internal void SendMoved() => Guard.Run( this, static x => x.OnMoved() );

	/// <summary>
	/// Send a press. Returns whether this has the mouse now, or it goes on to what's under it.
	/// </summary>
	internal bool SendPress( in ScenePointer pointer )
	{
		var accepted = false;

		try
		{
			OnMousePressed( new GraphicsMouseEvent( ref accepted, pointer, FromScene( pointer.ScenePosition ) ) );
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}

		if ( accepted ) return true;

		if ( pointer.Button == MouseButtons.Left && Selectable )
		{
			if ( !pointer.Modifiers.Contains( KeyboardModifiers.Ctrl ) && !Selected )
			{
				Scene?.ClearSelection();
				Selected = true;
			}

			return true;
		}

		return Movable;
	}

	internal void SendMove( in ScenePointer pointer )
	{
		var accepted = false;

		try
		{
			OnMouseMove( new GraphicsMouseEvent( ref accepted, pointer, FromScene( pointer.ScenePosition ) ) );
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}

		if ( !accepted && Movable && (pointer.Buttons & MouseButtons.Left) != 0 ) GraphicsView?.DragItems( this, pointer.ScenePosition );
	}

	internal void SendRelease( in ScenePointer pointer, bool moved )
	{
		var accepted = false;

		try
		{
			OnMouseReleased( new GraphicsMouseEvent( ref accepted, pointer, FromScene( pointer.ScenePosition ) ) );
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}

		if ( accepted || moved || pointer.Button != MouseButtons.Left || !Selectable ) return;

		if ( pointer.Modifiers.Contains( KeyboardModifiers.Ctrl ) )
		{
			Selected = !Selected;
			return;
		}

		Scene?.ClearSelection( except: this );
		Selected = true;
	}

	internal void SendHoverEnter( in ScenePointer pointer )
	{
		Hovered = true;
		var accepted = false;

		try
		{
			OnHoverEnter( new GraphicsHoverEvent( ref accepted, pointer, FromScene( pointer.ScenePosition ) ) );
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}
	}

	internal void SendHoverMove( in ScenePointer pointer )
	{
		var accepted = false;

		try
		{
			OnHoverMove( new GraphicsHoverEvent( ref accepted, pointer, FromScene( pointer.ScenePosition ) ) );
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}
	}

	internal void SendHoverLeave( in ScenePointer pointer )
	{
		Hovered = false;
		var accepted = false;

		try
		{
			OnHoverLeave( new GraphicsHoverEvent( ref accepted, pointer, FromScene( pointer.ScenePosition ) ) );
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}
	}

	//
	// Keyboard
	//

	/// <summary>
	/// A key has been pressed.
	/// </summary>
	protected virtual void OnKeyPress( KeyEvent e )
	{

	}

	/// <summary>
	/// A key has been released.
	/// </summary>
	protected virtual void OnKeyRelease( KeyEvent e )
	{

	}

	/// <summary>
	/// Send a key. Returns whether it was taken, or goes on to the parent.
	/// </summary>
	internal bool SendKey( in KeyPress press, bool down )
	{
		var accepted = false;

		try
		{
			var e = new KeyEvent( ref accepted, press );
			if ( down ) OnKeyPress( e );
			else OnKeyRelease( e );
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}

		return accepted;
	}
}
