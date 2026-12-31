using System;

namespace Editor;

public static partial class Paint
{
	/// <summary>
	/// Colour of lines, outlines and text. Transparent draws none of them.
	/// </summary>
	public static Color Pen
	{
		get => s.Pen;
		set => s.Pen = value;
	}

	/// <summary>
	/// Width of lines, in whole units: fractions are dropped. Zero is always one pixel, however drawing is scaled.
	/// </summary>
	public static float PenSize
	{
		get => s.PenSize;
		set => s.PenSize = value;
	}

	/// <summary>
	/// Solid, dashed or dotted lines.
	/// </summary>
	public static PenStyle PenStyle
	{
		get => s.PenStyle;
		set => s.PenStyle = value;
	}

	/// <summary>
	/// Draw no lines, outlines or text.
	/// </summary>
	public static void ClearPen()
	{
		Pen = Color.Transparent;
	}

	/// <summary>
	/// Set the colour of lines, outlines and text, and how lines are drawn. A transparent colour leaves the size and style alone.
	/// </summary>
	public static void SetPen( in Color color, in float size = 0.0f, in PenStyle style = PenStyle.Solid )
	{
		ThreadSafe.AssertIsMainThread();

		if ( color.a <= 0 )
		{
			ClearPen();
			return;
		}

		Pen = color;
		PenSize = size;
		PenStyle = style;
	}

	static bool HasPenColor => s.Pen.a > 0.001f;
	static bool HasPen => HasPenColor && s.PenStyle != PenStyle.None;

	/// <summary>
	/// Lengths of the marks in a pen style, in pen widths: how long each is, and where in the period it starts.
	/// </summary>
	static ReadOnlySpan<(float Length, float Start)> DashPattern( PenStyle style, out float period )
	{
		switch ( style )
		{
			case PenStyle.Dash:
				period = 6;
				return dash;
			case PenStyle.Dot:
				period = 3;
				return dot;
			case PenStyle.DashDot:
				period = 9;
				return dashDot;
			default:
				period = 12;
				return dashDotDot;
		}
	}

	static readonly (float, float)[] dash = [(4, 0)];
	static readonly (float, float)[] dot = [(1, 0)];
	static readonly (float, float)[] dashDot = [(4, 0), (1, 6)];
	static readonly (float, float)[] dashDotDot = [(4, 0), (1, 6), (1, 9)];
}
