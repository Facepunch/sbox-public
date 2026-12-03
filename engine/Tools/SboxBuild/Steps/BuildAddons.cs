using System;
using System.IO;
using static Facepunch.Constants;

namespace Facepunch.Steps;

internal class BuildAddons
{
	internal ExitCode Run()
	{
		try
		{
			string rootDir = Directory.GetCurrentDirectory();
			string gameDir = Path.Combine( rootDir, "game" );

			Log.Info( "Step 1: Generate solution" );

			string sboxDevPath = Path.Combine( gameDir, "sbox-dev" + (OperatingSystem.IsWindows() ? ".exe" : "") );
			if ( !File.Exists( sboxDevPath ) )
			{
				Log.Error( $"Error: sbox-dev not found at {sboxDevPath}" );
				return ExitCode.Failure;
			}

			bool gameTestSuccess = Utility.RunProcess(
				sboxDevPath,
				"-generatesolution",
				gameDir
			);

			if ( !gameTestSuccess )
			{
				Log.Error( "Solution generation failed!" );
				return ExitCode.Failure;
			}

			Log.Info( "Step 2: Building Addons" );

			bool addonsSuccess = Utility.RunDotnetCommand(
				gameDir,
				"build \"s&box.slnx\""
			);

			if ( !addonsSuccess )
			{
				Log.Error( "Addons build failed!" );
				return ExitCode.Failure;
			}

			Log.Info( "Step 3: Precompiling bundled projects" );

			string projectBuildPath = Path.Combine( gameDir, "bin", "managed", "ProjectBuild" + (OperatingSystem.IsWindows() ? ".exe" : "") );
			if ( !File.Exists( projectBuildPath ) )
			{
				Log.Error( $"Error: ProjectBuild not found at {projectBuildPath}" );
				return ExitCode.Failure;
			}

			string[] bundledProjects = ["addons/menu/.sbproj", "addons/sandbox/sandbox.sbproj", "addons/benchmark/benchmark.sbproj"];
			foreach ( var project in bundledProjects )
			{
				if ( !Utility.RunProcess( projectBuildPath, $"--project \"{project}\" --runtime-only", gameDir ) )
				{
					Log.Error( $"Failed to precompile {project}." );
					return ExitCode.Failure;
				}
			}

			Log.Info( "Addons and bundled projects built successfully!" );
			return ExitCode.Success;
		}
		catch ( Exception ex )
		{
			Log.Error( $"Build operations failed with error: {ex}" );
			return ExitCode.Failure;
		}
	}
}
