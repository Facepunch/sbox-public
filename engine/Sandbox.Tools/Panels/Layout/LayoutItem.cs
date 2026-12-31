using System;

namespace Editor;

/// <summary>
/// Something a <see cref="Layout"/> positions: a widget, another layout, or empty space.
/// </summary>
internal abstract class LayoutItem
{
	internal const TextFlag Horizontal = TextFlag.Left | TextFlag.Right | TextFlag.CenterHorizontally | TextFlag.Justify | TextFlag.Absolute;
	internal const TextFlag Vertical = TextFlag.Top | TextFlag.Bottom | TextFlag.CenterVertically;

	/// <summary>
	/// Its share of the spare space along the layout.
	/// </summary>
	public int Stretch;

	/// <summary>
	/// Where it sits in the space it's given. None on an axis fills that axis.
	/// </summary>
	public virtual TextFlag Alignment { get; set; }

	public abstract LayoutSize Hint { get; }
	public abstract LayoutSize Min { get; }
	public abstract LayoutSize Max { get; }
	public abstract bool ExpandsX { get; }
	public abstract bool ExpandsY { get; }

	/// <summary>
	/// Nothing to see: it gets no spacing around it.
	/// </summary>
	public abstract bool IsEmpty { get; }

	public virtual bool HasHeightForWidth => false;
	public virtual int HeightForWidth( int width ) => -1;

	public virtual Widget Widget => null;
	public virtual Layout Layout => null;

	public abstract void SetGeometry( LayoutRect rect );

	/// <summary>
	/// The height it wants at a width, whether or not that depends on the width.
	/// </summary>
	public int HintHeightAt( int width ) => HasHeightForWidth ? HeightForWidth( width ) : Hint.Height;

	/// <summary>
	/// The least height it can have at a width.
	/// </summary>
	public int MinHeightAt( int width ) => HasHeightForWidth ? HeightForWidth( width ) : Min.Height;

	/// <summary>
	/// Something aligned on an axis can be given any amount of space there: it won't fill it.
	/// </summary>
	public static LayoutSize UnlimitIfAligned( LayoutSize max, TextFlag alignment ) => new(
		(alignment & Horizontal) != 0 ? LayoutSize.Unlimited : max.Width,
		(alignment & Vertical) != 0 ? LayoutSize.Unlimited : max.Height );

	/// <summary>
	/// Place a size in a rectangle. With no alignment it's on the left, but in the middle vertically.
	/// </summary>
	public static LayoutRect Place( LayoutSize size, LayoutRect rect, TextFlag alignment )
	{
		var x = rect.X;
		var y = rect.Y;

		if ( (alignment & TextFlag.Right) != 0 ) x += rect.Width - size.Width;
		else if ( (alignment & Horizontal) != 0 && (alignment & TextFlag.Left) == 0 ) x += (rect.Width - size.Width) / 2;

		if ( (alignment & TextFlag.Bottom) != 0 ) y += rect.Height - size.Height;
		else if ( (alignment & TextFlag.Top) == 0 ) y += (rect.Height - size.Height) / 2;

		return new LayoutRect( x, y, size.Width, size.Height );
	}
}

/// <summary>
/// Empty space in a layout, of a fixed size or as much as it can get.
/// </summary>
internal sealed class SpacerItem( LayoutSize size, bool expandX, bool expandY, bool growX, bool growY ) : LayoutItem
{
	public override LayoutSize Hint => size;
	public override LayoutSize Min => new( expandX ? 0 : size.Width, expandY ? 0 : size.Height );
	public override LayoutSize Max => new( growX ? LayoutSize.Unlimited : size.Width, growY ? LayoutSize.Unlimited : size.Height );
	public override bool ExpandsX => expandX;
	public override bool ExpandsY => expandY;
	public override bool IsEmpty => true;
	public override void SetGeometry( LayoutRect rect ) { }
}

/// <summary>
/// A widget in a layout. Its limits come from its hints, its size modes and the sizes it was fixed or capped at.
/// </summary>
internal sealed class WidgetItem( Widget widget, Layout container ) : LayoutItem
{
	/// <summary>
	/// The layout it's directly in.
	/// </summary>
	public Layout Container => container;

	bool _cached;
	LayoutSize _hint;
	LayoutSize _min;
	LayoutSize _max;

	public override Widget Widget => widget;

	public override bool IsEmpty => widget.IsHiddenOrWindow;

	/// <summary>
	/// The widget's size may be different now; ask it again next time.
	/// </summary>
	public void Invalidate() => _cached = false;

	void Measure()
	{
		if ( _cached ) return;
		_cached = true;

		// SizeHint is the widget's own code: ask once, as it may well measure text
		var hint = widget.QuerySizeHint();
		var minHint = widget.QueryMinimumSizeHint();
		var wanted = hint.AtLeast( minHint );
		var min = widget.MinSizeLimit;
		var max = widget.MaxSizeLimit;
		var x = widget.HorizontalSizeMode;
		var y = widget.VerticalSizeMode;

		_min = LeastSize( widget, hint, minHint );
		_max = UnlimitIfAligned( new LayoutSize(
			MostSize( x, wanted.Width, min.Width, max.Width ),
			MostSize( y, wanted.Height, min.Height, max.Height ) ), Alignment );

		_hint = wanted.AtMost( max ).AtLeast( min );
		if ( IgnoresHint( x ) ) _hint = _hint with { Width = 0 };
		if ( IgnoresHint( y ) ) _hint = _hint with { Height = 0 };
	}

	/// <summary>
	/// The least a widget can be, whatever it's in.
	/// </summary>
	public static LayoutSize LeastSize( Widget widget ) => LeastSize( widget, widget.QuerySizeHint(), widget.QueryMinimumSizeHint() );

	/// <summary>
	/// The most a widget can be, whatever it's in.
	/// </summary>
	public static LayoutSize MostSize( Widget widget )
	{
		var hint = widget.QuerySizeHint().AtLeast( widget.QueryMinimumSizeHint() );
		return new(
			MostSize( widget.HorizontalSizeMode, hint.Width, widget.MinSizeLimit.Width, widget.MaxSizeLimit.Width ),
			MostSize( widget.VerticalSizeMode, hint.Height, widget.MinSizeLimit.Height, widget.MaxSizeLimit.Height ) );
	}

	static LayoutSize LeastSize( Widget widget, LayoutSize hint, LayoutSize minHint ) => new(
		LeastSize( widget.HorizontalSizeMode, hint.Width, minHint.Width, widget.MinSizeLimit.Width, widget.MaxSizeLimit.Width ),
		LeastSize( widget.VerticalSizeMode, hint.Height, minHint.Height, widget.MinSizeLimit.Height, widget.MaxSizeLimit.Height ) );

	static bool IgnoresHint( SizeMode mode ) => mode == (SizeMode.CanGrow | SizeMode.CanShrink | SizeMode.Ignore);

	static int LeastSize( SizeMode mode, int hint, int minHint, int min, int max )
	{
		var size = 0;

		if ( !IgnoresHint( mode ) )
			size = (mode & SizeMode.CanShrink) != 0 ? minHint : Math.Max( hint, minHint );

		size = Math.Min( size, max );
		if ( min > 0 ) size = min;
		return Math.Max( size, 0 );
	}

	static int MostSize( SizeMode mode, int hint, int min, int max )
	{
		if ( max == LayoutSize.WidgetUnlimited && (mode & SizeMode.CanGrow) == 0 )
			return Math.Max( hint, min );

		return max;
	}

	public override TextFlag Alignment
	{
		get => base.Alignment;
		set
		{
			base.Alignment = value;
			Invalidate();
		}
	}

	public override LayoutSize Hint { get { if ( IsEmpty ) return default; Measure(); return _hint; } }
	public override LayoutSize Min { get { if ( IsEmpty ) return default; Measure(); return _min; } }
	public override LayoutSize Max { get { if ( IsEmpty ) return default; Measure(); return _max; } }

	public override bool ExpandsX => !IsEmpty && (Alignment & Horizontal) == 0 && Expands( widget.HorizontalSizeMode, widget.Layout?.ExpandsX );
	public override bool ExpandsY => !IsEmpty && (Alignment & Vertical) == 0 && Expands( widget.VerticalSizeMode, widget.Layout?.ExpandsY );

	/// <summary>
	/// A widget wants more room if its size mode says so, or if it can grow and something in its layout wants more.
	/// </summary>
	static bool Expands( SizeMode mode, bool? layoutExpands ) =>
		(mode & SizeMode.Expand) != 0 || ((mode & SizeMode.CanGrow) != 0 && layoutExpands == true);

	public override bool HasHeightForWidth => !IsEmpty && widget.HasHeightForWidth;

	public override int HeightForWidth( int width )
	{
		if ( IsEmpty ) return -1;

		var height = widget.HeightForWidth( width );
		height = Math.Min( height, widget.MaxSizeLimit.Height );
		height = Math.Max( height, widget.MinSizeLimit.Height );
		return Math.Max( height, 0 );
	}

	public override void SetGeometry( LayoutRect rect )
	{
		if ( IsEmpty ) return;

		Measure();

		var size = rect.Size.AtMost( _max );

		if ( (Alignment & (Horizontal | Vertical)) != 0 )
		{
			// Aligned: as big as it wants to be, in the space it was given
			var wanted = _hint;
			if ( IgnoresHint( widget.HorizontalSizeMode ) ) wanted = wanted with { Width = widget.QuerySizeHint().AtLeast( widget.MinSizeLimit ).Width };
			if ( IgnoresHint( widget.VerticalSizeMode ) ) wanted = wanted with { Height = widget.QuerySizeHint().AtLeast( widget.MinSizeLimit ).Height };

			if ( (Alignment & Horizontal) != 0 )
				size = size with { Width = Math.Min( size.Width, wanted.Width ) };

			if ( (Alignment & Vertical) != 0 )
				size = size with { Height = Math.Min( size.Height, HasHeightForWidth ? HeightForWidth( size.Width ) : wanted.Height ) };
		}

		widget.SetGeometry( Place( size, rect, Alignment ) );
	}
}

/// <summary>
/// A layout inside another.
/// </summary>
internal sealed class NestedLayoutItem( Layout layout ) : LayoutItem
{
	public override Layout Layout => layout;
	public override TextFlag Alignment { get => layout.Alignment; set => layout.Alignment = value; }
	public override LayoutSize Hint => layout.Hint;
	public override LayoutSize Min => layout.Min;
	public override LayoutSize Max => layout.Max;
	public override bool ExpandsX => layout.ExpandsX;
	public override bool ExpandsY => layout.ExpandsY;
	public override bool IsEmpty => layout.IsEmpty;
	public override bool HasHeightForWidth => layout.HasHeightForWidth;
	public override int HeightForWidth( int width ) => layout.HeightForWidth( width );
	public override void SetGeometry( LayoutRect rect ) => layout.SetGeometry( rect );
}
