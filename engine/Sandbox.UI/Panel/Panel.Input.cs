namespace Sandbox.UI;


public partial class Panel
{
	/// <summary>
	/// Current mouse position in this panel's surface, top left is 0,0. This is the one to
	/// use inside panel code - the host cursor position is the game window's cursor,
	/// which is a different window when the panel lives in a panel window.
	/// </summary>
	internal Vector2 ScreenMousePosition => FindRootPanel()?.MousePos ?? default;

	/// <summary>
	/// The size of this panel's surface in pixels. The one to use inside panel code -
	/// the screen is the game window, which is a different window when the panel
	/// lives in a panel window.
	/// </summary>
	internal Vector2 ScreenSurfaceSize => FindRootPanel()?.Box.Rect.Size ?? default;

	/// <summary>
	/// Where IME composition happens in this panel, so the candidate window can sit next to
	/// the caret instead of covering it. The whole panel when there's no better answer.
	/// </summary>
	internal virtual Rect ImeCaretRect => Box.Rect;

	/// <summary>
	/// Current mouse position local to this panels top left corner.
	/// </summary>
	[Hide]
	public Vector2 MousePosition
	{
		get
		{
			if ( FindRootPanel() is not RootPanel root )
				return default;

			var mp = root.MousePos;

			if ( GlobalMatrix.HasValue )
			{
				mp = GlobalMatrix.Value.Transform( mp );
			}

			return mp - Box.Rect.Position;
		}

	}

	/// <summary>
	/// Called by <see cref="PanelInput.CheckHover(Panel, Vector2, ref Panel)" /> to transform
	/// the current mouse position using the panel's LocalMatrix (by default). This can be overriden for special cases.
	/// </summary>
	/// <param name="pos"></param>
	/// <returns></returns>
	public virtual Vector2 GetTransformPosition( Vector2 pos )
	{
		return LocalMatrix?.Transform( pos ) ?? pos;
	}

	/// <summary>
	/// Whether given screen position is within this panel. This will accurately handle border radius as well.
	/// </summary>
	/// <param name="pos">The position to test, in screen coordinates.</param>
	public bool IsInside( Vector2 pos )
	{
		if ( LayoutTree?.IsInlineParticipant == true ) return LayoutTree.ContainsInlineContent( pos );

		var rect = Box.Rect;

		if ( !rect.IsInside( pos ) ) return false;

		var s = ComputedStyle;
		if ( s == null ) return false;

		var local = pos - rect.Position;
		if ( s.BorderShape?.IsNone == false )
		{
			if ( s.BorderShape.Kind == BorderShapeKind.Circle )
			{
				var circle = s.BorderShape.ResolveCircle( new Rect( Vector2.Zero, rect.Size ) );
				if ( Vector2.Distance( local, circle.Center ) > circle.Radius ) return false;
			}
			else if ( !IsInsideShapePolygon( local, rect.Size, s.BorderShape.Points ) ) return false;
		}

		if ( !s.HasBorderRadius ) return true;

		var radii = _paintCache.OuterRadii;

		pos.x -= rect.Left;
		pos.y -= rect.Top;

		var right = rect.Width - pos.x;
		var bottom = rect.Height - pos.y;

		if ( OutsideCorner( radii.TopLeft, pos.x, pos.y ) ) return false;
		if ( OutsideCorner( radii.TopRight, right, pos.y ) ) return false;
		if ( OutsideCorner( radii.BottomRight, right, bottom ) ) return false;
		if ( OutsideCorner( radii.BottomLeft, pos.x, bottom ) ) return false;

		return true;
	}

	static bool IsInsideShapePolygon( Vector2 pos, Vector2 size, BorderShape.PointCollection points )
	{
		bool inside = false;
		for ( int i = 0, j = points.Count - 1; i < points.Count; j = i++ )
		{
			var a = new Vector2( points[i].X.GetPixels( size.x ), points[i].Y.GetPixels( size.y ) );
			var b = new Vector2( points[j].X.GetPixels( size.x ), points[j].Y.GetPixels( size.y ) );
			if ( (a.y > pos.y) != (b.y > pos.y) && pos.x < (b.x - a.x) * (pos.y - a.y) / (b.y - a.y) + a.x ) inside = !inside;
		}
		return inside;
	}

	/// <summary>
	/// Whether a point falls outside a corner's quarter ellipse. Distances are from the panel's
	/// two edges at that corner, so both are below the radius only within the corner itself.
	/// </summary>
	static bool OutsideCorner( Vector2 radius, float fromSide, float fromTopOrBottom )
	{
		if ( fromSide >= radius.x || fromTopOrBottom >= radius.y ) return false;

		var x = (radius.x - fromSide) / radius.x;
		var y = (radius.y - fromTopOrBottom) / radius.y;

		return x * x + y * y > 1.0f;
	}

	/// <summary>
	/// Whether the given rect is inside this panels bounds. (<see cref="Box.Rect"/>)
	/// </summary>
	/// <param name="rect">The rect to test, which should have screen-space coordinates.</param>
	/// <param name="fullyInside"><see langword="true"/> to test if the given rect is completely inside the panel. <see langword="false"/> to test for an intersection.</param>
	public bool IsInside( Rect rect, bool fullyInside )
	{
		return rect.IsInside( Box.Rect, fullyInside );
	}

	/// <summary>
	/// False by default, can this element accept keyboard focus. If an element accepts
	/// focus it'll be able to receive keyboard input.
	/// </summary>
	[Property]
	public bool AcceptsFocus { get; set; }

	/// <summary>
	/// True by default. Whether clicking this panel gives it focus. Controls that only want focus for
	/// keyboard navigation, like buttons, turn this off - clicking one focuses its nearest ancestor
	/// that takes focus from a click instead, or clears focus if there isn't one.
	/// </summary>
	[Hide]
	public bool FocusOnClick { get; set; } = true;

	/// <summary>
	/// The panel this one belongs to for focus - where a click that this panel won't take focus
	/// for looks next. Usually the parent, but a popup belongs to the panel that opened it.
	/// </summary>
	internal virtual Panel FocusOwner => Parent;

	/// <summary>
	/// Describe what to do with keyboard input. The default is InputMode.UI which means that when
	/// focused, this panel will receive Keys Typed and Button Events.
	/// If you set this to InputMode.Game, this panel will redirect its inputs to the game, which means
	/// for example that if you're focused on this panel and press space, it'll send the jump button to the game.
	/// </summary>
	[Property]
	public PanelInputType ButtonInput { get; set; }

	/// <summary>
	/// False by default. Anything that is capable of accepting IME input should return true. Which is probably just a TextEntry.
	/// </summary>
	[Hide]
	public virtual bool AcceptsImeInput => false;

	/// <summary>
	/// Give input focus to this panel.
	/// </summary>
	public bool Focus()
	{
		return UISystem.SetFocus( this );
	}

	/// <summary>
	/// Remove input focus from this panel.
	/// </summary>
	public bool Blur()
	{
		return UISystem.ClearFocus( this );
	}

	/// <summary>
	/// Where this panel sits in the Tab order. 0, the default, is tree order. Positive values come
	/// before that, lowest first. Negative means Tab skips it, though it can still be focused by
	/// clicking or <see cref="Focus"/>.
	/// </summary>
	[Property]
	public int TabIndex { get; set; }

	/// <summary>
	/// Move focus to the panel after this one in Tab order.
	/// </summary>
	public bool FocusNext()
	{
		return UISystem.MoveFocus( this, false );
	}

	/// <summary>
	/// Move focus to the panel before this one in Tab order.
	/// </summary>
	public bool FocusPrevious()
	{
		return UISystem.MoveFocus( this, true );
	}

	/// <summary>
	/// Enter or Space on a focused control clicks it. Returns true when the key was one of those
	/// and the click was sent.
	/// </summary>
	internal bool TryClickFromKeyboard( ButtonEvent e )
	{
		if ( !e.Pressed ) return false;
		if ( e.Button is not ("enter" or "space") ) return false;

		CreateEvent( new MousePanelEvent( "onclick", this, "mouseleft" ) );
		return true;
	}

	/// <summary>
	/// Scroll every scrolling ancestor the least amount that brings this panel into view.
	/// </summary>
	internal void ScrollAncestorsIntoView()
	{
		for ( var p = Parent; p is not null; p = p.Parent )
		{
			p.ScrollIntoView( Box.Rect );
		}
	}

	/// <summary>
	/// Called when any button, mouse (except for mouse4/5) and keyboard, are pressed or depressed while hovering this panel.
	/// </summary>
	public virtual void OnButtonEvent( ButtonEvent e )
	{
		Parent?.OnButtonEvent( e );
	}

	/// <summary>
	/// Called when a printable character has been typed (pressed) while this panel has input focus. (<see cref="Focus"/>)
	/// </summary>
	public virtual void OnKeyTyped( char k )
	{
		Parent?.OnKeyTyped( k );
	}

	/// <summary>
	/// Called for a typed character with the modifier keys held when it was received.
	/// By default, forwards to <see cref="OnKeyTyped(char)"/>.
	/// </summary>
	public virtual void OnKeyTyped( char k, KeyboardModifiers modifiers )
	{
		OnKeyTyped( k );
	}

	/// <summary>
	/// Called when any keyboard button has been typed (pressed) while this panel has input focus. (<see cref="Focus"/>)
	/// </summary>
	public virtual void OnButtonTyped( ButtonEvent e )
	{
		Parent?.OnButtonTyped( e );
	}

	/// <summary>
	/// Forwards a direct text paste to the parent panel.
	/// </summary>
	[Obsolete( "Override OnPaste(PasteEvent) to handle clipboard events, or call TextEntry.InsertText to insert text." )]
	public virtual void OnPaste( string text )
	{
		Parent?.OnPaste( text );
	}

	/// <summary>
	/// If we have a value that can be copied to the clipboard, return it here.
	/// </summary>
	public virtual string GetClipboardValue( bool cut )
	{
		if ( LayoutTree?.IsInlineParticipant == true ) return LayoutTree.SelectedInlineText;
		if ( AllowChildSelection )
			return CollectSelectedChildrenText( this );

		if ( Parent != null )
			return Parent.GetClipboardValue( cut );

		return null;
	}

	/// <summary>Modifier keys held when the current <see cref="OnMouseWheel"/> input was received.</summary>
	protected KeyboardModifiers WheelModifiers => UISystem?.Input.WheelModifiers ?? KeyboardModifiers.None;

	/// <summary>
	/// Called when the player scrolls their mouse wheel while hovering this panel.
	/// </summary>
	/// <param name="value">The scroll wheel delta. Positive values are scrolling down, negative - up.</param>
	public virtual void OnMouseWheel( Vector2 value )
	{
		TryScroll( value, out var remaining );
		if ( remaining != Vector2.Zero ) Parent?.OnMouseWheel( remaining );
	}

	/// <summary>
	/// Called from <see cref="OnMouseWheel"/> to try to scroll.
	/// </summary>
	/// <param name="value">The scroll wheel delta. Positive values are scrolling down, negative - up.</param>
	/// <returns>True if this panel consumes input on either axis. <see cref="OnMouseWheel"/> forwards unconsumed axes to the parent.</returns>
	public bool TryScroll( Vector2 value ) => TryScroll( value, out _ );

	bool TryScroll( Vector2 value, out Vector2 remaining )
	{
		remaining = value;
		if ( ComputedStyle == null ) return false;

		var velocityAdd = Vector2.Zero;
		if ( ConsumeWheelAxis( -value.x, true ) )
		{
			remaining.x = 0;
			if ( HasScrollX ) velocityAdd.x = value.x * -20;
		}
		if ( ConsumeWheelAxis( value.y, false ) )
		{
			remaining.y = 0;
			if ( HasScrollY ) velocityAdd.y = value.y * 20;
		}

		if ( velocityAdd != Vector2.Zero && FindRootPanel() is { ImmediateWheelScroll: true } )
		{
			ScrollTo( ScrollOffset + velocityAdd / 20 * ImmediateWheelStep * ScaleToScreen );
			return remaining != value;
		}

		velocityAdd *= (1 + ScrollVelocity.Length / 100.0f);
		ScrollVelocity += velocityAdd;
		// Keep pathological event bursts finite without changing ordinary wheel acceleration.
		var maxVelocity = 1000000.0f * ScaleToScreen;
		if ( velocityAdd.x != 0 ) ScrollVelocity.x = ScrollVelocity.x.Clamp( -maxVelocity, maxVelocity );
		if ( velocityAdd.y != 0 ) ScrollVelocity.y = ScrollVelocity.y.Clamp( -maxVelocity, maxVelocity );

		return remaining != value;
	}

	const float ImmediateWheelStep = 54;

	bool ConsumeWheelAxis( float direction, bool horizontal )
	{
		if ( direction == 0 || !IsScrollContainer( horizontal ) ) return false;
		if ( GetOverscrollBehavior( horizontal ) != OverscrollBehavior.Auto ) return true;
		if ( CanScrollInDirection( direction, horizontal ) ) return true;
		if ( FindScrollChainTarget( direction, horizontal ) != null ) return false;
		// The last scrollable container keeps the local boundary bounce.
		return horizontal ? HasScrollX : HasScrollY;
	}

	bool IsScrollContainer( bool horizontal ) => (horizontal ? ComputedStyle?.OverflowX : ComputedStyle?.OverflowY) == OverflowMode.Scroll;

	OverscrollBehavior GetOverscrollBehavior( bool horizontal ) =>
		(horizontal ? ComputedStyle?.OverscrollBehaviorX : ComputedStyle?.OverscrollBehaviorY) ?? OverscrollBehavior.Auto;

	bool CanScrollInDirection( float direction, bool horizontal )
	{
		var extent = horizontal ? ScrollSize.x : ScrollSize.y;
		if ( extent <= 0 ) return false;
		var offset = horizontal ? ScrollOffset.x : ScrollOffset.y;
		var min = IsScrollAxisReversed ? -extent : 0;
		var max = IsScrollAxisReversed ? 0 : extent;
		return direction < 0 ? offset > min : offset < max;
	}

	Panel FindScrollChainTarget( float direction, bool horizontal )
	{
		for ( var panel = Parent; panel != null; panel = panel.Parent )
		{
			if ( !panel.IsScrollContainer( horizontal ) ) continue;
			if ( panel.GetOverscrollBehavior( horizontal ) != OverscrollBehavior.Auto || panel.CanScrollInDirection( direction, horizontal ) )
				return panel;
		}
		return null;
	}

	/// <summary>
	/// Scroll to the bottom, if the panel has scrolling enabled.
	/// </summary>
	/// <returns>Whether we scrolled to the bottom or not.</returns>
	public bool TryScrollToBottom()
	{
		if ( ComputedStyle == null ) return false;
		if ( !HasScrollY ) return false;

		ScrollOffset = new Vector2( ScrollOffset.x, ScrollSize.y );
		IsScrollAtBottom = true;
		StopScrollVelocity();
		return true;
	}

	/// <summary>
	/// Jump to a scroll position, clamped to the scrollable area. Stops any inertia.
	/// </summary>
	public void ScrollTo( Vector2 offset )
	{
		var min = IsScrollAxisReversed ? -ScrollSize : Vector2.Zero;
		var max = IsScrollAxisReversed ? Vector2.Zero : ScrollSize;

		offset = Vector2.Max( Vector2.Min( offset, max ), min );

		StopScrollVelocity();
		IsScrollAtBottom = offset.y >= ScrollSize.y;

		if ( ScrollOffset == offset )
			return;

		ScrollOffset = offset;
		SetNeedsFinalLayout();
	}

	/// <summary>
	/// Scroll the least amount that brings a screen-space rect inside the content box. Returns false if
	/// nothing scrolled. The offset isn't clamped here: content that has just grown hasn't updated the
	/// scroll range yet, and the next layout clamps anyway.
	/// </summary>
	public bool ScrollIntoView( Rect rect )
	{
		if ( ComputedStyle is null ) return false;
		if ( ComputedStyle.Overflow != OverflowMode.Scroll ) return false;

		var view = Box.RectInner;
		var clip = ContentClipRect;
		view.Left = Math.Max( view.Left, clip.Left );
		view.Right = Math.Min( view.Right, clip.Right );

		var offset = ScrollOffset;

		// A scroll requested but not yet laid out will move the rect, so work from where it's going to be
		rect.Position -= offset - _laidOutScrollOffset;

		if ( ComputedStyle.OverflowY == OverflowMode.Scroll )
		{
			if ( rect.Bottom > view.Bottom ) offset.y += MathF.Ceiling( rect.Bottom - view.Bottom );
			if ( rect.Top < view.Top ) offset.y -= MathF.Ceiling( view.Top - rect.Top );
		}

		if ( ComputedStyle.OverflowX == OverflowMode.Scroll )
		{
			if ( rect.Right > view.Right ) offset.x += MathF.Ceiling( rect.Right - view.Right );
			if ( rect.Left < view.Left ) offset.x -= MathF.Ceiling( view.Left - rect.Left );
		}

		if ( offset == ScrollOffset ) return false;

		StopScrollVelocity();
		ScrollOffset = offset;
		SetNeedsFinalLayout();
		return true;
	}

	internal static Panel MouseCapture { get; private set; }

	/// <summary>
	/// Captures the mouse cursor while active. The cursor will be hidden and will be stuck in place.
	/// <para>Read <see cref="MousePanelEvent.MouseDelta"/> in <see cref="OnMouseMove"/> for movement while captured.</para>
	/// <para>You can call this from <see cref="OnButtonEvent"/> for mouse clicks.</para>
	/// </summary>
	/// <param name="b">Whether to enable or disable the capture.</param>
	public void SetMouseCapture( bool b )
	{
		if ( b )
		{
			if ( MouseCapture == this ) return;
			if ( UISystem?.Input is { } input )
				input.CaptureButton = input.DispatchButton ?? input.MouseStates.FirstOrDefault( x => x.Pressed )?.MouseButton;
			MouseCapture = this;
			return;
		}

		if ( MouseCapture == this )
		{
			MouseCapture = null;
			return;
		}
	}

	/// <summary>
	/// Whether this panel is capturing the mouse cursor. See <see cref="SetMouseCapture"/>.
	/// </summary>
	[Hide]
	public bool HasMouseCapture => MouseCapture == this;

	//
	// These are used by the input system as an optimization
	//
	internal Vector2 WorldCursor;
	internal float WorldDistance = float.MaxValue;

	/// <summary>
	/// Transform a ray in 3D space to a position on the panel. This is used for world panel input.
	/// </summary>
	/// <param name="ray">The ray in 3D world space to test against this panel.</param>
	/// <param name="position">Position on the panel where the intersection happened, local to the panel's top left corner.</param>
	/// <param name="distance">Distance from the ray's origin to the intersection in 3D space.</param>
	/// <returns>Return true if a hit/intersection was detected.</returns>
	public virtual bool RayToLocalPosition( Ray ray, out Vector2 position, out float distance )
	{
		position = default;
		distance = default;

		return false;
	}
}
