namespace Borealis.Vulkan;

/// <summary>
/// Receives device diagnostics through <see cref="DeviceOptions.CrashReporter"/>. Tag names and fingerprints match
/// the native Vulkan renderer so crash queries cover both renderers.
/// </summary>
public interface ICrashReporter
{
	/// <summary>Sets a tag for subsequent reports. A null value removes it.</summary>
	void SetTag( string key, string value );

	/// <summary>Add a breadcrumb: <paramref name="text"/> under <paramref name="category"/>.</summary>
	void Breadcrumb( string category, string text );

	/// <summary>Group the next report by these parts rather than its stack; null parts are left out.</summary>
	void SetFingerprint( string part1, string part2 = null, string part3 = null );

	/// <summary>
	/// Sends a report with the current crash context. Waits for delivery when <paramref name="exiting"/> is true.
	/// It's a crash only with a <paramref name="report"/>, a lost device's; anything else is sent as a warning.
	/// </summary>
	void Send( string message, bool exiting = true, GpuCrashReport report = null );

	/// <summary>
	/// The native crash context of the calling thread (a <c>GraphicsCrashContext_t</c>: the driver call it's in and the
	/// shader that call makes), which a native crash on this thread is tagged with; 0 for none. Asked once per thread.
	/// </summary>
	nint ThreadCrashContext();

	/// <summary>The native count of pipeline layouts being made (an int), for the crash tag; 0 for none.</summary>
	nint PipelineLayoutCreates();
}
