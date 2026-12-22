using Facepunch.XR;
using Sandbox.Utility;

namespace Sandbox.VR;

/// <summary>
/// VR through OpenXR (<see cref="XRInstance"/>, <see cref="XRSession"/>), rendering on the Borealis.Vulkan device.
/// <para>
/// With <c>-vr</c> we look for a headset before the renderer makes its device, because the runtime decides which GPU and
/// Vulkan extensions to use (<see cref="CreateDevice"/>). The session starts once the game or menu is running.
/// Rendering is in VRSystem.Rendering.cs, controllers in VRSystem.Input.cs. OpenXR's errors are logged, and setup that fails
/// leaves VR off. <c>-vrdebug</c> logs OpenXR's own messages too.
/// </para>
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
	public static bool IsActive => State == States.Active;
	public static bool HasHeadset => instance is not null;
	public static float WorldScale { get; set; } = 1.0f;

	static readonly Logger Log = OpenXR.XrLog;

	static bool initialized;
	static XRInstance instance;
	static XRSession session;

	/// <summary>
	/// Look for a headset, once. Called before the renderer makes its device.
	/// </summary>
	public static void Init()
	{
		if ( initialized )
			return;

		initialized = true;

		if ( Application.IsManagedOnly || !CommandLine.HasSwitch( "-vr" ) || CommandLine.HasSwitch( "-novr" ) )
			return;

		if ( Application.IsHeadless || !OperatingSystem.IsWindows() )
			return;

		if ( Application.IsStandalone && Standalone.Manifest?.IsVRProject != true )
			return;

		if ( !XRInstance.HasHeadset() )
		{
			Log.Info( "No headset found, VR is off" );
			return;
		}

		instance = XRInstance.Create( "s&box", "cfg/fpxr/actions.json", CommandLine.HasSwitch( "-vrdebug" ) );
		if ( instance is null )
		{
			Log.Warning( "Couldn't start OpenXR, VR is off" );
			return;
		}

		State = States.Active;
		Reset();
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
			instance.InstanceExtensions,
			instance.DeviceExtensions,
			instance.GetVulkanPhysicalDevice );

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

	/// <summary>
	/// Turn VR off for good: the renderer's device is going away, or it couldn't be made on the headset's GPU.
	/// </summary>
	internal static void Shutdown()
	{
		DestroySession();

		instance?.Dispose();
		instance = null;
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

		if ( session is null && !CreateSession() )
			return;

		if ( !session.PollEvents() )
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

		session = XRSession.Create( instance, device, [FormatRgba8Srgb, FormatBgra8Srgb] );

		if ( session is null )
		{
			Log.Warning( "Couldn't create the headset's session, VR is off" );
			State = States.Standby;
			return false;
		}

		RegisterSwapchainImages( device );
		return true;
	}

	static void DestroySession()
	{
		if ( session is null )
			return;

		if ( Device is { } device )
		{
			EndRenderFrame();

			// The swap chain images are destroyed with the session, so the GPU must be done with them
			device.WaitIdle();
			ForgetSwapchainImages( device );
		}

		session.Dispose();
		session = null;
		VRInput.Current = null;
		ForgetEyes();
	}
}
