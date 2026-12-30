using System;
using System.Text.Json.Serialization;

namespace Editor.MeshEditor;

[Title( "Path" ), Icon( "timeline" )]
public sealed record PathDeformer : MeshDeformer
{
	public Spline.Point[] Points { get; set; }

	/// <summary>Connect the last path point to the first.</summary>
	[Property] public bool Loop { get; set; }

	/// <summary>Fraction of path length where the mesh begins.</summary>
	[Property, Range( 0, 1 ), Step( 0.01f )]
	public float Start { get; set => field = value.Clamp( 0, 1 ); }

	/// <summary>Fraction of path length where the mesh ends.</summary>
	[Property, Range( 0, 1 ), Step( 0.01f )]
	public float End { get; set => field = value.Clamp( 0, 1 ); } = 1;

	/// <summary>Curve approximation error as a percentage of path length.</summary>
	[Property, Range( 0.001f, 1 ), Step( 0.001f ), Title( "Tolerance (%)" )]
	public float Tolerance { get; set => field = value.Clamp( 0.001f, 1 ); } = 0.1f;

	[JsonIgnore] public Transform[] Frames { get; private init; } = [];

	public override void Fit( Vector3 size )
	{
		if ( Points != null )
			Points = Points.Select( p => p with { Position = p.Position * (size / Size) } ).ToArray();

		base.Fit( size );
		if ( Points == null ) Reset();
	}

	public void Reset()
	{
		var end = Vector3.Forward * Size.x * 0.5f;
		Points = [new() { Position = -end }, new(), new() { Position = end }];
		Loop = false;
	}

	public override MeshDeformer Prepare()
	{
		if ( Points is not { Length: >= 2 } || !float.IsFinite( Start ) || !float.IsFinite( End ) || !float.IsFinite( Tolerance ) ) return null;
		if ( Start == End || (Loop && Points.Length < 3) ) return null;
		var spline = new Spline();
		foreach ( var point in Points )
		{
			if ( !point.Position.IsFinite || !point.Scale.IsFinite || !float.IsFinite( point.Roll ) ) return null;
			spline.AddPoint( point );
		}
		spline.IsLoop = Loop;
		var frames = Sample( spline, Tolerance );
		return frames.Length < 2 ? null : this with { Frames = frames };
	}

	public override Vector3 Map( Vector3 p )
	{
		var t = (p.x / Size.x + 0.5f).Clamp( 0, 1 );
		var index = (Start + (End - Start) * t) * (Frames.Length - 1);
		var i = Math.Min( (int)index, Frames.Length - 2 );
		var frame = Transform.Lerp( Frames[i], Frames[i + 1], index - i, false );
		// Traversing backwards reverses the tangent. Reverse the lateral axis as well to preserve winding.
		if ( Start > End ) p.y = -p.y;
		return frame.PointToWorld( p.WithX( 0 ) );
	}

	/// <summary>Build parallel-transport frames at equal distances, once per path edit.</summary>
	static Transform[] Sample( Spline spline, float tolerance )
	{
		var length = spline.Length;
		if ( !float.IsFinite( length ) || length <= 0.001f ) return [];

		// Refine until the midpoint error is within the requested percentage of path length.
		var error = length * tolerance.Clamp( 0.001f, 1f ) * 0.01f;
		var segments = Math.Min( spline.SegmentCount * 4, 1024 );
		while ( segments < 1024 && NeedsRefinement( spline, length / segments, segments, error ) )
			segments = Math.Min( segments * 2, 1024 );

		return spline.CalculateRotationMinimizingTangentFrames( segments + 1 );
	}

	static bool NeedsRefinement( Spline spline, float step, int count, float error )
	{
		var start = spline.SampleAtDistance( 0 ).Position;
		for ( int i = 1; i <= count; i++ )
		{
			var end = spline.SampleAtDistance( i * step ).Position;
			var middle = spline.SampleAtDistance( (i - 0.5f) * step ).Position;
			if ( middle.DistanceSquared( (start + end) * 0.5f ) > error * error )
				return true;

			start = end;
		}

		return false;
	}
}
