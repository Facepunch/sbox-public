using NativeEngine;
using Sandbox.Engine;
using System.Runtime.InteropServices;

namespace Sandbox.UI;

internal class PanelInput
{
	/// <summary>
	/// The UI this is the mouse for. Null for a world input, which points into UI that has its own.
	/// </summary>
	internal UISystem Owner { get; set; }

	/// <summary>
	/// Panel we're currently hovered over
	/// </summary>
	public Panel Hovered { get; private set; }

	/// <summary>
	/// Panel we're currently pressing down
	/// </summary>
	public Panel Active { get; private set; }

	/// <summary>
	/// During a drag, the panel currently under the cursor (potential drop target)
	/// </summary>
	internal Panel DropTarget { get; private set; }

	//public string LastCursor;

	public Selection Selection = new Selection();

	/// <summary>
	/// Cursor state in this input's coordinate space. The game's input reads the global mouse;
	/// a surface's input feeds its own, so drag detection works in windows the game input
	/// system knows nothing about.
	/// </summary>
	internal virtual Vector2 CursorPosition => UIHost.MousePosition();
	internal virtual Vector2 CursorDelta => UIHost.MouseDelta();
	internal virtual Vector2 CursorVelocity => UIHost.MouseVelocity();

	public PanelInput()
	{
		MouseStates = new MouseButtonState[5];

		for ( int i = 0; i < 5; i++ )
		{
			MouseStates[i] = new MouseButtonState( this, ButtonCode.MouseLeft + i );
		}
	}

	internal void Clear()
	{
		Hovered = null;
		Active = null;
		Selection = new Selection();

		foreach ( var state in MouseStates )
		{
			state.Active = null;
			state.DragTarget = null;
			state.MouseDownEvent = null;
		}
	}

	/// <summary>
	/// Release pointer capture without clicking or dropping. Keyboard focus and selection stay put.
	/// </summary>
	internal void CancelPointerInteraction( ButtonCode? button = null )
	{
		// A release routed elsewhere cancels only its own press. Focus loss cancels all of them.
		if ( button is { } code )
		{
			if ( !mousebuttons.Remove( code ) ) return;
			unseenPresses.Remove( code );
			deferredReleases.Remove( code );
		}
		else
		{
			mousebuttons.Clear();
			unseenPresses.Clear();
			deferredReleases.Clear();
		}

		if ( Panel.MouseCapture is { } captured && captured.UISystem?.Input == this &&
			(button is null || CaptureButton == button) )
			captured.SetMouseCapture( false );

		var cancelLeft = button is null or ButtonCode.MouseLeft;
		var dropTarget = cancelLeft ? DropTarget : null;
		var dragSource = MouseStates[0].DragTarget;
		var cancelled = MouseStates
			.Where( x => (button is null || x.MouseButton == button) && x.Dragged && x.DragTarget is not null )
			.DistinctBy( x => x.DragTarget )
			.Select( x => new DragEvent( "ondragcancel", x.DragTarget, x.StartHoldOffsetLocal, x.StartHoldOffsetScreen ) )
			.ToList();

		if ( cancelLeft ) DropTarget = null;

		foreach ( var state in MouseStates )
		{
			if ( button is null || state.MouseButton == button ) state.Reset();
		}
		UpdateActive();

		// Clear capture before notifying user code, which can delete panels or reenter input.
		if ( dropTarget is { IsValid: true, IsDeleting: false } )
			dropTarget.CreateEvent( new PanelEvent( "ondragleave", dragSource ) );

		foreach ( var e in cancelled )
		{
			if ( e.Target is { IsValid: true, IsDeleting: false } )
				e.Target.CreateEvent( e );
		}
	}

	/// <summary>
	/// Call off a drag in progress, like pressing Escape does - nothing is dropped, and the source
	/// gets <c>ondragcancel</c>. Returns false if nothing was being dragged.
	/// </summary>
	internal bool CancelDrag()
	{
		if ( !MouseStates.Any( x => x.Dragged && x.DragTarget is not null ) )
			return false;

		CancelPointerInteraction();
		return true;
	}

	internal virtual void Tick( IReadOnlyList<RootPanel> panels, bool mouseIsActive )
	{
		// Deliver pinned movement to its owner before a button release ends the drag.
		if ( Panel.MouseCapture is { } captured && captured.UISystem?.Input == this )
			captured.UISystem.InputEventQueue.DispatchMouseMove( captured );

		bool hoveredAny = false;

		// When we're ticking inputs, let's emulate the mouse if we're using a gamepad
		UIHost.AdvanceVirtualCursor();

		var inputData = GetInputData();

		if ( mouseIsActive )
		{
			for ( int i = 0; i < panels.Count; i++ )
			{
				if ( UpdateMouse( panels[i], inputData ) )
				{
					hoveredAny = true;
					break;
				}
			}
		}

		if ( !hoveredAny )
		{
			SetHovered( null );
			ClearDropTarget();

			// A press over nothing is still a press - it's what closes an open menu
			if ( mouseIsActive ) UpdateButtons( inputData, null );
		}
	}

	HashSet<ButtonCode> mousebuttons = new HashSet<ButtonCode>();

	// Buttons pressed since the last tick read them
	readonly HashSet<ButtonCode> unseenPresses = new();

	// Of those, the ones already released again
	readonly HashSet<ButtonCode> deferredReleases = new();

	internal bool RightMouseDown => mousebuttons.Contains( ButtonCode.MouseRight );
	internal ButtonCode? CaptureButton { get; set; }
	internal ButtonCode? DispatchButton { get; set; }
	Vector2 mouseWheelValue { get; set; }

	/// <summary>
	/// Modifier keys held when the pending wheel movement was received.
	/// </summary>
	internal KeyboardModifiers WheelModifiers { get; private set; }


	/// <summary>
	/// Called from input when mouse wheel changes
	/// </summary>
	public void AddMouseWheel( Vector2 value, KeyboardModifiers modifiers )
	{
		WheelModifiers = modifiers;
		//
		// Windows apps will typically translate vertical mouse wheel movement into
		// horizontal mouse wheel movement if the shift key is held down during a mouse
		// wheel event
		// This is also inverted, i.e. scrolling down will scroll to the right
		//
		if ( modifiers.Contains( KeyboardModifiers.Shift ) )
			value = value.WithX( -value.y ).WithY( 0 );

		mouseWheelValue -= value;
	}

	/// <summary>
	/// Called from input when mouse wheel changes
	/// </summary>
	/// <summary>
	/// What was held down when the mouse was last pressed or released, so click events can
	/// carry it - shift+click means something different to a click.
	/// </summary>
	internal KeyboardModifiers MouseModifiers { get; private set; }

	/// <summary>
	/// How far the cursor can move between press and release and still click the panel that was pressed.
	/// </summary>
	internal virtual float ClickSlop => 5.0f;

	internal void SetClickCount( ButtonCode button, int count )
	{
		var index = button - ButtonCode.MouseLeft;
		if ( index >= 0 && index < MouseStates.Length ) MouseStates[index].ClickCount = Math.Max( 1, count );
	}

	internal void AddMouseButton( ButtonCode code, bool down, KeyboardModifiers modifiers, int clickCount = 1 )
	{
		if ( down ) SetClickCount( code, clickCount );
		MouseModifiers = modifiers;

		if ( down )
		{
			mousebuttons.Add( code );
			unseenPresses.Add( code );
			deferredReleases.Remove( code );
		}
		else if ( unseenPresses.Contains( code ) )
		{
			// Pressed and released before a tick looked at it. Keep it down for one tick so the
			// press still happens, the release comes the tick after.
			deferredReleases.Add( code );
		}
		else
		{
			mousebuttons.Remove( code );
		}
	}

	internal virtual InputData GetInputData()
	{
		var mouseWheel = mouseWheelValue;
		var leftMouseDown = mousebuttons.Contains( ButtonCode.MouseLeft );

		// When using a controller, simulate left mouse click, and analog scroll wheel
		var virtualButtons = UIHost.VirtualCursorButtons();
		leftMouseDown |= virtualButtons.Left;
		if ( MathF.Abs( virtualButtons.Wheel.x ) > 0 ) mouseWheel.x = virtualButtons.Wheel.x;
		if ( MathF.Abs( virtualButtons.Wheel.y ) > 0 ) mouseWheel.y = virtualButtons.Wheel.y;

		var d = new InputData();
		d.MousePos = UIHost.MousePosition();
		d.Mouse0 = leftMouseDown;
		d.Mouse1 = mousebuttons.Contains( ButtonCode.MouseMiddle );
		d.Mouse2 = RightMouseDown;
		d.Mouse3 = mousebuttons.Contains( ButtonCode.MouseBack );
		d.Mouse4 = mousebuttons.Contains( ButtonCode.MouseForward );
		d.MouseWheel = mouseWheel;

		mouseWheelValue = 0;

		// Presses are seen now: let a press that was already released go
		unseenPresses.Clear();

		if ( deferredReleases.Count > 0 )
		{
			foreach ( var code in deferredReleases )
				mousebuttons.Remove( code );

			deferredReleases.Clear();
		}

		return d;
	}

	/// <summary>
	/// The cursor should change. Name could be null, meaning default.
	/// </summary>
	public virtual void SetCursor( string name ) => UIHost.SetCursor( name );

	internal virtual bool UpdateMouse( RootPanel root, InputData data )
	{
		root.MousePos = data.MousePos;

		if ( !UpdateHovered( root, data.MousePos ) )
			return false;

		var leftMousePressed = !MouseStates[0].Pressed && data.Mouse0;
		var leftMouseReleased = MouseStates[0].Pressed && !data.Mouse0;

		UpdateButtons( data, Hovered );

		if ( Hovered != null )
		{
			if ( data.MouseWheel != Vector2.Zero )
			{
				Hovered.OnMouseWheel( data.MouseWheel );
			}
		}

		Selection.UpdateSelection( root, Hovered, data.Mouse0, leftMousePressed, leftMouseReleased, data.MousePos );

		return true;
	}

	void UpdateButtons( InputData data, Panel hovered )
	{
		MouseStates[0].Update( data.Mouse0, hovered );
		MouseStates[1].Update( data.Mouse2, hovered );
		MouseStates[2].Update( data.Mouse1, hovered );
		MouseStates[3].Update( data.Mouse3, hovered );
		MouseStates[4].Update( data.Mouse4, hovered );

		UpdateActive();
	}

	void UpdateActive() => Active = MouseStates[0].Active ?? MouseStates[1].Active ?? MouseStates[2].Active;

	bool UpdateHovered( Panel panel, Vector2 pos )
	{
		Panel current = null;

		if ( !CheckHover( panel, pos, ref current ) )
		{
			return false;
		}

		if ( MouseStates[0].Dragged )
		{
			UpdateDropTarget( current );
			return true;
		}

		SetHovered( current );

		return true;
	}

	internal void SetHovered( Panel current )
	{
		if ( current != Hovered )
		{
			if ( Hovered != null )
			{
				Panel.Switch( PseudoClass.Hover, false, Hovered, current );
				Hovered.CreateEvent( new MousePanelEvent( "onmouseout", Hovered, "none" ) );
			}

			Hovered = current;

			if ( Hovered != null )
			{
				if ( Active == null || Active == Hovered )
					Panel.Switch( PseudoClass.Hover, true, Hovered );

				Hovered.CreateEvent( new MousePanelEvent( "onmouseover", Hovered, "none" ) );
			}
		}

		var cursor = Hovered?.ComputedStyle?.Cursor;

		if ( cursor != null )
		{
			SetCursor( cursor );
			_uiClaimedCursor = true;
		}
		else if ( _uiClaimedCursor )
		{
			SetCursor( null );
			_uiClaimedCursor = false;
		}
	}

	bool _uiClaimedCursor;

	void UpdateDropTarget( Panel current )
	{
		if ( current == DropTarget )
			return;

		var dragSource = MouseStates[0].DragTarget;

		DropTarget?.CreateEvent( new PanelEvent( "ondragleave", dragSource ) );
		DropTarget = current;
		DropTarget?.CreateEvent( new PanelEvent( "ondragenter", dragSource ) );
	}

	void ClearDropTarget()
	{
		if ( DropTarget is null )
			return;

		DropTarget.CreateEvent( new PanelEvent( "ondragleave", MouseStates[0].DragTarget ) );
		DropTarget = null;
	}

	internal static bool CheckHover( Panel panel, Vector2 pos, ref Panel current )
	{
		if ( panel is RootPanel root && root.FindFixedPanelAt( pos, needPointerEvents: true ) is { } overlayHit )
		{
			current = overlayHit;
			return true;
		}

		bool found = false;

		if ( !panel.IsVisible )
			return false;

		if ( panel.ComputedStyle == null )
			return false;

		//
		// Transform using this panel's local matrix
		//
		pos = panel.GetTransformPosition( pos );

		var inside = panel.IsInside( pos );

		if ( inside && panel.ComputedStyle.PointerEvents != PointerEvents.None )
		{
			current = panel;
			found = true;
		}

		//
		// If we're outside and this panel has overflow hidden we can avoid testing against the children
		//
		if ( !inside && (panel.ComputedStyle?.Overflow ?? OverflowMode.Visible) != OverflowMode.Visible )
		{
			return found;
		}

		if ( panel.FindScrollbarAt( pos, visibleOnly: true, needPointerEvents: true ) is { } scrollbarHit )
		{
			current = scrollbarHit;
			return true;
		}

		//
		// No content children
		//
		if ( panel._renderChildren is null || panel._renderChildren.Count == 0 )
		{
			return found;
		}

		panel.SortRenderChildren();

		// Children are in paint order, so the last one hit is the one drawn on top
		foreach ( var child in CollectionsMarshal.AsSpan( panel._renderChildren ) )
		{
			if ( child.IsFixed ) continue;

			if ( CheckHover( child, pos, ref current ) )
			{
				found = true;
			}
		}

		return found;
	}

	internal class MouseButtonState
	{
		public PanelInput Input { get; init; }
		public ButtonCode MouseButton { get; init; }

		internal int ClickCount = 1;
		public bool Pressed;
		public Panel Active;
		public bool Dragged;

		/// <summary>
		/// The press that started the current hold, so the drag watch can see whether a handler stopped it.
		/// Only set while pressed: its <see cref="PanelEvent.This"/> is the root it bubbled to, which would
		/// otherwise keep a deleted UI tree and its scene alive.
		/// </summary>
		internal MousePanelEvent MouseDownEvent;

		/// <summary>
		/// Then panel that is potentially being dragged
		/// </summary>
		public Panel DragTarget;

		/// <summary>
		/// The point where we first pressed on the Active element
		/// </summary>
		public Vector2 StartHoldOffsetLocal;
		public Vector2 StartHoldOffsetScreen;

		/// <summary>
		/// Where the cursor was when the press happened
		/// </summary>
		Vector2 PressScreenPos;

		public MouseButtonState( PanelInput input, ButtonCode i )
		{
			Input = input;
			MouseButton = i;
		}

		internal void Reset()
		{
			// Queued press and drag handlers could recapture the pointer on the next panel tick.
			if ( Pressed && MouseDownEvent is not null ) MouseDownEvent.Cancelled = true;

			Panel.Switch( PseudoClass.Active, false, Active );
			Pressed = false;
			ClickCount = 1;
			Active = null;
			Dragged = false;
			DragTarget = null;
			StartHoldOffsetLocal = default;
			StartHoldOffsetScreen = default;
			MouseDownEvent = null;
			RestoreActive();
		}

		public void Update( bool down, Panel hovered )
		{
			var mouseMoved = !Input.CursorDelta.IsNearZeroLength;

			//
			// Watch drag - we might have started dragging
			//
			if ( Pressed && down && DragTarget != null && mouseMoved && MouseDownEvent is { Propagate: true } )
			{
				var delta = StartHoldOffsetLocal - (DragTarget.MousePosition + DragTarget.ScrollOffset);

				if ( delta.Length > 5.0f && !Dragged )
				{
					Dragged = true;
					DragTarget?.CreateEvent( new DragEvent( "ondragstart", DragTarget, StartHoldOffsetLocal, StartHoldOffsetScreen ) { Press = MouseDownEvent } );

					// The drag-start handler is user code and may rebuild or delete the
					// panel that received the mouse-down event. Do not dispatch another
					// mouse event to an invalid panel after that callback returns.
					if ( !Active.IsValid() )
					{
						Active = null;
						DragTarget = null;
						return;
					}

					// We started dragging - stop active panel being active, no click events
					{
						Panel.Switch( PseudoClass.Active, false, Active );
						Panel.Switch( PseudoClass.Hover, false, Active );
						Active.CreateEvent( new MousePanelEvent( "onmouseup", Active, GetMouseButtonName( MouseButton ) ) { KeyboardModifiers = Input.MouseModifiers } );
						Active.OnButtonEvent( new ButtonEvent( MouseButton, false ) );
						Active = null;
						RestoreActive();
					}
				}

				if ( Dragged )
				{
					DragTarget?.CreateEvent( new DragEvent( "ondrag", DragTarget, StartHoldOffsetLocal, StartHoldOffsetScreen ) { Press = MouseDownEvent, MouseDelta = Input.CursorDelta } );
				}
			}

			if ( Pressed == down ) return;
			Pressed = down;

			if ( !down )
			{
				OnReleased( hovered );
				return;
			}

			var previous = Input.DispatchButton;
			Input.DispatchButton = MouseButton;
			try { OnPressed( hovered ); }
			finally { Input.DispatchButton = previous; }
		}

		string GetMouseButtonName( ButtonCode bc )
		{
			if ( bc == ButtonCode.MouseLeft ) return "mouseleft";
			if ( bc == ButtonCode.MouseRight ) return "mouseright";
			if ( bc == ButtonCode.MouseMiddle ) return "mousemiddle";
			if ( bc == ButtonCode.MouseBack ) return "mouseback";
			if ( bc == ButtonCode.MouseForward ) return "mouseforward";

			return bc.ToString().ToLower();
		}

		void OnPressed( Panel hovered )
		{
			// Any press puts the tooltip away - it would otherwise pop up over a menu the press opened
			hovered?.UISystem?.Tooltips.Dismiss();

			if ( MouseButton == ButtonCode.MouseBack )
			{
				hovered?.CreateEvent( new PanelEvent( "onback", hovered ) );
				hovered?.OnButtonEvent( new ButtonEvent( MouseButton, true ) );
				return;
			}

			if ( MouseButton == ButtonCode.MouseForward )
			{
				hovered?.CreateEvent( new PanelEvent( "onforward", hovered ) );
				hovered?.OnButtonEvent( new ButtonEvent( MouseButton, true ) );
				return;
			}

			Active = hovered;
			Dragged = false;
			DragTarget = null;
			MouseDownEvent = null;

			UIHost.ClosePopups( hovered );

			if ( Active == null )
			{
				// It's still clicking away from whatever has focus
				Input.Owner?.ClearFocus();
				return;
			}

			PressScreenPos = Input.CursorPosition;

			Panel.Switch( PseudoClass.Active, true, Active );

			if ( MouseButton == ButtonCode.MouseLeft || MouseButton == ButtonCode.MouseRight )
			{
				DragTarget = Active.FindDragTarget();

				if ( DragTarget != null )
				{
					StartHoldOffsetLocal = DragTarget.MousePosition + DragTarget.ScrollOffset;
					StartHoldOffsetScreen = Input.CursorPosition;
				}
			}

			Active.UISystem.SetFocusFromClick( Active );

			MouseDownEvent = new MousePanelEvent( "onmousedown", Active, GetMouseButtonName( MouseButton ) ) { SourceButton = MouseButton, KeyboardModifiers = Input.MouseModifiers, ClickCount = ClickCount };
			ClickCount = 1;
			Active.CreateEvent( MouseDownEvent );

			Active.OnButtonEvent( new ButtonEvent( MouseButton, true ) );
		}

		void RestoreActive()
		{
			// Other buttons can still hold this panel or one of its descendants.
			foreach ( var state in Input.MouseStates )
			{
				if ( state.Active is not null )
					Panel.Switch( PseudoClass.Active, true, state.Active );
			}
		}

		void OnReleased( Panel hovered )
		{
			if ( MouseButton == ButtonCode.MouseBack || MouseButton == ButtonCode.MouseForward )
			{
				hovered?.OnButtonEvent( new ButtonEvent( MouseButton, false ) );
				return;
			}

			MouseDownEvent = null;

			// Pressing can restyle the panel out from under the cursor (a :active scale-down shrinks its hit box),
			// so the release then lands on whatever is behind it. The cursor barely moving is still a click.
			var nearPress = Active != null && (Input.CursorPosition - PressScreenPos).Length <= Input.ClickSlop;
			bool canClick = (hovered == Active || nearPress) && !Dragged;

			if ( Dragged && DragTarget != null )
			{
				DragTarget.CreateEvent( new DragEvent( "ondragend", DragTarget, StartHoldOffsetLocal, StartHoldOffsetScreen ) );

				if ( Input.DropTarget != null )
				{
					Input.DropTarget.CreateEvent( new PanelEvent( "ondrop", DragTarget ) );
				}

				Input.ClearDropTarget();

				Dragged = default;
				StartHoldOffsetLocal = default;
				StartHoldOffsetScreen = default;
			}

			DragTarget = null;

			if ( Active == null )
				return;

			if ( canClick )
			{
				Active.CreateEvent( new MousePanelEvent( "onmouseup", Active, GetMouseButtonName( MouseButton ) ) { KeyboardModifiers = Input.MouseModifiers } );

				if ( MouseButton == ButtonCode.MouseLeft )
				{
					Active.CreateEvent( new MousePanelEvent( "onclick", Active, GetMouseButtonName( MouseButton ) ) );
				}
				else if ( MouseButton == ButtonCode.MouseMiddle )
				{
					Active.CreateEvent( new MousePanelEvent( "onmiddleclick", Active, GetMouseButtonName( MouseButton ) ) );
				}
				else if ( MouseButton == ButtonCode.MouseRight )
				{
					Active.CreateEvent( new MousePanelEvent( "onrightclick", Active, GetMouseButtonName( MouseButton ) ) );
				}
			}
			else
			{
				Active.CreateEvent( new MousePanelEvent( "onmouseup", Active, GetMouseButtonName( MouseButton ) ) { KeyboardModifiers = Input.MouseModifiers } );
				Panel.Switch( PseudoClass.Hover, false, Active, hovered );
			}

			Panel.Switch( PseudoClass.Active, false, Active );

			Active.OnButtonEvent( new ButtonEvent( MouseButton, false ) );
			Active = null;

			RestoreActive();
		}
	}

	internal MouseButtonState[] MouseStates;
}
