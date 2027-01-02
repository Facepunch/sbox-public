using Nav;
using NativeEngine;
using System.Buffers;
using NVector3 = System.Numerics.Vector3;

namespace Sandbox.Navigation;

public sealed partial class NavMesh
{
	static readonly ProfileScope CpuCollectGeometry = new( "Navigation.CollectGeometry" );

	private const float TileHeightWorldSpace = 1048576f;

	internal readonly List<NVector3> geometryVertices = new();
	internal readonly List<int> geometryIndices = new();

	// Whether a body counts, judged once per batch of tiles: a query returns a body once per shape
	internal readonly Dictionary<PhysicsBody, bool> relevantBodies = new();

	bool IsRelevant( PhysicsBody body )
	{
		if ( !relevantBodies.TryGetValue( body, out bool relevant ) ) relevantBodies[body] = relevant = IsBodyRelevantForNavmesh( body );
		return relevant;
	}

	static BBox GetBounds( TileJob job ) => new(
		new Vector3( job.BoundsMin.X, job.BoundsMin.Y, MathF.Max( job.MinZ, -0.5f * TileHeightWorldSpace ) ),
		new Vector3( job.BoundsMax.X, job.BoundsMax.Y, MathF.Min( job.MaxZ, 0.5f * TileHeightWorldSpace ) ) );

	// World space, wound as physics hands the triangles out. No triangles make the tile empty.
	internal void CollectGeometry( PhysicsWorld world, TileJob job, out NVector3[] vertices, out int[] indices )
	{
		using var cpu = CpuCollectGeometry.Start();
		ThreadSafe.AssertIsMainThread();

		geometryVertices.Clear();
		geometryIndices.Clear();

		if ( world.IsValid() && world._world is Box3dWorld box3d )
			box3d.Triangulate( GetBounds( job ), IsRelevant, geometryVertices, geometryIndices );

		// Returned to the pool when the job is committed
		vertices = VertexPool.Rent( geometryVertices.Count );
		indices = IndexPool.Rent( geometryIndices.Count );
		geometryVertices.CopyTo( vertices );
		geometryIndices.CopyTo( indices );
		job.SetGeometry( vertices.AsMemory( 0, geometryVertices.Count ), indices.AsMemory( 0, geometryIndices.Count ) );
	}
}
