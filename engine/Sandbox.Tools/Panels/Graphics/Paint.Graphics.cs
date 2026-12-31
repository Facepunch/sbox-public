using System;
using System.Numerics;

namespace Editor;

public static partial class Paint
{
	/// <summary>
	/// Paint an item in a graphics view, with everything in it drawn through a transform to the widget's units. That way
	/// text and lines are as sharp at any zoom.
	/// </summary>
	internal static IDisposable BeginItem( in Matrix3x2 transform, Rect localRect, StateFlag flags )
	{
		var scope = BeginItem( localRect, flags );
		SetTransform( transform );
		return scope;
	}

	/// <summary>
	/// Draw through a transform to the widget's units from now on, instead of the one there was.
	/// </summary>
	internal static void SetTransform( in Matrix3x2 transform )
	{
		var painter = Canvas;
		painter.Transform = (Matrix)new Matrix4x4( transform ) * s.BaseTransform;
	}

	/// <summary>
	/// Keep drawing inside a rectangle too, until the scope around it ends.
	/// </summary>
	internal static void Clip( in Rect rect ) => Canvas.Clip( Snap( rect ) );

	/// <summary>
	/// How many pixels a unit is drawn as, in the direction it's biggest.
	/// </summary>
	internal static float PixelsPerUnit
	{
		get
		{
			if ( _context is null ) return 1;
			var scale = GetPixelScale();
			return MathF.Max( scale.x, scale.y );
		}
	}

	/// <summary>
	/// Draw a line through points, and fill what's inside it if there's a brush.
	/// </summary>
	/// <param name="points">Close enough together that curves look like it.</param>
	/// <param name="cache">Keeps what a solid line is made of for the next time.</param>
	internal static void DrawPath( ReadOnlySpan<Vector2> points, Painter.CachedLine cache )
	{
		var painter = Canvas;
		if ( points.Length < 2 ) return;

		if ( s.Brush.Kind != BrushKind.None && points.Length > 2 )
		{
			painter.Fill = s.Brush.ToFill( GetBounds( points ) );
			painter.Stroke = default;
			painter.Polygon( points );
		}

		if ( !HasPen ) return;

		if ( s.PenStyle != PenStyle.Solid || points.Length == 2 )
		{
			StrokePath( painter, points, closed: false );
			return;
		}

		var line = LineWidth();
		var transform = painter.Transform;
		var offset = LineOffset( line );
		if ( offset != Vector2.Zero ) painter.Translate( offset );

		// The ends reach half a line further, as they do on any other
		if ( _pathPoints.Length < points.Length ) _pathPoints = new Vector2[points.Length * 2];
		var path = _pathPoints.AsSpan( 0, points.Length );
		points.CopyTo( path );
		path[0] += (points[0] - points[1]).Normal * line * 0.5f;
		path[^1] += (points[^1] - points[^2]).Normal * line * 0.5f;

		cache.Draw( painter, path, s.Pen, line );
		painter.Transform = transform;
	}

	static Vector2[] _pathPoints = [];
}
