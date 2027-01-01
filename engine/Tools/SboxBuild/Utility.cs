using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Facepunch;

internal static class Utility
{
	public static bool RunDotnetCommand( string workingDirectory, string arguments )
	{
		return RunProcess( "dotnet", arguments, workingDirectory );
	}

	/// <summary>
	/// Runs an external process with standard output/error redirection and logging.
	/// </summary>
	/// <param name="executablePath">Path to the executable</param>
	/// <param name="arguments">Command line arguments</param>
	/// <param name="workingDirectory">Working directory for the process</param>
	/// <param name="waitForInput">If true, will pause and wait for user input after process completes</param>
	/// <param name="successExitCode">Exit code that indicates success (default 0)</param>
	/// <returns>True if the process exited with success code, false otherwise</returns>
	public static bool RunProcess(
	   string executablePath,
	   string arguments = "",
	   string workingDirectory = null,
	   Dictionary<string, string> environmentVariables = null,
	   int timeoutMs = 0,
	   int successExitCode = 0,
	   DataReceivedEventHandler onDataReceived = null,
	   DataReceivedEventHandler onErrorReceived = null )
	{
		using Process process = new Process();
		var output = Log.IsBootstrapActive && !Log.Verbose ? new StringBuilder() : null;
		void ReceiveOutput( string text, bool error = false )
		{
			if ( output != null )
			{
				lock ( output ) output.AppendLine( text );
			}
			if ( BuildDisplay.IsActive || Log.IsBootstrapActive ) Log.ProcessOutput( text, error );
			else if ( error ) Log.Error( text );
			else if ( onDataReceived != null ) Log.Record( text );
			else Log.Info( text );
		}

		void ReportFailure( string reason )
		{
			var message = $"{reason}\nCommand: {executablePath} {arguments}\nWorking directory: {Path.GetFullPath( string.IsNullOrEmpty( workingDirectory ) ? Directory.GetCurrentDirectory() : workingDirectory )}";
			if ( output != null )
			{
				lock ( output ) message += "\n" + output.ToString();
			}
			Log.Error( message );
		}

		process.StartInfo.FileName = executablePath;
		process.StartInfo.Arguments = arguments;
		process.StartInfo.UseShellExecute = false;
		process.StartInfo.RedirectStandardOutput = true;
		process.StartInfo.RedirectStandardError = true;
		process.StartInfo.CreateNoWindow = false;

		if ( !string.IsNullOrEmpty( workingDirectory ) )
		{
			process.StartInfo.WorkingDirectory = Path.Combine( Directory.GetCurrentDirectory(), workingDirectory );
		}

		// ProcessStartInfo inherits the parent environment. Only SboxBuild itself
		// needs the upload credentials, never test hosts or SteamCMD.
		foreach ( var key in new[] { "SYNC_R2_ACCESS_KEY_ID", "SYNC_R2_SECRET_ACCESS_KEY", "SYNC_R2_ENDPOINT", "SYNC_R2_BUCKET", "SBOX_BUILD_KEY" } )
			process.StartInfo.Environment.Remove( key );

		if ( environmentVariables != null )
		{
			foreach ( var envVar in environmentVariables )
			{
				if ( envVar.Value is null )
				{
					process.StartInfo.EnvironmentVariables.Remove( envVar.Key );
					continue;
				}

				process.StartInfo.EnvironmentVariables[envVar.Key] = envVar.Value;
			}
		}

		process.OutputDataReceived += ( sender, e ) =>
		{
			if ( e.Data != null )
			{
				ReceiveOutput( e.Data );

				if ( onDataReceived != null )
				{
					onDataReceived( sender, e );
				}
			}
		};

		process.ErrorDataReceived += ( sender, e ) =>
		{
			if ( e.Data != null )
			{
				ReceiveOutput( e.Data, error: true );
				onErrorReceived?.Invoke( sender, e );
			}
		};

		Log.ClearTail();
		Log.Detail( $"Command: {executablePath} {arguments}" );
		Log.Detail( $"Working directory: {Path.GetFullPath( string.IsNullOrEmpty( process.StartInfo.WorkingDirectory ) ? Directory.GetCurrentDirectory() : process.StartInfo.WorkingDirectory )}" );
		process.Start();

		process.BeginOutputReadLine();
		process.BeginErrorReadLine();

		// Timed waits do not drain asynchronous output handlers. Always finish with WaitForExit().
		var timer = Stopwatch.StartNew();
		while ( !process.WaitForExit( 100 ) )
		{
			if ( timeoutMs > 0 && timer.ElapsedMilliseconds >= timeoutMs )
			{
				try
				{
					process.Kill( entireProcessTree: true );
					process.WaitForExit();
				}
				catch ( InvalidOperationException ) { }
				catch ( System.ComponentModel.Win32Exception ex ) { Log.Error( $"Unable to stop process: {ex.Message}" ); }
				ReportFailure( $"Process timed out after {timeoutMs}ms" );
				return false;
			}
		}
		process.WaitForExit();

		bool success = process.ExitCode == successExitCode;

		if ( !success )
		{
			ReportFailure( $"Process failed with exit code: {process.ExitCode}" );
		}

		Log.Info( "" );

		return success;
	}

	/// <summary>
	/// The commit CI built: SBOX_BUILD_COMMIT when the workflow builds another commit than the event's (a [steam:<name>]
	/// PR's head rather than its merge commit; GITHUB_SHA can't be overridden), else GITHUB_SHA. Null outside CI.
	/// </summary>
	public static string BuildCommit()
	{
		var sha = Environment.GetEnvironmentVariable( "SBOX_BUILD_COMMIT" );
		if ( string.IsNullOrWhiteSpace( sha ) )
			sha = Environment.GetEnvironmentVariable( "GITHUB_SHA" );

		return string.IsNullOrWhiteSpace( sha ) ? null : sha.Trim();
	}

	/// <summary>
	/// Gets the version name from GitHub environment variables
	/// </summary>
	/// <returns>Version name string</returns>
	public static string VersionName()
	{
		var versionHash = BuildCommit() ?? "";
		versionHash = versionHash[..Math.Min( versionHash.Length, 7 )];

		var versionName = $"{DateTime.Now:yy.MM.dd}-{versionHash}";

		// tagged release, prefer tag name
		if ( Environment.GetEnvironmentVariable( "GITHUB_REF" )?.StartsWith( "refs/tags/" ) == true )
		{
			versionName = Environment.GetEnvironmentVariable( "GITHUB_REF_NAME" ) ?? "";
		}

		return versionName;
	}

	public static bool IsCi()
	{
		return Environment.GetEnvironmentVariable( "GITHUB_ACTIONS" ) != null;
	}

	/// <summary>
	/// Returns true if the PR touches native C++ code or interop definitions,
	/// meaning a full native rebuild is required.
	/// Falls back to true (safe default) when not in a PR context or if the diff fails.
	/// </summary>
	public static bool PrTouchesNativeCode()
	{
		var diffTarget = PrDiffBase();
		if ( diffTarget is null )
		{
			Log.Info( "GITHUB_BASE_REF not set; assuming native code is touched." );
			return true;
		}

		var touchesNative = !NativeInputsMatch( diffTarget );

		if ( touchesNative )
		{
			Log.Info( "PR touches native code or interop definitions; full native build required." );
		}
		else
		{
			Log.Info( "PR does not touch native code; public artifacts will be used." );
		}

		return touchesNative;
	}

	/// <summary>
	/// The commit a PR's changes are measured from: where it forked from its base branch, fetched into a shallow CI
	/// checkout. Null when this isn't a PR run (no GITHUB_BASE_REF).
	/// </summary>
	public static string PrDiffBase()
	{
		var baseRef = Environment.GetEnvironmentVariable( "GITHUB_BASE_REF" );
		if ( string.IsNullOrEmpty( baseRef ) )
			return null;

		// Ordinary PRs check out the tested merge and both parents. Compare against
		// that exact base even if master moves or the runner cannot fetch again.
		var baseSha = Environment.GetEnvironmentVariable( "SBOX_PR_BASE_SHA" );
		if ( !string.IsNullOrEmpty( baseSha ) )
		{
			string parents = null;
			if ( RunProcess( "git", "show -s --format=%P HEAD", onDataReceived: ( _, e ) => parents ??= e.Data )
				&& parents?.Split( ' ' ) is [var first, _] && first == baseSha )
				return first;
		}

		// In shallow CI checkouts origin/{baseRef} won't exist until we fetch it.
		// Fetch enough history to find the merge-base; a depth of 50 is sufficient for
		// typical PR branch lengths while keeping the fetch fast.
		RunProcess( "git", $"fetch --depth=128 origin {baseRef}" );

		// Try to compute the merge-base (the true fork point of this PR against the base
		// branch). Diffing HEAD against the merge-base avoids spurious "changes" when the
		// PR branch is behind the base branch — git diff FETCH_HEAD HEAD would include all
		// commits that exist on the base but not on the PR branch, incorrectly forcing a
		// full native rebuild.
		var mergeBaseLines = new List<string>();
		var mergeBaseSuccess = RunProcess(
			"git",
			"merge-base FETCH_HEAD HEAD",
			onDataReceived: ( _, e ) =>
			{
				if ( !string.IsNullOrWhiteSpace( e.Data ) )
					mergeBaseLines.Add( e.Data.Trim() );
			} );

		string diffTarget;
		if ( mergeBaseSuccess && mergeBaseLines.Count > 0 )
		{
			diffTarget = mergeBaseLines[0]; // SHA of the merge-base commit
		}
		else
		{
			// No merge-base found (very shallow clone or unrelated histories).
			// Fall back to FETCH_HEAD — same as the previous behaviour; safe but may
			// over-report changes.
			Log.Warning( "Could not determine merge-base; falling back to FETCH_HEAD for diff." );
			diffTarget = "FETCH_HEAD";
		}

		return diffTarget;
	}

	/// <summary>
	/// What the native binaries are built from, as git pathspecs: the sources, public modules included, and the
	/// interop definitions. The build tooling isn't counted. Keep .github/actions/native-cache in step.
	/// </summary>
	public const string NativeSources = "src/ engine/ThirdParty/box2d/ engine/ThirdParty/box3d/ engine/Definitions/ engine/Tools/InteropGen/ engine/manifest.def";

	/// <summary>
	/// Compares native build inputs at a commit against HEAD. Fails closed on Git errors.
	/// </summary>
	public static bool NativeInputsMatch( string commit )
	{
		var changed = false;
		// Keep the public fallback as strict as .github/actions/native-cache, including
		// shader sources embedded in engine2 and the platform's tracked binaries.
		var success = RunProcess(
			"git",
			$"diff --name-only --no-renames --no-ext-diff {commit} HEAD -- {NativeSources} engine/Tools/SboxBuild/ engine/Tools/ShaderProc/ game/core/shaders/legacy/ game/bin/{NativePlatform.Current.DirectoryName}/",
			onDataReceived: ( _, e ) =>
			{
				if ( !string.IsNullOrWhiteSpace( e.Data ) )
					changed = true;
			} );

		if ( !success )
			Log.Warning( $"Unable to compare native inputs from {commit}; native artifacts cannot be reused." );

		return success && !changed;
	}

	public static string CalculateSha256( string filePath )
	{
		using var sha256 = SHA256.Create();
		using var stream = File.OpenRead( filePath );
		var hash = sha256.ComputeHash( stream );
		return Convert.ToHexString( hash ).ToLowerInvariant();
	}

	/// <summary>
	/// Creates a hard link at <paramref name="linkPath"/> to <paramref name="targetPath"/>. Fails when they're
	/// on different volumes, or the file system doesn't support them.
	/// </summary>
	public static bool TryCreateHardLink( string linkPath, string targetPath )
	{
		if ( OperatingSystem.IsWindows() )
			return CreateHardLinkW( linkPath, targetPath, IntPtr.Zero );

		return link( targetPath, linkPath ) == 0;
	}

	[DllImport( "kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true )]
	private static extern bool CreateHardLinkW( string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes );

	[DllImport( "libc", SetLastError = true )]
	private static extern int link( string oldpath, string newpath );

	public static string FormatSize( long bytes )
	{
		if ( bytes <= 0 )
		{
			return "0 B";
		}

		string[] units = { "B", "KB", "MB", "GB", "TB", "PB" };
		var size = (double)bytes;
		var unitIndex = 0;

		while ( size >= 1024 && unitIndex < units.Length - 1 )
		{
			size /= 1024;
			unitIndex++;
		}

		return $"{size:0.##} {units[unitIndex]}";
	}

	// Steam and R2 can finish concurrently and append to the same job file.
	private static readonly object GitHubEnvLock = new();

	/// <summary>
	/// Sets a variable for later steps of the job, and for the rest of this process.
	/// </summary>
	public static void SetGitHubEnv( string name, string value )
	{
		Environment.SetEnvironmentVariable( name, value );

		var githubEnv = Environment.GetEnvironmentVariable( "GITHUB_ENV" );
		if ( string.IsNullOrEmpty( githubEnv ) )
			return;

		lock ( GitHubEnvLock )
			File.AppendAllText( githubEnv, $"{name}={value}{Environment.NewLine}" );
	}
}
