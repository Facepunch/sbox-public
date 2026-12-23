
namespace Editor.MeshEditor;

static class SceneTraceMeshExtensions
{
	static Vector2 RayScreenPosition => Gizmo.Camera.ToScreen( Gizmo.Hitbox.Ray.Project( 100 ) );

	public static MeshVertex GetClosestVertex( this SceneTrace trace, int radius ) => GetClosestVertex( trace, radius, out _ );

	public static MeshVertex GetClosestVertex( this SceneTrace trace, int radius, out MeshFace bestFace )
	{
		var point = RayScreenPosition;
		bestFace = default;
		MeshVertex bestVertex = default;
		var bestHitDistance = float.MaxValue;

		// A translucent face can supply a snap target without hiding vertices behind it.
		foreach ( var hit in trace.RunAll() )
		{
			if ( !hit.Hit || hit.Component is not MeshComponent component ) continue;

			var face = new MeshFace( component, component.Mesh.TriangleToFace( hit.Triangle ) );
			if ( !bestFace.IsValid ) bestFace = face;

			var vertex = face.GetClosestVertex( point, radius );
			if ( vertex.IsValid )
			{
				bestFace = face;
				return vertex;
			}

			if ( IsTranslucent( face ) ) continue;
			bestHitDistance = hit.Distance;
			break;
		}

		foreach ( var result in TraceFaces( trace, radius, point ) )
		{
			if ( result.Distance >= bestHitDistance ) continue;

			var vertex = result.MeshFace.GetClosestVertex( point, radius );
			if ( !vertex.IsValid ) continue;

			bestHitDistance = result.Distance;
			bestVertex = vertex;
			bestFace = result.MeshFace;
		}

		return bestVertex;
	}

	public static MeshEdge GetClosestEdge( this SceneTrace trace, int radius ) => GetClosestEdge( trace, radius, out _, out _ );

	public static MeshEdge GetClosestEdge( this SceneTrace trace, int radius, out MeshFace bestFace, out Vector3 hitPosition )
	{
		var point = RayScreenPosition;
		bestFace = TraceFace( trace, out var bestHitDistance, out _ );
		hitPosition = Gizmo.Hitbox.Ray.Project( bestHitDistance );
		var bestEdge = bestFace.GetClosestEdge( hitPosition, point, radius );

		if ( bestFace.IsValid() && bestEdge.IsValid() )
			return bestEdge;

		var results = TraceFaces( trace, radius, point );
		foreach ( var result in results )
		{
			var face = result.MeshFace;
			var hitDistance = result.Distance;
			hitPosition = Gizmo.Hitbox.Ray.Project( hitDistance );

			var edge = face.GetClosestEdge( hitPosition, point, radius );
			if ( !edge.IsValid() )
				continue;

			if ( hitDistance < bestHitDistance || !bestFace.IsValid() )
			{
				bestHitDistance = hitDistance;
				bestEdge = edge;
				bestFace = face;
			}
		}

		return bestEdge;
	}

	public static MeshFace TraceFace( this SceneTrace trace )
	{
		return TraceFace( trace, out _, out _ );
	}

	public static MeshFace TraceFace( this SceneTrace trace, out Vector3 hitPosition )
	{
		return TraceFace( trace, out _, out hitPosition );
	}

	static MeshFace TraceFace( this SceneTrace trace, out float distance, out Vector3 hitPosition )
	{
		distance = default;
		hitPosition = default;

		var results = trace.RunAll();

		foreach ( var result in results )
		{
			if ( !result.Hit || result.Component is not MeshComponent component )
				continue;

			hitPosition = result.HitPosition;
			distance = result.Distance;
			var face = component.Mesh.TriangleToFace( result.Triangle );
			return new MeshFace( component, face );
		}

		return default;
	}

	struct MeshFaceTraceResult
	{
		public MeshFace MeshFace;
		public float Distance;
	}

	static bool IsTranslucent( MeshFace face ) => face.Material is { } material && material.Flags.IsTranslucent;

	static List<MeshFaceTraceResult> TraceFaces( this SceneTrace trace, int radius, Vector2 point )
	{
		var faces = new List<MeshFaceTraceResult>();
		var faceHash = new HashSet<MeshFace>();

		MeshFace AddFace( in SceneTraceResult result )
		{
			if ( result.Component is not MeshComponent component )
				return default;

			var face = new MeshFace( component, component.Mesh.TriangleToFace( result.Triangle ) );
			if ( faceHash.Add( face ) )
				faces.Add( new MeshFaceTraceResult { MeshFace = face, Distance = result.Distance } );

			return face;
		}

		void Sample( int x, int y, bool throughTranslucent = false )
		{
			var ray = Gizmo.Camera.GetRay( point + new Vector2( x, y ) );
			var sample = trace.Ray( ray, Gizmo.RayDepth );
			var first = sample.Run();
			if ( !first.Hit ) return;
			var face = AddFace( first );
			if ( !throughTranslucent || !IsTranslucent( face ) ) return;

			foreach ( var hit in sample.RunAll() )
			{
				if ( hit.Component == first.Component && hit.Triangle == first.Triangle ) continue;
				if ( !IsTranslucent( AddFace( hit ) ) ) break;
			}
		}

		for ( var ring = 1; ring < radius; ring++ )
		{
			Sample( 0, ring );
			Sample( ring, 0 );
			Sample( 0, -ring );
			Sample( -ring, 0 );
		}

		// Include diagonal misses at corners. Only collect deeper hits on the perimeter
		// so widening the search for the snap preview doesn't multiply full traces.
		for ( int x = -1; x <= 1; x++ )
		{
			for ( int y = -1; y <= 1; y++ )
			{
				if ( x != 0 || y != 0 )
					Sample( x * radius, y * radius, throughTranslucent: true );
			}
		}

		return faces;
	}

	public static MeshFace TraceFace( this SceneTrace trace, int radius, out Vector3 hitPosition )
	{
		MeshFace closest = default;
		var closestDist = float.MaxValue;
		var closestPoint = Vector3.Zero;
		var point = RayScreenPosition;

		void TestRay( Ray ray )
		{
			var result = trace.Ray( ray, Gizmo.RayDepth ).Run();
			if ( !result.Hit || result.Distance >= closestDist )
				return;

			if ( result.Component is not MeshComponent component )
				return;

			closest = new MeshFace( component, component.Mesh.TriangleToFace( result.Triangle ) );
			closestDist = result.Distance;
			closestPoint = result.HitPosition;
		}

		TestRay( Gizmo.Hitbox.Ray );

		for ( var ring = 1; ring < radius; ring++ )
		{
			TestRay( Gizmo.Camera.GetRay( point + new Vector2( 0, ring ) ) );
			TestRay( Gizmo.Camera.GetRay( point + new Vector2( ring, 0 ) ) );
			TestRay( Gizmo.Camera.GetRay( point + new Vector2( 0, -ring ) ) );
			TestRay( Gizmo.Camera.GetRay( point + new Vector2( -ring, 0 ) ) );
		}

		hitPosition = closestPoint;

		return closest;
	}
}
