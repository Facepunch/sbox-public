using System;

namespace Editor;

/// <summary>
/// A size in whole UI units. Layout works in whole units, so edges land on them and neighbours never overlap.
/// </summary>
internal readonly record struct LayoutSize( int Width, int Height )
{
	/// <summary>
	/// The largest size a layout deals in. A widget or cell this big is one with no limit.
	/// </summary>
	public const int Unlimited = 0x7ffff;

	/// <summary>
	/// The largest maximum size a widget can be given.
	/// </summary>
	public const int WidgetUnlimited = 0xffffff;

	public LayoutSize AtLeast( LayoutSize o ) => new( Math.Max( Width, o.Width ), Math.Max( Height, o.Height ) );
	public LayoutSize AtMost( LayoutSize o ) => new( Math.Min( Width, o.Width ), Math.Min( Height, o.Height ) );

	public static LayoutSize operator +( LayoutSize a, LayoutSize b ) => new( a.Width + b.Width, a.Height + b.Height );

	public static implicit operator Vector2( LayoutSize s ) => new( s.Width, s.Height );
	public static explicit operator LayoutSize( Vector2 v ) => new( ToUnit( v.x ), ToUnit( v.y ) );

	/// <summary>
	/// Drop the fraction, as every position and size handed to a widget does.
	/// </summary>
	public static int ToUnit( float value )
	{
		if ( float.IsNaN( value ) ) return 0;
		return (int)Math.Clamp( value, -WidgetUnlimited, WidgetUnlimited );
	}
}

/// <summary>
/// A rectangle in whole UI units.
/// </summary>
internal readonly record struct LayoutRect( int X, int Y, int Width, int Height )
{
	public LayoutSize Size => new( Width, Height );

	public static implicit operator Rect( LayoutRect r ) => new( r.X, r.Y, r.Width, r.Height );

	public LayoutRect Shrink( in LayoutMargins m ) => new( X + m.Left, Y + m.Top, Width - m.Left - m.Right, Height - m.Top - m.Bottom );
}

/// <summary>
/// Margins in whole UI units.
/// </summary>
internal readonly record struct LayoutMargins( int Left, int Top, int Right, int Bottom )
{
	public LayoutSize Size => new( Left + Right, Top + Bottom );

	public static explicit operator LayoutMargins( Sandbox.UI.Margin m ) => new( (int)m.Left, (int)m.Top, (int)m.Right, (int)m.Bottom );
}
