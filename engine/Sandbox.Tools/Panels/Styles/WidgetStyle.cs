using System;

namespace Editor;

/// <summary>
/// What stylesheets say about a widget, or a part of one. Anything they don't mention is null. Lengths are UI units.
/// </summary>
internal sealed class WidgetStyle
{
	/// <summary>
	/// Nothing was said about it.
	/// </summary>
	public static WidgetStyle Empty { get; } = new();

	public Color? BackgroundColor { get; set; }
	public Color? Color { get; set; }
	public Color? SelectionBackgroundColor { get; set; }
	public Color? SelectionColor { get; set; }

	/// <summary>Border widths: left, top, right, bottom.</summary>
	public BoxEdges<float> BorderWidth;
	public BoxEdges<Color> BorderColor;
	public BoxEdges<PenStyle> BorderStyle;

	/// <summary>Corner radii: top left, top right, bottom right, bottom left.</summary>
	public BoxEdges<float> BorderRadius;

	public BoxEdges<float> Padding;
	public BoxEdges<float> Margin;

	/// <summary>
	/// Whether padding or a margin was mentioned at all: a widget has its own otherwise.
	/// </summary>
	public bool HasPadding { get; set; }
	public bool HasMargin { get; set; }

	public string FontFamily { get; set; }
	public float? FontSize { get; set; }
	public int? FontWeight { get; set; }
	public bool? Underline { get; set; }
	public bool? LineThrough { get; set; }
	public TextFlag? TextAlign { get; set; }

	public float? Width { get; set; }
	public float? Height { get; set; }
	public float? MinWidth { get; set; }
	public float? MinHeight { get; set; }
	public float? MaxWidth { get; set; }
	public float? MaxHeight { get; set; }

	/// <summary>
	/// The space around the contents: margin, border and padding, on both sides together.
	/// </summary>
	public Vector2 BoxSize => new(
		Margin.Left + Margin.Right + BorderWidth.Left + BorderWidth.Right + Padding.Left + Padding.Right,
		Margin.Top + Margin.Bottom + BorderWidth.Top + BorderWidth.Bottom + Padding.Top + Padding.Bottom );

	/// <summary>
	/// The part of a rectangle this leaves for the contents, in the rectangle's units.
	/// </summary>
	public Rect ContentRect( Rect rect ) => rect.Shrink(
		Margin.Left + BorderWidth.Left + Padding.Left,
		Margin.Top + BorderWidth.Top + Padding.Top,
		Margin.Right + BorderWidth.Right + Padding.Right,
		Margin.Bottom + BorderWidth.Bottom + Padding.Bottom );

	/// <summary>
	/// Draw the background and border in a rectangle of pixels.
	/// </summary>
	public void DrawBox( Painter painter, Rect rect, float scale )
	{
		var hasBorder = BorderWidth.Left > 0 || BorderWidth.Top > 0 || BorderWidth.Right > 0 || BorderWidth.Bottom > 0;
		var hasBackground = BackgroundColor is { a: > 0 };
		if ( !hasBorder && !hasBackground ) return;

		rect = rect.Shrink( Margin.Left * scale, Margin.Top * scale, Margin.Right * scale, Margin.Bottom * scale );
		if ( rect.Width <= 0 || rect.Height <= 0 ) return;

		var radii = new Painter.CornerRadii(
			new Vector2( BorderRadius.Left * scale ), new Vector2( BorderRadius.Top * scale ),
			new Vector2( BorderRadius.Right * scale ), new Vector2( BorderRadius.Bottom * scale ) );

		using var _ = painter.Scope();
		painter.Fill = hasBackground ? BackgroundColor.Value : global::Color.Transparent;

		if ( !hasBorder )
		{
			painter.Rect( rect, radii );
			return;
		}

		if ( HasBrokenBorder )
		{
			if ( hasBackground ) painter.Rect( rect, radii );
			DrawBrokenBorder( painter, rect, scale );
			return;
		}

		// A border down only one side would show at the corners across from it too
		if ( BorderWidth is { Left: > 0, Top: <= 0, Right: <= 0, Bottom: <= 0 } && BorderRadius is { Left: <= 0, Bottom: <= 0 } )
		{
			if ( hasBackground ) painter.Rect( rect, radii );
			painter.Fill = BorderColor.Left;
			painter.Rect( rect with { Width = BorderWidth.Left * scale } );
			return;
		}

		painter.Rect( rect, new Vector4( BorderWidth.Left, BorderWidth.Top, BorderWidth.Right, BorderWidth.Bottom ) * scale,
			BorderColor.Left, BorderColor.Top, BorderColor.Right, BorderColor.Bottom, radii );
	}

	bool HasBrokenBorder => BorderStyle.Left != PenStyle.Solid || BorderStyle.Top != PenStyle.Solid
		|| BorderStyle.Right != PenStyle.Solid || BorderStyle.Bottom != PenStyle.Solid;

	/// <summary>
	/// A border with dots or dashes in it, a side at a time, up to where the corners start.
	/// </summary>
	void DrawBrokenBorder( Painter painter, Rect rect, float scale )
	{
		painter.Fill = default;

		// One the same all round goes round the corners
		if ( BorderWidth.Same && BorderColor.Same && BorderStyle.Same && BorderRadius.Same )
		{
			painter.Stroke = BorderStroke( BorderWidth.Left * scale, BorderColor.Left, BorderStyle.Left );
			painter.Rect( rect.Shrink( BorderWidth.Left * scale * 0.5f ), new Painter.CornerRadii( MathF.Max( (BorderRadius.Left - BorderWidth.Left * 0.5f) * scale, 0 ) ) );
			return;
		}

		Side( painter, BorderWidth.Left, BorderColor.Left, BorderStyle.Left, rect.TopLeft, rect.BottomLeft, new Vector2( 1, 0 ), BorderRadius.Left, BorderRadius.Bottom );
		Side( painter, BorderWidth.Top, BorderColor.Top, BorderStyle.Top, rect.TopLeft, rect.TopRight, new Vector2( 0, 1 ), BorderRadius.Left, BorderRadius.Top );
		Side( painter, BorderWidth.Right, BorderColor.Right, BorderStyle.Right, rect.TopRight, rect.BottomRight, new Vector2( -1, 0 ), BorderRadius.Top, BorderRadius.Right );
		Side( painter, BorderWidth.Bottom, BorderColor.Bottom, BorderStyle.Bottom, rect.BottomLeft, rect.BottomRight, new Vector2( 0, -1 ), BorderRadius.Bottom, BorderRadius.Right );

		void Side( Painter painter, float width, Color color, PenStyle style, Vector2 from, Vector2 to, Vector2 inward, float startRadius, float endRadius )
		{
			if ( width <= 0 || color.a <= 0 ) return;

			var along = (to - from).Normal;
			var inset = inward * width * scale * 0.5f;
			painter.Stroke = BorderStroke( width * scale, color, style );
			painter.Line( [from + along * startRadius * scale + inset, to - along * endRadius * scale + inset] );
		}
	}

	static Stroke BorderStroke( float width, Color color, PenStyle style )
	{
		if ( style == PenStyle.Solid ) return new Stroke( color, width );

		var mark = width * (style == PenStyle.Dot ? 1 : 3);
		return new Stroke( color, width ) { Style = global::Sandbox.BorderStyle.Dashed, DashLength = mark, Gap = mark };
	}
}

/// <summary>
/// A value for each side of a box, or each corner going round from the top left.
/// </summary>
internal struct BoxEdges<T>
{
	public T Left;
	public T Top;
	public T Right;
	public T Bottom;

	public BoxEdges( T all )
	{
		Left = Top = Right = Bottom = all;
	}

	/// <summary>
	/// Set one of them, or all with -1.
	/// </summary>
	public void Set( int index, T value )
	{
		if ( index is 0 or -1 ) Left = value;
		if ( index is 1 or -1 ) Top = value;
		if ( index is 2 or -1 ) Right = value;
		if ( index is 3 or -1 ) Bottom = value;
	}

	/// <summary>
	/// They're all the same.
	/// </summary>
	public readonly bool Same
	{
		get
		{
			var comparer = EqualityComparer<T>.Default;
			return comparer.Equals( Left, Top ) && comparer.Equals( Left, Right ) && comparer.Equals( Left, Bottom );
		}
	}
}

/// <summary>
/// What a widget, or a part of one, is doing, for selectors such as :hover.
/// </summary>
[Flags]
internal enum StyleState
{
	None = 0,
	Hover = 1 << 0,
	Pressed = 1 << 1,
	Enabled = 1 << 2,
	Disabled = 1 << 3,
	Focus = 1 << 4,
	Horizontal = 1 << 5,
	Vertical = 1 << 6,
	Selected = 1 << 7,
	Checked = 1 << 8,
	Unchecked = 1 << 9,
	Active = 1 << 10,
	Open = 1 << 11,
	Closed = 1 << 12,
	ReadOnly = 1 << 13,
}
