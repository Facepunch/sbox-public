using Borealis;
using Borealis.Gpu;
using BorealisTests.Headless;
using static BorealisTests.TestScenes;

namespace BorealisTests;

/// <summary>
/// The sun shadow views' receiver masks (<see cref="Borealis.Shadows.ShadowReceiverMasks"/>): made from the main view's depth
/// each frame and read by the shadow views' culls, unless something reads the sun's shadows away from the surfaces that
/// depth holds. A camera's effect declares that through its shader, which the view's plan carries
/// (<see cref="IRenderStages.ReadsSunShadowsOffSurfaces"/>); a declaring dispatch the plan didn't see counts on the device
/// (<see cref="GpuDevice.OffSurfaceSunReads"/>).
/// </summary>
// The device counts unplanned reads and its dispatch hooks for every render system
[TestClass]
[DoNotParallelize]
public class ShadowReceiverMaskTests
{
	const string MaskShader = "shaders/passes/gpu_driven/borealis_shadow_receivers_cs.shader";

	static HeadlessDevice Device => HeadlessRenderHost.Headless;

	/// <summary>
	/// A camera with an effect after the opaque pass that dispatches its material while <see cref="Runs"/>, and whose plan says it
	/// reads the sun's shadows off surfaces while <see cref="Declares"/> (its command lists recorded a declaring shader).
	/// </summary>
	sealed class EffectStages( GpuMaterial effect ) : IRenderStages
	{
		public bool Runs, Declares;

		public void Render( RenderStage stage, in StageTarget target )
		{
			if ( Runs && stage == RenderStage.AfterOpaque ) target.Context.Dispatch( effect, 8, 8, 1 );
		}

		public bool ReadsSunShadowsOffSurfaces => Declares;
	}

	/// <summary>A shadow caster drawn by code, which keeps the shadow layer's recording on the main thread.</summary>
	sealed class ShadowCustom : CustomObject
	{
		public ShadowCustom( Vector3 position )
		{
			LocalBounds = UnitBox;
			Transform = new Transform( position );
			IsOpaque = true;
			CastShadows = true;
		}

		internal override void Render( GpuContext context, ViewPass view, MeshLayer layer ) { }
	}

	static RenderWorld Boxes( GpuMaterial material )
	{
		var mesh = new RenderMesh( new HeadlessMesh( "box" ), UnitBox, [[new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, material )]] );
		var world = new RenderWorld();
		for ( int i = 0; i < 3; i++ )
			world.Add( new MeshObject( mesh, new Transform( new Vector3( 30, i * 3 - 3, 0 ) ) ) );
		return world;
	}

	/// <summary>Render a frame; whether it made the receiver masks from the depth, as the masks' culls then read them.</summary>
	static bool MadeMasks( RenderSystem system, RenderWorld world, ViewTarget target, IRenderStages stages )
	{
		using var frame = Device.Capture();
		RenderHost.Current.NextFrame();
		system.Render( world, LookingDownX(), target, stages );
		return frame.Commands.Any( c => c.Op == GpuOp.Dispatch && c.Material is HeadlessMaterial { Shader: MaskShader } );
	}

	/// <summary>
	/// An effect the camera's plan declares keeps every caster from its first frame: the plan is read before the masks. It
	/// needs no hold: an effect that comes back after an idle stretch keeps them on its first frame again. A second camera,
	/// whose plan doesn't declare it, keeps its masks throughout.
	/// </summary>
	[TestMethod]
	public void AnEffectTheCameraDeclaresKeepsEveryCasterFromItsFirstFrame()
	{
		using var material = new HeadlessMaterial( "box", "complex" );
		using var effect = new HeadlessMaterial( "shafts", "shaders/test_light_shafts_cs.shader" );
		var world = Boxes( material );
		using var target = ViewTarget.Create( new Vector2Int( 640, 480 ) );
		using var otherTarget = ViewTarget.Create( new Vector2Int( 640, 480 ) );
		using var system = new RenderSystem();
		using var other = new RenderSystem();
		var stages = new EffectStages( effect );
		var otherStages = new EffectStages( effect );

		Assert.IsTrue( MadeMasks( system, world, target, stages ), "no effect" );

		(stages.Runs, stages.Declares) = (true, true);
		for ( int i = 0; i < 3; i++ )
		{
			Assert.IsFalse( MadeMasks( system, world, target, stages ), $"frame {i} of the effect, its first included" );
			Assert.IsTrue( MadeMasks( other, world, otherTarget, otherStages ), $"the other camera, frame {i}" );
		}

		(stages.Runs, stages.Declares) = (false, false);
		Assert.IsTrue( MadeMasks( system, world, target, stages ), "the frame after the effect stops" );
		for ( int i = 0; i < 6; i++ ) Assert.IsTrue( MadeMasks( system, world, target, stages ), $"idle frame {i}" );

		// Back after the idle stretch, as an effect that runs now and then
		(stages.Runs, stages.Declares) = (true, true);
		Assert.IsFalse( MadeMasks( system, world, target, stages ), "its first frame after the idle stretch" );
		Assert.IsTrue( MadeMasks( other, world, otherTarget, otherStages ), "the other camera meanwhile" );
	}

	/// <summary>
	/// A declaring dispatch the plan didn't see (a render-thread hook's) counts on the device: the masks of the frames after it
	/// keep every caster, for <see cref="Borealis.Shadows.ShadowReceiverMasks.EffectHoldFrames"/> after the last, then come back.
	/// </summary>
	[TestMethod]
	public void AnUnplannedDeclaringDispatchKeepsEveryCasterForAFewFrames()
	{
		using var material = new HeadlessMaterial( "box", "complex" );
		using var effect = new HeadlessMaterial( "shafts", "shaders/test_light_shafts_cs.shader" ) { SunShadowsOffSurfaces = true };
		var world = Boxes( material );
		using var target = ViewTarget.Create( new Vector2Int( 640, 480 ) );
		using var system = new RenderSystem();
		var stages = new EffectStages( effect );

		Assert.IsTrue( MadeMasks( system, world, target, stages ), "no effect reads the sun's shadows" );

		// It records after the masks: its first frame's were made, the next frames' aren't
		stages.Runs = true;
		Assert.IsTrue( MadeMasks( system, world, target, stages ), "the unplanned effect's first frame" );
		for ( int i = 0; i < 5; i++ )
		{
			Assert.IsFalse( MadeMasks( system, world, target, stages ), $"frame {i} after the effect began" );
			Assert.IsTrue( system.ReadsSunShadowsOffSurfaces );
		}

		stages.Runs = false;
		var off = 0;
		while ( !MadeMasks( system, world, target, stages ) && off < 20 ) off++;
		Assert.AreEqual( Borealis.Shadows.ShadowReceiverMasks.EffectHoldFrames, off, "frames held after the effect's last" );
		Assert.IsFalse( system.ReadsSunShadowsOffSurfaces );
	}

	/// <summary>An effect whose shader doesn't declare it leaves the masks alone.</summary>
	[TestMethod]
	public void AnEffectThatDoesNotDeclareItLeavesTheMasks()
	{
		using var material = new HeadlessMaterial( "box", "complex" );
		using var effect = new HeadlessMaterial( "blur", "shaders/test_blur_cs.shader" );
		var world = Boxes( material );
		using var target = ViewTarget.Create( new Vector2Int( 640, 480 ) );
		using var system = new RenderSystem();
		var stages = new EffectStages( effect ) { Runs = true };

		for ( int i = 0; i < 4; i++ )
			Assert.IsTrue( MadeMasks( system, world, target, stages ), $"frame {i}" );
	}

	/// <summary>
	/// A custom shadow caster records the shadow layer on the main thread (it reads untracked), and the layer still reads the
	/// masks: the mask layer, which also dispatches the resident culls it draws from, stays in the frame.
	/// </summary>
	[TestMethod]
	public void ACustomCasterKeepsTheMaskLayer()
	{
		using var material = new HeadlessMaterial( "box", "complex" );
		var world = Boxes( material );
		world.Add( new ShadowCustom( new Vector3( 30, 6, 0 ) ) );
		using var target = ViewTarget.Create( new Vector2Int( 640, 480 ) );
		using var system = new RenderSystem();

		for ( int i = 0; i < 2; i++ )
			Assert.IsTrue( MadeMasks( system, world, target, null ), $"frame {i}" );
	}

	/// <summary>
	/// When the mask shader can't dispatch (not there, its variant not made), the masks the culls read keep every caster:
	/// they're uploaded again with culling off, rather than read empty as if no receiver were visible.
	/// </summary>
	[TestMethod]
	public void MasksWhoseShaderDoesNotDispatchCullNothing()
	{
		using var material = new HeadlessMaterial( "box", "complex" );
		var world = Boxes( material );
		using var target = ViewTarget.Create( new Vector2Int( 640, 480 ) );
		using var system = new RenderSystem();

		MadeMasks( system, world, target, null );
		Assert.IsTrue( system.ShadowMaps.ReceiverMasks is { Count: > 0, AnyCulls: true }, "masks that cull, once dispatched" );

		Device.DispatchFails = m => m is HeadlessMaterial { Shader: MaskShader };
		try
		{
			MadeMasks( system, world, target, null );
			Assert.IsTrue( system.ShadowMaps.ReceiverMasks.Count > 0 );
			Assert.IsFalse( system.ShadowMaps.ReceiverMasks.AnyCulls, "no mask culls when nothing marked it" );
		}
		finally
		{
			Device.DispatchFails = null;
		}
	}

	/// <summary>
	/// A camera drawn into part of its target (the right half, split screen) reads its own pixels of the depth: the mask
	/// dispatch is told where its viewport starts, over a viewport-sized grid.
	/// </summary>
	[TestMethod]
	public void AnOffsetViewportReadsItsOwnDepth()
	{
		using var material = new HeadlessMaterial( "box", "complex" );
		var world = Boxes( material );
		using var target = ViewTarget.Create( new Vector2Int( 640, 480 ) );
		using var system = new RenderSystem();
		var view = LookingDownX();
		view.Viewport = new Rect( 320, 0, 320, 480 );

		object origin = null;
		Device.Dispatched = ( m, p ) =>
		{
			if ( m is HeadlessMaterial { Shader: MaskShader } && p is HeadlessParameters parameters ) origin = parameters.Get( "ReceiverOrigin" );
		};
		try
		{
			using var frame = Device.Capture();
			RenderHost.Current.NextFrame();
			system.Render( world, view, target, null );
			var dispatch = frame.Commands.First( c => c.Op == GpuOp.Dispatch && c.Material is HeadlessMaterial { Shader: MaskShader } );
			Assert.AreEqual( (320, 480, 1), dispatch.Threads, "a thread a pixel of the viewport" );
		}
		finally
		{
			Device.Dispatched = null;
		}

		Assert.AreEqual( new Vector4( 320, 0, 0, 0 ), origin, "the viewport's corner in the depth target" );
	}
}
