using Facepunch.XR;
using Sandbox.Utility;
using System.Runtime.InteropServices;
using System.Text;

namespace Sandbox.VR;

/// <summary>
/// VR through OpenXR (native fpxr), rendering on the Borealis.Vulkan device.
/// <para>
/// With <c>-vr</c> we look for a headset before the renderer makes its device, because the runtime decides which GPU and
/// Vulkan extensions to use (<see cref="CreateDevice"/>). The session starts once the game or menu is running.
/// Rendering is in VRSystem.Rendering.cs, controllers in VRSystem.Input.cs. fpxr's errors are logged, and setup that fails
/// leaves VR off. <c>-vrdebug</c> logs OpenXR's own messages too.
/// </para>
/// </summary>
internal static unsafe partial class VRSystem
{
	public enum States
	{
		Inactive,
		Standby,
		Active
	}

	public static States State { get; private set; }
	public static bool IsActive => State == States.Active;
	public static bool HasHeadset => instance.IsValid;
	public static float WorldScale { get; set; } = 1.0f;

	static readonly Logger Log = new( "OpenXR" );

	static bool initialized;
	static Instance instance;
	static Compositor compositor;
	static Facepunch.XR.Input input;

	/// <summary>
	/// Look for a headset, once. Called before the renderer makes its device.
	/// </summary>
	public static void Init()
	{
		if ( initialized )
			return;

		initialized = true;

		if ( !CommandLine.HasSwitch( "-vr" ) || CommandLine.HasSwitch( "-novr" ) )
			return;

		if ( Application.IsHeadless || !OperatingSystem.IsWindows() )
			return;

		if ( Application.IsStandalone && Standalone.Manifest?.IsVRProject != true )
			return;

		if ( !Instance.HasHeadset() )
		{
			Log.Info( "No headset found, VR is off" );
			return;
		}

		// fpxr's errors and warnings always reach the log: its calls return their failures rather than stopping the game
		delegate* unmanaged< nint, DebugCallbackType, void > onDebug = &OnDebug;
		ApplicationConfig.SetDebugCallback( (nint)onDebug );

		var debug = CommandLine.HasSwitch( "-vrdebug" );
		var info = new InstanceInfo { useDebugMessenger = debug };
		Encoding.ASCII.GetBytes( "s&box", new Span<byte>( info.appName, Constants.MaxAppNameSize - 1 ) );
		Encoding.ASCII.GetBytes( "core/cfg/fpxr/actions.json", new Span<byte>( info.actionManifestPath, Constants.MaxPathSize - 1 ) );

		instance = Instance.Create( info );
		if ( instance.IsNull )
		{
			Log.Warning( "Couldn't start OpenXR, VR is off" );
			return;
		}

		State = States.Active;
		Reset();
	}

	[UnmanagedCallersOnly]
	static void OnDebug( nint message, DebugCallbackType type )
	{
		var text = Marshal.PtrToStringUTF8( message );

		switch ( type )
		{
			case DebugCallbackType.Error:
				Log.Error( text );
				break;
			case DebugCallbackType.Warning:
				Log.Warning( text );
				break;
			default:
				Log.Trace( text );
				break;
		}
	}

	/// <summary>
	/// Make the renderer's device with <paramref name="create"/>: with VR on, on the headset's GPU with what its runtime needs.
	/// A device the headset can't have turns VR off, and the game starts flat.
	/// </summary>
	internal static BorealisVulkanRenderBackend CreateDevice( Func<VulkanDeviceRequirements, BorealisVulkanRenderBackend> create )
	{
		Init();

		if ( !IsActive )
			return create( null );

		var requirements = new VulkanDeviceRequirements(
			SplitExtensions( instance.GetRequiredInstanceExtensions() ),
			SplitExtensions( instance.GetRequiredDeviceExtensions() ),
			vkInstance => instance.GetVulkanPhysicalDevice( vkInstance ) );

		try
		{
			return create( requirements );
		}
		catch ( Borealis.Vulkan.GpuException e )
		{
			Log.Warning( $"The headset's GPU can't be used ({e.Message}), so VR is off" );
			Shutdown();
			return create( null );
		}
	}

	static string[] SplitExtensions( string extensions ) => (extensions ?? "").Split( ' ', StringSplitOptions.RemoveEmptyEntries );

	/// <summary>
	/// Turn VR off for good: the renderer's device is going away, or it couldn't be made on the headset's GPU.
	/// </summary>
	internal static void Shutdown()
	{
		DestroySession();

		if ( instance.IsValid )
			instance.Destroy();

		instance = default;
		State = States.Inactive;
	}

	public static void Enable()
	{
		if ( HasHeadset )
			State = States.Active;
	}

	public static void Disable()
	{
		if ( !IsActive )
			return;

		DestroySession();
		State = States.Standby;
	}

	internal static void Reset()
	{
		WorldScale = 1.0f;
	}

	/// <summary>
	/// Called at the start of every engine frame. Keeps the session running while the game or menu is up, handles the
	/// runtime's events and reads the controllers.
	/// </summary>
	internal static void FrameStart()
	{
		if ( !IsActive )
			return;

		if ( !Game.IsPlaying && !Game.IsMainMenuVisible )
		{
			DestroySession();
			Reset();
			return;
		}

		if ( compositor.IsNull && !CreateSession() )
			return;

		if ( !PumpEvents() )
		{
			// The user quit the session, or the runtime is shutting down
			Log.Info( "The OpenXR runtime ended the session, VR is off" );
			Disable();
			return;
		}

		// The head the game places this frame's cameras from, before it reads VRInput.Head
		cameraHead = eyesTracked ? GetHeadTransform() : null;
		VRInput.Current ??= new VRInput( new TrackedDevice( InputSource.LeftHand ), new TrackedDevice( InputSource.RightHand ) );
		VRInput.Current.Update();
	}

	static bool CreateSession()
	{
		if ( Device is not { } device )
			return false;

		var native = device.Native;
		var info = new VulkanInfo
		{
			vkInstance = native.Instance,
			vkPhysicalDevice = native.PhysicalDevice,
			vkDevice = native.Device,
			vkQueueIndex = native.GraphicsQueueIndex,
			vkQueueFamilyIndex = native.GraphicsFamily,
		};

		// OpenXR can use the graphics queue while it sets up
		var swapchain = XRResult.Error;
		device.WithGraphicsQueue( () =>
		{
			compositor = instance.CreateCompositor( info );

			if ( compositor.IsValid )
				swapchain = compositor.CreateSwapchain( FormatRgba8Srgb );
		} );

		if ( compositor.IsNull )
		{
			Log.Warning( "Couldn't create the headset's session, VR is off" );
			State = States.Standby;
			return false;
		}

		input = instance.GetInput();

		// Without a swap chain nothing reaches the headset: the game is better off flat
		if ( swapchain != XRResult.Success || !RegisterSwapchainImages( device ) )
		{
			Log.Warning( $"Couldn't create the headset's swap chain ({swapchain}), VR is off" );
			DestroySession();
			State = States.Standby;
			return false;
		}

		return true;
	}

	static void DestroySession()
	{
		if ( compositor.IsNull )
			return;

		if ( Device is { } device )
		{
			EndRenderFrame();

			// The swap chain images are destroyed with the session, so the GPU must be done with them
			device.WaitIdle();
			ForgetSwapchainImages( device );
			device.WithGraphicsQueue( () => compositor.Destroy() );
		}
		else
		{
			compositor.Destroy();
		}

		compositor = default;
		input = default;
		VRInput.Current = null;
		ForgetEyes();
	}

	/// <summary>
	/// Handle the runtime's events. Returns false once the runtime is done with the session.
	/// </summary>
	static bool PumpEvents()
	{
		while ( compositor.PumpEvent( out var e ) == XRResult.Success )
		{
			if ( e.type == EventType.InstanceLossPending )
				return false;

			if ( e.type != EventType.SessionStateChanged )
				continue;

			Log.Trace( $"Session state changed to {e.state}" );

			switch ( e.state )
			{
				// Beginning and ending the session can use the graphics queue
				case SessionState.Ready:
					Device?.WithGraphicsQueue( () => Check( compositor.BeginSession() ) );
					break;

				case SessionState.Stopping:
					Device?.WithGraphicsQueue( () => Check( compositor.EndSession() ) );
					break;

				case SessionState.Exiting:
				case SessionState.LossPending:
					return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Log a failed fpxr call.
	/// </summary>
	static void Check( XRResult result )
	{
		if ( result < XRResult.Success )
			Log.Warning( $"fpxr: {result}" );
	}
}
