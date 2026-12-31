using System.Numerics;
using System.Runtime.InteropServices;

namespace Sandbox.ConvexHulls;

/// <summary>
/// The convex hull of a cloud of points, as faces with any number of edges: ones that are flat to within what rounding does
/// to the points become one face as it grows. It can be built again, and then uses the same memory.
/// </summary>
sealed class QuickHull
{
	public sealed class Vertex
	{
		public Vector3 Position;

		/// <summary>Its place in <see cref="Vertices"/>, once the hull's done.</summary>
		public int Index;

		internal bool Used;
	}

	public sealed class Edge
	{
		public Edge Next, Previous, Twin;
		public Vertex Origin;
		public Face Face;

		/// <summary>For whoever's going over the hull to number them with.</summary>
		public int Index;
	}

	/// <summary>The edges around a face.</summary>
	public struct EdgeLoop
	{
		readonly Edge first;
		Edge next;

		public EdgeLoop( Edge first ) => this.first = next = first;

		public Edge Current { get; private set; }

		public readonly EdgeLoop GetEnumerator() => this;

		public bool MoveNext()
		{
			if ( next is null ) return false;
			Current = next;
			next = next.Next == first ? null : next.Next;
			return true;
		}
	}

	public sealed class Face
	{
		public Edge First;
		public FacePlane Plane;
		public Vector3 Center;

		/// <summary>Its place in <see cref="Faces"/>, once the hull's done.</summary>
		public int Index;

		/// <summary>Twice as much once faces have merged into it, which makes it win against a new triangle.</summary>
		public float Area;

		internal State State;
		internal bool Flipped;

		/// <summary>Points outside the hull that this face sees best, and which of them is the farthest.</summary>
		internal readonly List<Vector3> Outside = [];
		internal int Farthest = Unknown;
		internal float FarthestDistance;

		public EdgeLoop Edges => new( First );
	}

	internal enum State { Visible, Concave, Deleted }

	const int Unknown = -1;
	const int None = -2;

	/// <summary>The topology fell apart, which needs a shape too thin for the precision there is.</summary>
	sealed class BrokenHullException : Exception;

	public const string NotThickEnough = "Degenerate Hull (not thick enough)";
	public const string Inconsistent = "Inconsistent hull geometry";

	readonly List<Vertex> vertices = [];
	readonly List<Face> faces = [];
	readonly List<Vector3> orphans = [];
	readonly List<Edge> horizon = [];
	readonly List<Face> cone = [];
	readonly Stack<(Edge At, Edge Stop)> visits = [];
	readonly List<Vector3> points = [];
	readonly List<Vector3> corners = [];
	readonly Pool<Vertex> vertexPool = new();
	readonly Pool<Edge> edgePool = new();
	readonly Pool<Face> facePool = new();
	float[] xs = [], ys = [], zs = [];

	Vector3 interior;
	float minRadius, minOutside;

	public List<Vertex> Vertices => vertices;
	public List<Face> Faces => faces;

	/// <summary>Why there's no hull, or null.</summary>
	public string Error { get; private set; }

	public bool IsValid => Error is null;

	public int HalfEdgeCount { get; private set; }

	/// <summary>A new hull of these points, which can be without one.</summary>
	public static QuickHull FromPoints( ReadOnlySpan<Vector3> points, float weld = 0 )
	{
		var hull = new QuickHull();
		hull.Build( points, weld );
		return hull;
	}

	/// <summary>Becomes the hull of these points. Without one it's false, and <see cref="Error"/> says why.</summary>
	/// <param name="source">Any points: those inside the hull are left out of it.</param>
	/// <param name="weld">Points closer than this fraction of the size of the whole become one.</param>
	public bool Build( ReadOnlySpan<Vector3> source, float weld = 0 )
	{
		Reset();
		try
		{
			Error = TryBuild( source, weld ) ? FindProblem() : NotThickEnough;
		}
		catch ( BrokenHullException )
		{
			Error = Inconsistent;
		}
		return IsValid;
	}

	/// <summary>Becomes what's inside all of these planes. Without anything it's false, and <see cref="Error"/> says why.</summary>
	/// <param name="planes">Any planes: those that don't touch what's inside the others are left out.</param>
	/// <param name="weld">Corners closer than this fraction of the size of the whole become one.</param>
	/// <param name="inside">A point inside of them, not on one.</param>
	/// <param name="dual">Another hull, which becomes the one with a vertex for each of this one's faces.</param>
	public bool BuildFromPlanes( ReadOnlySpan<FacePlane> planes, float weld, Vector3 inside, QuickHull dual )
	{
		// Each plane becomes a point, and each face of their hull is then a corner where planes meet
		corners.Clear();
		foreach ( var each in planes )
		{
			var plane = each.Moved( -inside );
			if ( !(plane.Offset > 0) ) return Fail( "Invalid Internal Point" );
			corners.Add( Geometry.Divide( plane.Normal, plane.Offset ) );
		}
		if ( !dual.Build( CollectionsMarshal.AsSpan( corners ) ) ) return Fail( dual.Error );

		corners.Clear();
		foreach ( var face in dual.faces )
		{
			if ( !(face.Plane.Offset > 0) ) return Fail( "Invalid Internal Point" );
			corners.Add( Geometry.Divide( face.Plane.Normal, face.Plane.Offset ) + inside );
		}
		return Build( CollectionsMarshal.AsSpan( corners ), weld );
	}

	bool Fail( string error )
	{
		Reset();
		Error = error;
		return false;
	}

	void Reset()
	{
		vertices.Clear();
		faces.Clear();
		orphans.Clear();
		horizon.Clear();
		cone.Clear();
		visits.Clear();
		vertexPool.Reset();
		edgePool.Reset();
		facePool.Reset();
		HalfEdgeCount = 0;
		Error = null;
	}

	/// <summary>Whether it has more than any of these.</summary>
	public bool Exceeds( int faceLimit, int halfEdgeLimit, int vertexLimit ) =>
		faces.Count > faceLimit || HalfEdgeCount > halfEdgeLimit || vertices.Count > vertexLimit;

	/// <summary>Where its vertices are, as a new array.</summary>
	public Vector3[] Positions
	{
		get
		{
			var positions = new Vector3[vertices.Count];
			for ( var i = 0; i < positions.Length; i++ ) positions[i] = vertices[i].Position;
			return positions;
		}
	}

	/// <summary>The mean of its vertices.</summary>
	public Vector3 Center
	{
		get
		{
			var sum = Vector3.Zero;
			foreach ( var vertex in vertices ) sum += vertex.Position;
			return vertices.Count > 0 ? Geometry.Divide( sum, vertices.Count ) : sum;
		}
	}

	bool TryBuild( ReadOnlySpan<Vector3> source, float weld )
	{
		if ( source.Length < 4 || !Geometry.IsUsable( source ) ) return false;

		var center = Geometry.Mean( source );
		points.Clear();
		points.EnsureCapacity( source.Length );
		foreach ( var point in source ) points.Add( point - center );

		var (min, max) = Geometry.Bounds( CollectionsMarshal.AsSpan( points ) );
		Weld( weld * (max - min) );
		if ( points.Count < 4 ) return false;

		var span = CollectionsMarshal.AsSpan( points );
		var tolerance = Tolerance( span );
		minRadius = 4 * tolerance;
		minOutside = 2 * minRadius;
		if ( !BuildTetrahedron( span, 100 * tolerance ) ) return false;

		while ( TakeFarthest() is var (face, apex) ) Add( face, apex );

		Finish( center );
		return true;
	}

	/// <summary>Every point near an earlier one goes, and the last takes its place.</summary>
	void Weld( Vector3 tolerance )
	{
		if ( tolerance.x <= 0 && tolerance.y <= 0 && tolerance.z <= 0 ) return;

		// Every pair is compared, so a render mesh needs them several at a time
		var count = points.Count;
		if ( xs.Length < count )
		{
			var size = Math.Max( count, xs.Length * 2 );
			(xs, ys, zs) = (new float[size], new float[size], new float[size]);
		}
		for ( var i = 0; i < count; i++ ) (xs[i], ys[i], zs[i]) = (points[i].x, points[i].y, points[i].z);

		var (toleranceX, toleranceY, toleranceZ) = (new Vector<float>( tolerance.x ), new Vector<float>( tolerance.y ), new Vector<float>( tolerance.z ));
		var width = Vector<float>.Count;
		for ( var i = 0; i < count; i++ )
		{
			var (x, y, z) = (xs[i], ys[i], zs[i]);
			var k = count - 1;
			while ( k > i )
			{
				if ( k - width >= i )
				{
					var from = k - width + 1;
					var near = Vector.LessThan( Vector.Abs( new Vector<float>( x ) - new Vector<float>( xs, from ) ), toleranceX )
						& Vector.LessThan( Vector.Abs( new Vector<float>( y ) - new Vector<float>( ys, from ) ), toleranceY )
						& Vector.LessThan( Vector.Abs( new Vector<float>( z ) - new Vector<float>( zs, from ) ), toleranceZ );
					if ( near == Vector<int>.Zero )
					{
						k -= width;
						continue;
					}
				}

				// Down to where that block ends, or to the start
				for ( var stop = Math.Max( k - width, i ); k > stop; k-- )
				{
					if ( MathF.Abs( x - xs[k] ) < tolerance.x && MathF.Abs( y - ys[k] ) < tolerance.y && MathF.Abs( z - zs[k] ) < tolerance.z )
					{
						count--;
						(xs[k], ys[k], zs[k]) = (xs[count], ys[count], zs[count]);
					}
				}
			}
		}

		points.RemoveRange( count, points.Count - count );
		for ( var i = 0; i < count; i++ ) points[i] = new Vector3( xs[i], ys[i], zs[i] );
	}

	/// <summary>How far rounding can put a point off a plane, for points this far from the origin.</summary>
	static float Tolerance( ReadOnlySpan<Vector3> points )
	{
		const float epsilon = 1.1920929e-7f;
		var (min, max) = Geometry.Bounds( points );
		var far = Vector3.Max( min.Abs(), max.Abs() );
		var coordinate = MathF.Max( far.x, MathF.Max( far.y, far.z ) );
		var distance = MathF.Min( 1.73205081f * coordinate, far.x + far.y + far.z );
		return (3 * distance * 1.01f + coordinate) * epsilon;
	}

	bool BuildTetrahedron( ReadOnlySpan<Vector3> points, float minDistance )
	{
		var (first, second) = FindFarthestApart( points, minDistance );
		if ( first < 0 ) return false;
		var third = FindFarthestFromLine( points, first, second, minDistance );
		if ( third < 0 ) return false;
		var fourth = FindFarthestFromPlane( points, first, second, third, minDistance );
		if ( fourth < 0 ) return false;

		interior = (points[first] + points[second] + points[third] + points[fourth]) / 4;

		var apex = points[fourth];
		if ( Geometry.Determinant( points[first] - apex, points[second] - apex, points[third] - apex ) < 0 ) (second, third) = (third, second);

		var (a, b) = (CreateVertex( points[first] ), CreateVertex( points[second] ));
		var (c, d) = (CreateVertex( points[third] ), CreateVertex( apex ));
		var (one, two) = (CreateFace( a, b, c ), CreateFace( d, b, a ));
		var (three, four) = (CreateFace( d, c, b ), CreateFace( d, a, c ));
		Append( vertices, [a, b, c, d] );
		Append( faces, [one, two, three, four] );
		Pair( one.First, two.First.Next );
		Pair( one.First.Next, three.First.Next );
		Pair( one.First.Previous, four.First.Next );
		Pair( two.First, three.First.Previous );
		Pair( three.First, four.First.Previous );
		Pair( four.First, two.First.Previous );

		for ( var i = 0; i < points.Length; i++ )
		{
			if ( i != first && i != second && i != third && i != fourth ) Assign( points[i], faces );
		}
		return true;
	}

	/// <summary>The two points at the ends of the longest axis.</summary>
	static (int, int) FindFarthestApart( ReadOnlySpan<Vector3> points, float minDistance )
	{
		var best = (-1, -1);
		for ( var axis = 0; axis < 3; axis++ )
		{
			var (low, high) = (0, 0);
			for ( var i = 1; i < points.Length; i++ )
			{
				if ( points[i][axis] < points[low][axis] ) low = i;
				else if ( points[i][axis] > points[high][axis] ) high = i;
			}

			var length = points[high][axis] - points[low][axis];
			if ( length > minDistance ) (minDistance, best) = (length, (low, high));
		}
		return best;
	}

	static int FindFarthestFromLine( ReadOnlySpan<Vector3> points, int first, int second, float minDistance )
	{
		var start = points[first];
		var along = points[second] - start;
		var best = -1;
		for ( var i = 0; i < points.Length; i++ )
		{
			if ( i == first || i == second ) continue;
			var fraction = Geometry.Dot( points[i] - start, along ) / Geometry.Dot( along, along );
			var distance = Geometry.Length( start + fraction * along - points[i] );
			if ( distance > minDistance ) (minDistance, best) = (distance, i);
		}
		return best;
	}

	static int FindFarthestFromPlane( ReadOnlySpan<Vector3> points, int first, int second, int third, float minDistance )
	{
		var plane = PlaneThrough( points[first], points[second], points[third], out _ );
		var best = -1;
		for ( var i = 0; i < points.Length; i++ )
		{
			if ( i == first || i == second || i == third ) continue;
			var distance = MathF.Abs( plane.Distance( points[i] ) );
			if ( distance > minDistance ) (minDistance, best) = (distance, i);
		}
		return best;
	}

	static FacePlane PlaneThrough( Vector3 a, Vector3 b, Vector3 c, out float length )
	{
		var normal = Geometry.Cross( b - a, c - a );
		length = Geometry.Length( normal );
		return new( Geometry.Divide( normal, length ), Geometry.Dot( normal, a ) * (1 / length) );
	}

	Vertex CreateVertex( Vector3 position )
	{
		var vertex = vertexPool.Take();
		vertex.Position = position;
		vertex.Used = false;
		return vertex;
	}

	Edge CreateEdge( Vertex origin, Face face )
	{
		var edge = edgePool.Take();
		edge.Origin = origin;
		edge.Face = face;
		edge.Twin = null;
		return edge;
	}

	Face CreateFace( Vertex a, Vertex b, Vertex c )
	{
		var face = facePool.Take();
		face.State = State.Visible;
		face.Outside.Clear();
		face.Farthest = Unknown;
		face.FarthestDistance = 0;

		var (one, two, three) = (CreateEdge( a, face ), CreateEdge( b, face ), CreateEdge( c, face ));
		Follow( one, two );
		Follow( two, three );
		Follow( three, one );

		face.First = one;
		face.Plane = PlaneThrough( a.Position, b.Position, c.Position, out var length );
		face.Area = length / 2;
		face.Center = Geometry.Divide( a.Position + b.Position + c.Position, 3 );
		face.Flipped = face.Plane.Distance( interior ) > 0;
		return face;
	}

	static void Follow( Edge edge, Edge next )
	{
		edge.Next = next;
		next.Previous = edge;
	}

	/// <summary>
	/// Adds items before the last one, so the first ever stays last. The order decides between equals, and this one gives
	/// symmetric shapes the hulls they've always had.
	/// </summary>
	static void Append<T>( List<T> list, ReadOnlySpan<T> items )
	{
		foreach ( var item in items ) list.Insert( Math.Max( 0, list.Count - 1 ), item );
	}

	static void Pair( Edge one, Edge other )
	{
		one.Twin = other;
		other.Twin = one;
	}

	/// <summary>Gives a point to the face it's farthest in front of, or drops it when it's inside.</summary>
	void Assign( Vector3 point, List<Face> among )
	{
		var farthest = minOutside;
		Face best = null;
		foreach ( var face in among )
		{
			if ( face.State != State.Visible ) continue;
			var distance = face.Plane.Distance( point );
			if ( distance > farthest ) (farthest, best) = (distance, face);
		}

		if ( best is null ) return;
		Append( best.Outside, [point] );
		best.Farthest = Unknown;
	}

	(Face, Vector3)? TakeFarthest()
	{
		Face best = null;
		var distance = minOutside;
		foreach ( var face in faces )
		{
			if ( face.Farthest == Unknown ) FindFarthest( face );
			if ( face.Farthest >= 0 && face.FarthestDistance > distance ) (distance, best) = (face.FarthestDistance, face);
		}
		if ( best is null ) return null;

		var point = best.Outside[best.Farthest];
		best.Outside.RemoveAt( best.Farthest );
		return (best, point);
	}

	void FindFarthest( Face face )
	{
		face.Farthest = None;
		face.FarthestDistance = minOutside;
		var points = CollectionsMarshal.AsSpan( face.Outside );
		for ( var i = 0; i < points.Length; i++ )
		{
			var distance = face.Plane.Distance( points[i] );
			if ( distance > face.FarthestDistance ) (face.FarthestDistance, face.Farthest) = (distance, i);
		}
	}

	/// <summary>Replaces the faces a point sees with a cone from what's left to it.</summary>
	void Add( Face seen, Vector3 position )
	{
		var apex = CreateVertex( position );
		Append( vertices, [apex] );
		FindHorizon( seen, position );
		BuildCone( apex );
		MergeCone();

		foreach ( var point in CollectionsMarshal.AsSpan( orphans ) ) Assign( point, cone );
		orphans.Clear();
		faces.RemoveAll( x => x.State == State.Deleted );
		foreach ( var face in cone )
		{
			if ( face.State != State.Deleted ) Append( faces, [face] );
		}
	}

	void FindHorizon( Face seen, Vector3 from )
	{
		horizon.Clear();
		Hide( seen );
		visits.Push( (seen.First, seen.First) );
		while ( visits.TryPop( out var visit ) )
		{
			var (edge, stop) = visit;
			var twin = edge.Twin;
			if ( edge.Next != stop ) visits.Push( (edge.Next, stop) );
			if ( twin.Face.State != State.Visible ) continue;

			if ( twin.Face.Plane.Distance( from ) > minRadius )
			{
				Hide( twin.Face );
				visits.Push( (twin.Next, twin) );
			}
			else
			{
				horizon.Add( edge );
			}
		}
		if ( horizon.Count < 3 ) throw new BrokenHullException();
	}

	void Hide( Face face )
	{
		face.State = State.Deleted;
		Append( orphans, CollectionsMarshal.AsSpan( face.Outside ) );
		face.Outside.Clear();
	}

	void BuildCone( Vertex apex )
	{
		cone.Clear();
		foreach ( var edge in horizon )
		{
			var face = CreateFace( apex, edge.Origin, edge.Twin.Origin );
			cone.Add( face );
			Pair( face.First.Next, edge.Twin );
		}

		var previous = cone[^1];
		foreach ( var face in cone )
		{
			Pair( previous.First.Previous, face.First );
			previous = face;
		}
	}

	void MergeCone()
	{
		foreach ( var face in cone )
		{
			if ( face.State != State.Visible || !face.Flipped ) continue;

			Edge best = null;
			var area = 0f;
			foreach ( var edge in face.Edges )
			{
				if ( edge.Twin.Face.Area > area ) (area, best) = (edge.Twin.Face.Area, edge);
			}
			Absorb( best ?? throw new BrokenHullException() );
			face.Flipped = false;
		}

		// The larger of two faces has the better plane, so it decides first
		foreach ( var face in cone )
		{
			while ( face.State == State.Visible && MergeConcave( face ) ) { }
		}
		foreach ( var face in cone )
		{
			if ( face.State != State.Concave ) continue;
			face.State = State.Visible;
			while ( MergeFlat( face ) ) { }
		}
	}

	bool IsConvex( Edge edge ) => edge.Face.Plane.Distance( edge.Twin.Face.Center ) < -minRadius;

	bool MergeConcave( Face face )
	{
		var concave = false;
		var edge = face.First;
		do
		{
			var (large, small) = face.Area > edge.Twin.Face.Area ? (edge, edge.Twin) : (edge.Twin, edge);
			if ( !IsConvex( large ) )
			{
				Absorb( edge );
				return true;
			}
			concave |= !IsConvex( small );
			edge = edge.Next;
		} while ( edge != face.First );

		if ( concave ) face.State = State.Concave;
		return false;
	}

	bool MergeFlat( Face face )
	{
		var edge = face.First;
		do
		{
			if ( !IsConvex( edge ) || !IsConvex( edge.Twin ) )
			{
				Absorb( edge );
				return true;
			}
			edge = edge.Next;
		} while ( edge != face.First );
		return false;
	}

	/// <summary>Merges the face across an edge into the edge's own.</summary>
	void Absorb( Edge edge )
	{
		var face = edge.Face;
		var other = edge.Twin.Face;
		if ( other == face ) throw new BrokenHullException();

		// The two may share more edges to both sides of this one
		var (previous, next) = (edge.Previous, edge.Next);
		var (otherPrevious, otherNext) = (edge.Twin.Previous, edge.Twin.Next);
		while ( previous.Twin.Face == other )
		{
			if ( previous == edge ) throw new BrokenHullException();
			previous = previous.Previous;
			otherNext = otherNext.Next;
		}
		while ( next.Twin.Face == other )
		{
			next = next.Next;
			otherPrevious = otherPrevious.Previous;
		}

		face.First = previous;
		other.State = State.Deleted;
		for ( var absorbed = otherNext; absorbed != otherPrevious.Next; absorbed = absorbed.Next ) absorbed.Face = face;

		var first = Join( previous, otherNext );
		var second = Join( otherPrevious, next );
		UpdatePlane( face );

		AbsorbOutside( face, other );
		if ( first is not null ) AbsorbOutside( face, first );
		if ( second is not null ) AbsorbOutside( face, second );
	}

	/// <summary>
	/// Makes one edge follow another. Two in a row to the same face become one, and if that face was a triangle it's all in
	/// this plane: then it goes too, and is returned.
	/// </summary>
	Face Join( Edge previous, Edge next )
	{
		if ( previous.Twin.Face != next.Twin.Face )
		{
			Follow( previous, next );
			return null;
		}

		if ( next.Face.First == next ) next.Face.First = previous;

		Face removed = null;
		var twin = next.Twin;
		if ( twin.Next.Next.Next == twin )
		{
			removed = twin.Face;
			removed.State = State.Deleted;
			twin = twin.Previous.Twin;
		}
		else
		{
			if ( twin.Face.First == previous.Twin ) twin.Face.First = twin;
			Follow( twin, previous.Twin.Next );
		}

		Follow( previous, next.Next );
		Pair( previous, twin );
		vertices.Remove( next.Origin );
		UpdatePlane( twin.Face );
		return removed;
	}

	void AbsorbOutside( Face face, Face from )
	{
		foreach ( var point in CollectionsMarshal.AsSpan( from.Outside ) )
		{
			Append( face.Plane.Distance( point ) > minOutside ? face.Outside : orphans, [point] );
		}
		from.Outside.Clear();
	}

	void UpdatePlane( Face face )
	{
		var center = Vector3.Zero;
		var (x, y, z) = (0f, 0f, 0f);
		var count = 0;
		var limit = 8 * (vertices.Count + 4);
		var edge = face.First;
		do
		{
			if ( ++count > limit ) throw new BrokenHullException();
			var (a, b) = (edge.Origin.Position, edge.Twin.Origin.Position);
			center += a;
			x += (a.y - b.y) * (a.z + b.z);
			y += (a.z - b.z) * (a.x + b.x);
			z += (a.x - b.x) * (a.y + b.y);
			edge = edge.Next;
		} while ( edge != face.First );

		var normal = new Vector3( x, y, z );
		var length = Geometry.Length( normal );
		face.Center = Geometry.Divide( center, count );
		normal = Geometry.Divide( normal, length );
		face.Plane = new( normal, Geometry.Dot( normal, face.Center ) );
		face.Area = length;
		face.Farthest = Unknown;
	}

	void Finish( Vector3 center )
	{
		foreach ( var face in faces )
		{
			foreach ( var edge in face.Edges )
			{
				edge.Origin.Used = true;
				HalfEdgeCount++;
			}
		}
		vertices.RemoveAll( x => !x.Used );
		for ( var i = 0; i < vertices.Count; i++ ) vertices[i].Index = i;
		for ( var i = 0; i < faces.Count; i++ ) faces[i].Index = i;
		Move( center );
	}

	public void Move( Vector3 by )
	{
		foreach ( var vertex in vertices ) vertex.Position += by;
		foreach ( var face in faces )
		{
			face.Plane = face.Plane.Moved( by );
			face.Center += by;
		}
		interior += by;
	}

	string FindProblem()
	{
		if ( vertices.Count - HalfEdgeCount / 2 + faces.Count != 2 ) return Inconsistent;
		foreach ( var face in faces )
		{
			if ( face.State != State.Visible || !face.Plane.IsFinite || face.Plane.Distance( interior ) > 0 ) return Inconsistent;
			if ( face.First.Next.Next == face.First ) return Inconsistent;
			foreach ( var edge in face.Edges )
			{
				var twin = edge.Twin;
				if ( edge.Face != face || twin.Face == face || twin.Face.State == State.Deleted || twin.Twin != edge ) return Inconsistent;
				if ( edge.Next.Previous != edge || edge.Next.Origin != twin.Origin || edge.Origin != twin.Next.Origin ) return Inconsistent;
				if ( edge.Origin.Position.Equals( twin.Origin.Position ) ) return Inconsistent;
			}
		}
		return null;
	}
}
