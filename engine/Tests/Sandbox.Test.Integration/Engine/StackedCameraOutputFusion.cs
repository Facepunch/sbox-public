using System;
using Sandbox.Rendering;

namespace EngineTests;

/// <summary>
/// A camera that blends over the cameras before it (no colour clear, a view model's) draws its post processing over what
/// they drew too, whether the output copy draws its first run (the uber post shader's output mode) or the run draws in its
/// stage: the same pixels.
/// </summary>
[TestClass]
[DoNotParallelize]
public class StackedCameraOutputFusionTests
{
	const int Size = 32;

	/// <summary>
	/// A background camera clears an empty scene to one colour; a camera over it, drawing nothing, desaturates in its
	/// AfterPostProcess stage. The output copy took that run into its own draw of the front camera's frame alone, so the
	/// background kept its colour. The reference is the same view with the output copy's uber post draw off
	/// (<see cref="PostProcessSystem.UberOutput"/>): the run draws in its stage over the composited output, the gray of the
	/// background's value.
	/// </summary>
	[TestMethod]
	public void FusedAndUnfusedStackedCamerasMatch()
	{
		TestGraphics.Require();
		var oldEnable = PostProcessSystem.EnablePostProcess;
		var oldUber = PostProcessSystem.UberOutput;
		PostProcessSystem.EnablePostProcess = true;
		var scene = new Scene();
		using var scope = scene.Push();
		using var target = Texture.CreateRenderTarget().WithSize( Size, Size ).WithFormat( ImageFormat.RGBA8888 ).Create( "stacked cameras" );
		try
		{
			var back = scene.CreateObject().Components.Create<CameraComponent>();
			back.BackgroundColor = new Color( 0.8f, 0.3f, 0.1f );
			back.ClearFlags = ClearFlags.All;

			var front = scene.CreateObject().Components.Create<CameraComponent>();
			front.ClearFlags = ClearFlags.Depth | ClearFlags.Stencil;
			front.Priority = back.Priority + 1;
			front.GameObject.Components.Create<ColorAdjustments>().Saturation = 0;

			Color32 Render( bool uber, bool withFront = true )
			{
				PostProcessSystem.UberOutput = uber;
				Application.FrameCount++;
				scene.GameTick( 1.0 / 60 );
				scene.PreRender();
				var setup = new ViewSetup { EnablePostprocessing = true, EnableUI = false, EnableDebugOverlays = false };
				Assert.IsTrue( back.RenderToTexture( target, setup ) );
				if ( withFront ) Assert.IsTrue( front.RenderToTexture( target, setup ) );
				Graphics.FlushGPU();
				return target.GetPixels()[Size / 2 * Size + Size / 2];
			}

			var background = Render( uber: true, withFront: false );
			var unfused = Render( uber: false );
			var fused = Render( uber: true );

			Assert.IsTrue( background.r > background.g + 40 && background.g > background.b + 20, $"the background camera's colour: {background}" );
			Assert.IsTrue( Math.Abs( unfused.r - unfused.g ) <= 2 && Math.Abs( unfused.g - unfused.b ) <= 2, $"the front camera's run desaturates the background it draws over: {unfused}" );
			// Saturation 0 at full brightness keeps the HSV value: the background's largest channel, in all three (a camera that
			// drew its own background instead, or black, makes another gray)
			Assert.IsTrue( Math.Abs( unfused.r - background.r ) <= 2 && Math.Abs( unfused.g - background.r ) <= 2 && Math.Abs( unfused.b - background.r ) <= 2,
				$"the background {background}'s value, desaturated: {unfused}" );
			Assert.IsTrue( Math.Abs( fused.r - unfused.r ) <= 2 && Math.Abs( fused.g - unfused.g ) <= 2 && Math.Abs( fused.b - unfused.b ) <= 2 && Math.Abs( fused.a - unfused.a ) <= 2,
				$"fused {fused}, unfused {unfused}" );
		}
		finally
		{
			PostProcessSystem.EnablePostProcess = oldEnable;
			PostProcessSystem.UberOutput = oldUber;
			scene.Destroy();
		}
	}
}
