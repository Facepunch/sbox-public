using Sandbox.VR;
using Sandbox.VR.OpenXR;

namespace Sandbox.Rendering.Bridge;

internal sealed partial class SceneBridge
{
	// Each eye's view state is its own (TAA and exposure history, culling), found again by this hash
	const int LeftEyeViewHash = 0x56524c45;
	const int RightEyeViewHash = 0x56525245;

	// The mirror's copy, drawn on the render thread only
	Texture mirrorSource;
	RenderAttributes mirrorAttributes;
	Action drawMirror;

	/// <summary>
	/// A camera targeting the headset's eyes while VR runs (<see cref="SceneCamera.TargetEye"/>), as native's
	/// <c>CCameraRenderer::RenderStereo</c> drew one: in a frame of the runtime, each eye renders the camera from its own pose
	/// and field of view into its target, both are submitted, and the left eye is shown in the camera's part of the window.
	/// False, with nothing drawn, when the camera doesn't target the headset, the session isn't running or the runtime doesn't
	/// show the frame: it renders as usual.
	/// </summary>
	unsafe bool RenderStereo( SceneCamera camera, Vector2? size, in ViewSetup setup )
	{
		if ( camera.TargetEye == StereoTargetEye.None || !camera.WantsStereoSubmit || !VRSystem.IsActive ) return false;
		if ( Gpu is null || !camera.World.IsValid() ) return false;
		if ( !VRSystem.BeginFrame( out var frame ) ) return false;

		var views = stackalloc XrCompositionLayerProjectionView[2];
		var submitted = false;
		try
		{
			// A frame the runtime doesn't show (not visible yet, another app in front) still ends; the camera draws as usual
			if ( !frame.ShouldRender || !VRSystem.PrepareEyes() ) return false;

			var left = VRSystem.EyeTarget( VREye.Left );
			var right = VRSystem.EyeTarget( VREye.Right );
			RenderEye( camera, setup, frame.Views, VREye.Left, left );
			RenderEye( camera, setup, frame.Views, VREye.Right, right );

			submitted = VRSystem.SubmitEyes( frame, views );

			if ( BorealisVulkanWindow.Drawing is { } window ) Mirror( window, camera, size, left );
		}
		finally
		{
			VRSystem.EndFrame( frame, submitted ? views : null );
		}

		return true;
	}

	void RenderEye( SceneCamera camera, in ViewSetup setup, in VRSystem.FrameViews views, VREye eye, Texture target )
	{
		var view = eye == VREye.Left ? views.Left : views.Right;
		var head = VRSystem.HeadFromEyes( views.Left.Transform, views.Right.Transform );
		var cameraTransform = setup.Transform ?? new Transform( camera.Position, camera.Rotation );
		var zNear = setup.ZNear ?? camera.ZNear;
		var zFar = setup.ZFar ?? camera.ZFar;

		var eyeSetup = setup;
		eyeSetup.Transform = VRSystem.EyeTransform( cameraTransform, head, view.Transform, VRSystem.WorldScale );
		eyeSetup.ProjectionMatrix = VRSystem.GetProjectionMatrix( view.Fov, zNear, zFar );
		eyeSetup.FieldOfView = VRSystem.HorizontalFieldOfView( view.Fov );
		eyeSetup.ZNear = zNear;
		eyeSetup.ZFar = zFar;
		eyeSetup.ViewHash = setup.ViewHash ^ (eye == VREye.Left ? LeftEyeViewHash : RightEyeViewHash);

		// Screen UI has no place in an eye: world panels draw in both, as part of the scene
		eyeSetup.EnableUI = false;

		RenderToTexture( camera, target, null, eyeSetup );
	}

	/// <summary>The left eye in the camera's part of the window, as native's stereo renderer mirrored it.</summary>
	void Mirror( BorealisVulkanWindow window, SceneCamera camera, Vector2? size, Texture eye )
	{
		var renderSize = size ?? window.Size;
		var viewport = PixelViewport( camera, renderSize );
		if ( viewport.Width < 1 || viewport.Height < 1 ) return;

		copyMaterial ??= Material.FromShader( "shaders/passes/frame/copytexture.shader" );
		Output.View ??= new BorealisVulkanView( Gpu );
		gpuView.Target = OutputTarget( window.Target );
		gpuView.Viewport = viewport;

		mirrorSource = eye;
		try
		{
			window.Draw( gpuView, drawMirror ??= DrawMirror );
		}
		finally
		{
			mirrorSource = null;
		}
	}

	void DrawMirror()
	{
		var attributes = mirrorAttributes ??= RenderAttributes.CreateManaged();
		attributes.Set( CopySource, mirrorSource );
		attributes.Set( FlipXName, false );
		attributes.Set( FlipYName, false );

		// The eye's 8-bit target is sampled decoded, and the window's target is bound linear: the copy encodes again
		attributes.SetCombo( SrgbTransfer, 1 );
		attributes.SetCombo( OverName, 0 );
		Graphics.Blit( copyMaterial, attributes );
	}
}
