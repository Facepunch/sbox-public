using System;
using System.IO;
using static Facepunch.Constants;

namespace Facepunch.Steps;

internal class BuildAddons
{
	internal ExitCode Run( bool seedOnly )
	{
		try
		{
			string rootDir = Directory.GetCurrentDirectory();
			string gameDir = Path.Combine( rootDir, "game" );

			if ( !seedOnly && !BuildSolution( gameDir ) ) return ExitCode.Failure;

			Log.Info( "Seeding the bundled addon cache" );

			string projectBuildPath = Path.Combine( gameDir, "bin", "managed", "ProjectBuild" + (OperatingSystem.IsWindows() ? ".exe" : "") );
			if ( !File.Exists( projectBuildPath ) )
			{
				Log.Error( $"Error: ProjectBuild not found at {projectBuildPath}" );
				return ExitCode.Failure;
			}

			if ( !AddonCachePublisher.Build( gameDir, ( project, staging ) => Utility.RunProcess( projectBuildPath, $"--project \"{project}\" --seed-cache --out \"{staging}\"", gameDir ) ) )
				return ExitCode.Failure;

			Log.Info( "Bundled addon cache built successfully." );
			return ExitCode.Success;
		}
		catch ( Exception ex )
		{
			Log.Error( $"Build operations failed with error: {ex}" );
			return ExitCode.Failure;
		}
	}

	static bool BuildSolution( string gameDir )
	{
		Log.Info( "Step 1: Generate solution" );

		string sboxDevPath = Path.Combine( gameDir, "sbox-dev" + (OperatingSystem.IsWindows() ? ".exe" : "") );
		if ( !File.Exists( sboxDevPath ) )
		{
			Log.Error( $"Error: sbox-dev not found at {sboxDevPath}" );
			return false;
		}

		bool gameTestSuccess = Utility.RunProcess(
			sboxDevPath,
			"-generatesolution",
			gameDir
		);

		if ( !gameTestSuccess )
		{
			Log.Error( "Solution generation failed!" );
			return false;
		}

		Log.Info( "Step 2: Building Addons" );

		bool addonsSuccess = Utility.RunDotnetCommand(
			gameDir,
			"build \"s&box.slnx\""
		);

		if ( !addonsSuccess )
		{
			Log.Error( "Addons build failed!" );
			return false;
		}

		return true;
	}
}
