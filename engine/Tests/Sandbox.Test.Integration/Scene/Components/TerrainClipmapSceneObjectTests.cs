using System;

namespace SceneTests.Components;

[TestClass]
public class TerrainClipmapSceneObjectTests
{
	/// <summary>
	/// A view's passes cull its terrain once and upload that list again in each later pass. A shadow pass recorded between
	/// them (between the prepass and the opaque pass) culls by its own planes, and must leave that list as it was: the
	/// opaque pass otherwise draws the shadow view's nodes, and the terrain outside it goes missing.
	/// </summary>
	[TestMethod]
	public void AShadowCullLeavesTheViewsCameraCull()
	{
		// Flat ground (coarse nodes) with a cliff across it (full-detail nodes)
		const int resolution = 256;
		var heights = new ushort[resolution * resolution];
		for ( int y = 0; y < resolution; y++ )
			for ( int x = 0; x < resolution; x++ )
				heights[y * resolution + x] = (ushort)(x > 128 ? 40000 : 15000);

		var world = new SceneWorld();
		try
		{
			var camera = new Vector3( 2000, 6000, 25000 );
			var terrain = new TerrainClipmapSceneObject( world )
			{
				Lod = new()
				{
					Bounds = TerrainHeightBounds.Build( heights, resolution ),
					Tree = TerrainLodTree.Build( heights, resolution ),
					UnitsPerTexel = 48.828125f,
					HeightScale = 20000.0f,
					Camera = camera,
				},
			};
			terrain.Build( 2, 2, null );

			var view = Frustum( camera, Rotation.From( 60, 0, 0 ) );
			Span<int> counts = stackalloc int[2];
			terrain.UpdateView( view, camera, counts );
			var fine = terrain.CameraMeshlets( 0 ).ToArray();
			var coarse = terrain.CameraMeshlets( 1 ).ToArray();
			Assert.IsTrue( fine.Length > 0 && coarse.Length > 0, $"The view sees both tiers ({fine.Length} fine, {coarse.Length} coarse)" );

			// Each node knows its coarser neighbour's mesh: subdivided twice below level 2, else once. A wrong one leaves the
			// shader collapsing an edge onto vertices its neighbour doesn't have.
			foreach ( var m in fine.Concat( coarse ) )
				Assert.AreEqual( m.Level + 1 < 2 ? 2u : 1u, (m.Pad >> 12) & 15, $"level {m.Level}" );

			// A shadow view looking straight down at a small area ahead of the camera
			Span<Plane> planes = stackalloc Plane[4];
			TerrainLodSelection.ToLocalPlanes( Frustum( new Vector3( 9000, 6000, 30000 ), Rotation.From( 90, 0, 0 ), 0.05f ), terrain.Transform, planes );
			int shadow = terrain.CullShadow( planes, counts );
			Assert.IsTrue( shadow > 0 && shadow < fine.Length + coarse.Length, "The shadow view culls differently" );

			// The view's opaque pass: same frustum, so no new cull
			terrain.UpdateView( view, camera, counts );
			CollectionAssert.AreEqual( fine, terrain.CameraMeshlets( 0 ).ToArray(), "The fine tier's list is the view's" );
			CollectionAssert.AreEqual( coarse, terrain.CameraMeshlets( 1 ).ToArray(), "The coarse tier's list is the view's" );

			// Other views drawn in between, more than are kept: each gets its own nodes, and this one's come out the same
			for ( int i = 1; i <= 6; i++ )
			{
				var other = new Vector3( 11000, 1500 * i, 21000 );
				terrain.UpdateView( Frustum( other, Rotation.From( 80, 180, 0 ), 0.2f ), other, counts );
				Assert.IsTrue( counts[0] + counts[1] is var seen && seen > 0 && seen < fine.Length + coarse.Length, $"View {i} is culled for itself" );
				terrain.UpdateView( view, camera, counts );
				CollectionAssert.AreEqual( fine, terrain.CameraMeshlets( 0 ).ToArray(), $"The fine tier after view {i}" );
				CollectionAssert.AreEqual( coarse, terrain.CameraMeshlets( 1 ).ToArray(), $"The coarse tier after view {i}" );
			}

			Assert.AreEqual( 7, terrain.CameraSelections, "Each view's nodes are picked once, not again after another view" );
		}
		finally
		{
			world.Delete();
		}
	}

	static Frustum Frustum( Vector3 position, Rotation rotation, float spread = 1.0f )
	{
		var forward = rotation.Forward;
		var left = rotation.Left * spread;
		var up = rotation.Up * (9.0f / 16.0f) * spread;

		return Sandbox.Frustum.FromCorners(
			new Ray( position, (forward + left + up).Normal ),
			new Ray( position, (forward - left + up).Normal ),
			new Ray( position, (forward - left - up).Normal ),
			new Ray( position, (forward + left - up).Normal ),
			1.0f, 500000.0f );
	}
}
