using Sandbox.Rendering;
using Sandbox.UI;
using System;

namespace Editor;

public static partial class Paint
{
	enum BrushKind
	{
		None,
		Solid,
		Linear,
		Radial,
		Image
	}

	/// <summary>
	/// What fills shapes. Kept as it was set, because a <see cref="Fill"/> maps onto the bounds of the shape it fills.
	/// </summary>
	struct Brush
	{
		public BrushKind Kind;
		public Color Color;
		public Color EndColor;
		public Vector2 Start;
		public Vector2 End;
		public float Radius;
		public float StartOffset;
		public float EndOffset;
		public Pixmap Image;

		/// <summary>
		/// The fill that shows this brush in a shape with these bounds.
		/// </summary>
		public readonly Fill ToFill( in Rect bounds )
		{
			switch ( Kind )
			{
				case BrushKind.Solid:
					return Color;

				case BrushKind.Linear:
					return Fill.LinearGradient( bounds, Start, End, new( StartOffset, Color ), new( EndOffset, EndColor ) );

				case BrushKind.Radial:
					return Fill.RadialGradient( bounds, Start, Radius, new( StartOffset, Color ), new( EndOffset, EndColor ) );

				case BrushKind.Image:
					// Tiled from the drawing origin, whatever is being filled
					var texture = Image.GetTexture();
					if ( texture is null ) return default;
					return Fill.Image( texture, Color.White, Image.Width, Image.Height, -bounds.Left, -bounds.Top, BackgroundRepeat.Repeat, Filter );

				default:
					return default;
			}
		}
	}

	static FilterMode Filter => s.BilinearFiltering ? FilterMode.Bilinear : FilterMode.Point;

	/// <summary>
	/// Don't fill shapes.
	/// </summary>
	public static void ClearBrush()
	{
		ThreadSafe.AssertIsMainThread();
		s.Brush = default;
	}

	/// <summary>
	/// Fill shapes with a colour.
	/// </summary>
	public static void SetBrush( in Color color )
	{
		ThreadSafe.AssertIsMainThread();
		s.Brush = color.a <= 0 ? default : new Brush { Kind = BrushKind.Solid, Color = color };
	}

	/// <summary>
	/// Fill shapes with a tiled image, loaded as <see cref="LoadImage(string)"/> does.
	/// </summary>
	public static void SetBrush( string image )
	{
		var pixmap = LoadImage( image );
		if ( pixmap is not null ) SetBrush( pixmap );
	}

	/// <summary>
	/// Fill shapes with an image, tiled from the drawing origin.
	/// </summary>
	public static void SetBrush( Pixmap pixmap )
	{
		ThreadSafe.AssertIsMainThread();
		ArgumentNullException.ThrowIfNull( pixmap );
		s.Brush = new Brush { Kind = BrushKind.Image, Image = pixmap };
	}

	/// <summary>
	/// Fill shapes with one colour and outline them with another.
	/// </summary>
	public static void SetBrushAndPen( Color brushColor, Color penColor, float penSize = 1.0f, PenStyle style = PenStyle.Solid )
	{
		SetBrush( brushColor );
		SetPen( penColor, penSize, style );
	}

	/// <summary>
	/// Fill shapes with a colour, without an outline.
	/// </summary>
	public static void SetBrushAndPen( Color brushColor )
	{
		SetBrush( brushColor );
		ClearPen();
	}

	/// <summary>
	/// Fill shapes with a gradient from one point to another, in drawing coordinates.
	/// </summary>
	public static void SetBrushLinear( Vector2 a_pos, Vector2 b_pos, Color a_color, Color b_color )
	{
		SetBrushGradient( new Brush { Kind = BrushKind.Linear, Start = a_pos, End = b_pos, EndOffset = 1, Color = a_color, EndColor = b_color }, (b_pos - a_pos).Length );
	}

	/// <summary>
	/// Fill shapes with a circular gradient, from its center to its radius, in drawing coordinates.
	/// </summary>
	public static void SetBrushRadial( Vector2 center, float radius, Color a_color, Color b_color )
	{
		SetBrushRadial( center, radius, 0, a_color, 1, b_color );
	}

	/// <summary>
	/// Fill shapes with a circular gradient between two fractions of its radius, in drawing coordinates.
	/// </summary>
	public static void SetBrushRadial( Vector2 center, float radius, float a, Color a_color, float b, Color b_color )
	{
		// Stops can come in either order, and ones outside the gradient are ignored
		if ( !(a >= 0 && a <= 1) ) (a, a_color) = (b, b_color);
		if ( !(b >= 0 && b <= 1) ) (b, b_color) = (a, a_color);
		if ( a > b ) (a, a_color, b, b_color) = (b, b_color, a, a_color);
		SetBrushGradient( new Brush { Kind = BrushKind.Radial, Start = center, Radius = radius, StartOffset = a, EndOffset = b, Color = a_color, EndColor = b_color }, radius );
	}

	static void SetBrushGradient( in Brush brush, float length )
	{
		ThreadSafe.AssertIsMainThread();

		// With no length, or no stops, there's only the color past the end
		bool valid = length > 0 && float.IsFinite( length * 2 ) && brush.StartOffset >= 0 && brush.StartOffset <= 1;
		s.Brush = valid ? brush : new Brush { Kind = BrushKind.Solid, Color = brush.EndColor };
	}
}
