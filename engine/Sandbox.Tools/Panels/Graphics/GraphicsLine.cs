using System;
using System.Runtime.InteropServices;

namespace Editor;

/// <summary>
/// A line of straight and curved parts. The mouse only hits it close to the line.
/// </summary>
public class GraphicsLine : GraphicsItem
{
	enum Kind : byte
	{
		Move,
		Line,
		Curve
	}

	readonly record struct Part( Kind Kind, Vector2 Point, Vector2 Control1 = default, Vector2 Control2 = default );

	readonly List<Part> _parts = new();

	// The parts as straight lines, close enough together for how big they're drawn, and where each run of them starts
	readonly List<Vector2> _points = new();
	readonly List<int> _starts = new();
	readonly List<Painter.CachedLine> _drawn = new();
	float _detail;

	/// <summary>
	/// An empty line.
	/// </summary>
	public GraphicsLine( GraphicsItem parent = null ) : base( parent )
	{

	}

	/// <summary>
	/// Start again with an empty line.
	/// </summary>
	public void Clear()
	{
		_parts.Clear();
		OnPathChanged();
	}

	/// <summary>
	/// Carry on from another point, with a gap before it.
	/// </summary>
	public void MoveTo( Vector2 point )
	{
		if ( _parts.Count > 0 && _parts[^1].Kind == Kind.Move ) _parts.RemoveAt( _parts.Count - 1 );
		_parts.Add( new Part( Kind.Move, point ) );
		OnPathChanged();
	}

	/// <summary>
	/// Add a straight line to a point.
	/// </summary>
	public void LineTo( Vector2 point )
	{
		Start();
		_parts.Add( new Part( Kind.Line, point ) );
		OnPathChanged();
	}

	/// <summary>
	/// Add a curve to a point, with two control points it's pulled towards on the way.
	/// </summary>
	public void CubicLineTo( Vector2 c1, Vector2 c2, Vector2 point )
	{
		Start();
		_parts.Add( new Part( Kind.Curve, point, c1, c2 ) );
		OnPathChanged();
	}

	/// <summary>
	/// A line starts at zero, unless it was moved first.
	/// </summary>
	void Start()
	{
		if ( _parts.Count == 0 ) _parts.Add( new Part( Kind.Move, default ) );
	}

	void OnPathChanged()
	{
		_detail = 0;
		_pathBounds = null;
		Scene?.OnItemsChanged();
	}

	/// <summary>
	/// How wide the line is to the mouse, however wide it's drawn.
	/// </summary>
	public float HitWidth
	{
		get;
		set
		{
			field = value;
			_pathBounds = null;
		}
	} = 10;

	Rect? _pathBounds;

	/// <summary>
	/// Around the line, unless it was given a size.
	/// </summary>
	public override Rect BoundingRect => Size == Vector2.Zero ? _pathBounds ??= GetPathBounds() : base.BoundingRect;

	Rect GetPathBounds()
	{
		if ( _parts.Count < 2 ) return default;

		// A curve stays between its points
		var bounds = new Rect( _parts[0].Point, 0 );
		foreach ( var part in _parts )
		{
			bounds.Add( part.Point );
			if ( part.Kind != Kind.Curve ) continue;
			bounds.Add( part.Control1 );
			bounds.Add( part.Control2 );
		}

		return bounds.Grow( HitWidth * 0.5f );
	}

	protected override void OnPaint()
	{
		Paint.SetPen( Color.Red, 5.0f );
		PaintLine();
	}

	/// <summary>
	/// Draw the line with the pen, and fill it with the brush if there is one.
	/// </summary>
	protected void PaintLine()
	{
		Flatten( Paint.PixelsPerUnit );

		var points = CollectionsMarshal.AsSpan( _points );
		for ( var i = 0; i < _starts.Count; i++ )
		{
			if ( _drawn.Count == i ) _drawn.Add( new() );
			Paint.DrawPath( Run( points, i ), _drawn[i] );
		}
	}

	ReadOnlySpan<Vector2> Run( ReadOnlySpan<Vector2> points, int index )
		=> points[_starts[index]..(index + 1 < _starts.Count ? _starts[index + 1] : points.Length)];

	/// <summary>
	/// Turn the curves into straight lines that look the same with this many pixels in a unit.
	/// </summary>
	void Flatten( float scale )
	{
		// In steps, so zooming doesn't do it again every frame
		var detail = MathF.Pow( 2, MathF.Ceiling( MathF.Log2( Math.Clamp( scale, 1 / 16f, 64 ) ) ) );
		if ( _detail == detail ) return;
		_detail = detail;

		_points.Clear();
		_starts.Clear();

		foreach ( var part in _parts )
		{
			if ( part.Kind == Kind.Move ) _starts.Add( _points.Count );
			if ( part.Kind == Kind.Curve ) AddCurve( _points[^1], part );
			_points.Add( part.Point );
		}
	}

	/// <summary>
	/// Add the points along a curve, between its ends.
	/// </summary>
	void AddCurve( Vector2 from, in Part part )
	{
		const float tolerance = 0.2f;

		var bend = MathF.Max( (from - part.Control1 * 2 + part.Control2).Length, (part.Control1 - part.Control2 * 2 + part.Point).Length );
		var count = Math.Clamp( MathF.Ceiling( MathF.Sqrt( bend * _detail * 0.75f / tolerance ) ), 1, 256 );

		for ( var i = 1; i < count; i++ )
		{
			var t = i / count;
			var u = 1 - t;
			_points.Add( from * (u * u * u) + part.Control1 * (3 * u * u * t) + part.Control2 * (3 * u * t * t) + part.Point * (t * t * t) );
		}
	}

	private protected override bool IsOnShape( Vector2 position )
	{
		if ( _detail == 0 ) Flatten( 1 );

		var distance = HitWidth * HitWidth * 0.25f;
		var points = CollectionsMarshal.AsSpan( _points );

		for ( var i = 0; i < _starts.Count; i++ )
		{
			var run = Run( points, i );
			for ( var j = 1; j < run.Length; j++ )
			{
				if ( SceneMath.DistanceSquared( position, run[j - 1], run[j] ) <= distance ) return true;
			}
		}

		return false;
	}

	internal override bool Touches( ReadOnlySpan<Vector2> area )
	{
		if ( !base.Touches( area ) ) return false;
		if ( _detail == 0 ) Flatten( 1 );

		var points = CollectionsMarshal.AsSpan( _points );

		for ( var i = 0; i < _starts.Count; i++ )
		{
			var run = Run( points, i );
			for ( var j = 1; j < run.Length; j++ )
			{
				if ( SceneMath.IsNear( area, run[j - 1], run[j], HitWidth * 0.5f ) ) return true;
			}
		}

		return false;
	}
}
