namespace EngineTests;

/// <summary>
/// Pooled targets keep their pixels. Game code asking for the same size and name must not be handed
/// one the menu UI or a screenshot drew into.
/// </summary>
[TestClass]
public class RenderTargetPoolIsolationTest
{
	[TestMethod]
	public void PublicRequestsNeverGetEngineTargets()
	{
		var engine = RenderTarget.GetEngineTemporary( 64, 64, ImageFormat.RGBA8888, ImageFormat.None, targetName: "FrameBufferCopyTexture" );
		RenderTarget.EndOfFrame();

		var game = RenderTarget.GetTemporary( 64, 64, ImageFormat.RGBA8888, ImageFormat.None, targetName: "FrameBufferCopyTexture" );
		RenderTarget.EndOfFrame();

		var engineAgain = RenderTarget.GetEngineTemporary( 64, 64, ImageFormat.RGBA8888, ImageFormat.None, targetName: "FrameBufferCopyTexture" );
		RenderTarget.EndOfFrame();

		Assert.AreNotSame( engine, game );
		Assert.AreSame( engine, engineAgain, "Engine requests still reuse their own targets" );
	}

	[TestMethod]
	public void NonMatchingDescriptorsNeverReuseATarget()
	{
		const string name = "DescriptorEquality";
		var original = RenderTarget.GetTemporary( 64, 32, ImageFormat.RGBA8888, ImageFormat.None, targetName: name );
		original.Dispose();
		using var otherWidth = RenderTarget.GetTemporary( 32, 32, ImageFormat.RGBA8888, ImageFormat.None, targetName: name );
		using var otherFormat = RenderTarget.GetTemporary( 64, 32, ImageFormat.R16F, ImageFormat.None, targetName: name );
		using var matching = RenderTarget.GetTemporary( 64, 32, ImageFormat.RGBA8888, ImageFormat.None, targetName: name );
		Assert.AreNotSame( original, otherWidth );
		Assert.AreNotSame( original, otherFormat );
		Assert.AreSame( original, matching );
	}

	[TestMethod]
	public void CaptureTargetsOutliveOrdinaryFrameTemporaries()
	{
		const string name = "CaptureLifetime";
		var capture = RenderTarget.GetCaptureTemporary( 64, 32, ImageFormat.RGBA8888, ImageFormat.None, name );
		using var ordinary = RenderTarget.GetTemporary( 64, 32, ImageFormat.RGBA8888, ImageFormat.None, targetName: name );
		Assert.AreNotSame( capture, ordinary );

		for ( int i = 0; i < 8; i++ ) RenderTarget.EndOfFrame();
		using var again = RenderTarget.GetCaptureTemporary( 64, 32, ImageFormat.RGBA8888, ImageFormat.None, name );
		Assert.AreSame( capture, again );
		Assert.IsNull( ordinary.ColorTarget );
	}

	struct SeesEverything : Sandbox.Rendering.PlanarReflections.IVisibility
	{
		public bool Sees( in BBox bounds ) => true;
	}

	static RenderTarget PlanReflection( SceneCamera camera, Vector2 viewport )
	{
		var eye = new Transform( new Vector3( 0, 0, 100 ), Rotation.From( 30, 0, 0 ) );
		Assert.IsTrue( Sandbox.Rendering.PlanarReflections.Plan( camera, eye, 60, viewport.x / viewport.y, 1, 1000, viewport, new SeesEverything(), out var reflection ) );
		return reflection.Target;
	}

	/// <summary>
	/// Two cameras get planar reflections at their own viewport sizes. One camera resizes while the other skips a frame:
	/// the resized camera's old-size target is released at the end of that frame, and the skipping camera reuses its
	/// still-allocated target when it draws again.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void CameraResizeReleasesOnlyItsOldReflectionTarget()
	{
		ThreadSafe.MarkMainThread();
		var world = new SceneWorld();
		var plane = new SceneReflectionPlane( world );
		try
		{
			plane.Update( new Transform( Vector3.Zero ), Vector2.Zero, true, 0, 1, "" );
			using var resizing = new SceneCamera( "resizing" ) { World = world };
			using var skipping = new SceneCamera( "skipping" ) { World = world };
			RenderTarget.EndOfFrame();

			var before = PlanReflection( resizing, new Vector2( 64, 32 ) );
			var kept = PlanReflection( skipping, new Vector2( 32, 32 ) );
			RenderTarget.EndOfFrame();

			// The first camera resizes; the second draws nothing this frame
			var after = PlanReflection( resizing, new Vector2( 48, 32 ) );
			RenderTarget.EndOfFrame();

			Assert.AreNotSame( before, after );
			Assert.IsNull( before.ColorTarget, "the resized camera's old-size reflection target is released" );
			Assert.IsNotNull( kept.ColorTarget, "a camera that skipped a frame keeps its target for the idle lifetime" );

			var keptAgain = PlanReflection( skipping, new Vector2( 32, 32 ) );
			RenderTarget.EndOfFrame();

			Assert.AreSame( kept, keptAgain, "the skipping camera reuses its target" );
			Assert.IsNotNull( keptAgain.ColorTarget );
			Assert.IsNotNull( after.ColorTarget, "the resized camera's current target stays warm" );
		}
		finally
		{
			plane.Delete();
			world.Delete();
		}
	}

	/// <summary>
	/// One camera takes two planar reflection targets at the same viewport size, then takes only one the next frame.
	/// Nothing was resized, so the target it skipped keeps its idle lifetime and is reused when the camera takes two again.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void SameSizeReflectionTargetSurvivesASkippedFrame()
	{
		ThreadSafe.MarkMainThread();
		var world = new SceneWorld();
		var plane = new SceneReflectionPlane( world );
		try
		{
			plane.Update( new Transform( Vector3.Zero ), Vector2.Zero, true, 0, 1, "" );
			using var camera = new SceneCamera( "same size" ) { World = world };
			RenderTarget.EndOfFrame();

			var viewport = new Vector2( 40, 24 );
			var first = PlanReflection( camera, viewport );
			var second = PlanReflection( camera, viewport );
			RenderTarget.EndOfFrame();
			Assert.AreNotSame( first, second );

			// Only one reflection this frame, at the same size
			var only = PlanReflection( camera, viewport );
			RenderTarget.EndOfFrame();

			Assert.AreSame( first, only );
			Assert.IsNotNull( second.ColorTarget, "a same-size target that skipped a frame is not treated as superseded" );

			var firstAgain = PlanReflection( camera, viewport );
			var secondAgain = PlanReflection( camera, viewport );
			RenderTarget.EndOfFrame();

			Assert.AreSame( first, firstAgain );
			Assert.AreSame( second, secondAgain, "the skipped target is reused, not reallocated" );
			Assert.IsNotNull( secondAgain.ColorTarget );
		}
		finally
		{
			plane.Delete();
			world.Delete();
		}
	}

	/// <summary>
	/// A camera at an unchanged viewport reflects in planes with different downsample factors on alternate frames, so
	/// its target size changes without the viewport resizing. The target at the original size isn't released and is
	/// reused when the original downsample comes back.
	/// </summary>
	[TestMethod]
	[DoNotParallelize]
	public void DownsampleChangeAtFixedViewportKeepsReflectionTarget()
	{
		ThreadSafe.MarkMainThread();
		var world = new SceneWorld();
		var plane = new SceneReflectionPlane( world );
		try
		{
			plane.Update( new Transform( Vector3.Zero ), Vector2.Zero, true, 0, 1, "" );
			using var camera = new SceneCamera( "downsample" ) { World = world };
			RenderTarget.EndOfFrame();

			var viewport = new Vector2( 64, 32 );
			var full = PlanReflection( camera, viewport );
			RenderTarget.EndOfFrame();

			plane.Update( new Transform( Vector3.Zero ), Vector2.Zero, true, 0, 2, "" );
			var half = PlanReflection( camera, viewport );
			RenderTarget.EndOfFrame();

			Assert.AreNotSame( full, half );
			Assert.AreEqual( 64, full.Width );
			Assert.AreEqual( 32, half.Width );
			Assert.IsNotNull( full.ColorTarget, "a downsample change at the same viewport doesn't release the original target" );

			plane.Update( new Transform( Vector3.Zero ), Vector2.Zero, true, 0, 1, "" );
			var fullAgain = PlanReflection( camera, viewport );
			RenderTarget.EndOfFrame();

			Assert.AreSame( full, fullAgain, "the original target is reused, not reallocated" );
			Assert.IsNotNull( fullAgain.ColorTarget );
			Assert.IsNotNull( half.ColorTarget, "the other downsample's target also stays reusable" );
		}
		finally
		{
			plane.Delete();
			world.Delete();
		}
	}
}
