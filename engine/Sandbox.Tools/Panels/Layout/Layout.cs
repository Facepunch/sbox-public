using Sandbox.UI;
using System;

namespace Editor;

/// <summary>
/// Positions a widget's children. Give one to <see cref="Widget.Layout"/>, or nest it in another layout.
/// </summary>
public abstract partial class Layout : QObject
{
	readonly List<LayoutItem> _items = new();

	Widget _owner;
	bool _dirty = true;
	bool _requested;
	bool _enabled = true;
	LayoutRect _rect;
	LayoutSize _hint;
	LayoutSize _min;
	LayoutSize _max;
	bool _expandsX;
	bool _expandsY;
	bool _heightForWidth;

	internal Layout()
	{
		ThreadSafe.AssertIsMainThread();
		Initialize();
	}

	/// <summary>
	/// What it positions, in the order it was added.
	/// </summary>
	private protected IReadOnlyList<LayoutItem> Items => _items;

	/// <summary>
	/// The layout this one is nested in.
	/// </summary>
	internal Layout ParentLayout { get; private set; }

	/// <summary>
	/// The widget whose children this lays out, however deeply it's nested.
	/// </summary>
	internal Widget Owner
	{
		get
		{
			var top = this;
			while ( top.ParentLayout is { } parent ) top = parent;
			return top._owner;
		}
	}

	private protected LayoutMargins UnitMargins => (LayoutMargins)_contentMargin;

	/// <summary>
	/// The amount of space between items
	/// </summary>
	public virtual float Spacing
	{
		get => _spacing;
		set
		{
			if ( _spacing == (int)value ) return;
			_spacing = (int)value;
			Invalidate();
		}
	}

	int _spacing;

	SizeConstraint _sc;

	/// <summary>
	/// How the layout should resize the owning widget
	/// </summary>
	public SizeConstraint SizeConstraint
	{
		get => _sc;
		set
		{
			if ( _sc == value ) return;
			_sc = value;
			Invalidate();
		}
	}

	/// <summary>
	/// An enabled layout adjusts dynamically to changes; a disabled layout acts as if it did not exist.
	/// </summary>
	public bool Enabled
	{
		get => _enabled;
		set
		{
			if ( _enabled == value ) return;
			_enabled = value;
			if ( value ) Invalidate();
		}
	}

	TextFlag _alignment;

	/// <summary>
	/// Where the items sit when there's more space than they want. None on an axis fills it.
	/// </summary>
	public TextFlag Alignment
	{
		get => _alignment;
		set
		{
			if ( _alignment == value ) return;
			_alignment = value;
			Invalidate();
		}
	}

	/// <summary>
	/// The rect of this layout including margins
	/// </summary>
	public Rect OuterRect => _rect;

	/// <summary>
	/// The rect of this layout excluding margins
	/// </summary>
	public Rect InnerRect => _rect.Shrink( UnitMargins );

	Margin _contentMargin;

	/// <summary>
	/// The amount of space to leave free around the outside of the layout
	/// </summary>
	public Margin Margin
	{
		get => _contentMargin;
		set
		{
			_contentMargin = value;
			Invalidate();
		}
	}

	//
	// Items
	//

	/// <summary>
	/// Remove all widgets from this layout, without deleting them outright.
	/// </summary>
	/// <param name="deleteWidgets">Also delete all the widgets.</param>
	public void Clear( bool deleteWidgets )
	{
		if ( _items.Count == 0 ) return;

		var items = _items.ToArray();
		_items.Clear();
		OnItemsChanged();

		foreach ( var item in items )
		{
			if ( item.Layout is { } layout )
			{
				if ( deleteWidgets ) layout.Clear( true );
				layout.ParentLayout = null;
				layout.Enabled = false;
				layout.Destroy();
			}

			if ( item.Widget is not { } widget ) continue;

			widget.LayoutItem = null;
			if ( deleteWidgets ) widget.Destroy();
		}

		Invalidate();
	}

	public abstract Layout Add( Layout layout );

	public virtual Layout Add( Layout layout, int stretch )
	{
		Assert.IsValid( layout );
		return Add( layout );
	}

	public virtual T AddLayout<T>( T layout, int stretch = 0 ) where T : Layout
	{
		Assert.IsValid( layout );
		Add( layout );

		return layout;
	}

	public virtual T Add<T>( T widget ) where T : Widget
	{
		Assert.IsValid( widget );

		AddItem( widget );
		return widget;
	}

	public virtual T Add<T>( T widget, int stretch ) where T : Widget
	{
		return Add( widget );
	}

	private protected void AddItem( LayoutItem item )
	{
		_items.Add( item );
		OnItemsChanged();
		Invalidate();
	}

	private protected WidgetItem AddItem( Widget widget, int stretch = 0 )
	{
		// It can only be in one place
		widget.Parent?.Layout?.RemoveWidget( widget );
		RemoveWidget( widget );

		var item = new WidgetItem( widget, this ) { Stretch = stretch };
		widget.LayoutItem = item;
		AddItem( item );
		AdoptWidget( widget, Owner );
		return item;
	}

	private protected NestedLayoutItem AddItem( Layout layout, int stretch = 0 )
	{
		if ( layout == this || IsInside( layout ) )
			throw new ArgumentException( "Trying to add a layout to itself" );

		layout.Detach();
		layout.ParentLayout = this;

		var item = new NestedLayoutItem( layout ) { Stretch = stretch };
		AddItem( item );
		layout.AdoptWidgets( Owner );
		return item;
	}

	bool IsInside( Layout layout )
	{
		for ( var parent = ParentLayout; parent is not null; parent = parent.ParentLayout )
		{
			if ( parent == layout ) return true;
		}

		return false;
	}

	/// <summary>
	/// The widgets positioned here are children of whatever widget the layout belongs to. One added to a layout nobody
	/// owns yet is left until somebody does.
	/// </summary>
	void AdoptWidgets( Widget owner )
	{
		if ( owner is null ) return;

		foreach ( var item in _items.ToArray() )
		{
			if ( item.Widget is { } widget ) AdoptWidget( widget, owner );
			item.Layout?.AdoptWidgets( owner );
		}
	}

	static void AdoptWidget( Widget widget, Widget owner )
	{
		if ( owner is null ) return;

		// Asked before it moves: moving hides it, and only a widget somebody hid themselves should stay that way
		var show = owner.Visible && !widget.IsExplicitlyHidden;

		widget.SetParentKeepingLayout( owner );

		if ( show ) widget.ShowLater();
	}

	/// <summary>
	/// Attach to a widget, or detach with null.
	/// </summary>
	internal void SetOwner( Widget owner )
	{
		if ( owner is not null ) Detach();
		_owner = owner;
		if ( owner is null ) return;

		AdoptWidgets( owner );
		Invalidate();
	}

	void Detach()
	{
		if ( ParentLayout is { } parent )
		{
			ParentLayout = null;
			parent._items.RemoveAll( x => x.Layout == this );
			parent.OnItemsChanged();
			parent.Invalidate();
		}

		if ( _owner is { } owner )
		{
			_owner = null;
			owner.ForgetLayout( this );
		}
	}

	/// <summary>
	/// Stop positioning a widget, wherever it is in here.
	/// </summary>
	internal bool RemoveWidget( Widget widget )
	{
		for ( var i = 0; i < _items.Count; i++ )
		{
			if ( _items[i].Widget == widget )
			{
				_items.RemoveAt( i );
				widget.LayoutItem = null;
				OnItemsChanged();
				Invalidate();
				return true;
			}

			if ( _items[i].Layout?.RemoveWidget( widget ) == true ) return true;
		}

		return false;
	}

	internal override void OnDestroying()
	{
		base.OnDestroying();

		Detach();

		foreach ( var item in _items.ToArray() )
		{
			if ( item.Widget is { } widget ) widget.LayoutItem = null;
			if ( item.Layout is not { } nested ) continue;

			nested.ParentLayout = null;
			nested.Destroy();
		}

		_items.Clear();
		OnItemsChanged();
	}

	private protected virtual void OnItemsChanged() { }

	//
	// Types
	//

	public static Layout Row( bool reversed = false )
	{
		return new BoxLayout( reversed ? BoxLayout.Direction.RightToLeft : BoxLayout.Direction.LeftToRight );
	}

	public static Layout Column( bool reversed = false )
	{
		return new BoxLayout( reversed ? BoxLayout.Direction.BottomToTop : BoxLayout.Direction.TopToBottom );
	}

	public static GridLayout Grid() => new GridLayout();

	public static Layout Flow() => new VerticalLayout();

	public Layout AddFlow( int stretch = 0 ) => Add( Flow(), stretch );
	public Layout AddRow( int stretch = 0, bool reversed = false ) => Add( Row( reversed ), stretch );
	public Layout AddColumn( int stretch = 0, bool reversed = false ) => Add( Column( reversed ), stretch );

	/// <summary>
	/// Add a spacing item
	/// </summary>
	public virtual void AddSpacingCell( float size )
	{
		throw new NotImplementedException();
	}

	/// <summary>
	/// Add a stretch item
	/// </summary>
	public virtual void AddStretchCell( int stretch = 0 )
	{
		throw new NotImplementedException();
	}

	/// <summary>
	/// Adds a 1 pixel line
	/// </summary>
	public Separator AddSeparator( bool light = false )
	{
		var separator = Add( new Separator( 1 ) { Color = light ? Color.White.WithAlpha( 0.1f ) : Color.Black.WithAlpha( 0.3f ) } );
		return separator;
	}

	/// <summary>
	/// Adds a line
	/// </summary>
	public Separator AddSeparator( float size, Color color )
	{
		var separator = Add( new Separator( size ) { Color = color } );
		return separator;
	}

	//
	// Sizing. Worked out when first asked after something changed. All of it includes the margins.
	//

	internal LayoutSize Hint { get { Refresh(); return _hint; } }
	internal LayoutSize Min { get { Refresh(); return _min; } }
	internal LayoutSize Max { get { Refresh(); return LayoutItem.UnlimitIfAligned( _max, _alignment ); } }
	internal bool ExpandsX { get { Refresh(); return _expandsX; } }
	internal bool ExpandsY { get { Refresh(); return _expandsY; } }
	internal bool HasHeightForWidth { get { Refresh(); return _heightForWidth; } }

	internal bool IsEmpty
	{
		get
		{
			foreach ( var item in _items )
			{
				if ( !item.IsEmpty ) return false;
			}

			return true;
		}
	}

	void Refresh()
	{
		if ( !_dirty ) return;
		_dirty = false;

		var measured = Measure();
		var margins = UnitMargins.Size;

		_hint = measured.Hint + margins;
		_min = measured.Min + margins;
		_max = measured.Max + margins;
		_expandsX = measured.ExpandsX;
		_expandsY = measured.ExpandsY;
		_heightForWidth = measured.HeightForWidth;
	}

	internal readonly record struct Measurements( LayoutSize Hint, LayoutSize Min, LayoutSize Max, bool ExpandsX, bool ExpandsY, bool HeightForWidth );

	/// <summary>
	/// Work out the sizes from the items, without the margins.
	/// </summary>
	private protected abstract Measurements Measure();

	/// <summary>
	/// The height the contents need at a width, neither including the margins.
	/// </summary>
	private protected virtual int MeasureHeight( int width ) => -1;

	/// <summary>
	/// Position the items in the space inside the margins.
	/// </summary>
	private protected abstract void Arrange( LayoutRect rect );

	internal int HeightForWidth( int width )
	{
		if ( !HasHeightForWidth ) return -1;

		var margins = UnitMargins.Size;
		return MeasureHeight( width - margins.Width ) + margins.Height;
	}

	internal void SetGeometry( LayoutRect rect )
	{
		if ( _arranged && !_dirty && rect == _rect ) return;

		Refresh();
		_rect = rect;
		_arranged = true;

		Arrange( (_alignment == 0 ? rect : AlignedRect( rect )).Shrink( UnitMargins ) );
	}

	bool _arranged;

	/// <summary>
	/// The part of a rectangle an aligned layout takes up: what it wants, or everything along an axis it expands or isn't
	/// aligned on.
	/// </summary>
	LayoutRect AlignedRect( LayoutRect rect )
	{
		var size = _hint;

		if ( _expandsX || (_alignment & LayoutItem.Horizontal) == 0 )
			size = size with { Width = Math.Min( rect.Width, _max.Width ) };

		if ( _expandsY || (_alignment & LayoutItem.Vertical) == 0 )
			size = size with { Height = Math.Min( rect.Height, _max.Height ) };
		else if ( _heightForWidth && HeightForWidth( size.Width ) is var height && height < size.Height )
			size = size with { Height = Math.Min( height, _max.Height ) };

		return LayoutItem.Place( size.AtMost( rect.Size ), rect, _alignment );
	}

	//
	// Invalidation
	//

	/// <summary>
	/// Something that affects this layout changed. It's laid out again before the next frame, however many times this is
	/// called.
	/// </summary>
	internal void Invalidate()
	{
		var layout = MarkDirtyUpwards();
		if ( layout._owner is not { } owner ) return;

		if ( layout._requested ) return;
		layout._requested = true;
		owner.RequestLayout();
	}

	/// <summary>
	/// Everything this is inside has to measure itself again, up to the window. Returns the outermost layout.
	/// </summary>
	internal Layout MarkDirtyUpwards()
	{
		var layout = this;
		layout._dirty = true;

		while ( layout.ParentLayout is { } parent )
		{
			layout = parent;
			layout._dirty = true;
		}

		layout._owner?.ForgetSize();
		return layout;
	}

	/// <summary>
	/// Mark this and everything nested in it for measuring again.
	/// </summary>
	void MarkDirty()
	{
		_dirty = true;

		// Measuring clears that, but everything still has to go where the new sizes put it
		_arranged = false;

		foreach ( var item in _items )
			item.Layout?.MarkDirty();
	}

	/// <summary>
	/// Lay out the owning widget now, if something changed since it last was.
	/// </summary>
	internal bool Activate()
	{
		if ( !_enabled || _owner is not { } owner || !_requested ) return false;

		MarkDirty();
		_requested = false;

		owner.ApplyLayoutLimits( this );
		FitOwner();

		// Whatever contains the owner may have to make room
		owner.UpdateGeometry();
		return true;
	}

	/// <summary>
	/// The owning widget was resized.
	/// </summary>
	internal void OnOwnerResized()
	{
		if ( !_enabled ) return;
		if ( !Activate() ) FitOwner();
	}

	void FitOwner()
	{
		if ( _owner is { } owner ) SetGeometry( owner.LayoutArea );
	}

	/// <summary>
	/// The widget a layout belongs to has its own margins around it.
	/// </summary>
	internal LayoutSize TotalHint
	{
		get
		{
			var hint = Hint;
			if ( HasHeightForWidth ) hint = hint with { Height = HeightForWidth( hint.Width ) };
			return hint + _owner.UnitMargins.Size;
		}
	}

	/// <inheritdoc cref="TotalHint"/>
	internal LayoutSize TotalMin => Min + _owner.UnitMargins.Size;

	/// <inheritdoc cref="TotalHint"/>
	internal LayoutSize TotalMax => (Max + _owner.UnitMargins.Size).AtMost( new( LayoutSize.Unlimited, LayoutSize.Unlimited ) );
}
