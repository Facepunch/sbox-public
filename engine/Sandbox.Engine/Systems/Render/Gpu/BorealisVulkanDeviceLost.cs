using NativeEngine;
using System.Threading;
using GpuDevice = Borealis.Vulkan.Device;
using GpuCrashReport = Borealis.Vulkan.GpuCrashReport;

namespace Sandbox;

/// <summary>
/// Reports the lost device and exits unless <c>-borealisvulkan-keeprunning</c> allows diagnostic tools to inspect the process.
/// </summary>
internal static class BorealisVulkanDeviceLost
{
	static int handled;

	/// <summary>Whether a thread has claimed the device loss for reporting.</summary>
	public static bool Handled => Volatile.Read( ref handled ) != 0;

	/// <summary>Editor callback that saves recovery copies of unsaved scenes and returns their paths.</summary>
	internal static Func<List<string>> SaveRecoveryCopies { get; set; }

	/// <summary>
	/// Send the device's loss report if it's lost and nothing has yet: the process is ending some other way than
	/// <see cref="Check"/> (shutting down, an exception nothing caught), so the report goes now, flushed before it does.
	/// Never sends a second.
	/// </summary>
	public static void ReportPending( GpuDevice device )
	{
		if ( device is null || !device.IsLost || device.LossReported ) return;
		try
		{
			var report = device.ReportLoss( BorealisVulkanCrashReports.ShaderSource );
			if ( report is not null ) Log.Error( report.Conclusion );
		}
		catch ( Exception e )
		{
			Log.Error( $"Couldn't send the GPU crash report: {e.Message}" );
		}
	}

	/// <summary>Handle the device's loss once, if it's lost. Called at the start of each frame and when a present fails.</summary>
	public static void Check( GpuDevice device )
	{
		if ( device is null || !device.IsLost || Interlocked.Exchange( ref handled, 1 ) != 0 ) return;

		// The detecting thread sets the lost flag before it finishes writing the report.
		device.WaitForLostReport();

		// Log the conclusion first and split diagnostics by line to avoid log truncation.
		GpuCrashReport report = null;
		try { report = device.ReportLoss( BorealisVulkanCrashReports.ShaderSource ); }
		catch ( Exception e ) { Log.Error( e, "Couldn't build the GPU crash report" ); }

		if ( report is not null )
		{
			foreach ( var line in report.Conclusion.Split( '\n', StringSplitOptions.RemoveEmptyEntries ) ) Log.Error( line );
			foreach ( var line in report.Diagnostics.Split( '\n', StringSplitOptions.RemoveEmptyEntries ) ) Log.Error( line );
		}
		else Log.Error( $"Borealis.Vulkan device lost. {device.LostReport}" );

		// Save recovery copies before showing the crash dialog.
		List<string> saved = null;
		try { saved = SaveRecoveryCopies?.Invoke(); }
		catch ( Exception e ) { Log.Error( e, "Couldn't save recovery copies" ); }

		if ( Utility.CommandLine.HasSwitch( "-borealisvulkan-keeprunning" ) ) return;

		// The window draws on the device that was just lost, from another process, so it may not manage to. Headless
		// processes only log the message box
		if ( !Engine.CrashDialog.ShowReport( Title, WindowText( report, saved ), BorealisVulkanCrashReports.Instance.LostDevice ) )
		{
			EngineGlobal.Plat_MessageBox( Title, SavedScenes( saved ) + Advice
				+ "If the problem persists please make an issue with your Log.txt and vulkaninfo" );
		}
		EngineGlobal.Plat_ExitProcess( 1 );
	}

	const string Title = "The GPU stopped responding";

	// Broken into lines about as long as the report's own. Shown on every platform, so it can't name one's own software
	const string Advice = "This is probably our fault. If it keeps happening, these sometimes help: updating your graphics\n"
		+ "driver, updating your operating system, or turning off any overlays.\n\n";

	static string SavedScenes( List<string> saved ) =>
		saved is { Count: > 0 } ? "Unsaved scenes were saved as copies beside them:\n" + string.Join( "\n", saved ) + "\n\n" : "";

	/// <summary>What the crash window shows: what matters to the user, what the report concluded, then the rest of it.</summary>
	internal static string WindowText( GpuCrashReport report, List<string> saved )
	{
		var text = SavedScenes( saved ) + Advice;
		if ( report is null ) return text.TrimEnd();

		// It's part way down the diagnostics, below everything it's drawn from
		return $"{text}{report.Conclusion}\n{report.Diagnostics.Replace( report.Conclusion, "" )}".TrimEnd();
	}
}
