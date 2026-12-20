using System.Diagnostics;
using System.Net.Http.Json;

namespace CrashReporter;

class Program
{
	static async Task<int> Main( string[] args )
	{
		if ( args.Length < 1 )
		{
			Console.WriteLine( "Usage: CrashReporter.exe <path to envelope>" );
			return 1;
		}

		using var stream = File.OpenRead( args[0] );
		var envelope = await Envelope.FromFileStreamAsync( stream );

		var dsn = envelope.TryGetDsn();
		var eventId = envelope.TryGetEventId();

		var sentryEvent = envelope.TryGetEvent()?.TryParseAsJson();
		var tags = sentryEvent?["tags"] as System.Text.Json.Nodes.JsonObject;
		if ( GpuDumpFolder( envelope.FilePath, tags?["launch_guid"]?.ToString() ) is { } dumpFolder )
		{
			AttachAftermathFiles( envelope, dumpFolder );
			AttachDeviceFaultFile( envelope, dumpFolder );
		}

		// Attach the crashing process's log if available
		AttachLatestLog( envelope );

		// Attach managed stack traces from minidump (ClrMD)
		AttachManagedStacks( envelope );

		// Submit to Sentry
		var sentrySubmitted = false;
		string? sentryError = null;
		try
		{
			await SentryClient.SubmitEnvelopeAsync( dsn!, envelope );
			sentrySubmitted = true;
		}
		catch ( Exception ex )
		{
			sentryError = ex.Message;
			Console.WriteLine( $"Failed to submit to Sentry: {ex.Message}" );
		}

		// Submit to our own API
		var processName = sentryEvent?["contexts"]?["process"]?["name"]?.GetValue<string>();

		var shutdownCrash = tags?["shutdown_crash"]?.GetValue<string>() == "true";

		var payload = new
		{
			sentry_event_id = eventId,
			sentry_submitted = sentrySubmitted,
			sentry_error = sentryError,
			timestamp = sentryEvent?["timestamp"],
			version = sentryEvent?["release"],
			session_id = tags?["session_id"],
			activity_session_id = tags?["activity_session_id"],
			launch_guid = tags?["launch_guid"],
			gpu = tags?["gpu"],
			cpu = tags?["cpu"],
			mode = tags?["mode"],
			process_name = processName,
			shutdown_crash = shutdownCrash,
		};

		try
		{
			using var client = new HttpClient();
			await client.PostAsJsonAsync( "https://public.facepunch.com/sbox/event/crash/1/", payload );
		}
		catch ( Exception ex )
		{
			Console.WriteLine( $"Failed to submit to Facepunch: {ex.Message}" );
		}

		// Open browser to crash report page (only if Sentry has the data)
		var isBenchmark = Environment.GetEnvironmentVariable( "SBOX_MODE" ) == "BENCHMARK";
		if ( sentrySubmitted && !shutdownCrash && !isBenchmark )
		{
			Process.Start( new ProcessStartInfo( $"https://sbox.game/crashes/{eventId}" ) { UseShellExecute = true } );
		}

		return 0;
	}

	// A recent dump may belong to another running game or the previous launch.
	static string? GpuDumpFolder( string? envelopePath, string? launchId )
	{
		if ( string.IsNullOrEmpty( envelopePath ) || !Guid.TryParseExact( launchId, "N", out var launch ) )
			return null;

		var root = FindGameRoot( envelopePath );
		return root is null ? null : Path.Combine( root, ".source2", "gpu-dumps", launch.ToString( "N" ) );
	}

	/// <summary>
	/// Looks for the most recent NVIDIA Aftermath GPU crash dump files and attaches them to the envelope.
	/// Files in this launch's aftermath_dumps directory include:
	/// - *.nv-gpudmp - The GPU crash dump file
	/// - *.nv-gpudmp.json - The decoded JSON representation
	/// - *.nvdbg - Shader debug info files
	/// - *.spv - SPIR-V shader binaries
	/// </summary>
	static void AttachAftermathFiles( Envelope envelope, string dumpFolder )
	{
		try
		{
			var aftermathDir = Path.Combine( dumpFolder, "aftermath_dumps" );
			if ( !Directory.Exists( aftermathDir ) )
			{
				Console.WriteLine( $"No aftermath_dumps directory found at {aftermathDir}" );
				return;
			}

			// Find the most recent .nv-gpudmp file (the main crash dump)
			var dumpFiles = Directory.GetFiles( aftermathDir, "*.nv-gpudmp" )
				.Select( f => new FileInfo( f ) )
				.OrderByDescending( f => f.LastWriteTimeUtc )
				.ToList();

			if ( dumpFiles.Count == 0 )
			{
				Console.WriteLine( "No aftermath dump files found" );
				return;
			}

			// The game shows a message box between writing the dump and crashing, so allow for the user sitting on it
			var latestDump = dumpFiles[0];
			var cutoffTime = DateTime.UtcNow.Add( -GpuDumpMaxAge );

			if ( latestDump.LastWriteTimeUtc < cutoffTime )
			{
				Console.WriteLine( $"Most recent aftermath dump is too old: {latestDump.Name}" );
				return;
			}

			Console.WriteLine( $"Found aftermath dump: {latestDump.Name}" );

			// Collect all related files (written within 5 seconds of the dump)
			var minTime = latestDump.LastWriteTimeUtc.AddSeconds( -5 );
			var filesToAttach = Directory.GetFiles( aftermathDir )
				.Select( f => new FileInfo( f ) )
				.Where( f => f.LastWriteTimeUtc >= minTime )
				.Where( f => f.Extension is ".nv-gpudmp" or ".json" or ".nvdbg" or ".spv" )
				.Select( f => f.FullName )
				.ToList();

			// Attach each file
			long totalSize = 0;
			const long maxTotalSize = 50 * 1024 * 1024; // 50MB limit for all aftermath files

			foreach ( var filePath in filesToAttach )
			{
				try
				{
					var fileInfo = new FileInfo( filePath );
					if ( totalSize + fileInfo.Length > maxTotalSize )
					{
						Console.WriteLine( $"Skipping {fileInfo.Name} - would exceed size limit" );
						continue;
					}

					var data = File.ReadAllBytes( filePath );
					var filename = Path.GetFileName( filePath );
					var contentType = GetContentType( filename );

					envelope.AddAttachment( filename, data, contentType );
					totalSize += data.Length;

					Console.WriteLine( $"Attached: {filename} ({data.Length:N0} bytes)" );
				}
				catch ( Exception ex )
				{
					Console.WriteLine( $"Failed to attach {filePath}: {ex.Message}" );
				}
			}

			Console.WriteLine( $"Total aftermath attachments: {filesToAttach.Count}, Size: {totalSize:N0} bytes" );
		}
		catch ( Exception ex )
		{
			Console.WriteLine( $"Error attaching aftermath files: {ex.Message}" );
		}
	}

	static readonly TimeSpan GpuDumpMaxAge = TimeSpan.FromMinutes( 10 );

	/// <summary>
	/// Attaches the most recent gpu_crash_dumps/device_fault_*.bin, which only the GPU vendor can decode.
	/// </summary>
	static void AttachDeviceFaultFile( Envelope envelope, string dumpFolder )
	{
		try
		{
			var dumpDir = Path.Combine( dumpFolder, "gpu_crash_dumps" );
			if ( !Directory.Exists( dumpDir ) )
				return;

			var latest = Directory.GetFiles( dumpDir, "device_fault_*.bin" )
				.Select( f => new FileInfo( f ) )
				.OrderByDescending( f => f.LastWriteTimeUtc )
				.FirstOrDefault();

			if ( latest is null || latest.LastWriteTimeUtc < DateTime.UtcNow.Add( -GpuDumpMaxAge ) || latest.Length > 50 * 1024 * 1024 )
				return;

			envelope.AddAttachment( latest.Name, File.ReadAllBytes( latest.FullName ), "application/octet-stream" );
			Console.WriteLine( $"Attached: {latest.Name} ({latest.Length:N0} bytes)" );
		}
		catch ( Exception ex )
		{
			Console.WriteLine( $"Error attaching device fault file: {ex.Message}" );
		}
	}

	/// <summary>
	/// Attaches the most recent s&box log file (sbox.log or sbox-dev.log) if it exists and is under 10MB.
	/// </summary>
	static void AttachLatestLog( Envelope envelope )
	{
		try
		{
			var envelopePath = envelope.FilePath;
			if ( string.IsNullOrEmpty( envelopePath ) )
				return;

			// Walk upward to find the game directory that holds logs and the game executable
			var gameDir = FindGameRoot( envelopePath, "logs" );

			var logsDir = Path.Combine( gameDir ?? string.Empty, "logs" );
			if ( !Directory.Exists( logsDir ) )
			{
				Console.WriteLine( $"No logs directory found at {logsDir}" );
				return;
			}

			// Each process logs to logs/<process name>.log, another process's log would only mislead
			var processName = envelope.TryGetEvent()?.TryParseAsJson()?["contexts"]?["process"]?["name"]?.GetValue<string>();
			var logNames = string.IsNullOrEmpty( processName )
				? new[] { "sbox.log", "sbox-dev.log" }
				: new[] { $"{processName.Split( '.' )[0]}.log" };

			var candidates = logNames
				.Select( name => new FileInfo( Path.Combine( logsDir, name ) ) )
				.Where( fi => fi.Exists )
				.OrderByDescending( fi => fi.LastWriteTimeUtc )
				.ToList();

			if ( candidates.Count == 0 )
			{
				Console.WriteLine( "No log files found" );
				return;
			}

			var latest = candidates[0];
			const long maxLogSize = 10 * 1024 * 1024; // 10MB

			if ( latest.Length > maxLogSize )
			{
				Console.WriteLine( $"Skipping log {latest.Name} - exceeds 10MB limit" );
				return;
			}

			try
			{
				// Log may still be locked by the game, so open with shared read access
				using var fs = new FileStream( latest.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete );
				using var ms = new MemoryStream();
				fs.CopyTo( ms );
				var data = ms.ToArray();
				envelope.AddAttachment( latest.Name, data, "text/plain" );
				Console.WriteLine( $"Attached log: {latest.Name} ({data.Length:N0} bytes)" );
			}
			catch ( Exception ex )
			{
				Console.WriteLine( $"Failed to read log {latest.Name}: {ex.Message}" );
			}
		}
		catch ( Exception ex )
		{
			Console.WriteLine( $"Error attaching logs: {ex.Message}" );
		}
	}

	static string GetContentType( string filename )
	{
		return Path.GetExtension( filename ).ToLowerInvariant() switch
		{
			".log" => "text/plain",
			".json" => "application/json",
			".spv" => "application/x-spirv",
			".nvdbg" => "application/octet-stream",
			_ => "application/octet-stream"
		};
	}

	/// <summary>
	/// Walks upward from the starting path to find the nearest ancestor that looks like a game root
	/// (sbox or sbox-dev present, .exe on Windows). Optionally requires a specific subdirectory to exist.
	/// </summary>
	static string? FindGameRoot( string startPath, string? requiredSubdirectory = null )
	{
		var dir = Path.GetDirectoryName( startPath );
		while ( !string.IsNullOrEmpty( dir ) )
		{
			var isRoot = File.Exists( Path.Combine( dir, Executable( "sbox" ) ) ) || File.Exists( Path.Combine( dir, Executable( "sbox-dev" ) ) );
			var hasSubdir = requiredSubdirectory is null || Directory.Exists( Path.Combine( dir, requiredSubdirectory ) );

			if ( isRoot && hasSubdir )
			{
				return dir;
			}

			var parent = Path.GetDirectoryName( dir );
			if ( parent == dir )
			{
				break;
			}
			dir = parent;
		}

		return null;
	}

	static string Executable( string name ) => OperatingSystem.IsWindows() ? $"{name}.exe" : name;

	/// <summary>
	/// Checks if this is a retail build by looking for .version file in the game root.
	/// This file is only present in retail builds.
	/// </summary>
	static bool IsRetailBuild( string pathInGameDir )
	{
		var gameRoot = FindGameRoot( pathInGameDir );
		if ( gameRoot is null )
			return false;

		return File.Exists( Path.Combine( gameRoot, ".version" ) );
	}

	/// <summary>
	/// Finds the most recent minidump and extracts managed (.NET) stack traces using ClrMD.
	/// This provides visibility into C# frames that would otherwise appear as "unknown" in native dumps.
	/// </summary>
	static void AttachManagedStacks( Envelope envelope )
	{
		try
		{
			string? managedStacks = null;
			string? minidumpPathToDelete = null;

			// First, try to find a minidump file on disk (dev builds write full memory dumps)
			var envelopePath = envelope.FilePath;
			if ( !string.IsNullOrEmpty( envelopePath ) )
			{
				var gameDir = FindGameRoot( envelopePath );
				if ( !string.IsNullOrEmpty( gameDir ) )
				{
					var minidumpPath = ManagedStackExtractor.FindRecentMinidump( gameDir );
					if ( !string.IsNullOrEmpty( minidumpPath ) )
					{
						Console.WriteLine( $"Processing disk minidump: {minidumpPath}" );
						managedStacks = ManagedStackExtractor.ExtractManagedStacks( minidumpPath );

						// Mark for deletion after successful extraction
						if ( !string.IsNullOrEmpty( managedStacks ) )
						{
							minidumpPathToDelete = minidumpPath;
						}
					}
				}
			}

			if ( string.IsNullOrEmpty( managedStacks ) )
			{
				Console.WriteLine( "No managed stacks extracted" );
				return;
			}

			// Attach as a text file
			var data = System.Text.Encoding.UTF8.GetBytes( managedStacks );
			envelope.AddAttachment( "managed_stacks.txt", data, "text/plain" );
			Console.WriteLine( $"Attached managed stacks: {data.Length:N0} bytes" );

			// Delete the disk minidump after successful processing (retail builds only)
			// Dev builds (sbox-dev.exe) keep the minidump for debugging
			if ( !string.IsNullOrEmpty( minidumpPathToDelete ) && IsRetailBuild( minidumpPathToDelete ) )
			{
				try
				{
					File.Delete( minidumpPathToDelete );
					Console.WriteLine( $"Deleted processed minidump: {Path.GetFileName( minidumpPathToDelete )}" );
				}
				catch ( Exception ex )
				{
					Console.WriteLine( $"Failed to delete minidump: {ex.Message}" );
				}
			}
		}
		catch ( Exception ex )
		{
			Console.WriteLine( $"Error attaching managed stacks: {ex.Message}" );
		}
	}
}
