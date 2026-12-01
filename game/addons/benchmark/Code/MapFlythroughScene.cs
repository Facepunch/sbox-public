using System;

/// <summary>
/// Flies the main camera along a looping spline through whatever map is loaded in the scene
/// and measures rendering performance. Intended for benchmarking a real shipped map (e.g.
/// facepunch.construct) where cost is dominated by world geometry, lighting and streaming
/// rather than a synthetic grid of objects like <see cref="GridScene"/>.
/// </summary>
public class MapFlythroughScene : Component, IBenchmarkComponent
{
	[Property] public string TestName { get; set; } = "rendering.map.construct";

	[Property] public float Duration { get; set; } = 10f;

	/// <summary>
	/// GameObjects the camera passes through, in order. Treated as a closed loop (it flies
	/// from the last back to the first) and Catmull-Rom interpolated, so 4+ points give a
	/// smooth curve. Drag the waypoint objects around in the editor to frame the map; null
	/// or destroyed entries are skipped.
	/// </summary>
	[Property] public List<GameObject> Waypoints { get; set; } = new();

	/// <summary>
	/// Seconds for one full loop of the path. The fly-through keeps looping for the whole
	/// benchmark, so camera speed stays the same regardless of the Duration / +benchmark.duration.
	/// </summary>
	[Property] public float SecondsPerLoop { get; set; } = 10f;

	string IBenchmarkComponent.Name => TestName;
	float IBenchmarkComponent.Duration => Duration;

	protected override void OnEnabled()
	{
		// Allow previewing the fly-through in the editor / when run without a BenchmarkRunner.
		if ( !Scene.GetAllComponents<BenchmarkRunner>().Any() )
			((IBenchmarkComponent)this).Start();
	}

	readonly List<Vector3> _positions = new();

	protected override void OnUpdate()
	{
		var camera = Scene.Camera;
		if ( camera is null )
			return;

		var points = GetWaypointPositions();
		if ( points.Count == 0 )
			return;

		var loop = SecondsPerLoop > 0f ? SecondsPerLoop : 1f;
		var t = (Time.Now / loop) % 1f;

		var pos = SamplePath( points, t );
		// Sample slightly ahead so the camera faces its direction of travel.
		var ahead = SamplePath( points, (t + 0.01f) % 1f );

		camera.WorldPosition = pos;

		var dir = ahead - pos;
		if ( dir.LengthSquared > 0.0001f )
			camera.WorldRotation = Rotation.LookAt( dir.Normal, Vector3.Up );
	}

	/// <summary>
	/// World positions of the valid (non-null) waypoint objects, in order. Reused each frame.
	/// </summary>
	List<Vector3> GetWaypointPositions()
	{
		_positions.Clear();

		if ( Waypoints is null )
			return _positions;

		foreach ( var go in Waypoints )
		{
			if ( go.IsValid() )
				_positions.Add( go.WorldPosition );
		}

		return _positions;
	}

	/// <summary>
	/// Closed Catmull-Rom spline evaluated at t in [0,1) across all points.
	/// </summary>
	static Vector3 SamplePath( List<Vector3> points, float t )
	{
		var count = points.Count;

		if ( count == 0 ) return Vector3.Zero;
		if ( count == 1 ) return points[0];

		// Map t onto the segment between point i and i+1, wrapping at the ends.
		var scaled = t * count;
		var i = (int)scaled;
		var frac = scaled - i;

		var p0 = points[(i - 1 + count) % count];
		var p1 = points[i % count];
		var p2 = points[(i + 1) % count];
		var p3 = points[(i + 2) % count];

		return CatmullRom( p0, p1, p2, p3, frac );
	}

	static Vector3 CatmullRom( Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float t )
	{
		var t2 = t * t;
		var t3 = t2 * t;
		return 0.5f * (
			(2f * p1) +
			(-p0 + p2) * t +
			(2f * p0 - 5f * p1 + 4f * p2 - p3) * t2 +
			(-p0 + 3f * p1 - 3f * p2 + p3) * t3 );
	}

	void IBenchmarkComponent.Start() { }
	void IBenchmarkComponent.End() { }
	bool IBenchmarkComponent.Frame() => true;

	// Don't start measuring until the map has finished streaming in.
	bool IBenchmarkComponent.IsReady()
	{
		var map = Scene.GetAllComponents<MapInstance>().FirstOrDefault();
		return map is null || map.IsLoaded;
	}
}
