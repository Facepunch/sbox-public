using System.Runtime.InteropServices;

namespace Sandbox.ConvexHulls;

/// <summary>
/// Simplifies a hull by taking vertices away, the one that changes how it looks from the side the least first. What's left
/// is inside the original.
/// </summary>
sealed class HullVertexRemover
{
	const int Passes = 3;

	/// <summary>An inch of outline that's gone counts as much as half a degree of it that got flatter.</summary>
	const float DegreesPerInch = 0.5f;

	sealed class Corner
	{
		public Vector3 Position;
		public readonly List<Polygon> Faces = [];

		/// <summary>The triangles that would close the hole it leaves.</summary>
		public readonly List<(Corner A, Corner B, Corner C)> Cap = [];

		/// <summary>The corners it has edges to, clockwise.</summary>
		public readonly List<Corner> Ring = [];

		/// <summary>What the outline loses, as an angle in degrees and a distance, and the volume that goes.</summary>
		public float LostAngle, LostDistance, LostVolume;
		public int Place;
		public bool Kept;
	}

	sealed class Polygon
	{
		public readonly List<Corner> Corners = [];
	}

	readonly Pool<Corner> cornerPool = new();
	readonly Pool<Polygon> polygonPool = new();
	readonly List<Corner> corners = [];
	readonly List<(Corner From, Corner To)> spokes = [];
	readonly List<Vector3> positions = [];
	readonly QuickHull result = new();
	readonly Heap<Corner> queue = new( IsWorse, ( corner, place ) => corner.Place = place );
	HullOptions options;
	int faceCount, halfEdgeCount;

	/// <summary>Null if nothing's left of it. It's only good until this makes another.</summary>
	public QuickHull Simplify( QuickHull source, HullOptions options )
	{
		Load( source, options );
		for ( var i = 0; i < Passes && RemoveSome(); i++ ) { }

		positions.Clear();
		foreach ( var corner in corners ) positions.Add( corner.Position );
		return result.Build( CollectionsMarshal.AsSpan( positions ), options.Precision ) ? result : null;
	}

	void Load( QuickHull source, HullOptions options )
	{
		this.options = options;
		queue.Clear();
		corners.Clear();
		cornerPool.Reset();
		polygonPool.Reset();
		faceCount = halfEdgeCount = 0;

		foreach ( var vertex in source.Vertices )
		{
			var corner = cornerPool.Take();
			corner.Position = vertex.Position;
			corner.Faces.Clear();
			corner.Place = -1;
			corners.Add( corner );
		}
		foreach ( var face in source.Faces )
		{
			var polygon = CreatePolygon();
			foreach ( var edge in face.Edges ) polygon.Corners.Add( corners[edge.Origin.Index] );
			AddFace( polygon );
		}
	}

	Polygon CreatePolygon()
	{
		var polygon = polygonPool.Take();
		polygon.Corners.Clear();
		return polygon;
	}

	static bool IsWorse( Corner a, Corner b )
	{
		var difference = a.LostAngle - b.LostAngle + (a.LostDistance - b.LostDistance) * DegreesPerInch;

		// Volume decides between those that make about the same outline
		var volume = MathF.Cbrt( a.LostVolume - b.LostVolume ) * 0.0625f;
		return difference + volume > 0;
	}

	void AddFace( Polygon face )
	{
		foreach ( var corner in face.Corners ) corner.Faces.Add( face );
		faceCount++;
		halfEdgeCount += face.Corners.Count;
	}

	bool RemoveSome()
	{
		queue.Clear();
		foreach ( var corner in corners )
		{
			corner.Kept = false;
			Evaluate( corner );
		}

		var removed = false;
		while ( queue.Count > 0 && corners.Count > 4 && faceCount > 4 )
		{
			var corner = queue.TakeFirst();
			corner.Kept = true;
			if ( corners.Count <= corner.Ring.Count + 1 ) continue;

			var wanted = corner.LostAngle < options.FaceMergeAngle || corner.LostDistance < options.Precision
				|| corners.Count > options.VertexLimit || faceCount > options.FaceLimit || halfEdgeCount > options.HalfEdgeLimit;
			if ( wanted && CanCap( corner ) )
			{
				Remove( corner );
				removed = true;
			}
		}
		return removed;
	}

	/// <summary>False when two faces would have the same side of an edge.</summary>
	static bool CanCap( Corner corner )
	{
		foreach ( var (a, b, c) in corner.Cap )
		{
			if ( HasEdge( a, b, corner ) || HasEdge( b, c, corner ) || HasEdge( c, a, corner ) ) return false;
		}
		return true;

		static bool HasEdge( Corner from, Corner to, Corner except )
		{
			foreach ( var face in from.Faces )
			{
				var loop = face.Corners;
				if ( !loop.Contains( except ) && loop[(loop.IndexOf( from ) + 1) % loop.Count] == to ) return true;
			}
			return false;
		}
	}

	void Remove( Corner corner )
	{
		corners.Remove( corner );
		foreach ( var face in corner.Faces )
		{
			face.Corners.Remove( corner );
			halfEdgeCount--;
			if ( face.Corners.Count > 2 ) continue;
			foreach ( var other in face.Corners ) other.Faces.Remove( face );
			halfEdgeCount -= face.Corners.Count;
			faceCount--;
		}
		foreach ( var (a, b, c) in corner.Cap )
		{
			var face = CreatePolygon();
			face.Corners.Add( a );
			face.Corners.Add( b );
			face.Corners.Add( c );
			AddFace( face );
		}
		for ( var i = corner.Ring.Count - 1; i >= 0; i-- ) Evaluate( corner.Ring[i] );
	}

	void Evaluate( Corner corner )
	{
		var ring = corner.Ring;
		if ( corner.Kept || !FindRing( corner ) || ring.Count < 3 )
		{
			if ( corner.Place >= 0 ) queue.RemoveAt( corner.Place );
			return;
		}

		corner.Cap.Clear();
		CapHole( ring, 0, ring.Count, corner.Cap );

		var peak = corner.Position;
		var (nearest, distance) = (peak, float.MaxValue);
		corner.LostVolume = 0;
		foreach ( var (a, b, c) in corner.Cap )
		{
			corner.LostVolume += Geometry.Determinant( a.Position - peak, c.Position - peak, b.Position - peak );
			var point = ClosestOnTriangle( peak, a.Position, b.Position, c.Position );
			var length = Geometry.Length( point - peak );
			if ( length < distance ) (nearest, distance) = (point, length);
		}

		corner.LostDistance = distance;
		corner.LostAngle = distance > 0.0001f
			? MathF.Max( 0, SilhouetteAngle( ring, peak, (nearest - peak) / distance ) - SilhouetteAngle( ring, nearest, (nearest - peak) / distance ) ).RadianToDegree()
			: 0;

		if ( corner.Place < 0 ) queue.Add( corner );
		else queue.Update( corner.Place );
	}

	/// <summary>Finds the corners it has edges to. False if they don't go all the way around.</summary>
	bool FindRing( Corner corner )
	{
		var ring = corner.Ring;
		ring.Clear();
		spokes.Clear();
		foreach ( var face in corner.Faces )
		{
			var loop = face.Corners;
			var at = loop.IndexOf( corner );
			var (from, to) = (loop[(at + loop.Count - 1) % loop.Count], loop[(at + 1) % loop.Count]);
			if ( FindSpoke( from ) >= 0 ) return false;
			spokes.Add( (from, to) );
		}
		if ( spokes.Count == 0 ) return false;

		var first = spokes[0].From;
		var next = first;
		do
		{
			ring.Add( next );
			var at = FindSpoke( next );
			if ( at < 0 ) return false;
			next = spokes[at].To;
			spokes[at] = spokes[^1];
			spokes.RemoveAt( spokes.Count - 1 );
		} while ( next != first );
		return spokes.Count == 0;
	}

	int FindSpoke( Corner from )
	{
		for ( var i = 0; i < spokes.Count; i++ )
		{
			if ( spokes[i].From == from ) return i;
		}
		return -1;
	}

	/// <summary>
	/// Closes part of a ring with triangles. The one from its first to its last has the corner that leaves the others the
	/// farthest behind it, and splits what's left in two.
	/// </summary>
	static void CapHole( List<Corner> ring, int from, int count, List<(Corner, Corner, Corner)> cap )
	{
		if ( count < 3 ) return;
		var last = from + count - 1;
		var best = from + 1;
		var least = float.MaxValue;
		for ( var i = from + 1; i < last && count > 3; i++ )
		{
			var normal = Geometry.Normalized( Geometry.Cross( ring[from].Position - ring[i].Position, ring[last].Position - ring[i].Position ) );
			var outside = float.MinValue;
			for ( var other = from + 1; other < last; other++ )
			{
				if ( other != i ) outside = MathF.Max( outside, Geometry.Dot( normal, ring[other].Position - ring[i].Position ) );
			}
			if ( outside < least ) (least, best) = (outside, i);
		}

		cap.Add( (ring[last], ring[best], ring[from]) );
		CapHole( ring, from, best - from + 1, cap );
		CapHole( ring, best, last - best + 1, cap );
	}

	/// <summary>How far the outline turns at the peak of a cone, looked at along the side of it where that's the least.</summary>
	static float SilhouetteAngle( List<Corner> ring, Vector3 peak, Vector3 down )
	{
		const float tiny = 1024 * 1.1920929e-7f;
		var (sine, cosine) = (0f, -1f);
		for ( var i = 0; i < ring.Count; i++ )
		{
			var one = Geometry.Normalized( ring[(i + ring.Count - 1) % ring.Count].Position - peak );
			var bisector = Geometry.Normalized( one + Geometry.Normalized( ring[i].Position - peak ) );
			var sideY = Math.Clamp( Geometry.Dot( bisector, down ), -1, 1 );
			var sideX = MathF.Sqrt( 1 - sideY * sideY );
			var tangent = bisector - sideY * down;
			var length = Geometry.Length( tangent );
			if ( length < tiny ) continue;
			tangent /= length;

			foreach ( var corner in ring )
			{
				var spoke = corner.Position - peak;
				var (x, y) = (Geometry.Dot( spoke, tangent ), Geometry.Dot( spoke, down ));
				var size = MathF.Sqrt( x * x + y * y );
				var (s, c) = size > tiny ? ((sideX * y - sideY * x) / size, -(x * sideX + y * sideY) / size) : (0, 1);
				if ( c > cosine ) (sine, cosine) = (s, c);
			}
		}
		return MathF.Atan2( sine, cosine );
	}

	static Vector3 ClosestOnTriangle( Vector3 p, Vector3 a, Vector3 b, Vector3 c )
	{
		var normal = Geometry.Cross( b - a, c - a );
		var area = Geometry.Dot( normal, normal );
		if ( area > 0 )
		{
			// Inside when it's on the inner side of all three edges
			var u = Geometry.Dot( Geometry.Cross( c - b, p - b ), normal );
			var v = Geometry.Dot( Geometry.Cross( a - c, p - c ), normal );
			var w = Geometry.Dot( Geometry.Cross( b - a, p - a ), normal );
			if ( u >= 0 && v >= 0 && w >= 0 ) return p - normal * (Geometry.Dot( p - a, normal ) / area);
		}

		var best = ClosestOnSegment( p, a, b );
		foreach ( var other in (ReadOnlySpan<Vector3>)[ClosestOnSegment( p, b, c ), ClosestOnSegment( p, c, a )] )
		{
			if ( Geometry.Length( other - p ) < Geometry.Length( best - p ) ) best = other;
		}
		return best;
	}

	static Vector3 ClosestOnSegment( Vector3 p, Vector3 a, Vector3 b )
	{
		var along = b - a;
		var length = Geometry.Dot( along, along );
		return length > 0 ? a + along * Math.Clamp( Geometry.Dot( p - a, along ) / length, 0, 1 ) : a;
	}
}
