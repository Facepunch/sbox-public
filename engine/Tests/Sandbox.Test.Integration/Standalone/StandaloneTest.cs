using Editor;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace StandaloneTests;

/// <summary>
/// Tests for the Standalone export pipeline
/// </summary>
[TestClass]
public class StandaloneTest
{
	[TestInitialize]
	public void TestInitialize()
	{
		Project.Clear();
	}

	[TestCleanup]
	public void TestCleanup()
	{
		Project.Clear();
	}

	// Slow: full export plus booting a second engine. PR runs skip it, master runs it.
	[TestMethod]
	[TestCategory( "Slow" )]
	[DataRow( ExportPlatform.Windows )]
	[DataRow( ExportPlatform.Linux )]
	public async Task ExportAndRun( ExportPlatform platform )
	{
		var windows = platform == ExportPlatform.Windows;
		var host = windows ? OperatingSystem.IsWindows() : OperatingSystem.IsLinux();
		var folder = windows ? "win64" : "linuxsteamrt64";
		if ( !host && !File.Exists( Path.Combine( Environment.CurrentDirectory, "bin", "export", folder, windows ? "sbox-standalone.exe" : "sbox-standalone" ) ) )
			Assert.Inconclusive( $"Exporting for {platform} needs its files: SboxBuild export-platform {folder}" );

		var config = new ExportConfig { Platform = platform };
		var tempFolderName = Guid.NewGuid().ToString();
		config.TargetDir = Path.Combine( Path.GetTempPath(), tempFolderName, "sboxexportest" );
		config.AppId = 480; // SpaceWar AppID
		config.TargetIcon = "core/tools/images/hammer/appicon.ico"; // the wizard always offers one, so exercise the icon path

		// We'll test to make sure this env var isn't changed by running the exported game
		var oldEnginePath = Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE", EnvironmentVariableTarget.User );
		var newEnginePath = oldEnginePath;

		try
		{
			var project = Project.AddFromFile( "unittest/addons/spacewars/.sbproj" );
			config.Project = project;
			config.ExecutableName = project.Package.Ident;

			CleanOutput( config );

			//
			// Build the project
			//
			{
				var exporter = await StandaloneExporter.FromConfig( config );
				await exporter.Run();
			}

			//
			// The game is the standalone launcher's apphost with the game's identity in its PE
			// resources; the launcher assembly lives in bin/managed with the rest of the engine.
			// Nothing about the game's identity is a loose file in assets/.
			//
			{
				var executable = Path.Combine( config.TargetDir, windows ? $"{config.ExecutableName}.exe" : config.ExecutableName );
				Assert.IsTrue( File.Exists( executable ), "Export is missing its executable" );

				foreach ( var file in new[] { "sbox-standalone.dll", "sbox-standalone.runtimeconfig.json" } )
				{
					Assert.IsTrue( File.Exists( Path.Combine( config.TargetDir, "bin", "managed", file ) ), $"Export is missing bin/managed/{file}" );
				}

				// The engine's .NET runtime, which the executable looks for first, all of it
				var runtime = host ? Path.Combine( Environment.CurrentDirectory, "bin", "dotnet" )
					: Path.Combine( Environment.CurrentDirectory, "bin", "export", folder, "dotnet" );
				foreach ( var file in Directory.EnumerateFiles( runtime, "*", SearchOption.AllDirectories ) )
				{
					var relative = Path.GetRelativePath( runtime, file );
					Assert.IsTrue( File.Exists( Path.Combine( config.TargetDir, "bin", "dotnet", relative ) ), $"Export is missing bin/dotnet/{relative}" );
				}

				Assert.AreEqual( 1, Directory.GetFiles( config.TargetDir ).Length, $"Only the executable should sit in the export root, found: {string.Join( ", ", Directory.GetFiles( config.TargetDir ).Select( Path.GetFileName ) )}" );

				var assets = Path.Combine( config.TargetDir, Standalone.GamePath );
				Assert.IsFalse( File.Exists( Path.Combine( assets, ".sbproj" ) ), "Export shouldn't have a loose .sbproj" );
				Assert.IsFalse( File.Exists( Path.Combine( assets, "standalone.manifest.json" ) ), "Export shouldn't have a loose manifest" );

				// Only compiled assemblies ship - never the code archive (the game's source) or doc xml
				var binFiles = Directory.GetFiles( Path.Combine( assets, ".bin" ) ).Select( Path.GetFileName ).ToArray();
				Assert.IsTrue( binFiles.Length > 0, ".bin should contain the game's assemblies" );
				CollectionAssert.AreEquivalent( binFiles.Where( f => f.EndsWith( ".dll" ) ).ToArray(), binFiles, $".bin should only contain assemblies, has: {string.Join( ", ", binFiles )}" );

				var image = File.ReadAllBytes( executable );
				if ( windows )
				{
					// What Windows shows for the exe (Explorer, Defender, SmartScreen) is the game, not the template it was made from
					if ( host )
					{
						var versionInfo = FileVersionInfo.GetVersionInfo( executable );
						Assert.AreEqual( project.Config.Title, versionInfo.ProductName, "Executable's version info should name the game" );
						Assert.AreEqual( project.Config.Title, versionInfo.FileDescription, "Executable's version info should name the game" );
						Assert.IsFalse( (versionInfo.OriginalFilename ?? "").Contains( "sbox-standalone" ), "Executable still carries the template's version info" );
					}

					// Resource names are UTF-16 in the PE resource directory, RCDATA contents are our UTF-8 JSON
					foreach ( var resource in new[] { Standalone.ManifestResourceName, Standalone.ProjectConfigResourceName } )
					{
						Assert.IsTrue( image.AsSpan().IndexOf( System.Text.Encoding.Unicode.GetBytes( resource ) ) >= 0, $"Executable has no {resource} resource" );
					}
					Assert.IsTrue( image.AsSpan().IndexOf( System.Text.Encoding.UTF8.GetBytes( $"\"Ident\":\"{project.Config.Ident}\"" ) ) >= 0, "Executable's manifest doesn't name the game" );
				}
				else
				{
					// Whatever .NET SDK built the launcher, the game asks for nothing of the machine that exported it
					Assert.IsTrue( image.AsSpan().IndexOf( "/lib64/ld-linux-x86-64.so.2\0"u8 ) >= 0, "Executable doesn't use the standard loader" );
					Assert.IsTrue( image.AsSpan().IndexOf( "linuxbrew/.linuxbrew/lib/ld.so"u8 ) < 0, "Executable still asks for Homebrew's loader" );

					var data = StandaloneData.Read( executable );
					Assert.IsNotNull( data, "Executable carries no game data" );
					StringAssert.Contains( data[Standalone.ManifestResourceName], $"\"Ident\":\"{project.Config.Ident}\"" );
					Assert.IsTrue( data.ContainsKey( Standalone.ProjectConfigResourceName ), "Executable has no project config" );
				}

				// Nothing references surfaces as assets, without them every MeshComponent fails to build
				Assert.IsTrue( File.Exists( Path.Combine( config.TargetDir, "core", "surfaces", "default.surface_c" ) ), "Export is missing core/surfaces/default.surface_c" );
			}

			//
			// Run the exported project, make sure it launches and exits cleanly
			//
			if ( host )
			{
				using var process = new Process
				{
					StartInfo = new ProcessStartInfo
					{
						FileName = Path.Combine( config.TargetDir, windows ? $"{config.ExecutableName}.exe" : config.ExecutableName ),
						WorkingDirectory = config.TargetDir,
						Arguments = "-headless -test-standalone",
						RedirectStandardError = true,
						UseShellExecute = false,
						CreateNoWindow = true
					}
				};

				// The runtime it ships, not one these variables name: a player has neither
				foreach ( var variable in process.StartInfo.Environment.Keys.Where( x => x.StartsWith( "DOTNET_ROOT", StringComparison.OrdinalIgnoreCase ) ).ToArray() )
					process.StartInfo.Environment.Remove( variable );

				// forward error output so we know why it's failed, and note the runtime it reports (SboxStandalone/Launcher.cs)
				const string runtimeReport = "[test-standalone] runtime: ";
				string reportedRuntime = null;
				process.ErrorDataReceived += ( sender, e ) =>
				{
					if ( e.Data == null ) return;
					if ( e.Data.StartsWith( runtimeReport, StringComparison.Ordinal ) ) reportedRuntime ??= e.Data[runtimeReport.Length..];
					Console.Error.WriteLine( e.Data );
				};

				bool success = process.Start();
				Assert.IsTrue( success, "Failed to start standalone exe" );

				process.BeginErrorReadLine();

				// A hung exe would otherwise stall the whole serial suite - kill it after a generous timeout
				using var timeout = new CancellationTokenSource( TimeSpan.FromMinutes( 5 ) );

				try
				{
					await process.WaitForExitAsync( timeout.Token );
				}
				catch ( OperationCanceledException )
				{
					process.Kill( entireProcessTree: true );
					Assert.Fail( "Standalone exe didn't exit within 5 minutes - killed the process" );
				}

				int exitCode = process.ExitCode;
				Assert.AreEqual( 0, exitCode, $"Process exited with code {exitCode}" );

				// It ran on the runtime in its own bin/dotnet, which no .NET installed on the machine can stand in for
				Assert.IsNotNull( reportedRuntime, "The exported game didn't report its .NET runtime" );
				var exportedRuntime = Path.GetFullPath( Path.Combine( config.TargetDir, "bin", "dotnet" ) ) + Path.DirectorySeparatorChar;
				Assert.IsTrue( Path.GetFullPath( reportedRuntime ).StartsWith( exportedRuntime, StringComparison.OrdinalIgnoreCase ), $"The exported game ran on the .NET runtime in {reportedRuntime}, not its own in {exportedRuntime}" );
			}
		}
		finally
		{
			CleanOutput( config );

			newEnginePath = Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE", EnvironmentVariableTarget.User );

			if ( oldEnginePath != newEnginePath )
			{
				// Put it back so other tests still work
				Environment.SetEnvironmentVariable( "FACEPUNCH_ENGINE", oldEnginePath, EnvironmentVariableTarget.User );
			}
		}

		Assert.AreEqual( oldEnginePath, newEnginePath, "The standalone exe overwrote the user-level FACEPUNCH_ENGINE" );
	}

	private void CleanOutput( ExportConfig config )
	{
		if ( config?.TargetDir is null || !Directory.Exists( config.TargetDir ) )
			return;

		try
		{
			Directory.Delete( config.TargetDir, true );
		}
		catch ( IOException )
		{
			Thread.Sleep( 500 );
			Directory.Delete( config.TargetDir, true );
		}
		catch ( UnauthorizedAccessException )
		{
			Thread.Sleep( 500 );
			Directory.Delete( config.TargetDir, true );
		}
	}

}
