using System;
using static Sandbox.TerrainClipmap;

namespace SceneTests.Components;

[TestClass]
public class TerrainClipmapSceneObjectTests
{
	/// <summary>
	/// A view's passes cull its terrain once and upload that list again in each later pass. A shadow pass recorded between
	/// them (between the prepass and the opaque pass) culls by its own planes, and must leave that list as it was: the
	/// opaque pass otherwise draws the shadow view's meshlets, and the rings outside it go missing.
	/// </summary>
	[TestMethod]
	public void AShadowCullLeavesTheViewsCameraCull()
	{
		var world = new SceneWorld();
		try
		{
			var terrain = new TerrainClipmapSceneObject( world ) { UnitsPerTexel = 48.828125f, HeightScale = 20000.0f };
			terrain.Build( BuildLayout( 7, 256, 4 ), 4, 1, 2, null );

			var camera = new Vector3( 0, 0, 500 );
			var view = Frustum( camera, Rotation.From( 0, 180, 0 ) );
			Span<int> counts = stackalloc int[2];
			terrain.UpdateView( view, camera, counts );
			var near = terrain.CameraMeshlets( 0 ).ToArray();
			var far = terrain.CameraMeshlets( 1 ).ToArray();
			Assert.IsTrue( near.Length > 0 && far.Length > 0, "The view sees both tiers" );

			// A shadow view looking straight down at a small area beside the camera
			Span<Plane> planes = stackalloc Plane[4];
			TerrainClipmapCuller.ToLocalPlanes( Frustum( new Vector3( 3000, 3000, 5000 ), Rotation.From( 90, 0, 0 ), 0.05f ), terrain.Transform, planes );
			int shadowFar = terrain.CullShadow( 1, planes, new Vector2( camera.x, camera.y ) );
			terrain.CullShadow( 0, planes, new Vector2( camera.x, camera.y ) );
			Assert.AreNotEqual( far.Length, shadowFar, "The shadow view culls differently" );

			// The view's opaque pass: same frustum, so no new cull
			terrain.UpdateView( view, camera, counts );
			CollectionAssert.AreEqual( near, terrain.CameraMeshlets( 0 ).ToArray(), "The near tier's list is the view's" );
			CollectionAssert.AreEqual( far, terrain.CameraMeshlets( 1 ).ToArray(), "The far tier's list is the view's" );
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
