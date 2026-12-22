using Sandbox.UI;
using System;
using System.Buffers;
using System.Runtime.InteropServices;

namespace Editor;

public static partial class Paint
{
	/// <summary>
	/// Draw a rectangle with rounded corners.
	/// </summary>
	public static void DrawRect( in Rect rect, float borderRadius )
	{
		DrawBox( rect, new Vector2( MathF.Max( borderRadius, 0 ) ) );
	}

	/// <summary>
	/// Draw a rectangle.
	/// </summary>
	public static void DrawRect( in Rect rect )
	{
		DrawBox( rect, Vector2.Zero );
	}

	/// <summary>
	/// Draw an ellipse that fits a rectangle.
	/// </summary>
	public static void DrawCircle( in Rect rect )
	{
		DrawBox( rect, new Vector2( float.MaxValue ) );
	}

	/// <summary>
	/// Draw an ellipse around a point.
	/// </summary>
	public static void DrawCircle( Vector2 position, Vector2 scale )
	{
		DrawCircle( new Rect( position - scale * 0.5f, scale ) );
	}

	/// <summary>
	/// Draw a rectangle around a point.
	/// </summary>
	public static void DrawSquare( Vector2 position, Vector2 scale )
	{
		DrawRect( new Rect( position - scale * 0.5f, scale ) );
	}

	/// <summary>
	/// Draws an arc (line). Angles are clockwise, 0 is north.
	/// </summary>
	/// <param name="center">The center of the circle</param>
	/// <param name="radius">The radius of the circle</param>
	/// <param name="angle">The center of the arc, in degrees</param>
	/// <param name="angleSize">The size of the arc, in degrees</param>
	public static void DrawArc( Vector2 center, Vector2 radius, float angle, float angleSize )
	{
		var painter = Canvas;
		if ( !HasPen ) return;

		var start = angle - 90 - angleSize * 0.5f;
		if ( radius.x == radius.y )
		{
			var line = LineWidth();
			center += LineOffset( line );
			for ( int i = 0; i < StrokeCount; i++ )
			{
				painter.Stroke = GetStroke( line, i );
				painter.Arc( center, radius.x, start, angleSize );
			}
			return;
		}

		using var points = new CurvePoints( radius, angleSize, 0 );
		points.AddArc( 0, center, radius, start, angleSize );
		StrokePath( painter, points.Span, closed: MathF.Abs( angleSize ) >= 360 );
	}

	/// <summary>
	/// Draws a pie. Angles are clockwise, 0 is north.
	/// </summary>
	/// <param name="center">The center of the circle</param>
	/// <param name="radius">The radius of the circle</param>
	/// <param name="angle">The center of the pie, in degrees</param>
	/// <param name="angleSize">The size of the pie, in degrees</param>
	public static void DrawPie( Vector2 center, Vector2 radius, float angle, float angleSize )
	{
		if ( MathF.Abs( angleSize ) >= 360 )
		{
			DrawCircle( center, radius * 2 );
			return;
		}

		using var points = new CurvePoints( radius, angleSize, 1 );
		points.Span[0] = center;
		points.AddArc( 1, center, radius, angle - 90 - angleSize * 0.5f, angleSize );
		DrawPolygon( points.Span );
	}

	static ReadOnlySpan<Vector2> AsPointSpan( IEnumerable<Vector2> points )
	{
		return points switch
		{
			Vector2[] array => array,
			List<Vector2> list => CollectionsMarshal.AsSpan( list ),
			_ => points.ToArray()
		};
	}

	/// <inheritdoc cref="DrawPolygon(ReadOnlySpan{Vector2})"/>
	public static void DrawPolygon( IEnumerable<Vector2> points ) => DrawPolygon( AsPointSpan( points ) );

	/// <summary>
	/// Draw a closed polygon through the supplied points.
	/// </summary>
	public static void DrawPolygon( ReadOnlySpan<Vector2> points )
	{
		var painter = Canvas;
		if ( points.Length < 2 ) return;

		if ( s.Brush.Kind != BrushKind.None && points.Length > 2 )
		{
			painter.Fill = s.Brush.ToFill( GetBounds( points ) );
			painter.Stroke = default;
			painter.Polygon( points );
		}

		if ( HasPen ) StrokePath( painter, points, closed: points.Length > 2 );
	}

	/// <inheritdoc cref="DrawPolygon(ReadOnlySpan{Vector2})"/>
	public static void DrawPolygon( params Vector2[] points ) => DrawPolygon( AsPointSpan( points ) );

	/// <summary>
	/// Draw a triangle whose base is centered on p1, pointing at p2.
	/// </summary>
	public static void DrawArrow( Vector2 p1, Vector2 p2, float width )
	{
		var delta = (p1 - p2);
		var left = delta.Perpendicular.Normal;

		DrawPolygon( [p1 + left * width * 0.5f, p1 - left * width * 0.5f, p2] );
	}

	/// <inheritdoc cref="DrawLine(ReadOnlySpan{Vector2})"/>
	public static void DrawLine( IEnumerable<Vector2> points ) => DrawLine( AsPointSpan( points ) );

	/// <summary>
	/// Draw connected line segments through the supplied points.
	/// </summary>
	public static void DrawLine( ReadOnlySpan<Vector2> points )
	{
		var painter = Canvas;
		if ( points.Length < 2 || !HasPen ) return;

		StrokePath( painter, points, closed: false );
	}

	/// <summary>
	/// Draw a line between two points.
	/// </summary>
	public static void DrawLine( in Vector2 from, in Vector2 to )
	{
		DrawLine( [from, to] );
	}

	/// <inheritdoc cref="DrawPoints(ReadOnlySpan{Vector2})"/>
	public static void DrawPoints( IEnumerable<Vector2> points ) => DrawPoints( AsPointSpan( points ) );

	/// <summary>
	/// Draw each supplied point.
	/// </summary>
	public static void DrawPoints( ReadOnlySpan<Vector2> points )
	{
		var painter = Canvas;
		if ( !HasPen ) return;

		var line = LineWidth();
		foreach ( var point in points ) DrawDot( painter, point, point, line );
	}

	/// <summary>
	/// Draw a rectangle using the background of a style
	/// </summary>
	public static void Rect( in Styles styles, in Rect rect )
	{
		Antialiasing = true;

		if ( styles.HasBorder )
		{
			SetPen( styles.BorderTopColor ?? Color.White, styles.BorderTopWidth?.GetPixels( 1024 ) ?? 0 );
		}
		else
		{
			ClearPen();
		}

		if ( styles.BackgroundColor?.a > 0 )
		{
			var bgRect = rect.Shrink( PenSize * 0.5f );
			SetBrush( styles.BackgroundColor.Value );
			DrawRect( bgRect );
		}
	}

	/// <summary>
	/// Rectangles, rounded rectangles and ellipses, which are all one box to the painter. The outline is centered on the edge.
	/// </summary>
	static void DrawBox( Rect rect, Vector2 radius )
	{
		var painter = Canvas;
		var hasBrush = s.Brush.Kind != BrushKind.None;
		var hasPen = HasPen;
		if ( !hasBrush && !hasPen ) return;

		if ( rect.Width < 0 ) (rect.Left, rect.Right) = (rect.Right, rect.Left);
		if ( rect.Height < 0 ) (rect.Top, rect.Bottom) = (rect.Bottom, rect.Top);

		// Each axis is limited on its own, so a radius too big for one side still rounds the other fully
		radius = Vector2.Min( radius, rect.Size * 0.5f );
		var fillRect = s.Antialiasing ? rect : Snap( rect );

		if ( !hasPen )
		{
			painter.Fill = s.Brush.ToFill( fillRect );
			painter.Stroke = default;
			DrawBox( painter, fillRect, radius );
			return;
		}

		var line = LineWidth();
		var half = line * 0.5f;

		if ( s.PenStyle != PenStyle.Solid )
		{
			if ( hasBrush )
			{
				painter.Fill = s.Brush.ToFill( fillRect );
				painter.Stroke = default;
				DrawBox( painter, fillRect, radius );
			}

			painter.Fill = default;
			var path = rect;
			path.Position += LineOffset( line );
			for ( int i = 0; i < StrokeCount; i++ )
			{
				painter.Stroke = GetStroke( line, i );
				painter.Rect( path, new Painter.CornerRadii( radius ) );
			}
			return;
		}

		var outer = rect.Grow( half );
		if ( !s.Antialiasing ) outer = Snap( outer );
		var outerRadius = radius == Vector2.Zero ? Vector2.Zero : radius + half;

		// A see-through outline shows the fill under its inner half, so they're only one box when it's opaque
		var combined = hasBrush && s.Pen.a >= 1;
		if ( hasBrush && !combined )
		{
			painter.Fill = s.Brush.ToFill( fillRect );
			painter.Stroke = default;
			DrawBox( painter, fillRect, radius );
		}

		painter.Fill = combined ? s.Brush.ToFill( outer ) : default;
		painter.Stroke = new Stroke( s.Pen, line ) { Alignment = Stroke.StrokeAlignment.Inside, Join = Stroke.LineJoin.Miter };
		DrawBox( painter, outer, outerRadius );
	}

	/// <summary>
	/// A box with the painter's fill and stroke. Square ones have hard edges when they're on whole pixels.
	/// </summary>
	static void DrawBox( Painter painter, in Rect rect, Vector2 radius )
	{
		var corners = new Painter.CornerRadii( radius );
		_context.State.HardEdges = !s.Antialiasing && radius == Vector2.Zero && CanSnap;

		if ( s.RenderMode != RenderMode.Multiply )
		{
			painter.Rect( rect, corners );
			return;
		}

		// The painter multiplies everything it touches, whatever the alpha: keep it to the box, and see-through colors near white
		var clip = _context.State.ClipIndex;
		painter.Clip( rect, corners );
		painter.BlendMode = BlendMode.Multiply;
		if ( painter.Fill.TryGetSolidColor( out var color ) && color.a > 0 ) painter.Fill = Fade( color );
		if ( painter.Stroke.Fill.TryGetSolidColor( out color ) && color.a > 0 ) painter.Stroke = painter.Stroke with { Fill = Fade( color ) };
		painter.Rect( rect, corners );
		painter.BlendMode = BlendMode.Normal;
		_context.State.ClipIndex = clip;

		static Color Fade( Color color ) => Color.Lerp( Color.White, color, color.a ).WithAlpha( 1 );
	}

	/// <summary>
	/// Outline a path with the pen, its ends reaching half a line past the last points.
	/// </summary>
	static void StrokePath( Painter painter, ReadOnlySpan<Vector2> points, bool closed )
	{
		var line = LineWidth();

		if ( points.Length == 2 && s.PenStyle == PenStyle.Solid && (points[0].x == points[1].x || points[0].y == points[1].y) )
		{
			DrawDot( painter, points[0], points[1], line );
			return;
		}

		var offset = LineOffset( line );
		var transform = painter.Transform;
		if ( offset != Vector2.Zero ) painter.Translate( offset );

		var reach = points.Length == 2 ? (points[1] - points[0]).Normal * line * 0.5f : Vector2.Zero;

		painter.Fill = default;
		for ( int i = 0; i < StrokeCount; i++ )
		{
			painter.Stroke = GetStroke( line, i, startsEarly: points.Length > 2 );
			if ( closed ) painter.Polygon( points );
			else if ( points.Length == 2 && s.PenStyle != PenStyle.Solid ) painter.Line( [points[0] - reach, points[1] + reach] );
			else painter.Line( points );
		}

		painter.Transform = transform;
	}

	/// <summary>
	/// The solid box a square capped line along one axis covers. A point is one of no length.
	/// </summary>
	static void DrawDot( Painter painter, Vector2 from, Vector2 to, float line )
	{
		var min = Vector2.Min( from, to ) - line * 0.5f;
		var max = Vector2.Max( from, to ) + line * 0.5f;
		var rect = new Rect( min, max - min );
		if ( !s.Antialiasing ) rect = Snap( rect );

		painter.Fill = s.Pen;
		painter.Stroke = default;
		DrawBox( painter, rect, Vector2.Zero );
	}

	/// <summary>
	/// How many strokes make up the pen style. One pattern only holds one length of mark.
	/// </summary>
	static int StrokeCount => s.PenStyle == PenStyle.Solid ? 1 : DashPattern( s.PenStyle, out _ ).Length;

	/// <param name="line">Width of the line.</param>
	/// <param name="index">Which of the pen style's marks to draw.</param>
	/// <param name="startsEarly">Start the pattern half a line before the path does, where the square end of a solid one would be.</param>
	static Stroke GetStroke( float line, int index, bool startsEarly = true )
	{
		// Corners are cut rather than rounded, which only shows on thick lines. Round ones draw cheaper.
		var join = line * GetPixelScale().x > 2 ? Stroke.LineJoin.Bevel : Stroke.LineJoin.Round;
		if ( s.PenStyle == PenStyle.Solid ) return new Stroke( s.Pen, line, Stroke.LineCap.Square ) { Join = join };

		var (length, start) = DashPattern( s.PenStyle, out var period )[index];

		// Marks have square ends too, unless the line is as thin as it gets
		var cap = s.PenSize >= 2 ? 1 : 0;
		return new Stroke( s.Pen, line )
		{
			Style = BorderStyle.Dashed,
			Join = join,
			DashLength = (length + cap) * line,
			Gap = (period - length - cap) * line,
			Offset = (period - start + (startsEarly ? 0.5f : 0)) % period * line,
		};
	}

	/// <summary>
	/// Width of the pen in drawing units. Without antialiasing it's a whole number of pixels.
	/// </summary>
	static float LineWidth()
	{
		var scale = GetPixelScale().x;
		if ( !(scale > 0) ) return 1;

		var width = MathF.Max( (int)s.PenSize, 0 ) * scale;
		if ( width == 0 ) width = 1;
		if ( !s.Antialiasing ) width = MathF.Max( MathF.Round( width ), 1 );
		return width / scale;
	}

	/// <summary>
	/// Moves lines an odd number of pixels wide to the middle of the pixels they cover, when not antialiased.
	/// </summary>
	static Vector2 LineOffset( float line )
	{
		if ( s.Antialiasing ) return Vector2.Zero;
		var scale = GetPixelScale();
		if ( !(scale.x > 0 && scale.y > 0) ) return Vector2.Zero;
		return ((int)MathF.Round( line * scale.x ) & 1) == 0 ? Vector2.Zero : new Vector2( 0.5f ) / scale;
	}

	/// <summary>
	/// How many pixels a drawing unit covers along each axis.
	/// </summary>
	static Vector2 GetPixelScale()
	{
		ref var m = ref _context.State.Transform;
		return new Vector2( MathF.Sqrt( m.M11 * m.M11 + m.M12 * m.M12 ), MathF.Sqrt( m.M21 * m.M21 + m.M22 * m.M22 ) );
	}

	/// <summary>
	/// Whether rectangles line up with pixels: drawing isn't rotated or flipped.
	/// </summary>
	static bool CanSnap
	{
		get
		{
			ref var m = ref _context.State.Transform;
			return m.M12 == 0 && m.M21 == 0 && m.M11 > 0 && m.M22 > 0;
		}
	}

	/// <summary>
	/// Move a rectangle's edges to the nearest pixels, if drawing isn't rotated.
	/// </summary>
	static Rect Snap( in Rect rect )
	{
		if ( !CanSnap ) return rect;

		ref var m = ref _context.State.Transform;
		return new Rect
		{
			Left = Snap( rect.Left, m.M11, m.M41 ),
			Top = Snap( rect.Top, m.M22, m.M42 ),
			Right = Snap( rect.Right, m.M11, m.M41 ),
			Bottom = Snap( rect.Bottom, m.M22, m.M42 )
		};
	}

	// Halves round up. The small bias keeps ones that lost a bit in the transform from rounding down.
	static float Snap( float value, float scale, float offset ) => (MathF.Floor( value * scale + offset + 0.501f ) - offset) / scale;

	static Rect GetBounds( ReadOnlySpan<Vector2> points )
	{
		var min = points[0];
		var max = points[0];
		foreach ( var point in points )
		{
			min = Vector2.Min( min, point );
			max = Vector2.Max( max, point );
		}
		return new Rect( min, max - min );
	}

	/// <summary>
	/// Pooled points for a curve, close enough together to look round.
	/// </summary>
	readonly ref struct CurvePoints
	{
		readonly Vector2[] _points;
		readonly int _count;

		public CurvePoints( Vector2 radius, float sweep, int extra )
		{
			var pixels = MathF.Max( radius.x, radius.y ) * MathF.Max( GetPixelScale().x, GetPixelScale().y );
			var step = 2 * MathF.Acos( Math.Clamp( 1 - 0.25f / pixels, 0, 1 ) );
			var segments = step > 0 ? Math.Clamp( MathF.Ceiling( MathF.Abs( sweep ) * MathF.PI / 180 / step ), 2, 1024 ) : 1024;
			_count = (int)segments + 1 + extra;
			_points = ArrayPool<Vector2>.Shared.Rent( _count );
		}

		public Span<Vector2> Span => _points.AsSpan( 0, _count );

		/// <summary>
		/// Fill the points from an index with an arc, in clockwise degrees from right.
		/// </summary>
		public void AddArc( int index, Vector2 center, Vector2 radius, float start, float sweep )
		{
			var points = Span[index..];
			for ( int i = 0; i < points.Length; i++ )
			{
				var (sin, cos) = MathF.SinCos( (start + sweep * i / (points.Length - 1)) * MathF.PI / 180 );
				points[i] = center + new Vector2( cos, sin ) * radius;
			}
		}

		public void Dispose() => ArrayPool<Vector2>.Shared.Return( _points );
	}
}
