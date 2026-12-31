using Borealis.Gpu;
using Borealis.Vulkan;
using NativeEngine;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Reports GPU startup failures and the first swap-chain failure.
/// </summary>
internal static class BorealisVulkanStartup
{
	/// <summary>
	/// What Borealis.Backend throws, as an <see cref="InvalidOperationException"/>, when it goes to read the engine's shaders and
	/// has no <c>core/shaders</c> to read them from. It's thrown for nothing else.
	/// </summary>
	const string NoShaderFolder = "No content folder to find the engine's shaders in";

	/// <summary>
	/// Creates and sets up the backend. Startup failures are reported to the player and propagate in unit tests.
	/// </summary>
	public static BorealisVulkanRenderBackend Create( Func<BorealisVulkanRenderBackend> create, Action<BorealisVulkanRenderBackend> setUp = null )
	{
		BorealisVulkanRenderBackend backend = null;
		try
		{
			backend = create();

			setUp?.Invoke( backend );
			WatchForUnreportedLoss();
			return backend;
		}
		catch ( Exception e ) when ( !Application.IsUnitTest )
		{
			var failure = AsStartupFailure( e, backend?.Device );
			Device.ReportStartupFailure( failure, BorealisVulkanCrashReports.Instance );
			// Logged as text: the crash report above is its report, not one of the managed exception reporter's as well
			Log.Error( e is GpuException ? $"Borealis.Vulkan couldn't start: {failure.Message}" : $"Borealis.Vulkan couldn't start: {e}" );

			if ( Application.IsManagedOnly ) throw;

			EngineGlobal.Plat_MessageBox( "Unable to Start Game", PlayerMessage( failure ) );
			EngineGlobal.Plat_ExitProcess( 1 );
			throw;
		}
	}

	/// <summary>
	/// Keep AMD's switchable graphics layer out of every Vulkan instance the process makes. On laptops with an AMD integrated
	/// GPU and another vendor's discrete one it can leave enumeration with no GPU or fail it, so the game finds none; the device
	/// picks its own GPU. Native's Vulkan renderer set the same variable before making its instance.
	/// </summary>
	public static void DisableSwitchableGraphicsLayer() => Environment.SetEnvironmentVariable( "DISABLE_LAYER_AMD_SWITCHABLE_GRAPHICS_1", "1" );

	/// <summary>
	/// A failure starting Borealis.Vulkan as the device's own startup failure: a <see cref="GpuException"/> with its stage as it
	/// is; anything else at <c>loader</c> when the Vulkan library or an entry point couldn't be loaded, else at <c>setup</c>
	/// on <paramref name="device"/>'s GPU (the backend's own setup failed once the device was made).
	/// </summary>
	internal static GpuException AsStartupFailure( Exception e, Device device )
	{
		if ( e is GpuException { Stage: not null } failure ) return failure;

		var stage = e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException ? "loader" : device is null && e is GpuException ? "device" : "setup";
		var adapter = device?.Adapter;
		IReadOnlyList<GpuAdapterProblem> adapters = adapter is null ? [] : [new GpuAdapterProblem( adapter.Name, adapter.VendorId, adapter.DeviceId, adapter.DriverVersion, adapter.ApiVersion, e.Message )];
		return new GpuException( e.Message, stage, adapters, e );
	}

	/// <summary>What the player's told when Borealis.Vulkan can't start, and what they can do about it.</summary>
	internal static string PlayerMessage( GpuException e )
	{
		// Steam puts the folder back, a graphics driver can't
		if ( e.InnerException is InvalidOperationException { Message: NoShaderFolder } ) return "The game's core/shaders folder couldn't be found, so it can't start.\n\nIn Steam, right-click the game and choose Properties > Installed Files > Verify integrity of game files.\nIf that doesn't fix it, install the game again.";

		var first = e.Adapters.Count > 0 ? e.Adapters[0] : null;
		var text = new System.Text.StringBuilder();
		if ( e.Stage == "loader" ) text.Append( $"The game couldn't start Vulkan. It requires a Vulkan 1.2 or newer loader and a Vulkan 1.3 capable GPU and driver.\n\n{e.Message}\n\n" );
		else if ( first is null && e.Stage == "setup" ) text.Append( $"The graphics device couldn't be started: {e.Message}\n\n" );
		else if ( first is null ) text.Append( $"No graphics device that can run the game was found: {e.Message}\n\n" );
		else if ( e.Stage == "device" || e.Stage == "setup" ) text.Append( $"Your graphics device \"{first.Name}\" couldn't be started ({first.Missing}).\n\n" );
		else text.Append( $"Your graphics device \"{first.Name}\" does not meet the minimum requirements to start the game.\n\n" );

		foreach ( var a in e.Adapters ) text.Append( $"{a.Name} (driver {a.DriverVersion}): {a.Missing}\n" );
		text.Append( "\nMake sure you have the latest graphics drivers installed.\nFor more information see: https://sbox.game/dev/" );
		return text.ToString();
	}

	static int swapChainReported;

	/// <summary>
	/// Reports the first swap-chain failure while the window continues retrying.
	/// </summary>
	public static void SwapChainFailed( Device device, GpuException e )
	{
		if ( device?.CrashReporter is not { } reporter || Interlocked.Exchange( ref swapChainReported, 1 ) != 0 ) return;
		ReportSwapChainFailure( device.Adapter, e, reporter );
	}

	/// <summary><see cref="SwapChainFailed"/>'s report, to <paramref name="reporter"/>.</summary>
	internal static void ReportSwapChainFailure( AdapterInfo adapter, GpuException e, ICrashReporter reporter )
	{
		var failure = new GpuException( e.Message, "swap_chain", [new GpuAdapterProblem( adapter.Name, adapter.VendorId, adapter.DeviceId, adapter.DriverVersion, adapter.ApiVersion, e.Message )], e );
		Device.ReportStartupFailure( failure, reporter, exiting: false );
	}

	static int watching;

	/// <summary>
	/// A device lost and not yet reported when the process ends some other way than its frame's check (an exception nothing
	/// caught, an exit before the next frame) is reported then, as the process goes.
	/// </summary>
	static void WatchForUnreportedLoss()
	{
		if ( Interlocked.Exchange( ref watching, 1 ) != 0 ) return;
		AppDomain.CurrentDomain.UnhandledException += ( _, _ ) => BorealisVulkanDeviceLost.ReportPending( Graphics.BorealisVulkanDevice );
		AppDomain.CurrentDomain.ProcessExit += ( _, _ ) => BorealisVulkanDeviceLost.ReportPending( Graphics.BorealisVulkanDevice );
	}
}
