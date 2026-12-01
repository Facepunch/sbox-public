using Sandbox.Engine;
using Sandbox.Utility;
using Sandbox.VR.OpenXR;

namespace Sandbox.VR;

/// <summary>
/// VR through OpenXR, on Borealis.Vulkan's device. The runtime is found before the device is made (<see cref="PreInit"/>),
/// which takes its Vulkan extensions and GPU; the session runs while a game plays or the menu shows, and stereo cameras
/// draw into it on the render thread (<c>VRSystem.Frame.cs</c>).
/// </summary>
internal static partial class VRSystem
{
	public enum States
	{
		Inactive,
		Standby,
		Active
	}

	public static States State { get; private set; }
	private static bool headsetChecked;
	public static bool IsActive => State == States.Active;

	private static float IPD { get; set; } = 0f;
	public static float IPDInches => IPD;
	public static float RefreshRate { get; private set; }
	public static List<TrackedDevice> TrackedDevices { get; private set; } = new();

	internal static Vector2 EyeRenderTargetSize { get; private set; }

	public static float WorldScale { get; set; } = 1.0f;
	public static bool HasHeadset { get; private set; }

	private static Logger Log = new( "OpenXR" );

	static XrRuntime Runtime;
	static XrSession Session;

	/// <summary>Taken around what the session does on the render thread and around its creation and destruction.</summary>
	static readonly object SessionLock = new();

	/// <summary>The session failed to start: not tried again until the game stops.</summary>
	static bool sessionFailed;

	/// <summary>The runtime lost the session (or the instance): it's shut down at the next frame start, on the main thread.</summary>
	static volatile bool sessionLost;

	/// <summary>
	/// Find the runtime and the headset before the Vulkan device is made, so it can take what the runtime asks of it. Does
	/// nothing without <c>-vr</c>, with <c>-novr</c>, headless, or in an exported game that isn't a VR project.
	/// </summary>
	internal static void PreInit()
	{
		if ( Runtime is not null ) return;

		if ( !CommandLine.HasSwitch( "-vr" ) || CommandLine.HasSwitch( "-novr" ) )
			return;

		if ( Application.IsHeadless )
			return;

		if ( Application.IsStandalone && Standalone.Manifest?.IsVRProject != true )
			return;

		Action<ulong, string> debug = CommandLine.HasSwitch( "-vrdebug" ) ? XrDebugCallback : null;
		Runtime = XrRuntime.Create( "s&box", debug, out var failure );

		if ( Runtime is null )
		{
			Log.Warning( $"VR is off: {failure}" );
			return;
		}

		HasHeadset = true;
		Log.Info( $"{Runtime.SystemName} on {Runtime.RuntimeName}" );
	}

	/// <summary>The device's optional instance extensions, with the runtime's.</summary>
	internal static IReadOnlyList<string> WithVulkanInstanceExtensions( IReadOnlyList<string> others )
	{
		if ( Runtime is null ) return others;
		return [.. others ?? [], .. Runtime.VulkanInstanceExtensions];
	}

	/// <summary>The device's optional device extensions, with the runtime's.</summary>
	internal static Func<nint, nint, IReadOnlyList<string>> WithVulkanDeviceExtensions( Func<nint, nint, IReadOnlyList<string>> others )
	{
		if ( Runtime is null ) return others;
		return ( instance, physicalDevice ) => [.. others?.Invoke( instance, physicalDevice ) ?? [], .. Runtime.VulkanDeviceExtensions];
	}

	/// <summary>The GPU the headset is on, which the device must use; null when VR isn't starting.</summary>
	internal static Func<nint, nint> VulkanAdapter => Runtime is null ? null : instance =>
	{
		try
		{
			return Runtime.GraphicsDevice( instance );
		}
		catch ( XrException e )
		{
			Log.Warning( $"Can't find the headset's GPU, using the default one: {e.Message}" );
			return 0;
		}
	};

	public static void Init()
	{
		if ( headsetChecked )
			return;

		headsetChecked = true;

		//
		// If we've already inited, don't do it again
		//
		if ( IsActive )
			return;

		if ( !HasHeadset )
			return;

		// The device was made without the runtime's GPU or extensions (another backend, or it failed): no session can be
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend )
		{
			Log.Warning( "VR is off: there's no Borealis.Vulkan device to render with" );
			return;
		}

		var (min, max) = Runtime.VulkanVersions;
		if ( max != 0 && max < XrConst.MakeVersion( 1, 3, 0 ) )
			Log.Warning( $"The OpenXR runtime was tested with Vulkan {FormatVersion( min )} to {FormatVersion( max )}; Borealis.Vulkan needs 1.3" );

		// All good, init
		{
			State = States.Active;
			Reset();
		}
	}

	static string FormatVersion( ulong xrVersion ) => $"{xrVersion >> 48}.{(xrVersion >> 32) & 0xffff}";

	[ConCmd( "vr_info", ConVarFlags.Protected )]
	public static void VrInfoConCommand()
	{
		if ( !IsActive )
		{
			Log.Info( "VR not initialized." );
			return;
		}

		Log.Info( $"Runtime: '{Runtime.RuntimeName}'" );
		Log.Info( $"Refresh rate: {RefreshRate}Hz" );
		Log.Info( $"Distance between eyes (IPD): {IPD} inches ({IPD.InchToMillimeter()}mm)" );
		Log.Info( $"Render target size: {EyeRenderTargetSize}" );
		Log.Info( $"System name: '{GetSystemName()}'" );
		Log.Info( $"Session state: {SessionState}" );
		Log.Info( $"Tracking space: {Session?.SpaceType}" );
		Log.Info( $"Hand tracking: {(Runtime.SupportsHandTracking ? "supported" : "not supported")}" );
		Log.Info( $"Controllers: {Actions?.Profiles[0] ?? "none"} (left), {Actions?.Profiles[1] ?? "none"} (right)" );

		Log.Info( $"------------------------------------------------------------------------------------------------------------------------" );

		Log.Info( $"Tracked objects:" );

		if ( Sandbox.Input.VR is null )
			return;

		int i = 0;
		foreach ( var trackedObject in Sandbox.Input.VR.TrackedObjects )
		{
			var device = trackedObject._trackedDevice;

			if ( device.IsActive )
			{
				Log.Info( $"Device {i}:" );
				Log.Info( $"\tType: {device.DeviceType}" );
				Log.Info( $"\tRole: {device.DeviceRole}" );
				Log.Info( $"\tIndex: {device.DeviceIndex}" );

				Log.Info( $"\tPosition: {device.Transform.Position}" );
				Log.Info( $"\tRotation: {device.Transform.Rotation.Angles()}" );

				Log.Info( $"\tInput source: \"{device.InputSource}\"" );

				Log.Info( $"------------------------------------------------------------------------------------------------------------------------" );
			}

			i++;
		}
	}

	internal static void FrameStart()
	{
		if ( sessionLost )
			ShutDownLostRuntime();

		if ( !IsActive )
		{
			// Events still come while VR is off in the editor: the instance can be lost, the session move on
			if ( Runtime is not null ) PollEvents();
			return;
		}

		// The session lives as long as VR is on, through the editor's play and stop: making it again flips the runtime to
		// its own home for seconds. Frames go on empty while nothing plays
		CreateSession();
		ResizeEyes();
		Update();

		if ( Game.IsPlaying || Game.IsMainMenuVisible )
		{
			// TODO: More than just controllers.. e.g. trackers
			// Not sure how easy this is to do nor how many people actually use them right now
			// since the biggest platform (by far) is Quest, which doesn't support trackers
			VRInput.Current ??= new VRInput( new TrackedDevice( Facepunch.XR.InputSource.LeftHand ), new TrackedDevice( Facepunch.XR.InputSource.RightHand ) );
			VRInput.Current.Update();
		}
	}

	internal static void FrameEnd()
	{
	}

	public static void Enable()
	{
		if ( IsActive || !HasHeadset )
			return;

		State = States.Active;
	}

	public static void Disable()
	{
		if ( !IsActive )
			return;

		State = States.Standby;
		DestroySession();
		sessionFailed = false;
	}

	internal static SessionState SessionState => Session?.State ?? SessionState.Unknown;

	static void CreateSession()
	{
		if ( Session is not null || sessionFailed || Runtime is null )
			return;

		if ( RenderBackend.Default is not BorealisVulkanRenderBackend backend )
			return;

		var native = backend.Device.Native;

		lock ( SessionLock )
		{
			try
			{
				Session = new XrSession( Runtime, native.Instance, native.PhysicalDevice, native.Device, native.GraphicsFamily );
			}
			catch ( XrException e )
			{
				Log.Warning( $"Couldn't start the VR session: {e.Message}" );
				sessionFailed = true;
				return;
			}
		}

		EyeRenderTargetSize = new Vector2( EyeSize.x, EyeSize.y );
		Reset();
		AttachActions();

		Log.Trace( $"Eye render target dims: {EyeRenderTargetSize}" );
		Log.Trace( $"Tracking space: {Session.SpaceType}" );
	}

	static void DestroySession()
	{
		if ( Session is null )
			return;

		// The render thread may be drawing into the session's images
		BorealisVulkanRenderBackend.JoinRenderThread();

		lock ( waitLock )
			lock ( SessionLock )
			{
				Session.RequestExit();
				DestroyFrameResources();
				Actions?.Detach();
				Session.Dispose();
				Session = null;
			}

		lock ( reportedFailures ) reportedFailures.Clear();

		ResumeDesktopPacing();
	}

	internal static void Update()
	{
		if ( Runtime is null )
			return;

		PollEvents();

		if ( Session is null )
			return;

		RefreshRate = Session.RefreshRate();
		ApplyRefreshRate();
		SyncActions();
		LocateForFrame();
	}

	static void PollEvents()
	{
		while ( Runtime is not null && Runtime.PollEvent( out var e ) )
		{
			HandleEvent( e );
		}
	}

	static unsafe void HandleEvent( in XrEventDataBuffer e )
	{
		fixed ( XrEventDataBuffer* p = &e )
		{
			switch ( p->type )
			{
				case XrStructureType.EventDataSessionStateChanged:
					{
						var changed = (XrEventDataSessionStateChanged*)p;
						Log.Trace( $"Session state changed to: {changed->state}" );

						if ( Session is null || changed->session != Session.Handle )
							break;

						bool keep;
						lock ( waitLock )
							lock ( SessionLock )
							{
								try
								{
									keep = Session.OnStateChanged( changed->state );
								}
								catch ( XrException ex )
								{
									Log.Warning( ex.Message );
									keep = true;
								}
							}

						if ( Session.IsRunning ) PaceToHeadset();
						else ResumeDesktopPacing();

						if ( !keep )
						{
							// The runtime is closing the session (it's quitting, or the headset went): stop until the game restarts
							DestroySession();
							sessionFailed = true;
						}

						break;
					}

				case XrStructureType.EventDataInstanceLossPending:
					OnRuntimeLost( "xrPollEvent", XrResult.ErrorInstanceLost );
					break;

				case XrStructureType.EventDataInteractionProfileChanged:
					OnInteractionProfileChanged();
					break;

				case XrStructureType.EventDataReferenceSpaceChangePending:
					{
						// The player recentred, or the play area changed: poses jump, so nothing carries over from before
						var changed = (XrEventDataReferenceSpaceChangePending*)p;
						Log.Trace( $"Tracking space {changed->referenceSpaceType} changes" );
						OnTrackingSpaceChanged();
						break;
					}

				case XrStructureType.EventDataDisplayRefreshRateChangedFB:
					{
						var changed = (XrEventDataDisplayRefreshRateChangedFB*)p;
						RefreshRate = changed->toDisplayRefreshRate;
						Log.Trace( $"Refresh rate changed to {RefreshRate}Hz" );
						break;
					}
			}
		}
	}

	/// <summary>
	/// Whether the headset paces the frames: while the session runs, <c>xrWaitFrame</c> holds each frame to the display's
	/// rate, so the desktop's vsync and frame caps would only fight it.
	/// </summary>
	internal static bool IsPaced => Session?.IsRunning == true;

	static bool pacing;

	static void PaceToHeadset()
	{
		if ( pacing ) return;
		pacing = true;
		GameWindow.Current?.Borealis?.SetVSync( false );
	}

	static void ResumeDesktopPacing()
	{
		if ( !pacing ) return;
		pacing = false;
		GameWindow.Current?.Borealis?.SetVSync( Sandbox.Engine.Settings.RenderSettings.Instance.VSync );
	}

	/// <summary>
	/// The runtime lost the session or the instance (the headset was unplugged, the runtime quit). Called from any thread;
	/// VR shuts down at the next frame start.
	/// </summary>
	internal static void OnRuntimeLost( string call, XrResult result )
	{
		if ( sessionLost ) return;
		sessionLost = true;
		Log.Warning( $"{call}: {result}, VR is shutting down" );
	}

	static void ShutDownLostRuntime()
	{
		sessionLost = false;
		DestroySession();

		State = States.Inactive;
		HasHeadset = false;
		Actions?.Dispose();
		Actions = null;
		Runtime?.Dispose();
		Runtime = null;
		VRInput.Current = null;
	}

	/// <summary>
	/// A per-frame call failed: logged, as fpxr did, and the frame goes on. Each call and result is logged once a session,
	/// since a call that fails tends to fail every frame.
	/// </summary>
	internal static void ReportFailure( string call, XrResult result )
	{
		lock ( reportedFailures )
		{
			if ( !reportedFailures.Add( (call, result) ) ) return;
		}

		Log.Warning( $"{call}: {result}" );
	}

	// Calls from the main, render and frame threads
	static readonly HashSet<(string Call, XrResult Result)> reportedFailures = new();

	private static void XrDebugCallback( ulong severity, string message )
	{
		if ( (severity & XrConst.DebugSeverityError) != 0 ) Log.Error( message );
		else if ( (severity & XrConst.DebugSeverityWarning) != 0 ) Log.Warning( message );
		else if ( (severity & XrConst.DebugSeverityInfo) != 0 ) Log.Info( message );
		else Log.Trace( message );
	}


	internal static void Reset()
	{
		WorldScale = 1.0f;
	}

	internal static string GetSystemName() => Runtime?.SystemName;
}
