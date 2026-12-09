using Facepunch.XR;
using GpuDevice = Borealis.Vulkan.Device;
using GpuFormat = Borealis.Vulkan.Format;
using GpuTexture = Borealis.Vulkan.TextureHandle;

namespace Sandbox.VR;

/// <summary>
/// The headset's frame, which wraps the window's frame:
/// <list type="number">
/// <item><see cref="BeginRenderFrame"/> waits for the headset and finds where the eyes are.</item>
/// <item>A stereo camera renders each eye into a texture, and <see cref="Submit"/> copies them side by side into the swap
/// chain image.</item>
/// <item><see cref="EndRenderFrame"/> shows it, after the window's frame has been submitted.</item>
/// </list>
/// The eyes hold sRGB-encoded bytes, like the window, so they're copied straight into the sRGB swap chain.
/// </summary>
internal static partial class VRSystem
{
	// VkFormat values
	const long FormatRgba8Srgb = 43;
	const long FormatBgra8Srgb = 50;

	internal static ViewInfo LeftEye = ViewInfo.Zero;
	internal static ViewInfo RightEye = ViewInfo.Zero;

	/// <summary>
	/// Whether the headset has tracked the eyes this session, so <see cref="LeftEye"/> and <see cref="RightEye"/> are real.
	/// </summary>
	static bool eyesTracked;

	/// <summary>
	/// The head the game placed this frame's cameras from (<see cref="VRInput.Head"/>), sampled at the frame's start from the
	/// last frame's eyes. Null until the eyes are tracked.
	/// </summary>
	static Transform? cameraHead;

	static GpuTexture[] swapchainImages = [];
	static bool frameOpen;
	static bool imageAcquired;

	/// <summary>
	/// Where the GPU finishes the last headset frame. The next frame waits for it before it locates the eyes: otherwise the
	/// device lets the CPU record a frame while the GPU still draws the last (<see cref="GpuDevice.FramesInFlight"/>), and each
	/// image would reach the headset a frame later than the runtime predicted its eyes for, more noticeably at low frame rates.
	/// </summary>
	static Borealis.Vulkan.SyncPoint lastFrameDrawn;

	static GpuDevice Device => (RenderBackend.Default as BorealisVulkanRenderBackend)?.Device;

	/// <summary>
	/// An eye's view for a camera at the head: where it renders from, and its off-centre frustum.
	/// </summary>
	internal readonly record struct EyeView( Transform Transform, float FieldOfView, Vector4 ClipSpaceBounds );

	/// <summary>
	/// The eyes the headset draws this frame: the size and format to render them in, so they can be copied into the swap
	/// chain, and each eye's view.
	/// </summary>
	internal readonly record struct StereoEyes( Vector2 Size, ImageFormat Format, EyeView Left, EyeView Right );

	/// <summary>
	/// The eyes to render this frame for a camera at <paramref name="head"/>; false when the headset isn't drawing it.
	/// </summary>
	internal static bool TryGetEyes( Transform head, out StereoEyes eyes )
	{
		eyes = default;

		if ( !ShouldRenderEyes )
			return false;

		// Only these two make it past RegisterSwapchainImages
		var format = compositor.GetImageFormat() == FormatBgra8Srgb ? ImageFormat.BGRA8888 : ImageFormat.RGBA8888;
		var size = new Vector2( compositor.GetEyeWidth(), compositor.GetEyeHeight() );
		var aspect = size.x / size.y;
		eyes = new StereoEyes( size, format, GetEyeView( head, LeftEye, aspect ), GetEyeView( head, RightEye, aspect ) );
		return true;
	}

	static bool ShouldRenderEyes => frameOpen && compositor.ShouldRender();

	/// <summary>
	/// Make the swap chain's images known to the device, so the eyes can be copied into them. False when there are none the
	/// eyes can be copied into.
	/// </summary>
	static bool RegisterSwapchainImages( GpuDevice device )
	{
		var format = compositor.GetImageFormat();
		if ( format != FormatRgba8Srgb && format != FormatBgra8Srgb )
		{
			Log.Warning( $"Unsupported headset swap chain format {format}" );
			return false;
		}

		var info = new Borealis.Vulkan.TextureInfo
		{
			Width = (int)compositor.GetRenderTargetWidth(),
			Height = (int)compositor.GetRenderTargetHeight(),
			Depth = 1,
			Layers = 1,
			Mips = 1,
			Samples = 1,
			Dimension = Borealis.Vulkan.TextureDimension.Texture2D,
			Format = format == FormatBgra8Srgb ? GpuFormat.BGRA8Srgb : GpuFormat.RGBA8Srgb,
			Usage = Borealis.Vulkan.TextureUsage.ColorTarget,
			Name = "OpenXR swap chain",
		};

		swapchainImages = new GpuTexture[compositor.GetImageCount()];

		for ( uint i = 0; i < swapchainImages.Length; i++ )
			swapchainImages[i] = device.AddExternalImage( compositor.GetImage( i ), info, (int)format );

		return swapchainImages.Length > 0;
	}

	static void ForgetSwapchainImages( GpuDevice device )
	{
		foreach ( var image in swapchainImages )
			device.RemoveExternalImage( image );

		swapchainImages = [];
	}

	/// <summary>
	/// Start the headset's frame, before the window's cameras render.
	/// </summary>
	internal static void BeginRenderFrame()
	{
		if ( frameOpen || compositor.IsNull || Device is not { } device )
			return;

		device.Wait( lastFrameDrawn );

		// Waits for the headset. Fails while the session isn't running
		if ( compositor.WaitFrame() != XRResult.Success )
			return;

		var result = XRResult.Error;
		device.WithGraphicsQueue( () => result = compositor.BeginFrame() );

		if ( result != XRResult.Success )
		{
			Check( result );
			return;
		}

		frameOpen = true;
		Check( compositor.GetViewInfo( 0, out LeftEye ) );
		Check( compositor.GetViewInfo( 1, out RightEye ) );

		// A frame is only drawn with tracked eyes
		eyesTracked |= compositor.ShouldRender();
	}

	static void ForgetEyes()
	{
		LeftEye = ViewInfo.Zero;
		RightEye = ViewInfo.Zero;
		eyesTracked = false;
		cameraHead = null;
	}

	/// <summary>
	/// End the headset's frame, after the window's frame has been submitted. If no camera submitted anything, the headset
	/// shows nothing new.
	/// </summary>
	internal static void EndRenderFrame()
	{
		if ( !frameOpen || Device is not { } device )
			return;

		frameOpen = false;

		var release = imageAcquired;
		imageAcquired = false;

		// The copy into the swap chain image has to be on the queue before the image is released
		device.Flush();
		lastFrameDrawn = device.LastFlushed( Borealis.Vulkan.QueueType.Graphics );
		device.WithGraphicsQueue( () =>
		{
			if ( release )
				Check( compositor.ReleaseImage() );

			Check( compositor.EndFrame() );
		} );
	}

	/// <summary>
	/// Copy the eyes into the swap chain image, side by side. Returns false if nothing was copied.
	/// </summary>
	internal static bool Submit( BorealisVulkanRenderBackend backend, Texture left, Texture right )
	{
		if ( !ShouldRenderEyes || imageAcquired )
			return false;

		var result = XRResult.Error;
		uint index = 0;
		backend.Device.WithGraphicsQueue( () => result = compositor.AcquireImage( out index ) );

		// Released at the frame's end even if waiting for it fails. Waiting can block on the runtime and doesn't use the
		// queue, so it's out of the queue's lock
		imageAcquired = result == XRResult.Success;
		if ( imageAcquired )
			result = compositor.WaitImage();

		if ( result != XRResult.Success )
		{
			Check( result );
			return false;
		}

		using ( Graphics.Scope.CreateOn( backend ) )
		{
			backend.CopyEyesToExternal( left, right, swapchainImages[index] );
		}

		Check( compositor.SetViewPoses( LeftEye.pose, RightEye.pose ) );
		return true;
	}

	/// <summary>
	/// An eye's view for a camera placed at the head. The camera was placed from the head sampled at the frame's start, and
	/// the eyes have been located again since: the eye's offset is taken from that sample, so the eye renders from where the
	/// headset is told it is, the head's movement since included. Scaled with the player.
	/// </summary>
	static EyeView GetEyeView( Transform camera, ViewInfo view, float aspect )
	{
		var head = cameraHead ?? GetHeadTransform();
		var local = head.ToLocal( view.pose.GetTransform() );

		var transform = new Transform(
			camera.Position + camera.Rotation * (local.Position / WorldScale),
			camera.Rotation * local.Rotation );

		var (fieldOfView, bounds) = AsymmetricProjection(
			MathF.Tan( view.fovLeft ),
			MathF.Tan( view.fovRight ),
			MathF.Tan( view.fovDown ),
			MathF.Tan( view.fovUp ),
			aspect );

		return new EyeView( transform, fieldOfView, bounds );
	}

	/// <summary>
	/// Turn an off-centre frustum, given as the tangents of its edges (left and down negative), into a field of view and
	/// clip-space bounds. The field of view is a symmetric frustum that contains the off-centre one, and the bounds are the
	/// part of it the off-centre frustum covers.
	/// </summary>
	internal static (float FieldOfView, Vector4 ClipSpaceBounds) AsymmetricProjection( float left, float right, float down, float up, float aspect )
	{
		var halfWidth = MathF.Max( MathF.Max( -left, right ), MathF.Max( -down, up ) * aspect );
		var halfHeight = halfWidth / aspect;
		var fieldOfView = (2.0f * MathF.Atan( halfWidth )).RadianToDegree();
		var bounds = new Vector4( left / halfWidth, down / halfHeight, right / halfWidth, up / halfHeight );

		return (fieldOfView, bounds);
	}

	/// <summary>
	/// The head: halfway between the eyes.
	/// </summary>
	internal static Transform GetHeadTransform()
	{
		var left = LeftEye.pose.GetTransform();
		var right = RightEye.pose.GetTransform();

		return new Transform(
			(left.Position + right.Position) / 2.0f,
			Rotation.Slerp( left.Rotation, right.Rotation, 0.5f ) );
	}
}
