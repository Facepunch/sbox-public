using Sandbox.VR.OpenXR;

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

	/// <summary>The eyes the main thread located this frame: the head the game sees.</summary>
	static FrameViews mainViews;

	enum FramePhase
	{
		/// <summary>No frame: nothing to begin or end.</summary>
		None,

		/// <summary><c>xrWaitFrame</c> returned it; it isn't begun yet.</summary>
		Waited,

		/// <summary>Begun at the render sync; the render thread ends it, with the eyes' layer or none.</summary>
		Begun,

		/// <summary>Ended: what a second stereo camera in the frame finds.</summary>
		Ended,
	}

	/// <summary>
	/// One of the runtime's frames. OpenXR wants each frame waited, begun and ended once, in that order, and the next one
	/// begun only after this one ended.
	/// </summary>
	struct XrFrame
	{
		public FramePhase Phase;
		public XrFrameState State;
		public FrameViews Views;
	}

	/// <summary>The frame the main thread waited for this engine frame (<see cref="WaitFrame"/>), until the render sync begins it.</summary>
	static XrFrame waitedFrame;

	/// <summary>The frame begun at the render sync, which the render thread ends.</summary>
	static XrFrame renderFrame;

	/// <summary>When the frame the main thread runs shows: what the eyes, the head, the hands and the actions are located for.</summary>
	static long PoseTime;

	static bool warnedTwoCameras;

	// The frame thread runs empty frames while the main thread is stuck (KeepFramesIdle). The main thread holds waitLock
	// over what it does with frames and the session's state, the render thread holds renderLock while a stereo camera
	// draws; the frame thread only ever tries them, so neither waits on it for more than a display period
	static readonly object waitLock = new();
	static readonly object renderLock = new();

	/// <summary>Held by the render thread while a stereo camera draws into the frame begun for it.</summary>
	internal static object RenderFrameLock => renderLock;

	/// <summary>
	/// At the top of the engine's frame, before input: wait for the runtime's next frame. Its display time is exactly when
	/// what this frame simulates shows, so poses are located for it; it also paces the engine to the headset. A frame
	/// waited before and never drawn (no render sync ran: a minimised window) is begun and ended empty first, since the
	/// next wait doesn't return until it's begun.
	/// </summary>
	internal static void WaitFrame()
	{
		if ( !IsActive || Session is not { IsRunning: true } || sessionLost ) return;

		lock ( waitLock )
		{
			if ( waitedFrame.Phase == FramePhase.Waited )
			{
				// The render thread may still be ending the frame before it
				BorealisVulkanRenderBackend.JoinRenderThread();
				lock ( renderLock )
				{
					EndRenderFrameEmpty();
					if ( BeginWaitedFrame() ) EndRenderFrameEmpty();
				}
			}

			if ( Session is not { IsRunning: true } || !Session.WaitFrame( out var state ) ) return;

			waitedFrame = new XrFrame { Phase = FramePhase.Waited, State = state };
			PoseTime = state.predictedDisplayTime;
		}
	}

	/// <summary>
	/// On the frame thread, while the main thread is stuck past a frame it handed over (a load) and the window presents its
	/// last output again: end the frame left open, begin and end the one the main thread waited for, and run one more frame,
	/// all empty, so the headset keeps its own view going rather than freezing or showing the runtime's. The main thread
	/// then finds no frame at its next sync and draws that frame to the desktop only. True when a frame was waited here:
	/// the runtime paced this call, and it can come again at once.
	/// </summary>
	internal static bool KeepFramesIdle()
	{
		if ( !IsPaced || sessionLost ) return false;
		if ( !System.Threading.Monitor.TryEnter( waitLock ) ) return false;
		try
		{
			if ( !System.Threading.Monitor.TryEnter( renderLock ) ) return false;
			try
			{
				if ( Session is not { IsRunning: true } ) return false;

				EndRenderFrameEmpty();
				if ( waitedFrame.Phase == FramePhase.Waited && BeginWaitedFrame() ) EndRenderFrameEmpty();

				var waited = Session.WaitFrame( out var state );
				if ( waited )
				{
					waitedFrame = new XrFrame { Phase = FramePhase.Waited, State = state };
					if ( BeginWaitedFrame() ) EndRenderFrameEmpty();
				}

				// Ended here, not by a camera: a stereo camera drawing next mustn't take it for a second camera's frame
				renderFrame = default;
				return waited;
			}
			finally
			{
				System.Threading.Monitor.Exit( renderLock );
			}
		}
		finally
		{
			System.Threading.Monitor.Exit( waitLock );
		}
	}

	/// <summary>
	/// Locate the eyes for the frame the main thread runs. When tracking is lost the last eyes are kept, so the headset
	/// shows the scene as it was rather than nothing. The compositor gets the poses the frame drew with, and reprojects to
	/// where the head really is when it shows.
	/// </summary>
	static void LocateForFrame()
	{
		if ( PoseTime == 0 ) return;
		if ( !Session.LocateViews( PoseTime, out var left, out var right ) ) return;

		mainViews = new FrameViews { Valid = true, Left = left, Right = right };
		UpdateIPD();
	}

	/// <summary>The runtime recentred or changed the play area: last frame's eyes mean nothing in the new space.</summary>
	static void OnTrackingSpaceChanged()
	{
		mainViews = default;
		ForgetLastLayer();
	}

	/// <summary>
	/// At the render sync, on the main thread with the render thread joined: end the frame the last drawing left open (no
	/// stereo camera drew it), then begin the one waited for this frame, with the eyes the game saw, for the render thread.
	/// </summary>
	internal static void SyncForRender()
	{
		if ( Session is null ) return;

		lock ( waitLock )
			lock ( renderLock )
			{
				EndRenderFrameEmpty();
				if ( waitedFrame.Phase == FramePhase.Waited ) BeginWaitedFrame();
			}
	}

	/// <summary>Begin the waited frame as the render thread's. False when the runtime refused it: it's then dropped.</summary>
	static bool BeginWaitedFrame()
	{
		var frame = waitedFrame;
		waitedFrame = default;
		frame.Views = mainViews;

		bool begun;
		lock ( SessionLock )
		{
			// Some runtimes submit to the graphics queue here
			using ( GraphicsDevice.LockGraphicsQueue() )
				begun = Session is not null && Session.BeginFrame();
		}

		frame.Phase = begun ? FramePhase.Begun : FramePhase.None;
		renderFrame = frame;
		return begun;
	}

	/// <summary>End the render thread's frame with no layer, if it's still open. Main thread, render thread joined.</summary>
	static unsafe void EndRenderFrameEmpty() => EndRenderFrame( null );

	static Borealis.Vulkan.Device GraphicsDevice => ((BorealisVulkanRenderBackend)RenderBackend.Default).Device;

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
	/// On the render thread, for a stereo camera: the eyes of the frame begun for this drawing, if the runtime shows it and
	/// no camera drew it yet. False otherwise, and the camera renders as usual; the frame then ends empty at the next sync.
	/// </summary>
	internal static bool TakeStereoFrame( out FrameViews views )
	{
		views = renderFrame.Views;

		if ( renderFrame.Phase == FramePhase.Ended )
		{
			// One projection layer a frame: a second camera targeting the headset shows on the desktop only
			if ( !warnedTwoCameras ) Log.Warning( "More than one camera targets the headset: only the first one is shown in it" );
			warnedTwoCameras = true;
			return false;
		}

		return renderFrame.Phase == FramePhase.Begun && renderFrame.State.shouldRender != 0 && views.Valid;
	}

	/// <summary>
	/// On the render thread, just before the eyes draw: the eyes located again for the frame's display time, later than
	/// the main thread located them. The camera stays where the game put the head; each eye moves by how far it moved since,
	/// and the frame submits these poses. The game's eyes when that's off or tracking is lost.
	/// </summary>
	internal static FrameViews LatchViews( in FrameViews game )
	{
		if ( !LateLatch || renderFrame.Phase != FramePhase.Begun ) return game;

		var session = Session;
		if ( session is null || !session.LocateViews( renderFrame.State.predictedDisplayTime, out var left, out var right ) ) return game;

		return new FrameViews { Valid = true, Left = left, Right = right };
	}

	/// <summary>
	/// End the frame begun for this drawing, with <paramref name="views"/> as its projection layer, or none. On the render
	/// thread after a stereo camera drew, or on the main thread with the render thread joined.
	/// </summary>
	internal static unsafe void EndRenderFrame( XrCompositionLayerProjectionView* views )
	{
		if ( renderFrame.Phase != FramePhase.Begun ) return;
		renderFrame.Phase = FramePhase.Ended;

		lock ( SessionLock )
		{
			if ( Session is null ) return;

			var again = stackalloc XrCompositionLayerProjectionView[2];
			var againDepths = stackalloc XrCompositionLayerDepthInfoKHR[2];
			if ( views is not null ) KeepLastLayer( views );
			else if ( lastLayer.Valid ) views = LastLayer( again, againDepths );

			// The runtime submits to the graphics queue in xrEndFrame
			using ( GraphicsDevice.LockGraphicsQueue() )
				Session.EndFrame( renderFrame.State.predictedDisplayTime, renderFrame.State.shouldRender != 0 ? views : null );
		}
	}

	/// <summary>The last projection layer submitted, with its depth if it had any.</summary>
	struct SubmittedLayer
	{
		public bool Valid;
		public bool HasDepth;
		public XrCompositionLayerProjectionView Left, Right;
		public XrCompositionLayerDepthInfoKHR LeftDepth, RightDepth;
	}

	// Under SessionLock
	static SubmittedLayer lastLayer;

	static unsafe void KeepLastLayer( XrCompositionLayerProjectionView* views )
	{
		lastLayer = new SubmittedLayer { Valid = true, HasDepth = views[0].next is not null, Left = views[0], Right = views[1] };
		if ( !lastLayer.HasDepth ) return;

		lastLayer.LeftDepth = *(XrCompositionLayerDepthInfoKHR*)views[0].next;
		lastLayer.RightDepth = *(XrCompositionLayerDepthInfoKHR*)views[1].next;
	}

	/// <summary>
	/// A frame nothing drew (the main thread is stuck, or no stereo camera drew it) shows the last eyes again, at the poses
	/// they drew from: the layer names each swap chain's last released image, and the compositor reprojects it to the
	/// head. With no layer at all the headset would flash black.
	/// </summary>
	static unsafe XrCompositionLayerProjectionView* LastLayer( XrCompositionLayerProjectionView* views, XrCompositionLayerDepthInfoKHR* depths )
	{
		views[0] = lastLayer.Left;
		views[1] = lastLayer.Right;
		views[0].next = null;
		views[1].next = null;

		if ( lastLayer.HasDepth )
		{
			depths[0] = lastLayer.LeftDepth;
			depths[1] = lastLayer.RightDepth;
			views[0].next = &depths[0];
			views[1].next = &depths[1];
		}

		return views;
	}

	/// <summary>Forget the last layer: its swap chains are going, or its poses are in a space that changed.</summary>
	static void ForgetLastLayer()
	{
		lock ( SessionLock ) lastLayer = default;
	}

	// Each eye's swap chain, and the engine target it renders into before the copy; made on the render thread with the
	// session's first frame drawn
	static XrSwapchain[] swapchains;
	static Texture[] eyeTargets;
	static bool warnedInBlock;
	static bool eyesFailed;

	// Each eye's depth swap chain and the target its depth is written into, where the runtime takes depth; made with the eyes
	static XrSwapchain[] depthChains;
	static Texture[] depthTargets;

	/// <summary>An eye's render target, the size and channel order of its swap chain's images. Null before the swap chains are made.</summary>
	internal static Texture EyeTarget( VREye eye ) => eyeTargets?[eye == VREye.Right ? 1 : 0];

	/// <summary>Where an eye's depth goes for the compositor, or null when it takes none (<see cref="SubmitDepth"/>).</summary>
	internal static Texture EyeDepthTarget( VREye eye ) => SubmitDepth ? depthTargets?[eye == VREye.Right ? 1 : 0] : null;

	/// <summary>
	/// On the render thread, in a frame begun for it: make the swap chains and eye targets the first time. False if they
	/// can't be made, and the frame ends with no layer.
	/// </summary>
	internal static bool PrepareEyes()
	{
		if ( eyeTargets is not null ) return true;
		if ( Session is null || eyesFailed ) return false;

		var device = GraphicsDevice;
		var size = EyeSize;
		XrSwapchain leftChain = null, rightChain = null;
		try
		{
#pragma warning disable CA2000 // Kept in swapchains, disposed with the session (DestroyFrameResources)
			leftChain = new XrSwapchain( Runtime.Api, Session.Handle, device, size, "OpenXR left eye" );
			rightChain = new XrSwapchain( Runtime.Api, Session.Handle, device, size, "OpenXR right eye" );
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

		eyeTargets =
		[
			Texture.CreateRenderTarget().WithSize( size.x, size.y ).WithFormat( swapchains[0].EyeFormat ).Create( "VR left eye" ),
			Texture.CreateRenderTarget().WithSize( size.x, size.y ).WithFormat( swapchains[1].EyeFormat ).Create( "VR right eye" ),
		];

		PrepareDepth( device, size );
		return true;
	}

	/// <summary>The depth swap chains, where the runtime takes depth. Without them the eyes go with colour alone.</summary>
	static void PrepareDepth( Borealis.Vulkan.Device device, Vector2Int size )
	{
		if ( !Runtime.SupportsDepthLayer ) return;

		XrSwapchain left = null, right = null;
		try
		{
#pragma warning disable CA2000 // Kept in depthChains, disposed with the eyes (DestroyEyes)
			left = new XrSwapchain( Runtime.Api, Session.Handle, device, size, "OpenXR left eye depth", depth: true );
			right = new XrSwapchain( Runtime.Api, Session.Handle, device, size, "OpenXR right eye depth", depth: true );
#pragma warning restore CA2000
			depthChains = [left, right];
			left = right = null;
		}
		catch ( XrException e )
		{
			Log.Warning( $"Can't make the eyes' depth swap chains, the eyes go without depth: {e.Message}" );
			return;
		}
		finally
		{
			left?.Dispose();
			right?.Dispose();
		}

		depthTargets =
		[
			Texture.CreateRenderTarget().WithSize( size.x, size.y ).WithFormat( ImageFormat.D32 ).Create( "VR left eye depth" ),
			Texture.CreateRenderTarget().WithSize( size.x, size.y ).WithFormat( ImageFormat.D32 ).Create( "VR right eye depth" ),
		];
	}

	/// <summary>
	/// On the render thread, once both <see cref="EyeTarget"/>s are drawn: copy them into the swap chains' images, submit
	/// that, give the images back and fill the projection layer's <paramref name="views"/> with the poses the eyes drew
	/// from. The <see cref="EyeDepthTarget"/>s, if any, go the same way, described by <paramref name="depths"/> chained to
	/// the views for <paramref name="zNear"/> and <paramref name="zFar"/> in world units. False when nothing could be
	/// submitted: the frame then ends with no layer.
	/// </summary>
	internal static unsafe bool SubmitEyes( in FrameViews eyes, XrCompositionLayerProjectionView* views, XrCompositionLayerDepthInfoKHR* depths, float zNear, float zFar )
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

		var withDepth = depthChains is not null && depthTargets is not null && SubmitDepth;
		var count = withDepth ? 4 : 2;
		Span<Borealis.Vulkan.TextureHandle> images = stackalloc Borealis.Vulkan.TextureHandle[count];
		var acquired = 0;
		try
		{
			using ( device.LockGraphicsQueue() )
			{
				for ( ; acquired < count; acquired++ )
				{
					if ( !ChainAt( acquired ).Acquire( out images[acquired] ) ) return false;
				}
			}

			using ( Graphics.Scope.CreateOn( backend ) )
			{
				for ( var i = 0; i < count; i++ ) backend.CopyToXrImage( i < 2 ? eyeTargets[i] : depthTargets[i - 2], images[i], depth: i >= 2 );
			}

			device.Flush();
		}
		finally
		{
			using ( device.LockGraphicsQueue() )
			{
				for ( var i = 0; i < acquired; i++ ) ChainAt( i ).Release();
			}
		}

		views[0] = new XrCompositionLayerProjectionView { type = XrStructureType.CompositionLayerProjectionView, pose = eyes.Left.Pose, fov = eyes.Left.Fov, subImage = swapchains[0].SubImage };
		views[1] = new XrCompositionLayerProjectionView { type = XrStructureType.CompositionLayerProjectionView, pose = eyes.Right.Pose, fov = eyes.Right.Fov, subImage = swapchains[1].SubImage };

		if ( withDepth )
		{
			for ( var i = 0; i < 2; i++ )
			{
				depths[i] = DepthInfo( depthChains[i].SubImage, zNear, zFar, WorldScale );
				views[i].next = &depths[i];
			}
		}

		return true;
	}

	/// <summary>The colour swap chains, then the depth ones.</summary>
	static XrSwapchain ChainAt( int i ) => i < 2 ? swapchains[i] : depthChains[i - 2];

	/// <summary>Borealis's <c>RenderSystem.MainWorldMinZ</c>: the depth the scene's far plane draws at, the 3D skybox below it.</summary>
	internal const float SceneMinDepth = 0.02f;

	/// <summary>
	/// What an eye's depth means to the compositor. Borealis draws reverse-Z, the scene from depth 1 at the near plane down
	/// to <see cref="SceneMinDepth"/> at the far one; OpenXR takes a reversed range as a near distance greater than the far
	/// one. Distances in metres, from world units at <paramref name="worldScale"/>.
	/// </summary>
	internal static XrCompositionLayerDepthInfoKHR DepthInfo( XrSwapchainSubImage image, float zNear, float zFar, float worldScale )
	{
		var toMetres = 1f.InchToMeter() / worldScale;
		return new XrCompositionLayerDepthInfoKHR
		{
			type = XrStructureType.CompositionLayerDepthInfoKHR,
			subImage = image,
			minDepth = SceneMinDepth,
			maxDepth = 1.0f,
			nearZ = zFar * toMetres,
			farZ = zNear * toMetres,
		};
	}

	/// <summary>
	/// On the main thread: the eyes are made again at their new size when <see cref="RenderScale"/> changed. They're let
	/// go here, with the render thread joined; the next stereo camera makes them.
	/// </summary>
	static void ResizeEyes()
	{
		if ( eyeTargets is null ) return;

		var size = EyeSize;
		if ( eyeTargets[0].Width == size.x && eyeTargets[0].Height == size.y ) return;

		BorealisVulkanRenderBackend.JoinRenderThread();
		DestroyEyes();
		EyeRenderTargetSize = new Vector2( size.x, size.y );
		Log.Trace( $"Eye render target dims: {EyeRenderTargetSize}" );
	}

	/// <summary>The swap chains and eye targets the session's frames drew with, let go with the session.</summary>
	static void DestroyFrameResources()
	{
		mainViews = default;
		waitedFrame = default;
		renderFrame = default;
		PoseTime = 0;
		requestedRate = 0;
		DestroyEyes();
	}

	static void DestroyEyes()
	{
		eyesFailed = false;
		ForgetLastLayer();

		if ( swapchains is not null )
		{
			// Nothing on the GPU may still read or write the images
			GraphicsDevice.WaitIdle();
			foreach ( var swapchain in swapchains ) swapchain.Dispose();
			swapchains = null;
		}

		if ( depthChains is not null )
		{
			GraphicsDevice.WaitIdle();
			foreach ( var swapchain in depthChains ) swapchain.Dispose();
			depthChains = null;
		}

		if ( eyeTargets is not null )
		{
			foreach ( var target in eyeTargets ) target.Dispose();
			eyeTargets = null;
		}

		if ( depthTargets is not null )
		{
			foreach ( var target in depthTargets ) target.Dispose();
			depthTargets = null;
		}
	}
}
