using Sandbox.UI;
using System;
using System.Numerics;

namespace Editor;

public partial class Widget
{
	const float FloatClamp = 1000000;

	// Where it is in its parent, or on the desktop if it's a window. Kept as asked while it's hidden.
	LayoutRect _rect;

	LayoutMargins _contentMargins;
	Layout _layout;
	Vector2 _fixedSize;

	// Smallest and largest it can be. The explicit ones were set on purpose, so the layout leaves them alone.
	LayoutSize _minSize;
	LayoutSize _maxSize = new( LayoutSize.WidgetUnlimited, LayoutSize.WidgetUnlimited );
	bool _explicitMinX;
	bool _explicitMinY;

	SizeMode _horizontal = SizeMode.Default;
	SizeMode _vertical = SizeMode.Default;

	// Whether somebody chose where it goes and how big it is. If not, showing it works that out.
	bool _moved;
	bool _resized;

	// Moved or resized while hidden. It hears about that when it's shown, and always does the first time.
	bool _pendingMove = true;
	bool _pendingResize = true;

	bool _layoutPosted;
	bool _inDoLayout;

	/// <summary>
	/// Its place in the layout that positions it, if one does.
	/// </summary>
	internal WidgetItem LayoutItem { get; set; }

	internal bool IsHiddenOrWindow => _hidden || IsWindow;
	internal LayoutSize MinSizeLimit => _minSize;
	internal LayoutSize MaxSizeLimit => _maxSize;
	internal LayoutMargins UnitMargins => _contentMargins;
	internal LayoutRect Geometry => _rect;

	/// <summary>
	/// The part of the widget its layout fills.
	/// </summary>
	internal LayoutRect LayoutArea => new LayoutRect( 0, 0, _rect.Width, _rect.Height ).Shrink( _contentMargins );

	/// <summary>
	/// The widget's internal layout, if any
	/// </summary>
	public Layout Layout
	{
		get => _layout;
		set
		{
			if ( _layout == value ) return;

			if ( ArrangesItself )
			{
				Log.Warning( $"{GetType().Name} arranges what's in it by itself, and can't be given a layout" );
				return;
			}

			var old = _layout;
			_layout = null;
			old?.SetOwner( null );

			_layout = value;
			value?.SetOwner( this );
		}
	}

	/// <summary>
	/// Its children go where this type of widget puts them, so it can't have a layout.
	/// </summary>
	private protected bool ArrangesItself { get; set; }

	/// <summary>
	/// Put the parts it's made of where they go: it was resized, or it's appearing, or something in it changed.
	/// </summary>
	private protected virtual void ArrangeParts( bool contentsChanged ) { }

	/// <summary>
	/// Limit how big it can be to what the parts it's made of can.
	/// </summary>
	private protected void LimitSize( LayoutSize max ) => ApplyMaxSize( max );

	/// <summary>
	/// Something chose its size, rather than it still being what it started as.
	/// </summary>
	internal bool WasResized => _resized;

	/// <summary>
	/// The layout belongs to something else now.
	/// </summary>
	internal void ForgetLayout( Layout layout )
	{
		if ( _layout == layout ) _layout = null;
	}

	/// <summary>
	/// Space around the edge that the <see cref="Layout"/> stays out of.
	/// </summary>
	public Margin ContentMargins
	{
		get => new( _contentMargins.Left, _contentMargins.Top, _contentMargins.Right, _contentMargins.Bottom );
		set
		{
			var margins = (LayoutMargins)value;
			if ( _contentMargins == margins ) return;
			_contentMargins = margins;

			if ( _layout is not null ) _layout.Invalidate();
			else UpdateGeometry();

			if ( !_visible ) return;
			Update();
			SendResize();
		}
	}

	/// <summary>
	/// This widget's rect without the <see cref="ContentMargins"/>.
	/// </summary>
	public Rect ContentRect => LayoutArea;

	/// <summary>
	/// Size of this widget.
	/// </summary>
	public Vector2 Size
	{
		get => _rect.Size;
		set => Resize( (LayoutSize)value );
	}

	void Resize( LayoutSize size )
	{
		_resized = true;
		ApplyGeometry( _rect with { Width = size.Width, Height = size.Height } );
	}

	/// <summary>
	/// This panel's rect at 0,0
	/// </summary>
	[Hide]
	public Rect LocalRect => new( 0, Size );

	/// <summary>
	/// This panel's rect in screen coordinates
	/// </summary>
	[Hide]
	public Rect ScreenRect => new( ScreenPosition, Size );

	/// <summary>
	/// Utility to interact with a widget's width - use Size where possible
	/// </summary>
	[Hide]
	public float Width
	{
		get => Size.x;
		set => Size = Size.WithX( value );
	}

	/// <summary>
	/// Utility to interact with a widget's width - use Size where possible
	/// </summary>
	[Hide]
	public float Height
	{
		get => Size.y;
		set => Size = Size.WithY( value );
	}

	/// <summary>
	/// Sets <see cref="MinimumWidth"/> and <see cref="MinimumHeight"/> simultaneously.
	/// </summary>
	public Vector2 MinimumSize
	{
		get => new( MinimumWidth, MinimumHeight );
		set
		{
			MinimumWidth = value.x;
			MinimumHeight = value.y;
		}
	}

	/// <summary>
	/// This widgets width should never be smaller than the given value.
	/// </summary>
	public float MinimumWidth
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			ForgetSize();
		}
	}

	/// <summary>
	/// This widgets height should never be smaller than the given value.
	/// </summary>
	public float MinimumHeight
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			ForgetSize();
		}
	}

	/// <summary>
	/// Sets the fixed height for this widget
	/// </summary>
	public float FixedHeight
	{
		// Swapped with the width, as it always has been: FixedSize reads back what was set through it
		get => _fixedSize.x;
		set
		{
			_fixedSize.x = value;

			var height = Math.Max( LayoutSize.ToUnit( value ), 0 );
			var changed = SetMinSize( _minSize with { Height = height } ) | SetMaxSize( _maxSize with { Height = height } );
			_explicitMinY = _minSize.Height > 0;

			if ( changed )
			{
				ApplyWindowLimits();
				UpdateGeometry( force: true );
			}

			if ( height < LayoutSize.WidgetUnlimited ) FitLimits( _rect.Size with { Height = height } );
		}
	}

	/// <summary>
	/// Sets the fixed width for this widget
	/// </summary>
	public float FixedWidth
	{
		get => _fixedSize.y;
		set
		{
			_fixedSize.y = value;

			var width = Math.Max( LayoutSize.ToUnit( value ), 0 );
			var changed = SetMinSize( _minSize with { Width = width } ) | SetMaxSize( _maxSize with { Width = width } );
			_explicitMinX = _minSize.Width > 0;

			if ( changed )
			{
				ApplyWindowLimits();
				UpdateGeometry( force: true );
			}

			if ( width < LayoutSize.WidgetUnlimited ) FitLimits( _rect.Size with { Width = width } );
		}
	}

	/// <summary>
	/// The one size this widget can be. A side of 16777215 lets it be any size again.
	/// </summary>
	public Vector2 FixedSize
	{
		get => _fixedSize;

		set
		{
			_fixedSize = value;
			SetFixedLimits( ((LayoutSize)value).AtLeast( default ) );
		}
	}

	void SetFixedLimits( LayoutSize size )
	{
		var minChanged = SetMinSize( size );
		var maxChanged = SetMaxSize( size );
		_explicitMinX = _minSize.Width > 0;
		_explicitMinY = _minSize.Height > 0;

		if ( !minChanged && !maxChanged ) return;

		ApplyWindowLimits();
		if ( !IsWindow ) UpdateGeometry( force: true );
		if ( !maxChanged ) return;

		Resize( new(
			size.Width < LayoutSize.WidgetUnlimited ? size.Width : _rect.Width,
			size.Height < LayoutSize.WidgetUnlimited ? size.Height : _rect.Height ) );
	}

	/// <summary>
	/// This widgets width should never be larger than the given value.
	/// </summary>
	public float MaximumWidth
	{
		get => MaximumSize.x;
		set => MaximumSize = MaximumSize.WithX( value );
	}

	/// <summary>
	/// This widgets height should never be larger than the given value.
	/// </summary>
	public float MaximumHeight
	{
		get => MaximumSize.y;
		set => MaximumSize = MaximumSize.WithY( value );
	}

	/// <summary>
	/// Sets <see cref="MaximumWidth"/> and <see cref="MaximumHeight"/> simultaneously.
	/// </summary>
	public Vector2 MaximumSize
	{
		get => new( MathF.Min( _maxSize.Width, FloatClamp ), MathF.Min( _maxSize.Height, FloatClamp ) );
		set
		{
			if ( value.x > FloatClamp ) value = value.WithX( FloatClamp );
			if ( value.y > FloatClamp ) value = value.WithY( FloatClamp );

			ApplyMaxSize( ((LayoutSize)value).AtLeast( default ) );
		}
	}

	bool SetMinSize( LayoutSize size )
	{
		// The most a widget can be means there's no least: it's how a fixed size is taken off again
		if ( size.Width >= LayoutSize.WidgetUnlimited ) size = size with { Width = 0 };
		if ( size.Height >= LayoutSize.WidgetUnlimited ) size = size with { Height = 0 };

		if ( _minSize == size ) return false;
		_minSize = size;
		return true;
	}

	bool SetMaxSize( LayoutSize size )
	{
		if ( _maxSize == size ) return false;
		_maxSize = size;
		return true;
	}

	/// <summary>
	/// Change the least it can be, growing it if it's smaller. That doesn't count as somebody having chosen its size.
	/// </summary>
	void ApplyMinSize( LayoutSize size )
	{
		if ( !SetMinSize( size ) ) return;

		ApplyWindowLimits();
		FitLimits( _rect.Size.AtLeast( size ) );
		UpdateGeometry( force: true );
	}

	void ApplyMaxSize( LayoutSize size )
	{
		if ( !SetMaxSize( size ) ) return;

		ApplyWindowLimits();
		FitLimits( _rect.Size.AtMost( size ) );
		UpdateGeometry( force: true );
	}

	void FitLimits( LayoutSize size )
	{
		if ( size == _rect.Size ) return;

		var resized = _resized;
		Resize( size );
		_resized = resized;
	}

	void ApplyWindowLimits()
	{
		if ( IsWindow ) _host?.Native?.SetSizeLimits( _minSize, _maxSize );
	}

	/// <summary>
	/// The layout was worked out again: it may limit how big this widget can be.
	/// </summary>
	internal void ApplyLayoutLimits( Layout layout )
	{
		switch ( layout.SizeConstraint )
		{
			case SizeConstraint.SetFixedSize:
				var explicitX = _explicitMinX;
				var explicitY = _explicitMinY;
				SetFixedLimits( layout.TotalHint.AtLeast( default ) );
				_explicitMinX = explicitX;
				_explicitMinY = explicitY;
				break;

			case SizeConstraint.SetMinimumSize:
				ApplyMinSize( layout.TotalMin );
				break;

			case SizeConstraint.SetMaximumSize:
				ApplyMaxSize( layout.TotalMax );
				break;

			case SizeConstraint.SetMinAndMaxSize:
				ApplyMinSize( layout.TotalMin );
				ApplyMaxSize( layout.TotalMax );
				break;

			case SizeConstraint.SetDefaultConstraint:
				// A window can't be made too small for its contents. Anything else is up to what it's in.
				var least = IsWindow ? layout.TotalMin : default;
				if ( _explicitMinX ) least = least with { Width = _minSize.Width };
				if ( _explicitMinY ) least = least with { Height = _minSize.Height };
				ApplyMinSize( least );
				break;
		}
	}

	/// <summary>
	/// Position of this widget, relative to its parent if it has one.
	/// </summary>
	public Vector2 Position
	{
		get => new( _rect.X, _rect.Y );
		set
		{
			_moved = true;
			if ( Position == value ) return;

			ApplyGeometry( _rect with { X = LayoutSize.ToUnit( value.x ), Y = LayoutSize.ToUnit( value.y ) } );
		}
	}

	/// <summary>
	/// Move and resize at once, as a layout does.
	/// </summary>
	internal void SetGeometry( LayoutRect rect )
	{
		_moved = true;
		_resized = true;
		ApplyGeometry( rect );
	}

	void ApplyGeometry( LayoutRect rect )
	{
		var size = rect.Size.AtMost( _maxSize ).AtLeast( _minSize ).AtLeast( default );
		rect = rect with { Width = size.Width, Height = size.Height };
		if ( rect == _rect ) return;

		if ( IsWindow && _host?.Native is { } native )
			native.Geometry = rect;

		ChangeGeometry( rect );
	}

	/// <summary>
	/// The window was moved or resized by the user, or by the system.
	/// </summary>
	internal void OnWindowGeometry( LayoutRect rect )
	{
		if ( rect == _rect ) return;
		ChangeGeometry( rect );
	}

	void ChangeGeometry( LayoutRect rect )
	{
		var moved = rect.X != _rect.X || rect.Y != _rect.Y;
		var resized = rect.Size != _rect.Size;

		_rect = rect;
		SyncPanelRect( resized );

		if ( !_visible )
		{
			_pendingMove |= moved;
			_pendingResize |= resized;
			return;
		}

		if ( moved ) SendMove();
		if ( resized ) SendResize();
	}

	void SendMove()
	{
		_pendingMove = false;

		using var _ = PostedEvents.Dispatch();
		Guard.Run( this, static x => x.OnMoved() );
	}

	void SendResize()
	{
		_pendingResize = false;

		using var _ = PostedEvents.Dispatch();
		_layout?.OnOwnerResized();
		ArrangeParts( false );
		RunDoLayout();
		Guard.Run( this, static x => x.OnResize() );
	}

	/// <summary>
	/// Lay out before the next frame.
	/// </summary>
	internal void RequestLayout()
	{
		if ( _layoutPosted ) return;
		_layoutPosted = true;
		PostedEvents.Layout( this );
	}

	internal void RunRequestedLayout()
	{
		_layoutPosted = false;
		if ( !IsValid ) return;

		using var _ = PostedEvents.Dispatch();
		if ( _visible )
		{
			_layout?.Activate();
			ArrangeParts( true );
		}

		RunDoLayout();
	}

	void RunDoLayout()
	{
		if ( _inDoLayout ) return;
		_inDoLayout = true;

		Guard.Run( this, static x => x.DoLayout() );
		_inDoLayout = false;
	}

	/// <summary>
	/// Whatever positions this has to measure it again.
	/// </summary>
	internal void ForgetSize()
	{
		if ( LayoutItem is not { } item ) return;

		item.Invalidate();
		item.Container.MarkDirtyUpwards();
	}

	/// <summary>
	/// Tell everything that the geometry of this has changed
	/// </summary>
	public void UpdateGeometry() => UpdateGeometry( false );

	/// <summary>
	/// Forced when it was shown or its limits changed. That matters outside even if it can only be one size.
	/// </summary>
	void UpdateGeometry( bool force )
	{
		LayoutItem?.Invalidate();

		// One size fits all: nothing outside can tell the difference
		if ( !force && _minSize == _maxSize ) return;
		if ( IsHiddenOrWindow || _parent is not { } parent ) return;

		if ( parent._layout is { } layout ) layout.Invalidate();
		else if ( parent._visible ) parent.RequestLayout();
	}

	/// <summary>
	/// How the width relates to what <see cref="SizeHint"/> asks for, and the height.
	/// </summary>
	public void SetSizeMode( SizeMode horizontal, SizeMode vertical )
	{
		if ( _horizontal == horizontal && _vertical == vertical ) return;

		_horizontal = horizontal;
		_vertical = vertical;
		UpdateGeometry();
	}

	/// <summary>
	/// How the width relates to what <see cref="SizeHint"/> asks for.
	/// </summary>
	public SizeMode HorizontalSizeMode
	{
		get => _horizontal;
		set => SetSizeMode( value, _vertical );
	}

	/// <summary>
	/// How the height relates to what <see cref="SizeHint"/> asks for.
	/// </summary>
	public SizeMode VerticalSizeMode
	{
		get => _vertical;
		set => SetSizeMode( _horizontal, value );
	}

	//
	// Hints
	//

	/// <summary>
	/// The size this kind of widget wants before <see cref="SizeHint"/> has its say. Negative is no opinion.
	/// </summary>
	private protected virtual LayoutSize BaseSizeHint() => _layout?.TotalHint ?? new( -1, -1 );

	/// <summary>
	/// The least this kind of widget can be before <see cref="MinimumSizeHint"/> has its say. Negative is no opinion.
	/// </summary>
	private protected virtual LayoutSize BaseMinimumSizeHint() => _layout?.TotalMin ?? new( -1, -1 );

	internal LayoutSize QuerySizeHint()
	{
		_baseSizeHint = BaseSizeHint();
		return (LayoutSize)Guard.Run( this, static x => x.SizeHint(), _baseSizeHint );
	}

	internal LayoutSize QueryMinimumSizeHint()
	{
		_baseMinimumSizeHint = BaseMinimumSizeHint();
		var s = Guard.Run( this, static x => x.MinimumSizeHint(), _baseMinimumSizeHint );

		// enforce limits
		if ( MinimumWidth > 0 ) s.x = MathF.Max( s.x, MinimumWidth );
		if ( MinimumHeight > 0 ) s.y = MathF.Max( s.y, MinimumHeight );
		if ( MaximumHeight > 0 ) s.y = MathF.Min( s.y, MaximumHeight );
		if ( MaximumWidth > 0 ) s.x = MathF.Min( s.x, MaximumWidth );

		return (LayoutSize)s;
	}

	Vector2 _baseMinimumSizeHint;
	Vector2 _baseSizeHint;

	/// <summary>
	/// Return the minimum size this widget wants to be
	/// </summary>
	protected virtual Vector2 MinimumSizeHint() => _baseMinimumSizeHint;

	/// <summary>
	/// Should return the size this widget really wants to be if it can its way. The default
	/// is that you don't care - and just to return whatever the base value is.
	/// </summary>
	protected virtual Vector2 SizeHint() => _baseSizeHint;

	/// <summary>
	/// Whether how tall it wants to be depends on how wide it is, as wrapped text does.
	/// </summary>
	internal virtual bool HasHeightForWidth => _layout?.HasHeightForWidth ?? false;

	internal virtual int HeightForWidth( int width )
	{
		if ( _layout is null || !_layout.HasHeightForWidth ) return -1;
		return _layout.HeightForWidth( width - _contentMargins.Size.Width ) + _contentMargins.Size.Height;
	}

	//
	// Fitting
	//

	/// <summary>
	/// Adjusts the size of the widget to fit its contents.
	/// </summary>
	public void AdjustSize()
	{
		FitContents();

		if ( Width < MinimumWidth ) Width = MinimumWidth;
		if ( Height < MinimumHeight ) Height = MinimumHeight;
	}

	void FitContents()
	{
		var size = FittingSize();
		_layout?.Activate();
		if ( size.Width >= 0 && size.Height >= 0 ) Resize( size );
	}

	/// <summary>
	/// How big it is when nobody has said.
	/// </summary>
	private protected virtual LayoutSize FittingSize()
	{
		var size = QuerySizeHint();

		if ( IsWindow )
		{
			// Text wraps at the width it's allowed, not the one it would like
			if ( HasHeightForWidth ) size = size with { Height = HeightForWidth( Math.Min( size.Width, _maxSize.Width ) ) };

			// A window that wants more room opens with some, but doesn't fill the screen
			if ( _layout?.ExpandsX ?? (_horizontal & SizeMode.Expand) != 0 ) size = size with { Width = Math.Max( size.Width, 200 ) };
			if ( _layout?.ExpandsY ?? (_vertical & SizeMode.Expand) != 0 ) size = size with { Height = Math.Max( size.Height, 100 ) };

			var screen = (LayoutSize)ScreenGeometry.Size;
			size = size.AtMost( new( screen.Width * 2 / 3, screen.Height * 2 / 3 ) );
		}

		if ( size.Width >= 0 && size.Height >= 0 ) return size;

		// No opinion of its own: whatever the children cover, with as much space after as there is before
		var area = ChildrenArea();
		return area is { } r ? new( r.Width + r.X * 2, r.Height + r.Y * 2 ) : size;
	}

	/// <summary>
	/// The rectangle around the children that aren't hidden, or null if there are none.
	/// </summary>
	private protected LayoutRect? ChildrenArea()
	{
		LayoutRect? area = null;

		foreach ( var child in _children )
		{
			if ( child.IsHiddenOrWindow || !child.IsValid ) continue;

			var r = child._rect;
			if ( r.Width <= 0 && r.Height <= 0 ) continue;
			if ( area is not { } a )
			{
				area = r;
				continue;
			}

			var x = Math.Min( a.X, r.X );
			var y = Math.Min( a.Y, r.Y );
			area = new LayoutRect( x, y, Math.Max( a.X + a.Width, r.X + r.Width ) - x, Math.Max( a.Y + a.Height, r.Y + r.Height ) - y );
		}

		return area;
	}

	/// <summary>
	/// Returns the geometry of the screen this widget is currently on.
	/// </summary>
	public Rect ScreenGeometry => ScreenUnits.ScreenAt( this ).Bounds;

	/// <summary>
	/// Constrain this widget to the screen it's currently on.
	/// </summary>
	public void ConstrainToScreen()
	{
		AdjustSize();

		var area = ScreenUnits.ScreenAt( this ).WorkArea;
		var rect = ScreenRect;

		var x = Math.Max( area.Left, Math.Min( rect.Left, area.Right - rect.Width ) );
		var y = Math.Max( area.Top, Math.Min( rect.Top, area.Bottom - rect.Height ) );
		Position += new Vector2( x, y ) - rect.Position;
	}

	/// <summary>
	/// Reposition this widget to ensure it is within the given rectangle.
	/// </summary>
	/// <param name="parentRect">Rectangle to constraint to, relative to the parent widget.</param>
	public void ConstrainTo( Rect parentRect )
	{
		AdjustSize();

		var p = Position;
		var s = Size;
		var pr = new Rect( p, s );

		if ( pr.Top < parentRect.Top ) p = p.WithY( parentRect.Top );
		if ( pr.Left < parentRect.Left ) p = p.WithX( parentRect.Left );
		if ( pr.Bottom > parentRect.Bottom ) p = p.WithY( parentRect.Bottom - s.y );
		if ( pr.Right > parentRect.Right ) p = p.WithX( parentRect.Right - s.x );

		Position = p;
	}

	/// <summary>
	/// Align this widget to its parents edge, with an offset.
	/// </summary>
	public virtual void AlignToParent( TextFlag alignment, Vector2 offset = default )
	{
		AdjustSize();

		if ( Parent is null )
			return;

		var rect = Parent.LocalRect;
		var size = Size + offset * 2;
		var childRect = rect.Align( size, alignment );
		Position = childRect.Position + offset;
	}

	//
	// Screen positions
	//

	/// <summary>
	/// Position of the widget relative to the monitor's top left corner.
	/// </summary>
	public Vector2 ScreenPosition => ToScreen( default );

	/// <summary>
	/// Transform coordinates relative to the panel's top left corner, to coordinates relative to monitors's top left corner.
	/// </summary>
	/// <param name="p">Position on the panel, relative it its top left corner.</param>
	/// <returns>The same position relative to the monitors top left corner.</returns>
	public Vector2 ToScreen( Vector2 p )
	{
		if ( !IsValid ) return default;
		return ToWindow( p ) + WindowPosition;
	}

	/// <summary>
	/// Transform coordinates relative to the monitors's top left corner, to coordinates relative to panel's top left corner.
	/// </summary>
	/// <param name="p">Position relative to the monitors top left corner.</param>
	/// <returns>The same position on the panel, relative it its top left corner.</returns>
	public Vector2 FromScreen( Vector2 p ) => FromWindow( p - WindowPosition );

	Vector2 WindowPosition
	{
		get
		{
			var window = GetWindow();
			return new Vector2( window._rect.X, window._rect.Y );
		}
	}

	/// <summary>
	/// What this is seen through in its parent, instead of just being at its position: a graphics view zooms and turns the
	/// widgets in it.
	/// </summary>
	internal Matrix3x2? Placement
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			SyncPanelRect( false );
		}
	}

	/// <summary>
	/// From the parent's coordinates to this widget's.
	/// </summary>
	internal Vector2 FromParent( Vector2 p )
	{
		if ( Placement is not { } placement ) return p - Position;
		return Matrix3x2.Invert( placement, out var inverse ) ? System.Numerics.Vector2.Transform( p, inverse ) : new Vector2( float.MinValue );
	}

	/// <summary>
	/// From this widget's coordinates to its window's.
	/// </summary>
	internal Vector2 ToWindow( Vector2 p )
	{
		for ( var widget = this; !widget.IsWindow && widget._parent is not null; widget = widget._parent )
			p = widget.Placement is { } placement ? System.Numerics.Vector2.Transform( p, placement ) : p + widget.Position;

		return p;
	}

	/// <summary>
	/// From the window's coordinates to this widget's.
	/// </summary>
	internal Vector2 FromWindow( Vector2 p )
	{
		if ( IsWindow || _parent is null ) return p;
		return FromParent( _parent.FromWindow( p ) );
	}

	/// <summary>
	/// Where the top left corner is in the window.
	/// </summary>
	internal Vector2 WindowOffset => ToWindow( default );
}
