using HalfEdgeMesh;

namespace Sandbox;

partial class PolygonMesh
{
	public enum BooleanOperation
	{
		Union,
		Subtract,
		Intersect
	}

	/// <summary>
	/// Perform a boolean operation between this mesh (A) and another mesh (B).
	/// The result replaces this mesh. The other mesh is not modified.
	/// </summary>
	public bool PerformBoolean( PolygonMesh other, Transform relativeTransform, BooleanOperation operation )
	{
		var boundsA = CalculateBounds();
		var boundsB = BBox.FromPoints( other.GetVertexPositions().Select( v => relativeTransform.PointToWorld( v ) ) );

		if ( !boundsA.Overlaps( boundsB ) )
		{
			// A union also needs to remove internal faces where two solids just touch.
			var overlap = Vector3.Min( boundsA.Maxs, boundsB.Maxs ) - Vector3.Max( boundsA.Mins, boundsB.Mins );
			const float tolerance = BooleanSurfaceTolerance;
			var sharesFace = (MathF.Abs( overlap.x ) <= tolerance && overlap.y > tolerance && overlap.z > tolerance)
				|| (MathF.Abs( overlap.y ) <= tolerance && overlap.x > tolerance && overlap.z > tolerance)
				|| (MathF.Abs( overlap.z ) <= tolerance && overlap.x > tolerance && overlap.y > tolerance);

			if ( operation != BooleanOperation.Union || !sharesFace )
				return HandleNonOverlapping( other, relativeTransform, operation );
		}

		var planesA = CollectUniquePlanes( this, Transform.Zero );
		var planesB = CollectUniquePlanes( other, relativeTransform );
		var bvhA = BuildTriangleBvh( this, Transform.Zero );
		var bvhB = BuildTriangleBvh( other, relativeTransform );

		var resultA = ProcessOperand( this, Transform.Zero, planesB, bvhB, boundsB, operation, isOperandB: false );
		var resultB = ProcessOperand( other, relativeTransform, planesA, bvhA, boundsA, operation, isOperandB: true );

		if ( operation == BooleanOperation.Subtract )
		{
			resultB.FlipAllFaces();
			resultB.ComputeFaceTextureCoordinatesFromParameters();
		}

		RemoveFaces( FaceHandles.ToList() );
		MergeMesh( resultA, Transform.Zero, out _, out _, out _ );
		MergeMesh( resultB, Transform.Zero, out _, out _, out _ );

		var allVertices = VertexHandles.ToList();
		if ( allVertices.Count >= 2 )
			MergeVerticesWithinDistance( allVertices, 0.001f, true, true, out _ );

		IsDirty = true;
		return true;
	}

	private PolygonMesh ProcessOperand( PolygonMesh source, Transform sourceTransform, List<Plane> otherPlanes, TriangleBvh otherBvh, BBox otherBounds, BooleanOperation operation, bool isOperandB )
	{
		var result = new PolygonMesh();
		result.MergeMesh( source, sourceTransform, out _, out _, out _ );
		result.SetTransform( Transform );

		var expandedBounds = new BBox( otherBounds.Mins - 1.0f, otherBounds.Maxs + 1.0f );
		var facesToClip = new List<FaceHandle>();

		foreach ( var plane in otherPlanes )
		{
			facesToClip.Clear();
			foreach ( var face in result.FaceHandles )
			{
				if ( face.IsValid && result.DoesFaceStraddlePlaneAndOverlapBounds( face, plane, expandedBounds ) )
					facesToClip.Add( face );
			}

			if ( facesToClip.Count > 0 )
				result.ClipFacesByPlaneAndCap( facesToClip, plane, false, false );
		}

		var facesToRemove = result.FaceHandles
			.Where( f => f.IsValid && ShouldRemoveFace( result, f, otherBvh, otherBounds, operation, isOperandB ) )
			.ToList();

		result.RemoveFaces( facesToRemove );
		DissolveCoplanarEdges( result );
		result.ComputeFaceTextureCoordinatesFromParameters();

		return result;
	}

	private static bool ShouldRemoveFace( PolygonMesh mesh, FaceHandle face, TriangleBvh otherBvh, BBox otherBounds, BooleanOperation operation, bool isOperandB )
	{
		var location = ClassifyFace( mesh, face, otherBvh, otherBounds );

		// Retain a shared exterior surface only once. Opposing faces touch without
		// overlapping, so only subtraction keeps the original surface.
		if ( location == FaceLocation.Coplanar )
			return isOperandB || operation == BooleanOperation.Subtract;

		if ( location == FaceLocation.Opposing )
			return isOperandB || operation != BooleanOperation.Subtract;

		var inside = location == FaceLocation.Inside;
		return operation switch
		{
			BooleanOperation.Union => inside,
			BooleanOperation.Subtract => isOperandB ? !inside : inside,
			BooleanOperation.Intersect => !inside,
			_ => false
		};
	}

	private enum FaceLocation
	{
		Outside,
		Inside,
		Coplanar,
		Opposing
	}

	private static readonly Vector3[] ClassificationDirections =
	[
		new Vector3( 1.0f, 0.3f, 0.1f ).Normal,
		new Vector3( -0.5f, 1.0f, 0.2f ).Normal,
		new Vector3( 0.2f, -0.7f, 1.0f ).Normal
	];

	private static FaceLocation ClassifyFace( PolygonMesh mesh, FaceHandle face, TriangleBvh bvh, BBox meshBounds )
	{
		if ( bvh.IsEmpty )
			return FaceLocation.Outside;

		var point = GetFaceSamplePoint( mesh, face );
		if ( !meshBounds.Contains( point ) )
			return FaceLocation.Outside;

		Vector3 faceNormal = default;
		bool hasFaceNormal = false;
		int insideVotes = 0;

		foreach ( var dir in ClassificationDirections )
		{
			var surface = bvh.CastRay( point, dir, mesh, face, ref faceNormal, ref hasFaceNormal, out int count );
			if ( surface.HasValue )
				return surface.Value;

			if ( (count % 2) == 1 )
				insideVotes++;
		}

		return insideVotes >= 2 ? FaceLocation.Inside : FaceLocation.Outside;
	}

	private const float BooleanSurfaceTolerance = 0.0001f;

	/// <summary>
	/// Return a point strictly inside <paramref name="face"/>, even for concave polygons whose
	/// vertex-average centroid may fall outside the face.
	/// </summary>
	private static Vector3 GetFaceSamplePoint( PolygonMesh mesh, FaceHandle face )
	{
		if ( !face.IsValid || !face.Edge.IsValid )
			return default;

		int count = 0;
		var edge = face.Edge;
		do
		{
			count++;
			edge = edge.NextEdge;
		}
		while ( edge != face.Edge );

		if ( count < 3 )
			return mesh.GetFaceCenter( face );

		Span<Vector3> positions = count <= 128 ? stackalloc Vector3[count] : new Vector3[count];
		int idx = 0;
		edge = face.Edge;
		do
		{
			positions[idx++] = mesh.GetVertexPosition( edge.Vertex );
			edge = edge.NextEdge;
		}
		while ( edge != face.Edge );

		if ( count == 3 )
			return (positions[0] + positions[1] + positions[2]) * (1.0f / 3.0f);

		var indices = PolygonTriangulation.TriangulateFace( positions );
		if ( indices.Length >= 3 )
		{
			int best = 0;
			float bestAreaSq = -1.0f;

			for ( int i = 0; i + 2 < indices.Length; i += 3 )
			{
				var a = positions[indices[i]];
				var b = positions[indices[i + 1]];
				var c = positions[indices[i + 2]];
				var areaSq = Vector3.Cross( b - a, c - a ).LengthSquared;
				if ( areaSq > bestAreaSq )
				{
					bestAreaSq = areaSq;
					best = i;
				}
			}

			if ( bestAreaSq > 0.0f )
				return (positions[indices[best]] + positions[indices[best + 1]] + positions[indices[best + 2]]) * (1.0f / 3.0f);
		}

		return mesh.GetFaceCenter( face );
	}

	private static TriangleBvh BuildTriangleBvh( PolygonMesh mesh, Transform transform )
	{
		var triangles = new List<TriangleBvh.Triangle>();
		Span<Vector3> stackBuffer = stackalloc Vector3[128];

		foreach ( var face in mesh.FaceHandles )
		{
			if ( !face.IsValid || !face.Edge.IsValid )
				continue;

			int count = 0;
			var edge = face.Edge;
			do
			{
				count++;
				edge = edge.NextEdge;
			}
			while ( edge != face.Edge );

			if ( count < 3 )
				continue;

			Span<Vector3> world = count <= stackBuffer.Length ? stackBuffer[..count] : new Vector3[count];
			int idx = 0;
			edge = face.Edge;
			do
			{
				world[idx++] = transform.PointToWorld( mesh.GetVertexPosition( edge.Vertex ) );
				edge = edge.NextEdge;
			}
			while ( edge != face.Edge );

			if ( count == 3 )
			{
				triangles.Add( TriangleBvh.Triangle.Create( world[0], world[1], world[2] ) );
				continue;
			}

			var indices = PolygonTriangulation.TriangulateFace( world );
			if ( indices.Length >= 3 )
			{
				for ( int i = 0; i + 2 < indices.Length; i += 3 )
					triangles.Add( TriangleBvh.Triangle.Create( world[indices[i]], world[indices[i + 1]], world[indices[i + 2]] ) );
			}
			else
			{
				var v0 = world[0];
				for ( int i = 1; i < count - 1; i++ )
					triangles.Add( TriangleBvh.Triangle.Create( v0, world[i], world[i + 1] ) );
			}
		}

		return new TriangleBvh( triangles );
	}

	private sealed class TriangleBvh
	{
		internal readonly struct Triangle
		{
			public readonly Vector3 A;
			public readonly Vector3 Edge1;
			public readonly Vector3 Edge2;
			public readonly Vector3 Normal;
			public readonly Vector3 Mins;
			public readonly Vector3 Maxs;
			public readonly Vector3 Centroid;

			private Triangle( Vector3 a, Vector3 edge1, Vector3 edge2, Vector3 normal, Vector3 mins, Vector3 maxs, Vector3 centroid )
			{
				A = a;
				Edge1 = edge1;
				Edge2 = edge2;
				Normal = normal;
				Mins = mins;
				Maxs = maxs;
				Centroid = centroid;
			}

			public static Triangle Create( Vector3 a, Vector3 b, Vector3 c )
			{
				var edge1 = b - a;
				var edge2 = c - a;
				var mins = Vector3.Min( a, Vector3.Min( b, c ) ) - BooleanSurfaceTolerance;
				var maxs = Vector3.Max( a, Vector3.Max( b, c ) ) + BooleanSurfaceTolerance;
				return new Triangle( a, edge1, edge2, Vector3.Cross( edge1, edge2 ).Normal, mins, maxs, (a + b + c) * (1.0f / 3.0f) );
			}
		}

		private struct Node
		{
			public Vector3 Mins;
			public Vector3 Maxs;
			public int FirstOrRight;
			public int Count;
		}

		private const int LeafSize = 4;
		private const int MaxDepth = 60;

		private readonly Triangle[] _triangles;
		private readonly Node[] _nodes;
		private int _nodeCount;

		public bool IsEmpty => _triangles.Length == 0;

		public TriangleBvh( List<Triangle> triangles )
		{
			_triangles = triangles.ToArray();
			if ( _triangles.Length == 0 )
			{
				_nodes = [];
				return;
			}

			_nodes = new Node[Math.Max( 1, _triangles.Length * 2 )];
			Build( 0, _triangles.Length, 0 );
		}

		private int Build( int start, int count, int depth )
		{
			int nodeIndex = _nodeCount++;
			var mins = new Vector3( float.MaxValue );
			var maxs = new Vector3( float.MinValue );
			var cMins = new Vector3( float.MaxValue );
			var cMaxs = new Vector3( float.MinValue );

			for ( int i = start; i < start + count; i++ )
			{
				ref readonly var tri = ref _triangles[i];
				mins = Vector3.Min( mins, tri.Mins );
				maxs = Vector3.Max( maxs, tri.Maxs );
				cMins = Vector3.Min( cMins, tri.Centroid );
				cMaxs = Vector3.Max( cMaxs, tri.Centroid );
			}

			if ( count <= LeafSize || depth >= MaxDepth )
			{
				_nodes[nodeIndex] = new Node { Mins = mins, Maxs = maxs, FirstOrRight = start, Count = count };
				return nodeIndex;
			}

			var extent = cMaxs - cMins;
			int axis = extent.x >= extent.y && extent.x >= extent.z ? 0 : extent.y >= extent.z ? 1 : 2;
			float split = (cMins[axis] + cMaxs[axis]) * 0.5f;

			int mid = start;
			for ( int i = start; i < start + count; i++ )
			{
				if ( _triangles[i].Centroid[axis] < split )
				{
					(_triangles[i], _triangles[mid]) = (_triangles[mid], _triangles[i]);
					mid++;
				}
			}

			int leftCount = mid - start;
			if ( leftCount == 0 || leftCount == count )
				leftCount = count / 2;

			Build( start, leftCount, depth + 1 );
			int rightIndex = Build( start + leftCount, count - leftCount, depth + 1 );
			_nodes[nodeIndex] = new Node { Mins = mins, Maxs = maxs, FirstOrRight = rightIndex, Count = 0 };
			return nodeIndex;
		}

		/// <summary>
		/// Count ray hits beyond <see cref="BooleanSurfaceTolerance"/>. Returns <see cref="FaceLocation.Coplanar"/>
		/// or <see cref="FaceLocation.Opposing"/> immediately if the origin lies on a coplanar/opposing triangle.
		/// </summary>
		public FaceLocation? CastRay( Vector3 origin, Vector3 dir, PolygonMesh mesh, FaceHandle face, ref Vector3 faceNormal, ref bool hasFaceNormal, out int count )
		{
			count = 0;
			if ( _nodeCount == 0 )
				return null;

			var invDir = new Vector3( 1.0f / dir.x, 1.0f / dir.y, 1.0f / dir.z );
			Span<int> stack = stackalloc int[MaxDepth + 4];
			int top = 0;
			stack[top++] = 0;

			while ( top > 0 )
			{
				int nodeIndex = stack[--top];
				ref readonly var node = ref _nodes[nodeIndex];

				if ( !RayHitsBox( origin, invDir, node.Mins, node.Maxs ) )
					continue;

				if ( node.Count > 0 )
				{
					int end = node.FirstOrRight + node.Count;
					for ( int i = node.FirstOrRight; i < end; i++ )
					{
						ref readonly var tri = ref _triangles[i];
						if ( !RayHitsTriangle( origin, dir, tri, out var distance ) )
							continue;

						if ( distance > BooleanSurfaceTolerance )
						{
							count++;
							continue;
						}

						if ( !hasFaceNormal )
						{
							mesh.ComputeFaceNormal( face, out faceNormal );
							hasFaceNormal = true;
						}

						// A ray starting on the other surface has no meaningful inside vote.
						var alignment = Vector3.Dot( faceNormal, tri.Normal );
						if ( MathF.Abs( alignment ) > 0.999f )
							return alignment > 0 ? FaceLocation.Coplanar : FaceLocation.Opposing;
					}
				}
				else
				{
					stack[top++] = node.FirstOrRight;
					stack[top++] = nodeIndex + 1;
				}
			}

			return null;
		}

		private static bool RayHitsBox( Vector3 origin, Vector3 invDir, Vector3 mins, Vector3 maxs )
		{
			var t0 = (mins - origin) * invDir;
			var t1 = (maxs - origin) * invDir;
			var lo = Vector3.Min( t0, t1 );
			var hi = Vector3.Max( t0, t1 );
			float tMin = MathF.Max( lo.x, MathF.Max( lo.y, lo.z ) );
			float tMax = MathF.Min( hi.x, MathF.Min( hi.y, hi.z ) );
			return tMax >= -BooleanSurfaceTolerance && tMin <= tMax;
		}

		private static bool RayHitsTriangle( Vector3 origin, Vector3 dir, in Triangle tri, out float distance )
		{
			distance = 0;
			var h = Vector3.Cross( dir, tri.Edge2 );
			var a = Vector3.Dot( tri.Edge1, h );

			if ( MathF.Abs( a ) < 0.00001f )
				return false;

			var f = 1.0f / a;
			var s = origin - tri.A;
			var u = f * Vector3.Dot( s, h );

			if ( u < 0.0f || u > 1.0f )
				return false;

			var q = Vector3.Cross( s, tri.Edge1 );
			var v = f * Vector3.Dot( dir, q );

			if ( v < 0.0f || (u + v) > 1.0f )
				return false;

			distance = f * Vector3.Dot( tri.Edge2, q );
			return distance >= -BooleanSurfaceTolerance;
		}
	}

	private bool DoesFaceStraddlePlaneAndOverlapBounds( FaceHandle face, Plane plane, BBox expandedBounds )
	{
		if ( !face.IsValid || !face.Edge.IsValid )
			return false;

		const float eps = 0.001f;
		bool hasFront = false, hasBack = false;
		var faceMin = new Vector3( float.MaxValue );
		var faceMax = new Vector3( float.MinValue );

		var edge = face.Edge;
		do
		{
			var pos = GetVertexPosition( edge.Vertex );
			faceMin = Vector3.Min( faceMin, pos );
			faceMax = Vector3.Max( faceMax, pos );

			var dist = plane.GetDistance( pos );
			if ( dist > eps ) hasFront = true;
			else if ( dist < -eps ) hasBack = true;

			edge = edge.NextEdge;
		}
		while ( edge != face.Edge );

		if ( !hasFront || !hasBack )
			return false;

		return new BBox( faceMin, faceMax ).Overlaps( expandedBounds );
	}

	private static List<Plane> CollectUniquePlanes( PolygonMesh mesh, Transform transform )
	{
		var planes = new List<Plane>();

		foreach ( var face in mesh.Topology.FaceHandles )
		{
			mesh.GetFacePlane( face, transform, out var plane );

			bool isDuplicate = planes.Any( existing =>
				Vector3.Dot( plane.Normal, existing.Normal ) > 0.999f &&
				MathF.Abs( plane.GetDistance( Vector3.Zero ) - existing.GetDistance( Vector3.Zero ) ) < 0.01f
			);

			if ( !isDuplicate )
				planes.Add( plane );
		}

		return planes;
	}

	private static void DissolveCoplanarEdges( PolygonMesh mesh )
	{
		var edgesToDissolve = new List<HalfEdgeHandle>();
		var seen = new HashSet<int>();

		foreach ( var edge in mesh.HalfEdgeHandles )
		{
			var fullEdge = mesh.Topology.GetFullEdgeForHalfEdge( edge );
			if ( !fullEdge.IsValid || !seen.Add( fullEdge.Index ) )
				continue;

			mesh.Topology.GetFacesConnectedToFullEdge( fullEdge, out var faceA, out var faceB );
			if ( faceA == FaceHandle.Invalid || faceB == FaceHandle.Invalid )
				continue;

			mesh.ComputeFaceNormal( faceA, out var normalA );
			mesh.ComputeFaceNormal( faceB, out var normalB );

			if ( normalA.Normal.Dot( normalB.Normal ) > 0.999f )
				edgesToDissolve.Add( fullEdge );
		}

		if ( edgesToDissolve.Count > 0 )
			mesh.DissolveEdges( edgesToDissolve, true, DissolveRemoveVertexCondition.Colinear );
	}

	private bool HandleNonOverlapping( PolygonMesh other, Transform relativeTransform, BooleanOperation operation ) => operation switch
	{
		BooleanOperation.Union => MergeMeshAndReturn( other, relativeTransform ),
		BooleanOperation.Subtract => true,
		BooleanOperation.Intersect => RemoveAllFacesAndReturn(),
		_ => false
	};

	private bool MergeMeshAndReturn( PolygonMesh other, Transform transform )
	{
		MergeMesh( other, transform, out _, out _, out _ );
		return true;
	}

	private bool RemoveAllFacesAndReturn()
	{
		RemoveFaces( FaceHandles.ToList() );
		return true;
	}
}
