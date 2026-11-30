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

	/// <summary>The swap chains and eye targets the session's frames drew with, let go with the session.</summary>
	static void DestroyFrameResources()
	{
		mainViews = default;
		renderViews = default;
		Interlocked.Exchange( ref lastDisplayTime, 0 );
	}
}
