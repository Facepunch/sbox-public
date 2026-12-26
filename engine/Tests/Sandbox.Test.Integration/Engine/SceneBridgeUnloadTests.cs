using Sandbox.Rendering.Bridge;

namespace EngineTests;

/// <summary>
/// What the scene bridge keeps for a world and its cameras (<see cref="SceneBridge"/>'s renders, views and extra worlds)
/// goes when the world is deleted and the camera disposed, as at a map unload, rather than waiting for a later frame's sweep.
/// </summary>
[TestClass, DoNotParallelize]
public class SceneBridgeUnloadTests
{
#pragma warning disable CS0618 // The obsolete entry point renders a camera of its own

	[TestMethod]
	public void ADeletedWorldItsExtraWorldAndItsCameraLeaveTheBridge()
	{
		TestGraphics.Require();
		var bridge = (SceneBridge)Sandbox.Rendering.SceneRenderer.Borealis;
		var world = new SceneWorld();
		var extra = new SceneWorld();
		var camera = new SceneCamera( "unload" ) { World = world, BackgroundColor = Color.Red, ClearFlags = ClearFlags.All };
		camera.Worlds.Add( extra );

		try
		{
			using var color = Texture.CreateRenderTarget().WithSize( 32, 32 ).WithFormat( ImageFormat.RGBA8888 ).Create();
			Assert.IsTrue( Graphics.RenderToTexture( camera, color ) );
			Assert.IsTrue( bridge.Holds( world ), "the camera's world is kept while it lives" );
			Assert.IsTrue( bridge.Holds( extra ), "its extra world is kept while it lives" );
			Assert.IsTrue( bridge.HoldsViewsOf( camera ), "the camera's view is kept while it lives" );
		}
		finally
		{
			camera.Dispose();
			extra.Delete();
			world.Delete();
		}

		Assert.IsFalse( bridge.HoldsViewsOf( camera ), "a disposed camera's views go" );
		Assert.IsFalse( bridge.Holds( extra ), "a deleted extra world goes" );
		Assert.IsFalse( bridge.Holds( world ), "a deleted world goes" );
	}

	[TestMethod]
	public void ADestroyedScenesWorldAndCameraLeaveTheBridge()
	{
		TestGraphics.Require();
		var bridge = (SceneBridge)Sandbox.Rendering.SceneRenderer.Borealis;
		var scene = new Scene();
		SceneWorld world;
		SceneCamera camera;
		using ( scene.Push() )
		{
			var component = scene.CreateObject().Components.Create<CameraComponent>();
			component.ClearFlags = ClearFlags.All;
			component.BackgroundColor = Color.Green;
			world = scene.SceneWorld;
			camera = component.SceneCamera;

			using var color = Texture.CreateRenderTarget().WithSize( 32, 32 ).WithFormat( ImageFormat.RGBA8888 ).Create();
			Assert.IsTrue( Graphics.RenderToTexture( camera, color ) );
			Assert.IsTrue( bridge.Holds( world ), "the scene's world is kept while it lives" );
			Assert.IsTrue( bridge.HoldsViewsOf( camera ), "its camera's view is kept while it lives" );
		}

		scene.Destroy();

		Assert.IsFalse( bridge.HoldsViewsOf( camera ), "a destroyed scene's camera views go" );
		Assert.IsFalse( bridge.Holds( world ), "a destroyed scene's world goes" );
	}

	[TestMethod]
	[DataRow( false, false )]
	[DataRow( false, true )]
	[DataRow( true, false )]
	[DataRow( true, true )]
	public void ACameraGoneDuringItsOwnFrameLeavesTheBridgeAfterIt( bool wholeScene, bool toBitmap )
	{
		TestGraphics.Require();
		var bridge = (SceneBridge)Sandbox.Rendering.SceneRenderer.Borealis;
		var scene = new Scene();
		try
		{
			using var scope = scene.Push();
			var component = scene.CreateObject().Components.Create<CameraComponent>();
			component.ClearFlags = ClearFlags.All;
			component.BackgroundColor = Color.Green;
			var world = scene.SceneWorld;
			var camera = component.SceneCamera;

			var draws = 0;
			var heldInDraw = false;
			_ = new SceneCustomObject( world )
			{
				Bounds = new BBox( new Vector3( -1000 ), new Vector3( 1000 ) ),
				RenderOverride = _ =>
				{
					if ( draws++ > 0 ) return;
					if ( wholeScene ) scene.Destroy();
					else camera.Dispose();
					heldInDraw = bridge.HoldsViewsOf( camera ) && bridge.Holds( world );
				}
			};

			if ( toBitmap )
			{
				using var bitmap = new Bitmap( 32, 32 );
				component.RenderToBitmap( bitmap );
			}
			else
			{
				using var color = Texture.CreateRenderTarget().WithSize( 32, 32 ).WithFormat( ImageFormat.RGBA8888 ).Create();
				Assert.IsTrue( Graphics.RenderToTexture( camera, color ) );
			}

			Assert.IsTrue( draws > 0, "the custom object drew" );
			Assert.IsTrue( heldInDraw, "the frame keeps the view and world it draws" );
			Application.FrameCount += 61;
			Sandbox.Rendering.SceneRenderer.BeginFrame();
			Assert.IsFalse( bridge.HoldsViewsOf( camera ), "the camera's views go after its frame" );
			Assert.AreEqual( !wholeScene, bridge.Holds( world ), "the world goes with its scene" );
		}
		finally
		{
			scene.Destroy();
		}
	}

#pragma warning restore CS0618
}
