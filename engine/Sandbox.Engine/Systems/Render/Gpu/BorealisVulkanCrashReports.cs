using NativeEngine;

namespace Sandbox;

/// <summary>
/// Uses the native crash reporter's tag names and fingerprints so GPU failures group with existing reports.
/// Logs every report before calling the native crash reporter.
/// </summary>
internal sealed class BorealisVulkanCrashReports : Borealis.Vulkan.ICrashReporter
{
	public static BorealisVulkanCrashReports Instance { get; } = new();

	// What's set for the next report, for its log line
	readonly Dictionary<string, string> tags = new();
	string fingerprint;

	/// <summary>The lost device's report. Null when it wasn't sent.</summary>
	public Engine.SentReport LostDevice { get; private set; }

	BorealisVulkanCrashReports()
	{
	}

	public void SetTag( string key, string value )
	{
		lock ( tags )
		{
			if ( value is null ) tags.Remove( key );
			else tags[key] = value;
		}

		Native( () => NativeErrorReporter.SetTag( key, value ) );
	}

	public void Breadcrumb( string category, string text ) => Native( () => NativeErrorReporter.Breadcrumb( false, category, text ) );

	public void SetFingerprint( string part1, string part2 = null, string part3 = null )
	{
		lock ( tags ) fingerprint = string.Join( ", ", new[] { part1, part2, part3 }.Where( p => p is not null ) );
		Native( () => NativeErrorReporter.SetFingerprint( part1, part2, part3 ) );
	}

	public void Send( string message, bool exiting = true, Borealis.Vulkan.GpuCrashReport report = null )
	{
		// Only a lost device ends the game. Running out of memory, a damaged cache or a PC that can't run it isn't a crash
		var crash = report is not null;
		string said;
		lock ( tags ) said = $"{message}; fingerprint [{fingerprint}]; tags {string.Join( ", ", tags.OrderBy( t => t.Key ).Select( t => $"{t.Key}={t.Value}" ) )}";
		Log.Info( $"{(crash ? "Crash report" : "Report")} sent: {said}" );

		Native( () =>
		{
			// Reserve the diagnostic text first. The JSON can be regenerated from the dump.
			const int budget = 50 * 1024 * 1024;
			var diagnostics = report?.Diagnostics;
			long remaining = budget - System.Text.Encoding.UTF8.GetByteCount( diagnostics ?? string.Empty );
			if ( remaining < 0 )
			{
				diagnostics = "GPU diagnostics exceeded the attachment budget.";
				remaining = budget - diagnostics.Length; // ASCII
			}
			var dump = Attachment( report?.AftermathPath, ref remaining );
			var fault = Attachment( report?.DeviceFaultPath, ref remaining );
			var json = Attachment( report?.AftermathJsonPath, ref remaining );
			var id = NativeErrorReporter.CaptureEvent( crash, "borealis_vulkan", message, diagnostics, dump, json, fault );
			if ( report is not null && !string.IsNullOrEmpty( id ) ) LostDevice = new( id, NativeErrorReporter.Dsn() );
		} );

		// Flush queued reports before process exit.
		if ( !exiting ) return;
		Native( () => NativeErrorReporter.Flush( 3000 ) );
		Sandbox.Engine.ErrorReporter.Flush();
	}

	// A missing or oversized vendor dump must not prevent the report itself from going out.
	static string Attachment( string path, ref long remaining )
	{
		if ( string.IsNullOrEmpty( path ) ) return null;
		try
		{
			var file = new System.IO.FileInfo( path );
			var size = file.Length;
			if ( size <= 0 || size > remaining ) return null;
			remaining -= size;
			// Native file reads can still require extended paths even when .NET accepts the original.
			var full = file.FullName;
			if ( !OperatingSystem.IsWindows() || full.Length < 260 || full.StartsWith( @"\\?\" ) ) return full;
			return full.StartsWith( @"\\" ) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
		}
		catch ( System.IO.IOException ) { return null; }
		catch ( UnauthorizedAccessException ) { return null; }
	}

	public nint ThreadCrashContext()
	{
		nint context = 0;
		Native( () => context = NativeErrorReporter.GraphicsCrashContext() );
		return context;
	}

	public nint PipelineLayoutCreates()
	{
		nint count = 0;
		Native( () => count = NativeErrorReporter.PipelineLayoutCreates() );
		return count;
	}

	/// <summary>Adds adapter details to native crash reports and tags this renderer as <c>borealis_vulkan</c>.</summary>
	public void UpdateGpu( Borealis.Vulkan.AdapterInfo adapter )
	{
		Native( () => NativeErrorReporter.UpdateGpu( adapter.Name, adapter.DeviceLocalBytes, adapter.DriverVersion, "vulkan" ) );
		SetTag( "borealis_vulkan", "yes" );
	}

	// A process without the native engine (a test's) has no crash reporter to call
	static void Native( Action call )
	{
		if ( Application.IsManagedOnly ) return;
		try { call(); }
		catch ( Exception ) { }
	}

	/// <summary>
	/// Checks the compiled shader and then its source to classify it as core or game content. Returns null if neither can be classified.
	/// </summary>
	public static string ShaderSource( string shader )
	{
		if ( string.IsNullOrWhiteSpace( shader ) ) return null;

		// Modules are named "<shader file> <entry>"
		var file = shader.Split( ' ', 2 )[0];
		var extension = file.LastIndexOf( '.' );
		var stem = extension > 0 && file[extension..].StartsWith( ".shader", StringComparison.OrdinalIgnoreCase ) ? file[..extension] : file;

		try
		{
			foreach ( var candidate in (ReadOnlySpan<string>)[$"{stem}.shader_c", $"{stem}.shader"] )
			{
				var inGame = EngineFileSystem.Mounted?.FileExists( candidate ) ?? false;
				var inCore = EngineFileSystem.CoreContent?.FileExists( candidate ) ?? false;
				if ( !inGame && !inCore ) continue;
				if ( !inCore ) return "game";
				if ( !inGame ) return "core";

				// Both have it: core unless what's loaded is a game's file over it
				var loaded = EngineFileSystem.Mounted.GetFullPath( candidate );
				var core = EngineFileSystem.CoreContent.GetFullPath( candidate );
				return loaded is null || core is null || string.Equals( loaded, core, StringComparison.OrdinalIgnoreCase ) ? "core" : "game";
			}
		}
		catch ( Exception )
		{
		}

		return null;
	}
}
