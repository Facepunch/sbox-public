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
		var second = CaptureBothWays( bridge, new Vector3( -200, 250, 40 ), new Vector3( 0, -300, 120 ) );
		Assert.AreNotSame( first, second );
		Assert.AreSame( second, bridge.CaptureFacesWorld, "the faces are the new world's" );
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

	/// <summary>
	/// <see cref="EnvmapProbe"/> defaults keep <see cref="EnvmapProbe.FacesPerUpdate"/> at 6 and
	/// <see cref="EnvmapProbe.ReprojectStaleFaces"/> enabled, clamp out-of-range values, and always capture all 6 faces
	/// on the probe's initial realtime capture even when <see cref="EnvmapProbe.FacesPerUpdate"/> is smaller than 6.
	/// </summary>
	[TestMethod]
	public void EnvmapProbeDefaultsAndFirstCaptureGuarantee()
	{
		TestGraphics.Require();
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			scene.CreateObject().Components.Create<AmbientLight>().Color = Color.White;
			var box = scene.CreateObject().Components.Create<ModelRenderer>();
			box.Model = Model.Load( "models/dev/box.vmdl" );
			box.MaterialOverride = Material.Load( "materials/dev/primary_white.vmat" );
			box.WorldPosition = new Vector3( 300, 0, 0 );

			var probe = scene.CreateObject().Components.Create<EnvmapProbe>();
			Assert.AreEqual( 6, probe.FacesPerUpdate );
			Assert.IsTrue( probe.ReprojectStaleFaces );
			Assert.IsTrue( probe.ReprojectParallax );

			probe.FacesPerUpdate = 0;
			Assert.AreEqual( 1, probe.FacesPerUpdate );
			probe.FacesPerUpdate = 99;
			Assert.AreEqual( 6, probe.FacesPerUpdate );

			probe.Mode = EnvmapProbe.EnvmapProbeMode.Realtime;
			probe.Resolution = EnvmapProbe.CubemapResolution.Small;
			probe.FacesPerUpdate = 1;
			probe.ReprojectStaleFaces = true;

			scene.GameTick( 1.0 / 60 );
			scene.PreRender();
			scene.PrepareSceneForRendering();
			probe.RenderCubemap();

			var cubemap = scene.SceneWorld.SceneObjects.OfType<SceneCubemap>().Single();
			var dynamicTex = cubemap.Texture;
			Assert.IsNotNull( dynamicTex );
			Assert.AreEqual( 7, dynamicTex.Mips );

			// Initial capture must populate all 6 faces (slice 1 sees the white box at +X, away-facing slice 0 does not) and keep all mips finite across RGB.
			var size = dynamicTex.Width;
			var facePixels = new ulong[size * size];
			dynamicTex.GetPixels( (0, 0, size, size), 1, 0, facePixels.AsSpan(), ImageFormat.RGBA16161616F );
			var center1 = facePixels[size / 2 * size + size / 2];
			var r1 = Channel( center1, 0 );
			var g1 = Channel( center1, 1 );
			var b1 = Channel( center1, 2 );
			Assert.IsTrue( float.IsFinite( r1 ) && r1 > 0.05f && g1 > 0.05f && b1 > 0.05f, $"first capture renders white box in slice 1 even with FacesPerUpdate=1 ({r1}, {g1}, {b1})" );

			dynamicTex.GetPixels( (0, 0, size, size), 0, 0, facePixels.AsSpan(), ImageFormat.RGBA16161616F );
			var r0 = Channel( facePixels[size / 2 * size + size / 2], 0 );
			Assert.IsTrue( float.IsFinite( r0 ) && r0 < r1 * 0.1f, $"away-facing slice 0 does not see the +X box ({r0} vs {r1})" );

			for ( int mip = 0; mip < dynamicTex.Mips; mip++ )
			{
				var mipSize = Math.Max( 1, size >> mip );
				var mipPixels = new ulong[mipSize * mipSize];
				for ( int slice = 0; slice < 6; slice++ )
				{
					dynamicTex.GetPixels( (0, 0, mipSize, mipSize), slice, mip, mipPixels.AsSpan(), ImageFormat.RGBA16161616F );
					AssertRgbFinite( mipPixels, $"mip {mip} slice {slice}" );
					if ( mip > 0 )
						Assert.AreEqual( 1f, Channel( mipPixels[0], 3 ), $"mip {mip} slice {slice} written by filter" );
				}
			}

			// Verify rough mip 3 on slice 1 is brighter than slice 0 across RGB.
			var roughSize = Math.Max( 1, size >> 3 );
			var rough1 = new ulong[roughSize * roughSize];
			var rough0 = new ulong[roughSize * roughSize];
			dynamicTex.GetPixels( (0, 0, roughSize, roughSize), 1, 3, rough1.AsSpan(), ImageFormat.RGBA16161616F );
			dynamicTex.GetPixels( (0, 0, roughSize, roughSize), 0, 3, rough0.AsSpan(), ImageFormat.RGBA16161616F );
			Assert.IsTrue( AverageRgb( rough1 ) > AverageRgb( rough0 ), "slice 1 rough mip reflects the +X box more brightly than slice 0" );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// A spread partial capture (<see cref="CubemapRendering.PartialCaptureOptions"/>) queues only its masked faces
	/// (<see cref="SceneBridge.QueuedFaces"/>), reprojects untouched stale slices using the probe's static parallax bounds,
	/// and keeps every mip finite.
	/// </summary>
	[TestMethod]
	public void SpreadPartialCaptureQueuesMaskedFacesAndReprojectsStaleSlices()
	{
		TestGraphics.Require();
		var bridge = (SceneBridge)Sandbox.Rendering.SceneRenderer.Borealis;
		var scene = new Scene();
		using var scope = scene.Push();
		using var cube = Cube();
		try
		{
			scene.CreateObject().Components.Create<AmbientLight>().Color = Color.White;
			var box = scene.CreateObject().Components.Create<ModelRenderer>();
			box.Model = Model.Load( "models/dev/box.vmdl" );
			box.MaterialOverride = Material.Load( "materials/dev/primary_red.vmat" );
			box.WorldPosition = new Vector3( 350, 150, 0 );
			box.WorldScale = new Vector3( 1, 2, 2 );

			scene.GameTick( 1.0 / 60 );
			scene.PreRender();
			scene.PrepareSceneForRendering();

			var pos0 = Transform.Zero;
			var pos1 = new Transform( new Vector3( 0, 150, 0 ) );
			CubemapRendering.Render( scene.SceneWorld, cube, pos0, 1, 4096, CubemapRendering.GGXFilterType.Fast );

			var initialFace1 = new ulong[Size * Size];
			cube.GetPixels( (0, 0, Size, Size), 1, 0, initialFace1.AsSpan(), ImageFormat.RGBA16161616F );
			var midIdx = Size / 2 * Size + Size / 2;
			var beforeRed = (float)BitConverter.UInt16BitsToHalf( (ushort)(initialFace1[midIdx] & 0xFFFF) );
			Assert.IsTrue( beforeRed < 0.02f, $"initial face 1 center misses off-center box ({beforeRed})" );

			var prevTransforms = CubemapRendering.FaceTransforms.Uniform( pos0.WithScale( -1 ) );
			var partial = new CubemapRendering.PartialCaptureOptions(
				FaceMask: 1u << 0,
				ReprojectStaleFaces: true,
				CurrentCubeTransform: pos1.WithScale( -1 ),
				PrevFaceTransforms: prevTransforms,
				Projection: SceneCubemap.ProjectionMode.Box,
				Bounds: BBox.FromPositionAndSize( 0, 600 ) );

			bridge.FacesInDrawing = true;
			bridge.SpreadCaptureMs = 0;
			try
			{
				CubemapRendering.Render( scene.SceneWorld, cube, pos1, 1, 4096, CubemapRendering.GGXFilterType.Fast, excludeTags: null, renderer: null, partial );
			}
			finally
			{
				bridge.SpreadCaptureMs = -1;
			}

			Assert.AreEqual( 1, bridge.QueuedFaces, "only 1 masked face queued for spread capture" );
			bridge.DrawingBudgetMs = 10000;
			bridge.DrawCaptures();
			Assert.IsFalse( bridge.CaptureSpread );

			var reprojectedFace1 = new ulong[Size * Size];
			cube.GetPixels( (0, 0, Size, Size), 1, 0, reprojectedFace1.AsSpan(), ImageFormat.RGBA16161616F );
			var afterRed = (float)BitConverter.UInt16BitsToHalf( (ushort)(reprojectedFace1[midIdx] & 0xFFFF) );
			Assert.IsTrue( afterRed > 0.05f, $"stale face 1 center reprojects red box into view ({afterRed})" );

			AssertRgbFinite( Pixels( cube ), "all mips/faces remain finite" );
		}
		finally
		{
			bridge.FacesInDrawing = false;
			bridge.DrawingBudgetMs = 0;
			scene.Destroy();
		}
	}

	/// <summary>
	/// Consecutive partial updates on a moving <see cref="EnvmapProbe"/> with <see cref="EnvmapProbe.ReprojectStaleFaces"/>
	/// update all stored face poses after each pass so stale faces reproject by single deltas without compounding drift.
	/// </summary>
	[TestMethod]
	public void EnvmapProbeMultiFrameMovingReprojectionDoesNotCompoundParallax()
	{
		TestGraphics.Require();
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			scene.CreateObject().Components.Create<AmbientLight>().Color = Color.White;
			// box.vmdl is 50x50x50; at (150, -350, 0) with scale (2, 1, 2) its +Y face sits at Y = -325, X in [100, 200].
			var box = scene.CreateObject().Components.Create<ModelRenderer>();
			box.Model = Model.Load( "models/dev/box.vmdl" );
			box.MaterialOverride = Material.Load( "materials/dev/primary_red.vmat" );
			box.WorldPosition = new Vector3( 150, -350, 0 );
			box.WorldScale = new Vector3( 2, 1, 2 );

			var probe = scene.CreateObject().Components.Create<EnvmapProbe>();
			probe.Mode = EnvmapProbe.EnvmapProbeMode.Realtime;
			probe.UpdateStrategy = EnvmapProbe.CubemapDynamicUpdate.EveryFrame;
			probe.Resolution = EnvmapProbe.CubemapResolution.Small;
			probe.Projection = SceneCubemap.ProjectionMode.Box;
			probe.Bounds = BBox.FromPositionAndSize( 0, 600 );
			probe.FacesPerUpdate = 1;
			probe.ReprojectStaleFaces = true;
			probe.WorldPosition = Vector3.Zero;

			scene.GameTick( 1.0 / 60 );
			scene.PreRender();
			scene.PrepareSceneForRendering();

			// Initial full capture at (0,0,0): face 2 (-Y) misses X=[100,200].
			probe.RenderCubemap();

			var dynamicTex = scene.SceneWorld.SceneObjects.OfType<SceneCubemap>().Single().Texture;
			var size = dynamicTex.Width;
			var midIdx = size / 2 * size + size / 2;
			var pixels = new ulong[size * size];

			dynamicTex.GetPixels( (0, 0, size, size), 2, 0, pixels.AsSpan(), ImageFormat.RGBA16161616F );
			var r0 = (float)BitConverter.UInt16BitsToHalf( (ushort)(pixels[midIdx] & 0xFFFF) );
			Assert.IsTrue( r0 < 0.02f, $"initial face 2 center misses box ({r0})" );

			// Partial move 1 (renders face 0, reprojects face 2) then move 2 (renders face 1, reprojects face 2 again).
			probe.WorldPosition = new Vector3( 75, 0, 0 );
			probe.RenderCubemap();

			probe.WorldPosition = new Vector3( 150, 0, 0 );
			probe.RenderCubemap();

			dynamicTex.GetPixels( (0, 0, size, size), 2, 0, pixels.AsSpan(), ImageFormat.RGBA16161616F );
			AssertRgbFinite( pixels, "face 2 after multi-frame move" );
			var r2 = Channel( pixels[midIdx], 0 );
			Assert.IsTrue( r2 > 0.05f, $"face 2 tracks (150,0,0) without compounding overshoot ({r2})" );
		}
		finally
		{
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

	static float Channel( ulong pixel, int index ) => (float)BitConverter.UInt16BitsToHalf( (ushort)((pixel >> (index * 16)) & 0xFFFF) );

	static void AssertRgbFinite( ReadOnlySpan<ulong> pixels, string label )
	{
		for ( int i = 0; i < pixels.Length; i++ )
		{
			var p = pixels[i];
			Assert.IsTrue( float.IsFinite( Channel( p, 0 ) ) && float.IsFinite( Channel( p, 1 ) ) && float.IsFinite( Channel( p, 2 ) ), $"{label} texel {i} RGB finite" );
		}
	}

	static double AverageRgb( ReadOnlySpan<ulong> pixels )
	{
		double sum = 0;
		for ( int i = 0; i < pixels.Length; i++ )
		{
			var p = pixels[i];
			sum += Channel( p, 0 ) + Channel( p, 1 ) + Channel( p, 2 );
		}
		return sum / (pixels.Length * 3.0);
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
