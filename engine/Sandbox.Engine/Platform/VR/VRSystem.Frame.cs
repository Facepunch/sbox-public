using Sandbox.VR.OpenXR;
using System.Threading;

namespace Sandbox.VR;

internal static partial class VRSystem
{
	/// <summary>Both eyes as located for a frame: what the head is read from, and what that frame's eyes draw and submit.</summary>
	internal struct FrameViews
	{
		public bool Valid;
		public EyeView Left;
		public EyeView Right;
	}

	// The display time of the last frame the render thread waited for, and the runtime's frame period, for the main
	// thread's guess at when the frame it's starting will show
	static long lastDisplayTime;
	static long displayPeriod;

	/// <summary>The eyes the main thread located this frame: the head the game sees.</summary>
	static FrameViews mainViews;

	/// <summary>The eyes of the frame the render thread draws, taken from the main thread at the render sync.</summary>
	static FrameViews renderViews;

	/// <summary>
	/// Locate the eyes for the frame the main thread starts, at the time it should show: the render thread draws it while
	/// the main thread runs the next one, a frame period or two from the last frame waited for. The compositor gets the
	/// poses the frame drew with, and reprojects to where the head really is when it shows.
	/// </summary>
	static void LocateForFrame()
	{
		var last = Interlocked.Read( ref lastDisplayTime );
		var period = Interlocked.Read( ref displayPeriod );
		if ( last == 0 ) return;

		if ( !Session.LocateViews( last + period * 2, out var left, out var right ) )
		{
			mainViews.Valid = false;
			return;
		}

		mainViews = new FrameViews { Valid = true, Left = left, Right = right };
		UpdateIPD();
	}

	/// <summary>
	/// At the render sync, on the main thread with the render thread joined: the frame about to be drawn takes the eyes the
	/// game saw this frame.
	/// </summary>
	internal static void SyncForRender()
	{
		renderViews = IsActive ? mainViews : default;
	}

	internal static Transform GetHeadTransform()
	{
		if ( !mainViews.Valid ) return Transform.Zero;
		return HeadFromEyes( mainViews.Left.Transform, mainViews.Right.Transform );
	}

	internal static void UpdateIPD()
	{
		IPD = (mainViews.Left.Transform.Position - mainViews.Right.Transform.Position).Length / WorldScale;
	}

	/// <summary>
	/// A frame of the session on the render thread, from <see cref="BeginFrame"/> to <see cref="EndFrame"/>, both on the
	/// same thread: the session can't be destroyed in between.
	/// </summary>
	internal struct StereoFrame
	{
		public XrFrameState State;
		public FrameViews Views;
		public bool Begun;

		/// <summary>Whether the frame wants its eyes drawn: false while the runtime doesn't show it (another app has focus).</summary>
		public readonly bool ShouldRender => Begun && State.shouldRender != 0 && Views.Valid;
	}

	/// <summary>
	/// On the render thread: wait for the runtime's next frame and begin it. False, with nothing to end, when there's no
	/// running session; otherwise <see cref="EndFrame"/> must follow, even if nothing was drawn.
	/// </summary>
	internal static bool BeginFrame( out StereoFrame frame )
	{
		frame = default;
		if ( !IsActive || Session is null || sessionLost ) return false;

		Monitor.Enter( SessionLock );
		try
		{
			if ( Session is null || !Session.IsRunning || !Session.WaitFrame( out frame.State ) )
			{
				Monitor.Exit( SessionLock );
				return false;
			}

			Interlocked.Exchange( ref lastDisplayTime, frame.State.predictedDisplayTime );
			Interlocked.Exchange( ref displayPeriod, frame.State.predictedDisplayPeriod );

			frame.Begun = Session.BeginFrame();

			// The first frames, before the main thread had a display time to locate for: the eyes are located now
			frame.Views = renderViews;
			if ( !frame.Views.Valid && Session.LocateViews( frame.State.predictedDisplayTime, out var left, out var right ) )
				frame.Views = new FrameViews { Valid = true, Left = left, Right = right };

			return true;
		}
		catch
		{
			Monitor.Exit( SessionLock );
			throw;
		}
	}

	/// <summary>Ends a frame <see cref="BeginFrame"/> began, with <paramref name="views"/> as its layer or none.</summary>
	internal static unsafe void EndFrame( in StereoFrame frame, XrCompositionLayerProjectionView* views )
	{
		try
		{
			if ( !frame.Begun || Session is null ) return;

			// The runtime submits to the graphics queue in xrEndFrame
			var device = ((BorealisVulkanRenderBackend)RenderBackend.Default).Device;
			using ( device.LockGraphicsQueue() )
			{
				Session.EndFrame( frame.State.predictedDisplayTime, frame.ShouldRender ? views : null );
			}
		}
		finally
		{
			Monitor.Exit( SessionLock );
		}
	}

	// Each eye's swap chain, and the engine target it renders into before the copy; made on the render thread with the
	// session's first frame drawn
	static XrSwapchain[] swapchains;
	static Texture[] eyeTargets;
	static bool warnedInBlock;
	static bool eyesFailed;

	/// <summary>An eye's render target, the size and channel order of its swap chain's images. Null before the swap chains are made.</summary>
	internal static Texture EyeTarget( VREye eye ) => eyeTargets?[eye == VREye.Right ? 1 : 0];

	/// <summary>
	/// On the render thread, in a frame <see cref="BeginFrame"/> began: make the swap chains and eye targets the first time.
	/// False if they can't be made, and the frame ends with no layer.
	/// </summary>
	internal static bool PrepareEyes()
	{
		if ( eyeTargets is not null ) return true;
		if ( Session is null || eyesFailed ) return false;

		var device = ((BorealisVulkanRenderBackend)RenderBackend.Default).Device;
		XrSwapchain leftChain = null, rightChain = null;
		try
		{
#pragma warning disable CA2000 // Kept in swapchains, disposed with the session (DestroyFrameResources)
			leftChain = new XrSwapchain( Runtime.Api, Session.Handle, device, Session.EyeSize, "OpenXR left eye" );
			rightChain = new XrSwapchain( Runtime.Api, Session.Handle, device, Session.EyeSize, "OpenXR right eye" );
#pragma warning restore CA2000
			swapchains = [leftChain, rightChain];
			leftChain = rightChain = null;
		}
		catch ( XrException e )
		{
			Log.Warning( $"Can't make the eyes' swap chains: {e.Message}" );
			eyesFailed = true;
			return false;
		}
		finally
		{
			// Only a pair that wasn't kept
			leftChain?.Dispose();
			rightChain?.Dispose();
		}

		var size = Session.EyeSize;
		eyeTargets =
		[
			Texture.CreateRenderTarget().WithSize( size.x, size.y ).WithFormat( swapchains[0].EyeFormat ).Create( "VR left eye" ),
			Texture.CreateRenderTarget().WithSize( size.x, size.y ).WithFormat( swapchains[1].EyeFormat ).Create( "VR right eye" ),
		];

		return true;
	}

	/// <summary>
	/// On the render thread, once both <see cref="EyeTarget"/>s are drawn: copy them into the swap chains' images, submit
	/// that, give the images back and fill the projection layer's <paramref name="views"/> with the poses the eyes drew
	/// from. False when nothing could be submitted: the frame then ends with no layer.
	/// </summary>
	internal static unsafe bool SubmitEyes( in StereoFrame frame, XrCompositionLayerProjectionView* views )
	{
		if ( swapchains is null || eyeTargets is null ) return false;

		// The copy has to reach the GPU before the images go back to the runtime: it can't be left in a block still recording
		if ( Graphics.IsActive )
		{
			if ( !warnedInBlock ) Log.Warning( "A VR camera rendered inside a render block: its eyes can't be submitted" );
			warnedInBlock = true;
			return false;
		}

		var backend = (BorealisVulkanRenderBackend)RenderBackend.Default;
		var device = backend.Device;

		Borealis.Vulkan.TextureHandle left, right;
		using ( device.LockGraphicsQueue() )
		{
			if ( !swapchains[0].Acquire( out left ) ) return false;
			if ( !swapchains[1].Acquire( out right ) )
			{
				swapchains[0].Release();
				return false;
			}
		}

		try
		{
			using ( Graphics.Scope.CreateOn( backend ) )
			{
				backend.CopyToXrImage( eyeTargets[0], left );
				backend.CopyToXrImage( eyeTargets[1], right );
			}

			device.Flush();
		}
		finally
		{
			using ( device.LockGraphicsQueue() )
			{
				swapchains[0].Release();
				swapchains[1].Release();
			}
		}

		views[0] = new XrCompositionLayerProjectionView { type = XrStructureType.CompositionLayerProjectionView, pose = frame.Views.Left.Pose, fov = frame.Views.Left.Fov, subImage = swapchains[0].SubImage };
		views[1] = new XrCompositionLayerProjectionView { type = XrStructureType.CompositionLayerProjectionView, pose = frame.Views.Right.Pose, fov = frame.Views.Right.Fov, subImage = swapchains[1].SubImage };
		return true;
	}

	/// <summary>The swap chains and eye targets the session's frames drew with, let go with the session.</summary>
	static void DestroyFrameResources()
	{
		mainViews = default;
		renderViews = default;
		eyesFailed = false;
		Interlocked.Exchange( ref lastDisplayTime, 0 );

		if ( swapchains is not null )
		{
			// Nothing on the GPU may still read or write the images
			((BorealisVulkanRenderBackend)RenderBackend.Default).Device.WaitIdle();
			foreach ( var swapchain in swapchains ) swapchain.Dispose();
			swapchains = null;
		}

		if ( eyeTargets is not null )
		{
			foreach ( var target in eyeTargets ) target.Dispose();
			eyeTargets = null;
		}
	}
}
