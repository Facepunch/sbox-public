using Sandbox.VR;
using Sandbox.VR.OpenXR;

namespace Sandbox.Rendering.Bridge;

internal sealed partial class SceneBridge
{
	// Each eye's view state is its own (exposure history, culling), found again by this hash; the head's is the view the
	// eyes' sun cascades are fit to
	const int LeftEyeViewHash = 0x56524c45;
	const int RightEyeViewHash = 0x56525245;
	const int HeadViewHash = 0x56524844;

	// The eyes' depth for the compositor, written from each eye's frame on the render thread
	Material eyeDepthMaterial;
	RenderAttributes eyeDepthAttributes;
	Texture eyeDepthScratch;

	// The mirror's copy, drawn on the render thread only
	Texture mirrorSource;
	RenderAttributes mirrorAttributes;
	Action drawMirror;

	/// <summary>
	/// What a headset's two eyes share while they render, on the render thread: the head, its view for the sun's cascades,
	/// the first eye's exposure for the second.
	/// </summary>
	sealed class StereoState
	{
		public SceneCamera Camera;
		public int LeftHash, RightHash;

		/// <summary>The head in the world: the camera, which a game puts there.</summary>
		public Transform Head;

		/// <summary>The head seeing what both eyes see, the size of an eye.</summary>
		public ViewSetup HeadSetup;
		public Vector2 EyeSize;
		public bool HeadViewFilled;

		public float ReflectionScale;

		/// <summary>The exposure the first eye metered, which the second takes.</summary>
		public Borealis.Backend.AutoExposure MeteredExposure;
		public Borealis.Backend.AutoExposure SharedExposure;
	}

	readonly StereoState stereoState = new();
	readonly Borealis.RenderView stereoHeadView = new();

	/// <summary>Set while a stereo camera's eyes render.</summary>
	StereoState stereo;

	/// <summary>The eyes' shared state, for a render of one of them; null for anything else (a texture a stage renders meanwhile).</summary>
	StereoState StereoOf( SceneCamera camera, in ViewSetup setup )
	{
		if ( stereo is not { } s || s.Camera != camera ) return null;
		return setup.ViewHash == s.LeftHash || setup.ViewHash == s.RightHash ? s : null;
	}

	/// <summary>
	/// A camera targeting the headset's eyes while VR runs (<see cref="SceneCamera.TargetEye"/>), as native's
	/// <c>CCameraRenderer::RenderStereo</c> drew one: in the runtime's frame, each eye renders the camera from its own pose
	/// and field of view into its target, both are submitted, and the left eye is shown in the camera's part of the window.
	/// False, with nothing drawn, when the camera doesn't target the headset, the session isn't running or the runtime doesn't
	/// show the frame: it renders as usual.
	/// </summary>
	unsafe bool RenderStereo( SceneCamera camera, Vector2? size, in ViewSetup setup )
	{
		if ( camera.TargetEye == StereoTargetEye.None || !camera.WantsStereoSubmit || !VRSystem.IsActive ) return false;
		if ( Gpu is null || !camera.World.IsValid() ) return false;

		// The frame thread's idle frames (a load) keep off the frame while the eyes draw into it
		lock ( VRSystem.RenderFrameLock )
		{
			// A frame the runtime doesn't show (not visible yet, another app in front) ends empty at the next sync; the camera
			// draws as usual
			if ( !VRSystem.TakeStereoFrame( out var game ) || !VRSystem.PrepareEyes() ) return false;

			// The eyes as late as can be; the head the game placed the camera at stays the game's
			var eyes = VRSystem.LatchViews( game );

			var views = stackalloc XrCompositionLayerProjectionView[2];
			var depths = stackalloc XrCompositionLayerDepthInfoKHR[2];
			var submitted = false;
			try
			{
				var left = VRSystem.EyeTarget( VREye.Left );
				var right = VRSystem.EyeTarget( VREye.Right );

				BeginStereo( camera, setup, eyes, left.Size );
				try
				{
					RenderEye( camera, setup, game, eyes, VREye.Left, left );
					stereoState.SharedExposure = stereoState.MeteredExposure;
					RenderEye( camera, setup, game, eyes, VREye.Right, right );
				}
				finally
				{
					stereo = null;
				}

				submitted = VRSystem.SubmitEyes( eyes, views, depths, setup.ZNear ?? camera.ZNear, setup.ZFar ?? camera.ZFar );

				if ( BorealisVulkanWindow.Drawing is { } window ) Mirror( window, camera, size, left );
			}
			finally
			{
				VRSystem.EndRenderFrame( submitted ? views : null );
			}

			return true;
		}
	}

	void BeginStereo( SceneCamera camera, in ViewSetup setup, in VRSystem.FrameViews eyes, Vector2 eyeSize )
	{
		var head = setup.Transform ?? new Transform( camera.Position, camera.Rotation );
		var zNear = setup.ZNear ?? camera.ZNear;
		var zFar = setup.ZFar ?? camera.ZFar;
		var both = VRSystem.UnionFov( eyes.Left.Fov, eyes.Right.Fov );

		var headSetup = setup;
		headSetup.Transform = head;
		headSetup.ProjectionMatrix = VRSystem.GetProjectionMatrix( both, zNear, zFar );
		headSetup.FieldOfView = VRSystem.HorizontalFieldOfView( both );
		headSetup.ZNear = zNear;
		headSetup.ZFar = zFar;
		headSetup.ViewHash = setup.ViewHash ^ HeadViewHash;

		var s = stereoState;
		s.Camera = camera;
		s.LeftHash = setup.ViewHash ^ LeftEyeViewHash;
		s.RightHash = setup.ViewHash ^ RightEyeViewHash;
		s.Head = head;
		s.HeadSetup = headSetup;
		s.EyeSize = eyeSize;
		s.HeadViewFilled = false;
		s.ReflectionScale = VRSystem.EyeReflectionScale;
		s.MeteredExposure = null;
		s.SharedExposure = null;
		stereo = s;
	}

	/// <summary>
	/// The head's view, made once a frame, as both eyes' <c>CascadesFor</c>: the first eye draws the sun's cascades fit to
	/// it, and the second takes them as they are, as a texture camera takes the window camera's.
	/// </summary>
	Borealis.RenderView StereoLeadView( SceneCamera camera, Borealis.RenderView view, WorldRender render )
	{
		var s = stereo;
		if ( !s.HeadViewFilled )
		{
			FillView( stereoHeadView, camera, s.HeadSetup, s.EyeSize, render );
			stereoHeadView.SubWorlds = view.SubWorlds;
			stereoHeadView.HostView = camera.Attributes;
			stereoHeadView.HostViewHash = s.HeadSetup.ViewHash;
			stereoHeadView.HostViewInstance = 0;
			stereoHeadView.HostCubeFace = -1;
			stereoHeadView.Update();
			s.HeadViewFilled = true;
		}

		return stereoHeadView;
	}

	/// <summary>
	/// One eye: the camera is the head as the game saw it (<paramref name="game"/>), and the eye goes where it is now
	/// (<paramref name="eyes"/>) relative to that head.
	/// </summary>
	void RenderEye( SceneCamera camera, in ViewSetup setup, in VRSystem.FrameViews game, in VRSystem.FrameViews eyes, VREye eye, Texture target )
	{
		var view = eye == VREye.Left ? eyes.Left : eyes.Right;
		var head = VRSystem.HeadFromEyes( game.Left.Transform, game.Right.Transform );
		var zNear = setup.ZNear ?? camera.ZNear;
		var zFar = setup.ZFar ?? camera.ZFar;

		var eyeSetup = setup;
		eyeSetup.Transform = VRSystem.EyeTransform( stereoState.Head, head, view.Transform, VRSystem.WorldScale );
		eyeSetup.ProjectionMatrix = VRSystem.GetProjectionMatrix( view.Fov, zNear, zFar );
		eyeSetup.FieldOfView = VRSystem.HorizontalFieldOfView( view.Fov );
		eyeSetup.ZNear = zNear;
		eyeSetup.ZFar = zFar;
		eyeSetup.ViewHash = eye == VREye.Left ? stereoState.LeftHash : stereoState.RightHash;

		// Screen UI has no place in an eye: world panels draw in both, as part of the scene
		eyeSetup.EnableUI = false;

		// Straight into the eye's target, multisampled as VR asks; the copy into the runtime's image needs no block open
		if ( !Graphics.IsActive ) RenderIntoTexture( Gpu, camera, target, target.Size, eyeSetup, out _, samples: VRSystem.EyeSamples, depthTarget: VRSystem.EyeDepthTarget( eye ) );
		else RenderToTexture( camera, target, null, eyeSetup );
	}

	/// <summary>
	/// The eye's depth, one sample at the eye's size, into <paramref name="depthTarget"/> for the compositor: written by
	/// <c>depthresolve</c> as the upscaler writes its output's depth, while the eye's frame is still alive. In a block
	/// being recorded.
	/// </summary>
	void WriteEyeDepth( BorealisVulkanFrame frame, Texture depthTarget )
	{
		var depth = frame?.Depth;
		if ( depth is null || eyeDepthMaterial is null ) return;

		// The resolve writes depth alone; the engine's drawing always has a colour target
		if ( eyeDepthScratch is null || eyeDepthScratch.Width != depthTarget.Width || eyeDepthScratch.Height != depthTarget.Height )
		{
			eyeDepthScratch?.Dispose();
			eyeDepthScratch = Texture.CreateRenderTarget().WithSize( depthTarget.Width, depthTarget.Height ).WithFormat( ImageFormat.RGBA8888 ).Create( "VR eye depth scratch" );
		}

		var attributes = eyeDepthAttributes ??= RenderAttributes.CreateManaged();
		var scaled = depth.Width != depthTarget.Width || depth.Height != depthTarget.Height;
		attributes.Set( "SourceDepth", depth );
		attributes.SetCombo( "D_MSAA", frame.Multisampled ? 1 : 0 );
		attributes.SetCombo( "D_UPSCALE", scaled ? 1 : 0 );
		attributes.Set( "OutputToSourceScale", new Vector2( (float)depth.Width / depthTarget.Width, (float)depth.Height / depthTarget.Height ) );

		Graphics.RenderTarget = RenderTarget.From( eyeDepthScratch, depthTarget );
		Graphics.Viewport = new Rect( 0, 0, depthTarget.Width, depthTarget.Height );
		Graphics.Clear( Color.Transparent, false, true, true );
		Graphics.Blit( eyeDepthMaterial, attributes );

		// No going back to a null target: a block with no view has no frame target to return to, and its disposal
		// restores the previous state anyway
	}

	/// <summary>
	/// The left eye in the camera's part of the window, as native's stereo renderer mirrored it, at the eye's own aspect in
	/// the middle of that part rather than stretched over it.
	/// </summary>
	void Mirror( BorealisVulkanWindow window, SceneCamera camera, Vector2? size, Texture eye )
	{
		var renderSize = size ?? window.Size;
		var viewport = PixelViewport( camera, renderSize );
		if ( viewport.Width < 1 || viewport.Height < 1 || eye.Height < 1 ) return;

		var eyeAspect = (float)eye.Width / eye.Height;
		var width = MathF.Min( viewport.Width, viewport.Height * eyeAspect );
		var height = width / eyeAspect;
		viewport = new Rect( viewport.Left + (viewport.Width - width) * 0.5f, viewport.Top + (viewport.Height - height) * 0.5f, width, height );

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
