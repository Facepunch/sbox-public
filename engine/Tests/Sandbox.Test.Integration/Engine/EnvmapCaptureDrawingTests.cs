using Sandbox.Rendering.Bridge;
using System;

namespace EngineTests;

/// <summary>
/// An envmap capture spread over the game window's drawings (<see cref="SceneBridge.FacesInDrawing"/>): its faces render
/// only where the window's frame draws (<see cref="SceneBridge.DrawCaptures"/>, the render thread when the frame is handed to
/// it), not where the capture starts, and the cube they make is the one a whole capture makes.
/// </summary>
[TestClass, DoNotParallelize]
public class EnvmapCaptureDrawingTests
{
	const int Size = 64;

	/// <summary>
	/// A capture's faces draw with the window's samples (so with the pipelines its view's draws make), up to a 256-pixel face at
	/// 4x; bigger faces, a window without multisampling and a camera with stage hooks of its own draw with one.
	/// </summary>
	[TestMethod]
	public void CaptureFacesDrawWithTheWindowsSamples()
	{
		Assert.AreEqual( 4, SceneBridge.CaptureSamples( 128, 4, hooked: false ), "a small probe at the window's 4x" );
		Assert.AreEqual( 4, SceneBridge.CaptureSamples( 256, 4, hooked: false ) );
		Assert.AreEqual( 2, SceneBridge.CaptureSamples( 256, 2, hooked: false ) );
		Assert.AreEqual( 1, SceneBridge.CaptureSamples( 512, 4, hooked: false ), "a big probe's faces stay single-sampled" );
		Assert.AreEqual( 1, SceneBridge.CaptureSamples( 128, 1, hooked: false ), "the window doesn't multisample" );
		Assert.AreEqual( 1, SceneBridge.CaptureSamples( 128, 4, hooked: true ), "a camera's stages draw on the face's target" );
	}

	[TestMethod]
	public void FacesInTheDrawingMakeTheCubeAWholeCaptureMakes()
	{
		TestGraphics.Require();
		var bridge = (SceneBridge)Sandbox.Rendering.SceneRenderer.Borealis;
		CaptureBothWays( bridge, new Vector3( 300, 60, 0 ), new Vector3( -40, 0, -300 ) );
	}

	/// <summary>
	/// A map change: the faces' render systems drew the last scene's world, which is gone; the next scene's capture makes them
	/// again for its own world rather than drawing with what they kept of the last (its freed buffers lost the device in game),
	/// and its cube is still the whole capture's.
	/// </summary>
	[TestMethod]
	public void FacesAreMadeAgainForANewWorld()
	{
		TestGraphics.Require();
		var bridge = (SceneBridge)Sandbox.Rendering.SceneRenderer.Borealis;
		var first = CaptureBothWays( bridge, new Vector3( 300, 60, 0 ), new Vector3( -40, 0, -300 ) );
		Assert.IsNull( bridge.CaptureFacesWorld, "the unloaded world's faces are freed at once" );
		var second = CaptureBothWays( bridge, new Vector3( -200, 250, 40 ), new Vector3( 0, -300, 120 ) );
		Assert.AreNotSame( first, second );
		Assert.IsNull( bridge.CaptureFacesWorld, "and so are the next world's, once it unloads" );
	}

	/// <summary>
	/// A world unloaded partway through a spread capture: the capture under way and the one queued for it go, the capture
	/// queued for a live world stays and finishes as its whole capture does.
	/// </summary>
	[TestMethod]
	public void UnloadDropsOnlyTheDeletedWorldsSpreadCaptures()
	{
		TestGraphics.Require();
		var bridge = (SceneBridge)Sandbox.Rendering.SceneRenderer.Borealis;
		var dead = BoxScene( new Vector3( 300, 60, 0 ) );
		var live = BoxScene( new Vector3( -40, 0, -300 ) );
		using var whole = Cube();
		using var deadA = Cube();
		using var deadB = Cube();
		using var liveSpread = Cube();
		var deadDestroyed = false;
		try
		{
			CubemapRendering.Render( live.SceneWorld, whole, Transform.Zero, 1, 4096, CubemapRendering.GGXFilterType.Fast );

			bridge.FacesInDrawing = true;
			bridge.SpreadCaptureMs = 0;
			try
			{
				CubemapRendering.Render( dead.SceneWorld, deadA, Transform.Zero, 1, 4096, CubemapRendering.GGXFilterType.Fast );
				CubemapRendering.Render( dead.SceneWorld, deadB, Transform.Zero, 1, 4096, CubemapRendering.GGXFilterType.Fast );
				CubemapRendering.Render( live.SceneWorld, liveSpread, Transform.Zero, 1, 4096, CubemapRendering.GGXFilterType.Fast );
			}
			finally
			{
				bridge.SpreadCaptureMs = -1;
			}

			// The smallest budget renders one face of the first capture
			bridge.DrawingBudgetMs = 0.001;
			bridge.DrawCaptures();
			Assert.AreEqual( 5 + 6 + 6, bridge.QueuedFaces, "one face drawn, two captures queued behind" );

			dead.Destroy();
			deadDestroyed = true;
			Assert.AreEqual( 6, bridge.QueuedFaces, "only the live world's capture is left" );
			Assert.IsNull( bridge.CaptureFacesWorld, "the deleted world's faces are freed at once" );

			bridge.DrawingBudgetMs = 10000;
			bridge.DrawCaptures();
			Assert.IsFalse( bridge.CaptureSpread, "the live capture finishes" );
			CollectionAssert.AreEqual( Pixels( whole ), Pixels( liveSpread ), "as its whole capture" );
			Assert.AreSame( live.SceneWorld, bridge.CaptureFacesWorld );
		}
		finally
		{
			bridge.FacesInDrawing = false;
			bridge.DrawingBudgetMs = 0;
			if ( !deadDestroyed ) dead.Destroy();
			live.Destroy();
		}
	}

	/// <summary>A scene of a lit red box at <paramref name="position"/>, ticked and ready to capture.</summary>
	static Scene BoxScene( Vector3 position )
	{
		var scene = new Scene();
		using var scope = scene.Push();
		scene.CreateObject().Components.Create<AmbientLight>().Color = Color.White;
		var box = scene.CreateObject().Components.Create<ModelRenderer>();
		box.Model = Model.Load( "models/dev/box.vmdl" );
		box.MaterialOverride = Material.Load( "materials/dev/primary_red.vmat" );
		box.WorldPosition = position;
		scene.GameTick( 1.0 / 60 );
		scene.PreRender();
		return scene;
	}

	/// <summary>
	/// Two spread captures started in one frame: the second waits behind the first, and a drawing with time for both renders
	/// all twelve faces, each cube the one its whole capture makes. Before, a capture started while another was spread
	/// finished that one where it started, all its faces at once.
	/// </summary>
	[TestMethod]
	public void QueuedCapturesFinishInOneDrawing()
	{
		TestGraphics.Require();
		var bridge = (SceneBridge)Sandbox.Rendering.SceneRenderer.Borealis;
		var scene = new Scene();
		using var scope = scene.Push();
		using var wholeA = Cube();
		using var wholeB = Cube();
		using var spreadA = Cube();
		using var spreadB = Cube();
		var at = new Transform( new Vector3( 0, 0, 0 ) );
		var atB = new Transform( new Vector3( 150, -100, 50 ) );
		try
		{
			scene.CreateObject().Components.Create<AmbientLight>().Color = Color.White;
			foreach ( var (position, material) in new[] { (new Vector3( 300, 60, 0 ), "materials/dev/primary_red.vmat"), (new Vector3( -40, 0, -300 ), "materials/dev/primary_white.vmat") } )
			{
				var box = scene.CreateObject().Components.Create<ModelRenderer>();
				box.Model = Model.Load( "models/dev/box.vmdl" );
				box.MaterialOverride = Material.Load( material );
				box.WorldPosition = position;
			}

			scene.GameTick( 1.0 / 60 );
			scene.PreRender();

			CubemapRendering.Render( scene.SceneWorld, wholeA, at, 1, 4096, CubemapRendering.GGXFilterType.Fast );
			CubemapRendering.Render( scene.SceneWorld, wholeB, atB, 1, 4096, CubemapRendering.GGXFilterType.Fast );

			bridge.FacesInDrawing = true;
			bridge.SpreadCaptureMs = 0;
			try
			{
				CubemapRendering.Render( scene.SceneWorld, spreadA, at, 1, 4096, CubemapRendering.GGXFilterType.Fast );
				CubemapRendering.Render( scene.SceneWorld, spreadB, atB, 1, 4096, CubemapRendering.GGXFilterType.Fast );
			}
			finally
			{
				bridge.SpreadCaptureMs = -1;
			}

			Assert.AreEqual( 12, bridge.QueuedFaces, "both wait for the drawing" );
			bridge.DrawingBudgetMs = 10000;
			bridge.DrawCaptures();
			Assert.IsFalse( bridge.CaptureSpread, "one drawing renders both" );

			var expectedA = Pixels( wholeA );
			CollectionAssert.AreNotEqual( expectedA, Pixels( wholeB ), "the two places see different things" );
			CollectionAssert.AreEqual( expectedA, Pixels( spreadA ), "the first as its whole capture" );
			CollectionAssert.AreEqual( Pixels( wholeB ), Pixels( spreadB ), "the second as its whole capture" );
		}
		finally
		{
			bridge.FacesInDrawing = false;
			bridge.DrawingBudgetMs = 0;
			scene.Destroy();
		}
	}

	/// <summary>
	/// A quick capture's faces overlapping (<see cref="SceneBridge.OverlapQuickFaces"/>: each left to finish after its workers
	/// while the next records) make the cube they make one after another.
	/// </summary>
	[TestMethod]
	public void OverlappedQuickFacesMakeTheCubeTheyMakeInTurn()
	{
		TestGraphics.Require();
		var bridge = (SceneBridge)Sandbox.Rendering.SceneRenderer.Borealis;
		var scene = new Scene();
		using var scope = scene.Push();
		using var inTurn = Cube();
		using var overlapped = Cube();
		var overlapBefore = SceneBridge.OverlapQuickFaces;
		try
		{
			scene.CreateObject().Components.Create<AmbientLight>().Color = Color.White;
			foreach ( var (position, material) in new[] { (new Vector3( 300, 60, 0 ), "materials/dev/primary_red.vmat"), (new Vector3( -40, 0, -300 ), "materials/dev/primary_white.vmat") } )
			{
				var box = scene.CreateObject().Components.Create<ModelRenderer>();
				box.Model = Model.Load( "models/dev/box.vmdl" );
				box.MaterialOverride = Material.Load( material );
				box.WorldPosition = position;
			}

			scene.GameTick( 1.0 / 60 );
			scene.PreRender();

			var before = Pixels( inTurn );
			foreach ( var (cube, overlap) in new[] { (inTurn, false), (overlapped, true) } )
			{
				SceneBridge.OverlapQuickFaces = overlap;
				bridge.FacesInDrawing = true;
				bridge.SpreadCaptureMs = 0;
				bridge.QuickCapture = true;
				try
				{
					CubemapRendering.Render( scene.SceneWorld, cube, Transform.Zero, 1, 4096, CubemapRendering.GGXFilterType.Fast );
				}
				finally
				{
					bridge.SpreadCaptureMs = -1;
					bridge.QuickCapture = false;
				}

				bridge.DrawingBudgetMs = 10000;
				bridge.DrawCaptures();
				Assert.IsFalse( bridge.CaptureSpread );
			}

			var expected = Pixels( inTurn );
			CollectionAssert.AreNotEqual( before, expected, "the capture drew something" );
			CollectionAssert.AreEqual( expected, Pixels( overlapped ), "every face and mip as in turn" );
		}
		finally
		{
			SceneBridge.OverlapQuickFaces = overlapBefore;
			bridge.FacesInDrawing = false;
			bridge.DrawingBudgetMs = 0;
			scene.Destroy();
		}
	}

	/// <summary>A scene of two boxes captured whole, then spread with its faces in the drawings; their cubes compared. The scene's world.</summary>
	static SceneWorld CaptureBothWays( SceneBridge bridge, Vector3 red, Vector3 white )
	{
		var scene = new Scene();
		using var scope = scene.Push();
		using var whole = Cube();
		using var spread = Cube();
		try
		{
			scene.CreateObject().Components.Create<AmbientLight>().Color = Color.White;
			foreach ( var (position, material) in new[] { (red, "materials/dev/primary_red.vmat"), (white, "materials/dev/primary_white.vmat") } )
			{
				var box = scene.CreateObject().Components.Create<ModelRenderer>();
				box.Model = Model.Load( "models/dev/box.vmdl" );
				box.MaterialOverride = Material.Load( material );
				box.WorldPosition = position;
			}

			scene.GameTick( 1.0 / 60 );
			scene.PreRender();

			CubemapRendering.Render( scene.SceneWorld, whole, Transform.Zero, 1, 4096, CubemapRendering.GGXFilterType.Fast );

			// Started as the envmap scheduler starts one in the game window: no face renders yet
			var before = Pixels( spread );
			bridge.FacesInDrawing = true;
			bridge.SpreadCaptureMs = 0;
			try
			{
				CubemapRendering.Render( scene.SceneWorld, spread, Transform.Zero, 1, 4096, CubemapRendering.GGXFilterType.Fast );
			}
			finally
			{
				bridge.SpreadCaptureMs = -1;
			}

			Assert.IsTrue( bridge.CaptureSpread, "the capture waits for the drawings" );
			CollectionAssert.AreEqual( before, Pixels( spread ), "nothing rendered where the capture started" );

			// The smallest budget renders a face a drawing
			var drawings = 0;
			while ( bridge.CaptureSpread && drawings < 12 )
			{
				bridge.DrawingBudgetMs = 0.001;
				bridge.DrawCaptures();
				drawings++;
			}

			Assert.IsFalse( bridge.CaptureSpread );
			Assert.AreEqual( 6, drawings, "a face a drawing" );
			Assert.IsTrue( bridge.TakeDrawnMs() > 0, "the drawings' time is counted for the scheduler" );

			var expected = Pixels( whole );
			CollectionAssert.AreNotEqual( before, expected, "the whole capture drew something" );
			CollectionAssert.AreEqual( expected, Pixels( spread ), "every face and mip as the whole capture's" );
			Assert.AreSame( scene.SceneWorld, bridge.CaptureFacesWorld );
			return scene.SceneWorld;
		}
		finally
		{
			bridge.FacesInDrawing = false;
			bridge.DrawingBudgetMs = 0;
			scene.Destroy();
		}
	}

	static Texture Cube()
	{
		var cube = Texture.CreateCube( Size, Size, ImageFormat.RGBA16161616F ).AsRenderTarget().WithUAVBinding().WithMips( 7 ).Finish();
		cube.Clear( Color.Blue );
		return cube;
	}

	/// <summary>Every face of every mip, as RGBA16F.</summary>
	static ulong[] Pixels( Texture cube )
	{
		var all = new System.Collections.Generic.List<ulong>();
		for ( int mip = 0; mip < cube.Mips; mip++ )
		{
			var size = Math.Max( 1, Size >> mip );
			var face = new ulong[size * size];
			for ( int slice = 0; slice < 6; slice++ )
			{
				cube.GetPixels( (0, 0, size, size), slice, mip, face.AsSpan(), ImageFormat.RGBA16161616F );
				all.AddRange( face );
			}
		}

		return all.ToArray();
	}
}
