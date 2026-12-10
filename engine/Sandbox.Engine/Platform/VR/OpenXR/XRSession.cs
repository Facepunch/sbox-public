using static Facepunch.XR.OpenXR;
using GpuDevice = Borealis.Vulkan.Device;

namespace Facepunch.XR;

/// <summary>
/// A session on the renderer's Vulkan device: its events and frame loop, and a swap chain that holds both eyes side by side.
/// Controllers are read through it too (XRSession.Input.cs).
/// <para>
/// OpenXR uses the device's graphics queue in the calls that begin and end the session and the frame, acquire and release a
/// swap chain image, and make and destroy the session and swap chain. Those hold the queue's lock
/// (<see cref="GpuDevice.WithGraphicsQueue"/>); the calls that block on the runtime, which don't use the queue, don't.
/// </para>
/// </summary>
internal sealed unsafe partial class XRSession : IDisposable
{
	readonly XRInstance instance;
	readonly GpuDevice device;

	nint handle;
	nint appSpace;
	nint swapchain;

	/// <summary>
	/// Where the runtime has taken the session. Its frames run while it's ready, up to focused.
	/// </summary>
	public XrSessionState State { get; private set; }
	bool IsRunning => State is >= XrSessionState.Ready and <= XrSessionState.Focused;

	public uint EyeWidth { get; private set; }
	public uint EyeHeight { get; private set; }

	/// <summary>
	/// The swap chain image format (a VkFormat), and its images (VkImages): one eye's size by two wide.
	/// </summary>
	public long Format { get; private set; }
	public ulong[] Images { get; private set; }

	/// <summary>
	/// Whether the frame has begun, until <see cref="EndFrame"/>.
	/// </summary>
	public bool FrameOpen { get; private set; }

	/// <summary>
	/// Whether the open frame is drawn: the runtime wants it and the eyes are tracked.
	/// </summary>
	public bool ShouldRender => FrameOpen && shouldRender;

	/// <summary>
	/// Where the eyes were the last time they were tracked: the left, then the right. Looking ahead from the origin until then.
	/// </summary>
	public XrView[] Views { get; } = [XrView.Untracked, XrView.Untracked];

	readonly XrView[] locatedViews = [new XrView(), new XrView()];
	readonly XrCompositionLayerProjectionView[] projectionViews = [new(), new()];

	bool shouldRender;
	long displayTime;
	int acquiredIndex;
	bool imageAcquired;
	bool imageReady;

	XRSession( XRInstance instance, GpuDevice device )
	{
		this.instance = instance;
		this.device = device;
	}

	/// <summary>
	/// Make a session on <paramref name="device"/>, with the first of <paramref name="formats"/> (VkFormats) the runtime has
	/// for its swap chain. Null, with the reason logged, when that can't be done.
	/// </summary>
	public static XRSession Create( XRInstance instance, GpuDevice device, long[] formats )
	{
		var session = new XRSession( instance, device );

		if ( !session.Initialize( formats ) )
		{
			session.Dispose();
			return null;
		}

		return session;
	}

	bool Initialize( long[] formats )
	{
		// OpenXR wants the graphics requirements asked for before a session
		if ( !instance.GetGraphicsRequirements( out _ ) )
			return false;

		// A view for each eye, both the same size
		uint count = 0;
		if ( !Check( xrEnumerateViewConfigurationViews( instance.Handle, instance.SystemId, XrConstants.ViewConfigurationTypePrimaryStereo, 0, &count, null ), "Failed to count the headset's views" ) )
			return false;

		if ( count != 2 )
		{
			XrLog.Warning( "The headset doesn't have a view for each eye" );
			return false;
		}

		var eyes = stackalloc XrViewConfigurationView[2];
		eyes[0] = new XrViewConfigurationView();
		eyes[1] = new XrViewConfigurationView();

		if ( !Check( xrEnumerateViewConfigurationViews( instance.Handle, instance.SystemId, XrConstants.ViewConfigurationTypePrimaryStereo, 2, &count, eyes ), "Failed to get the headset's views" ) )
			return false;

		EyeWidth = eyes[0].recommendedImageRectWidth;
		EyeHeight = eyes[0].recommendedImageRectHeight;

		var native = device.Native;
		var created = OnQueue( () =>
		{
			var binding = new XrGraphicsBindingVulkanKHR
			{
				instance = native.Instance,
				physicalDevice = native.PhysicalDevice,
				device = native.Device,
				queueFamilyIndex = native.GraphicsFamily,
				queueIndex = native.GraphicsQueueIndex,
			};

			var info = new XrSessionCreateInfo { next = &binding, systemId = instance.SystemId };
			nint session;
			var result = xrCreateSession( instance.Handle, &info, &session );
			handle = result >= 0 ? session : 0;
			return result;
		}, "Failed to create the session" );

		return created && CreateAppSpace() && CreateSwapchain( formats ) && InitializeInput();
	}

	/// <summary>
	/// The space everything is placed in: the stage if the headset has one, else its starting place.
	/// </summary>
	bool CreateAppSpace()
	{
		var info = new XrReferenceSpaceCreateInfo { referenceSpaceType = XrConstants.ReferenceSpaceTypeStage };
		nint space;

		if ( xrCreateReferenceSpace( handle, &info, &space ) < 0 )
		{
			info.referenceSpaceType = XrConstants.ReferenceSpaceTypeLocal;

			if ( !Check( xrCreateReferenceSpace( handle, &info, &space ), "Failed to create the reference space" ) )
				return false;
		}

		appSpace = space;
		return true;
	}

	bool CreateSwapchain( long[] formats )
	{
		uint count = 0;
		if ( !Check( xrEnumerateSwapchainFormats( handle, 0, &count, null ), "Failed to count the swap chain formats" ) )
			return false;

		var supported = new long[count];

		fixed ( long* p = supported )
		{
			if ( !Check( xrEnumerateSwapchainFormats( handle, count, &count, p ), "Failed to get the swap chain formats" ) )
				return false;
		}

		Format = formats.FirstOrDefault( f => supported.Contains( f ) );
		if ( Format == 0 )
		{
			XrLog.Warning( "The headset has no swap chain format the engine can use" );
			return false;
		}

		var created = OnQueue( () =>
		{
			var info = new XrSwapchainCreateInfo
			{
				usageFlags = XrConstants.SwapchainUsageColorAttachment | XrConstants.SwapchainUsageTransferDst,
				format = Format,
				sampleCount = 1,
				width = EyeWidth * 2,
				height = EyeHeight,
				faceCount = 1,
				arraySize = 1,
				mipCount = 1,
			};

			nint chain;
			var result = xrCreateSwapchain( handle, &info, &chain );
			swapchain = result >= 0 ? chain : 0;
			return result;
		}, "Failed to create the swap chain" );

		if ( !created )
			return false;

		if ( !Check( xrEnumerateSwapchainImages( swapchain, 0, &count, null ), "Failed to count the swap chain images" ) )
			return false;

		var images = new XrSwapchainImageVulkanKHR[count];
		Array.Fill( images, new XrSwapchainImageVulkanKHR() );

		fixed ( XrSwapchainImageVulkanKHR* p = images )
		{
			if ( !Check( xrEnumerateSwapchainImages( swapchain, count, &count, p ), "Failed to get the swap chain images" ) )
				return false;
		}

		Images = images.Select( i => i.image ).ToArray();

		// Each eye is its half of the swap chain image
		for ( int eye = 0; eye < 2; eye++ )
		{
			projectionViews[eye].subImage = new XrSwapchainSubImage
			{
				swapchain = swapchain,
				imageRect = new XrRect2Di { x = eye * (int)EyeWidth, width = (int)EyeWidth, height = (int)EyeHeight },
			};
		}

		return Images.Length > 0;
	}

	/// <summary>
	/// Run a call that uses the graphics queue, logging its failure. Returns whether it succeeded.
	/// </summary>
	bool OnQueue( Func<XrResult> call, string failure )
	{
		var result = XrResult.Success;
		device.WithGraphicsQueue( () => result = call() );
		return Check( result, failure );
	}

	/// <summary>
	/// Handle the runtime's events, beginning and ending the session as it asks. Returns false once the runtime is done with
	/// the session or the instance.
	/// </summary>
	public bool PollEvents()
	{
		while ( true )
		{
			var buffer = new XrEventDataBuffer();
			if ( xrPollEvent( instance.Handle, &buffer ) != XrResult.Success )
				return true;

			if ( buffer.type == XrStructureType.EventDataInstanceLossPending )
				return false;

			if ( buffer.type != XrStructureType.EventDataSessionStateChanged )
				continue;

			State = ((XrEventDataSessionStateChanged*)&buffer)->state;
			XrLog.Trace( $"Session state changed to {State}" );

			switch ( State )
			{
				case XrSessionState.Ready:
					OnQueue( () =>
					{
						var info = new XrSessionBeginInfo { primaryViewConfigurationType = XrConstants.ViewConfigurationTypePrimaryStereo };
						return xrBeginSession( handle, &info );
					}, "Failed to begin the session" );
					break;

				case XrSessionState.Stopping:
					OnQueue( () => xrEndSession( handle ), "Failed to end the session" );
					break;

				case XrSessionState.Exiting:
				case XrSessionState.LossPending:
					return false;
			}
		}
	}

	/// <summary>
	/// Wait for the headset's turn, then begin the frame and find where the eyes are. False when there's no frame to draw:
	/// the session isn't running, or a call failed.
	/// </summary>
	public bool BeginFrame()
	{
		if ( FrameOpen || !IsRunning )
			return false;

		var frameState = new XrFrameState();
		var waitInfo = new XrFrameWaitInfo();

		// Blocks for the runtime's frame pacing
		if ( !Check( xrWaitFrame( handle, &waitInfo, &frameState ), "Failed to wait for the frame" ) )
			return false;

		displayTime = frameState.predictedDisplayTime;

		if ( !OnQueue( () =>
		{
			var info = new XrFrameBeginInfo();
			return xrBeginFrame( handle, &info );
		}, "Failed to begin the frame" ) )
			return false;

		var viewState = new XrViewState();
		var locateInfo = new XrViewLocateInfo { displayTime = displayTime, space = appSpace };
		uint count = 0;
		XrResult located;

		fixed ( XrView* p = locatedViews )
			located = xrLocateViews( handle, &locateInfo, &viewState, 2, &count, p );

		if ( !Check( located, "Failed to locate the eyes" ) || count != 2 )
		{
			// The frame has begun, so it has to end, with nothing shown
			Submit( false );
			return false;
		}

		// The poses are undefined while the eyes aren't tracked (the headset lost tracking): the last tracked views are kept,
		// and the frame isn't drawn
		const ulong trackedFlags = XrConstants.ViewStatePositionValid | XrConstants.ViewStateOrientationValid;
		var tracked = (viewState.viewStateFlags & trackedFlags) == trackedFlags;

		if ( tracked )
		{
			for ( int eye = 0; eye < 2; eye++ )
			{
				Views[eye] = locatedViews[eye];
				projectionViews[eye].pose = locatedViews[eye].pose;
				projectionViews[eye].fov = locatedViews[eye].fov;
			}
		}

		shouldRender = frameState.shouldRender != 0 && tracked;
		FrameOpen = true;
		SyncActions();
		return true;
	}

	/// <summary>
	/// Take the swap chain image to draw the eyes in, and wait until the headset is done with it (<see cref="Images"/> at
	/// <paramref name="index"/>). False when the frame isn't drawn, or the image can't be had.
	/// </summary>
	public bool TryAcquireImage( out int index )
	{
		index = 0;

		if ( !ShouldRender || imageAcquired )
			return false;

		if ( !OnQueue( () =>
		{
			var info = new XrSwapchainImageAcquireInfo();
			uint acquired = 0;
			var result = xrAcquireSwapchainImage( swapchain, &info, &acquired );
			acquiredIndex = (int)acquired;
			return result;
		}, "Failed to acquire a swap chain image" ) )
			return false;

		// It's released at the frame's end even if waiting for it fails. Waiting can block on the runtime
		imageAcquired = true;

		var waitInfo = new XrSwapchainImageWaitInfo { timeout = XrConstants.InfiniteDuration };
		if ( !Check( xrWaitSwapchainImage( swapchain, &waitInfo ), "Failed to wait for the swap chain image" ) )
			return false;

		imageReady = true;
		index = acquiredIndex;
		return true;
	}

	/// <summary>
	/// End the frame, showing the swap chain image if it was taken and drawn in. The GPU work that draws in it has to be on
	/// the queue by now.
	/// </summary>
	public void EndFrame()
	{
		if ( !FrameOpen )
			return;

		var showImage = ShouldRender && imageReady;
		FrameOpen = false;
		Submit( showImage );
	}

	void Submit( bool showImage )
	{
		device.WithGraphicsQueue( () =>
		{
			// An image that failed to release isn't shown
			if ( imageAcquired )
			{
				var releaseInfo = new XrSwapchainImageReleaseInfo();
				showImage &= Check( xrReleaseSwapchainImage( swapchain, &releaseInfo ), "Failed to release the swap chain image" );
			}

			fixed ( XrCompositionLayerProjectionView* p = projectionViews )
			{
				var layer = new XrCompositionLayerProjection { space = appSpace, viewCount = 2, views = p };
				var header = (void*)&layer;

				var info = new XrFrameEndInfo
				{
					displayTime = displayTime,
					layerCount = showImage ? 1u : 0u,
					layers = showImage ? &header : null,
				};

				Check( xrEndFrame( handle, &info ), "Failed to end the frame" );
			}
		} );

		imageAcquired = false;
		imageReady = false;
	}

	/// <summary>
	/// Destroy the session, and with it the swap chain and everything else made on it. The GPU must be done with the swap
	/// chain's images.
	/// </summary>
	public void Dispose()
	{
		if ( handle == 0 )
			return;

		XrLog.Trace( "Destroying the session" );
		device.WithGraphicsQueue( () => xrDestroySession( handle ) );
		handle = 0;
	}
}
