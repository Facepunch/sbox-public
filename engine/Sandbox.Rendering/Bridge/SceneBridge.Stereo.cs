using Sandbox.VR;

namespace Sandbox.Rendering.Bridge;

/// <summary>
/// A camera targeting the headset's eyes: each eye renders as a texture render, from the eye's tracked pose and off-centre
/// frustum, then the eyes go into the headset's swap chain (<see cref="VRSystem.Submit"/>) and one of them into the camera's
/// part of the window. Screen UI isn't drawn into the eyes.
/// </summary>
internal sealed partial class SceneBridge
{
	Texture leftEye, rightEye;

	/// <summary>
	/// Render <paramref name="camera"/>'s eyes for the headset's open frame; false when the headset isn't drawing this frame,
	/// and the camera renders into the window as any other.
	/// </summary>
	bool RenderStereo( BorealisVulkanRenderBackend backend, SceneCamera camera, BorealisVulkanWindow window, Vector2? size, in ViewSetup setup )
	{
		var head = setup.Transform ?? new Transform( camera.Position, camera.Rotation );
		if ( !camera.World.IsValid() || !VRSystem.TryGetEyes( head, out var eyes ) )
			return false;

		EnsureEyes( eyes.Size, eyes.Format );

		var renderLeft = camera.TargetEye.HasFlag( StereoTargetEye.LeftEye );
		var renderRight = camera.TargetEye.HasFlag( StereoTargetEye.RightEye );

		camera.OnPreRender( eyes.Size );

		if ( renderLeft ) RenderEye( backend, camera, setup, eyes.Left, VREye.Left, leftEye );
		if ( renderRight ) RenderEye( backend, camera, setup, eyes.Right, VREye.Right, rightEye );

		// The headset shows both eyes; one alone is for a camera that draws the other some other way
		if ( camera.WantsStereoSubmit && renderLeft && renderRight )
			VRSystem.Submit( backend, leftEye, rightEye );

		if ( !GameLoading( Sandbox.Engine.GlobalContext.Game?.ActiveScene ) )
			RenderFor( camera.World ).Shown = true;

		if ( window is not null )
			MirrorEye( backend, camera, window, size ?? window.Size, renderLeft ? leftEye : rightEye );

		return true;
	}

	void RenderEye( BorealisVulkanRenderBackend backend, SceneCamera camera, in ViewSetup setup, VRSystem.EyeView view, VREye eye, Texture target )
	{
		var eyeSetup = setup;
		eyeSetup.Transform = view.Transform;
		eyeSetup.FieldOfView = view.FieldOfView;
		eyeSetup.ClipSpaceBounds = view.ClipSpaceBounds;
		eyeSetup.EnableUI = false;

		// Each eye keeps its own view history (exposure, shadow caches, occlusion)
		eyeSetup.ViewHash = HashCode.Combine( setup.ViewHash, eye );
		RenderIntoTexture( backend, camera, target, target.Size, eyeSetup, out _ );
	}

	void EnsureEyes( Vector2 size, ImageFormat format )
	{
		if ( leftEye is { IsValid: true } && leftEye.Size == size && leftEye.ImageFormat == format ) return;

		leftEye?.Dispose();
		rightEye?.Dispose();
		leftEye = CreateEye( "VR left eye" );
		rightEye = CreateEye( "VR right eye" );

		Texture CreateEye( string name ) => Texture.CreateRenderTarget()
			.WithSize( (int)size.x, (int)size.y )
			.WithFormat( format )
			.Create( name );
	}

	/// <summary>
	/// The eye in the camera's part of the window, its middle cropped to the viewport's shape, for whoever watches the monitor.
	/// </summary>
	void MirrorEye( BorealisVulkanRenderBackend backend, SceneCamera camera, BorealisVulkanWindow window, Vector2 renderSize, Texture eye )
	{
		var viewport = PixelViewport( camera, renderSize );
		if ( viewport.Width < 1 || viewport.Height < 1 ) return;

		var crop = eye.Size;
		var aspect = viewport.Width / viewport.Height;
		if ( crop.x / crop.y > aspect ) crop.x = crop.y * aspect;
		else crop.y = crop.x / aspect;

		var from = ((int)((eye.Width - crop.x) / 2), (int)((eye.Height - crop.y) / 2), Math.Max( (int)crop.x, 1 ), Math.Max( (int)crop.y, 1 ));
		var to = ((int)viewport.Left, (int)viewport.Top, (int)viewport.Width, (int)viewport.Height);
		using ( Graphics.Scope.CreateOn( backend ) )
			backend.BlitTexture( eye, from, window.Target, to );
	}
}
