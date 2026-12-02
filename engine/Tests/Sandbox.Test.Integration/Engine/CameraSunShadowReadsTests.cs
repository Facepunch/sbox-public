using Sandbox.Rendering;

namespace EngineTests;

/// <summary>
/// A camera's effects that read the sun's shadows off surfaces, as its view's plan says before Borealis makes its receiver
/// masks (<see cref="SceneCamera.ReadsSunShadowsOffSurfaces"/>): a command list's blit, quad or compute dispatch of a shader that
/// declares <c>BoolAttribute( ReadsSunShadowsOffSurfaces, true )</c> records <see cref="StageInputs.SunShadows"/>, through the
/// render backend's answer for its shader (<see cref="MaterialSunShadows"/>; stood in for here, a test of its own reads real
/// shader files).
/// </summary>
[TestClass, DoNotParallelize]
public class CameraSunShadowReadsTests
{
	[TestMethod]
	public void ACommandListBlitOrDispatchOfADeclaringShaderIsPlanned()
	{
		ThreadSafe.MarkMainThread();
		var resolve = MaterialSunShadows.Resolve;
		var shafts = Material.Create( "light shafts", "shaders/complex.shader" );
		var plain = Material.Create( "plain blit", "shaders/complex.shader" );
		var compute = new ComputeShader( "shaders/passes/frame/downsample_cs.shader" );
		MaterialSunShadows.Resolve = m => m == shafts || m == compute.ComputeMaterial;

		var scene = new Scene();
		using var sceneScope = scene.Push();
		try
		{
			var blitting = scene.CreateObject().Components.Create<CameraComponent>();
			var dispatching = scene.CreateObject().Components.Create<CameraComponent>();
			var other = scene.CreateObject().Components.Create<CameraComponent>();
			foreach ( var c in new[] { blitting, dispatching, other } ) c.EnablePostProcessing = false;

			var blit = new CommandList( "shafts" );
			blit.Blit( shafts );
			blitting.AddCommandList( blit, Stage.AfterTransparent );

			var dispatch = new CommandList( "shafts compute" );
			dispatch.DispatchCompute( compute, 8, 8, 1 );
			dispatching.AddCommandList( dispatch, Stage.AfterOpaque );

			var unrelated = new CommandList( "plain" );
			unrelated.Blit( plain );
			other.AddCommandList( unrelated, Stage.AfterTransparent );

			foreach ( var c in new[] { blitting, dispatching, other } ) c.InitializeRendering();

			IStageContents contents = blitting.SceneCamera;
			Assert.AreEqual( StageInputs.SunShadows, contents.InputsAt( Stage.AfterTransparent, null ) & StageInputs.SunShadows );
			Assert.IsTrue( blitting.SceneCamera.ReadsSunShadowsOffSurfaces, "a blit of a declaring shader" );
			Assert.IsTrue( dispatching.SceneCamera.ReadsSunShadowsOffSurfaces, "a compute dispatch of one" );
			Assert.IsFalse( other.SceneCamera.ReadsSunShadowsOffSurfaces, "a camera whose blit doesn't declare it" );

			// Turned off, the list reads nothing
			blit.Enabled = false;
			Assert.IsFalse( blitting.SceneCamera.ReadsSunShadowsOffSurfaces, "a disabled list" );
		}
		finally
		{
			MaterialSunShadows.Resolve = resolve;
			scene.Destroy();
		}
	}
}
