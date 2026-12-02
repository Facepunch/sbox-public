using Nav;
using NativeEngine;
using System.Buffers;
using NVector3 = System.Numerics.Vector3;

namespace Sandbox.Navigation;

public sealed partial class NavMesh
{
	static readonly ProfileScope CpuCollectGeometry = new( "Navigation.CollectGeometry" );
	static readonly ProfileScope CpuQueryShapes = new( "Navigation.QueryShapes" );
	static readonly ProfileScope CpuTriangulateShapes = new( "Navigation.TriangulateShapes" );

	private const float TileHeightWorldSpace = 1048576f;

	internal readonly List<NVector3> geometryVertices = new();
	internal readonly List<int> geometryIndices = new();

	// Whether a body counts, judged once per batch of tiles: a query returns a body once per shape
	internal readonly Dictionary<PhysicsBody, bool> relevantBodies = new();

	// World space, wound as physics hands the triangles out. No triangles make the tile empty.
	internal unsafe void CollectGeometry( PhysicsWorld world, TileJob job, out NVector3[] vertices, out int[] indices )
	{
		using var cpu = CpuCollectGeometry.Start();
		ThreadSafe.AssertIsMainThread();

		geometryVertices.Clear();
		geometryIndices.Clear();

		if ( world.IsValid() && world._world is PhysicsWorld3d world3d )
		{
			var bounds = new BBox(
				new Vector3( job.BoundsMin.X, job.BoundsMin.Y, MathF.Max( job.MinZ, -0.5f * TileHeightWorldSpace ) ),
				new Vector3( job.BoundsMax.X, job.BoundsMax.Y, MathF.Min( job.MaxZ, 0.5f * TileHeightWorldSpace ) ) );

			var results = CQueryResult.Create();
			var shapeVertices = CUtlVectorVector.Create( 0, 512 );
			var shapeIndices = CUtlVectorUInt32.Create( 0, 1024 );

			try
			{
				using ( CpuQueryShapes.Start() )
					world3d.native.Query( results, bounds, 0x07 );

				// Judging the bodies, triangulating the shapes and copying their triangles over
				using var triangulateCpu = CpuTriangulateShapes.Start();
				for ( int i = 0; i < results.Count(); i++ )
				{
					var shape = results.Element( i );
					if ( !shape.IsValid() ) continue;

					var body = shape.Body;
					if ( !body.IsValid() ) continue;
					if ( !relevantBodies.TryGetValue( body, out bool relevant ) ) relevantBodies[body] = relevant = IsBodyRelevantForNavmesh( body );
					if ( !relevant ) continue;

					shapeVertices.SetCount( 0 );
					shapeIndices.SetCount( 0 );
					shape.native.GetTriangulationForNavmesh( shapeVertices, shapeIndices, bounds );

					// Read in place, before the vectors change again
					int first = geometryVertices.Count;
					var bodyTransform = body.Transform;
					foreach ( var vertex in new ReadOnlySpan<Vector3>( (void*)shapeVertices.Base(), shapeVertices.Count() ) ) geometryVertices.Add( bodyTransform.PointToWorld( vertex ) );
					foreach ( uint index in new ReadOnlySpan<uint>( (void*)shapeIndices.Base(), shapeIndices.Count() ) ) geometryIndices.Add( (int)index + first );
				}
			}
			finally
			{
				shapeIndices.DeleteThis();
				shapeVertices.DeleteThis();
				results.DeleteThis();
			}
		}

		// Returned to the pool when the job is committed
		vertices = ArrayPool<NVector3>.Shared.Rent( geometryVertices.Count );
		indices = ArrayPool<int>.Shared.Rent( geometryIndices.Count );
		geometryVertices.CopyTo( vertices );
		geometryIndices.CopyTo( indices );
		job.SetGeometry( vertices.AsMemory( 0, geometryVertices.Count ), indices.AsMemory( 0, geometryIndices.Count ) );
	}
}
