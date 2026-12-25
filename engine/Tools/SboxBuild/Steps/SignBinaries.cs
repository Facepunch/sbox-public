using static Facepunch.Constants;

namespace Facepunch.Steps;

/// <summary>
/// Signs all eligible binaries in the build output using the <c>sign</c> dotnet tool
/// with Azure Trusted Signing (artifact-signing). Auth is handled via DefaultAzureCredential
/// (expects AZURE_CLIENT_ID, AZURE_TENANT_ID, AZURE_CLIENT_SECRET in the environment).
/// </summary>
internal class SignBinaries
{
	internal ExitCode Run()
	{
		string rootDir = Directory.GetCurrentDirectory();

		var endpointUrl = Environment.GetEnvironmentVariable( "CODESIGN_ENDPOINT_URL" );
		var accountName = Environment.GetEnvironmentVariable( "CODESIGN_ACCOUNT_NAME" );
		var certificateProfile = Environment.GetEnvironmentVariable( "CODESIGN_CERTIFICATE_PROFILE" );

		if ( string.IsNullOrEmpty( endpointUrl ) || string.IsNullOrEmpty( accountName ) || string.IsNullOrEmpty( certificateProfile ) )
		{
			Log.Error( "Missing signing env vars — need CODESIGN_ENDPOINT_URL, CODESIGN_ACCOUNT_NAME, CODESIGN_CERTIFICATE_PROFILE" );
			return ExitCode.Failure;
		}

		var filesToSign = CollectFilesToSign( rootDir );

		if ( filesToSign.Count == 0 )
		{
			Log.Warning( "No files found to sign." );
			return ExitCode.Success;
		}

		// Installed (or updated) on every run as a global tool, and run from where that puts it:
		// the tools folder isn't necessarily on this process's PATH.
		if ( !Utility.RunProcess( "dotnet", "tool install --global sign --prerelease" ) )
		{
			Log.Error( "Failed to install the sign tool." );
			return ExitCode.Failure;
		}

		var signPath = Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.UserProfile ), ".dotnet", "tools",
			OperatingSystem.IsWindows() ? "sign.exe" : "sign" );
		if ( !File.Exists( signPath ) )
		{
			Log.Error( $"The sign tool wasn't installed at {signPath}" );
			return ExitCode.Failure;
		}

		// One command line can't name them all (SignBatches), so the tool runs once per batch that fits
		var options = $"code artifact-signing -ase \"{endpointUrl}\" -asa \"{accountName}\" -ascp \"{certificateProfile}\" -v warning -m 16";
		var batches = SignBatches.Split( filesToSign, SignBatches.ArgumentRoom( signPath, options ) );
		Log.Info( $"Signing {filesToSign.Count} files in {batches.Count} batches..." );

		var failed = 0;
		for ( var i = 0; i < batches.Count; i++ )
		{
			var batch = batches[i];
			if ( Utility.RunProcess( signPath, $"{options} {SignBatches.Arguments( batch )}", rootDir, timeoutMs: 600000 ) )
				continue;

			failed++;
			Log.Error( $"Failed to sign batch {i + 1} of {batches.Count}: {batch.Count} files, {Path.GetRelativePath( rootDir, batch[0] )} to {Path.GetRelativePath( rootDir, batch[^1] )}." );
		}

		if ( failed > 0 )
		{
			Log.Error( $"Failed to sign {failed} of {batches.Count} batches." );
			return ExitCode.Failure;
		}

		Log.Info( $"Successfully signed {filesToSign.Count} files." );
		return ExitCode.Success;
	}

	private static List<string> CollectFilesToSign( string rootDir )
	{
		var gamePath = Path.Combine( rootDir, "game" );
		var files = new List<string>();

		// bin/dotnet included: the .NET runtime there is our own build, so unlike Microsoft's it comes
		// unsigned, and Windows' reputation checks (Smart App Control, SmartScreen) treat it as unknown code.
		// It's signed as ours because it is: built from the runtime's source with our patches, which the
		// engine depends on. The two files Microsoft signed (msquic, DiaSymReader) are also passed to the tool.

		files.AddRange( Directory.EnumerateFiles( gamePath, "*.exe", SearchOption.AllDirectories ) );
		files.AddRange( Directory.EnumerateFiles( gamePath, "*.dll", SearchOption.AllDirectories )
			.Where( path => !Path.GetFileName( path.AsSpan() ).Equals( "nvngx_dlss.dll", StringComparison.OrdinalIgnoreCase ) ) );
		return files;
	}
}
