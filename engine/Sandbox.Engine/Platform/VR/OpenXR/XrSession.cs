namespace Sandbox.VR.OpenXR;

/// <summary>
/// An <c>XrSession</c> on Borealis.Vulkan's device, what fpxr's <c>Compositor</c> was: its tracking space, the lifecycle the
/// runtime drives through events, and the frame calls.
/// </summary>
internal sealed unsafe class XrSession : IDisposable
{
	readonly XrRuntime runtime;
	XrInstanceApi Api => runtime.Api;

	public ulong Handle { get; private set; }

	/// <summary>
	/// The space poses are in: the play area's (<c>STAGE</c>, origin on the floor), else the floor under the headset's
	/// starting point (<c>LOCAL_FLOOR</c>), else that starting point itself (<c>LOCAL</c>), with the floor wherever the head was.
	/// </summary>
	public ulong Space { get; private set; }
	public XrReferenceSpaceType SpaceType { get; private set; }

	public SessionState State { get; private set; } = SessionState.Unknown;

	/// <summary>Between <c>xrBeginSession</c> and <c>xrEndSession</c>: frames can be waited for, begun and ended.</summary>
	public bool IsRunning { get; private set; }

	/// <summary>What fpxr called ready: from READY to FOCUSED, frames are shown.</summary>
	public bool IsReady => State >= SessionState.Ready && State <= SessionState.Focused;

	/// <summary>An eye's recommended render size, and how many samples the runtime suggests.</summary>
	public Vector2Int EyeSize { get; }
	public uint RecommendedSamples { get; }
	public Vector2Int MaxEyeSize { get; }

	public XrSession( XrRuntime runtime, nint vkInstance, nint vkPhysicalDevice, nint vkDevice, uint queueFamily )
	{
		this.runtime = runtime;

		var binding = new XrGraphicsBindingVulkanKHR
		{
			type = XrStructureType.GraphicsBindingVulkanKHR,
			instance = vkInstance,
			physicalDevice = vkPhysicalDevice,
			device = vkDevice,
			queueFamilyIndex = queueFamily,
			queueIndex = 0,
		};

		var info = new XrSessionCreateInfo { type = XrStructureType.SessionCreateInfo, next = &binding, systemId = runtime.SystemId };
		ulong session = 0;
		Check( Api.xrCreateSession( runtime.Instance, &info, &session ), "xrCreateSession" );
		Handle = session;

		try
		{
			(Space, SpaceType) = CreatePlaySpace();

			var views = stackalloc XrViewConfigurationView[2];
			views[0] = new XrViewConfigurationView { type = XrStructureType.ViewConfigurationView };
			views[1] = new XrViewConfigurationView { type = XrStructureType.ViewConfigurationView };
			uint count = 0;
			Check( Api.xrEnumerateViewConfigurationViews( runtime.Instance, runtime.SystemId, XrViewConfigurationType.PrimaryStereo, 2, &count, views ), "xrEnumerateViewConfigurationViews" );

			EyeSize = new Vector2Int( (int)views[0].recommendedImageRectWidth, (int)views[0].recommendedImageRectHeight );
			MaxEyeSize = new Vector2Int( (int)views[0].maxImageRectWidth, (int)views[0].maxImageRectHeight );
			RecommendedSamples = Math.Max( 1, views[0].recommendedSwapchainSampleCount );
		}
		catch
		{
			Dispose();
			throw;
		}
	}

	(ulong, XrReferenceSpaceType) CreatePlaySpace()
	{
		uint count = 0;
		Check( Api.xrEnumerateReferenceSpaces( Handle, 0, &count, null ), "xrEnumerateReferenceSpaces" );
		var types = stackalloc XrReferenceSpaceType[(int)count];
		Check( Api.xrEnumerateReferenceSpaces( Handle, count, &count, types ), "xrEnumerateReferenceSpaces" );

		var type = XrReferenceSpaceType.Local;
		for ( var i = 0; i < count; i++ )
		{
			if ( types[i] == XrReferenceSpaceType.Stage ) type = XrReferenceSpaceType.Stage;
			else if ( types[i] == XrReferenceSpaceType.LocalFloor && runtime.SupportsLocalFloor && type != XrReferenceSpaceType.Stage ) type = XrReferenceSpaceType.LocalFloor;
		}

		return (CreateReferenceSpace( type ), type);
	}

	public ulong CreateReferenceSpace( XrReferenceSpaceType type )
	{
		var info = new XrReferenceSpaceCreateInfo { type = XrStructureType.ReferenceSpaceCreateInfo, referenceSpaceType = type, poseInReferenceSpace = XrPosef.Identity };
		ulong space = 0;
		Check( Api.xrCreateReferenceSpace( Handle, &info, &space ), $"xrCreateReferenceSpace( {type} )" );
		return space;
	}

	/// <summary>
	/// The runtime moved the session on: READY starts it, STOPPING ends it. Returns false once it's over (EXITING or
	/// LOSS_PENDING): the caller destroys the session.
	/// </summary>
	public bool OnStateChanged( SessionState state )
	{
		State = state;

		switch ( state )
		{
			case SessionState.Ready when !IsRunning:
				{
					var info = new XrSessionBeginInfo { type = XrStructureType.SessionBeginInfo, primaryViewConfigurationType = XrViewConfigurationType.PrimaryStereo };
					Check( Api.xrBeginSession( Handle, &info ), "xrBeginSession" );
					IsRunning = true;
					break;
				}

			case SessionState.Stopping when IsRunning:
				IsRunning = false;
				Check( Api.xrEndSession( Handle ), "xrEndSession" );
				break;

			case SessionState.Exiting:
			case SessionState.LossPending:
				return false;
		}

		return true;
	}

	/// <summary>Waits for the runtime's next frame. False with nothing to do when the session isn't running.</summary>
	public bool WaitFrame( out XrFrameState state )
	{
		state = new XrFrameState { type = XrStructureType.FrameState };
		if ( !IsRunning ) return false;

		var info = new XrFrameWaitInfo { type = XrStructureType.FrameWaitInfo };
		fixed ( XrFrameState* p = &state )
		{
			return Report( Api.xrWaitFrame( Handle, &info, p ), "xrWaitFrame" );
		}
	}

	public bool BeginFrame()
	{
		var info = new XrFrameBeginInfo { type = XrStructureType.FrameBeginInfo };
		var result = Api.xrBeginFrame( Handle, &info );

		// The previous frame was begun and never ended: it's dropped, this one goes ahead
		return result == XrResult.FrameDiscarded || Report( result, "xrBeginFrame" );
	}

	/// <summary>Ends the frame, with a projection layer of both eyes, or none (the runtime keeps its own view).</summary>
	public bool EndFrame( long displayTime, XrCompositionLayerProjectionView* views )
	{
		var layer = new XrCompositionLayerProjection
		{
			type = XrStructureType.CompositionLayerProjection,
			space = Space,
			viewCount = 2,
			views = views,
		};

		var layers = stackalloc void*[1];
		layers[0] = &layer;

		var info = new XrFrameEndInfo
		{
			type = XrStructureType.FrameEndInfo,
			displayTime = displayTime,
			environmentBlendMode = XrEnvironmentBlendMode.Opaque,
			layerCount = views is null ? 0u : 1u,
			layers = views is null ? null : layers,
		};

		return Report( Api.xrEndFrame( Handle, &info ), "xrEndFrame" );
	}

	/// <summary>Both eyes' poses in <see cref="Space"/> and their fields of view at <paramref name="time"/>.</summary>
	public bool LocateViews( long time, out VRSystem.EyeView left, out VRSystem.EyeView right )
	{
		left = right = default;
		if ( time == 0 ) return false;

		var info = new XrViewLocateInfo { type = XrStructureType.ViewLocateInfo, viewConfigurationType = XrViewConfigurationType.PrimaryStereo, displayTime = time, space = Space };
		var state = new XrViewState { type = XrStructureType.ViewState };
		var views = stackalloc XrView[2];
		views[0] = new XrView { type = XrStructureType.View };
		views[1] = new XrView { type = XrStructureType.View };

		uint count = 0;
		if ( !Report( Api.xrLocateViews( Handle, &info, &state, 2, &count, views ), "xrLocateViews" ) || count < 2 ) return false;

		const ulong valid = XrConst.ViewStateOrientationValid | XrConst.ViewStatePositionValid;
		if ( (state.viewStateFlags & valid) != valid ) return false;

		left = new VRSystem.EyeView { Pose = views[0].pose, Fov = views[0].fov };
		right = new VRSystem.EyeView { Pose = views[1].pose, Fov = views[1].fov };
		return true;
	}

	/// <summary>
	/// Where <paramref name="space"/> is in <see cref="Space"/> at <paramref name="time"/>, if it's tracked, and how fast it
	/// moves into <paramref name="velocity"/> when given.
	/// </summary>
	public bool Locate( ulong space, long time, out XrPosef pose, XrSpaceVelocity* velocity = null )
	{
		pose = XrPosef.Identity;
		if ( space == 0 || time == 0 ) return false;

		if ( velocity is not null ) *velocity = new XrSpaceVelocity { type = XrStructureType.SpaceVelocity };
		var location = new XrSpaceLocation { type = XrStructureType.SpaceLocation, next = velocity };
		if ( !Api.xrLocateSpace( space, Space, time, &location ).Succeeded() ) return false;

		const ulong valid = XrConst.SpaceLocationOrientationValid | XrConst.SpaceLocationPositionValid;
		if ( (location.locationFlags & valid) != valid ) return false;

		pose = location.pose;
		return true;
	}

	/// <summary>The display's refresh rate, where the runtime says (<c>XR_FB_display_refresh_rate</c>), else 0.</summary>
	public float RefreshRate()
	{
		if ( !runtime.SupportsRefreshRate || Api.xrGetDisplayRefreshRateFB == null ) return 0;

		float rate = 0;
		return Api.xrGetDisplayRefreshRateFB( Handle, &rate ).Succeeded() ? rate : 0;
	}

	/// <summary>The refresh rates the display can run at, where the runtime says; empty otherwise.</summary>
	public float[] RefreshRates()
	{
		if ( !runtime.SupportsRefreshRate || Api.xrEnumerateDisplayRefreshRatesFB == null ) return [];

		uint count = 0;
		if ( !Api.xrEnumerateDisplayRefreshRatesFB( Handle, 0, &count, null ).Succeeded() || count == 0 ) return [];

		var rates = new float[count];
		fixed ( float* p = rates )
		{
			if ( !Api.xrEnumerateDisplayRefreshRatesFB( Handle, count, &count, p ).Succeeded() ) return [];
		}

		return rates;
	}

	/// <summary>Ask the display to run at <paramref name="rate"/>, one of <see cref="RefreshRates"/>. It answers with an event.</summary>
	public bool RequestRefreshRate( float rate )
	{
		if ( !runtime.SupportsRefreshRate || Api.xrRequestDisplayRefreshRateFB == null ) return false;
		return Report( Api.xrRequestDisplayRefreshRateFB( Handle, rate ), "xrRequestDisplayRefreshRateFB" );
	}

	/// <summary>Asks the runtime to end the session; it answers with STOPPING then EXITING.</summary>
	public void RequestExit()
	{
		if ( IsRunning ) Api.xrRequestExitSession( Handle );
	}

	static void Check( XrResult result, string call )
	{
		if ( !result.Succeeded() ) throw new XrException( call, result );
	}

	/// <summary>
	/// A per-frame call's result: a failure is logged, as fpxr did, rather than thrown out of the frame. Losing the session
	/// or the instance goes to <see cref="VRSystem"/>, which shuts VR down.
	/// </summary>
	static bool Report( XrResult result, string call )
	{
		if ( result is XrResult.SessionLossPending or XrResult.ErrorSessionLost or XrResult.ErrorInstanceLost )
		{
			VRSystem.OnRuntimeLost( call, result );
			return false;
		}

		if ( result.Succeeded() ) return true;

		VRSystem.ReportFailure( call, result );
		return false;
	}

	public void Dispose()
	{
		if ( Handle == 0 ) return;

		if ( Space != 0 ) Api.xrDestroySpace( Space );
		Space = 0;

		Api.xrDestroySession( Handle );
		Handle = 0;
		IsRunning = false;
	}
}
