using static Facepunch.Constants;

namespace Facepunch.Steps;

internal class BuildManaged( bool clean, BuildConfiguration configuration, Func<ExitCode> alongsideLaunchers = null )
{
	/// <summary>
	/// The platforms a Windows Retail build makes ReadyToRun images for, and the runtime build each one's run on.
	/// </summary>
	static readonly (string Rid, string Platform, RemoteDeps.Dep Runtime)[] ReadyToRunTargets =
	[
		("win-x64", "win64", RemoteDeps.DotnetRuntime),
		("linux-x64", "linuxsteamrt64", RemoteDeps.DotnetRuntimeLinux),
	];

	/// <summary>Where the launchers look for a platform's images (LauncherEnvironment.ReadyToRunDllPath).</summary>
	static string ReadyToRunDir( string rootDir, string platform ) => Path.Combine( rootDir, "game", "bin", platform, "managed" );

	internal ExitCode Run() => BuildDisplay.Run( "Build managed code", () =>
	{
		string engineDir = Path.Combine( Directory.GetCurrentDirectory(), "engine" );
		string rootDir = Directory.GetCurrentDirectory();
		string publishRoot = null;

		try
		{
			Log.Info( "Step 1: Dotnet Clean" );
			if ( clean )
			{
				BuildDisplay.Status( "Clean managed projects" );
				if ( !Utility.RunDotnetCommand( engineDir, "clean -c Release Sandbox-Engine.slnx" ) )
					return ExitCode.Failure;
			}
			else
			{
				Log.Info( "Skipping dotnet clean as cleanBuild is false." );
			}

			Log.Info( "Step 2: Clear managed folder" );
			BuildDisplay.Status( "Clear managed output" );
			string managedDir = Path.Combine( rootDir, "game", "bin", "managed" );
			if ( Directory.Exists( managedDir ) )
			{
				try
				{
					Directory.Delete( managedDir, true );
					Directory.CreateDirectory( managedDir ); // Recreate the empty directory
					Log.Info( $"Successfully cleared directory: {managedDir}" );
				}
				catch ( Exception ex )
				{
					Log.Warning( $"Warning: Failed to clear directory: {managedDir}. Error: {ex.Message}" );
					// Continue execution since this is a warning in the original script
				}
			}
			else
			{
				Log.Info( $"Directory does not exist, creating: {managedDir}" );
				Directory.CreateDirectory( managedDir );
			}

			// ReadyToRun images of the bin/managed IL; only a Windows Retail build makes them again.
			// The launchers check an image matches its IL, this keeps them from piling up.
			foreach ( var (_, platform, _) in ReadyToRunTargets )
			{
				var readyToRunDir = ReadyToRunDir( rootDir, platform );
				if ( Directory.Exists( readyToRunDir ) )
					Directory.Delete( readyToRunDir, true );
			}

			// dotnet build restores the solution with the same configuration it compiles.
			Log.Info( "Step 3: Build Managed" );
			BuildDisplay.Status( "Build managed engine" );
			if ( !Utility.RunDotnetCommand( engineDir, "build -c Release Sandbox-Engine.slnx -p:TreatWarningsAsErrors=true" ) )
				return ExitCode.Failure;

			var launcherRid = OperatingSystem.IsWindows() ? "win-x64"
				: OperatingSystem.IsLinux() ? "linux-x64"
				: null;
			if ( launcherRid is not null )
			{
				Log.Info( $"Step 4: Publish {launcherRid} launchers (NativeAOT desktop, framework-dependent game hosts)" );
				publishRoot = Directory.CreateTempSubdirectory( "sbox-launchers-" ).FullName;
				var completedLaunchers = 0;
				BuildDisplay.Status( $"Publish {launcherRid} launchers" );

				var launcherProjects = new[]
				{
					"Sbox/Sbox.csproj",
					"SboxDev/Sbox-Dev.csproj",
					"StandaloneTest/Sbox-Launcher.csproj",
					"SboxServer/Sbox-Server.csproj",
					"SboxBench/SboxBench.csproj"
				};
				BuildDisplay.Progress( completedLaunchers, launcherProjects.Length );

				// Each launcher has its own obj and publish directory. Their shared references were
				// built above, so neither restore nor publish should traverse those projects again.
				void PublishLaunchers() => Parallel.ForEach( launcherProjects, project =>
				{
					if ( project == "StandaloneTest/Sbox-Launcher.csproj" )
					{
						BuildDisplay.Detail( "Publish NativeAOT launcher" );
						if ( !BuildLauncher.Publish( launcherRid, Path.Combine( rootDir, "game" ) ) )
							throw new InvalidOperationException( "Failed to publish NativeAOT launcher" );
						BuildDisplay.Progress( Interlocked.Increment( ref completedLaunchers ), launcherProjects.Length );
						return;
					}

					var output = Path.Combine( publishRoot, Path.GetFileNameWithoutExtension( project ) );
					var launcherDir = Path.Combine( engineDir, "Launcher" );
					BuildDisplay.Detail( $"Restore {project}" );

					// The launchers look for .NET in game/bin/dotnet, where the build restored the runtime
					// (AppHostRelativeDotNet, set by Launcher/GameDotNet.targets for restore and publish alike).
					if ( !Utility.RunDotnetCommand( launcherDir,
						$"restore {project} -r {launcherRid} -p:Configuration=Release -p:SelfContained=false -p:RestoreRecursive=false" ) )
						throw new InvalidOperationException( $"Failed to restore {project}" );

					BuildDisplay.Detail( $"Publish {project}" );
					if ( !Utility.RunDotnetCommand( launcherDir,
						$"publish {project} -c Release -r {launcherRid} -p:SelfContained=false -p:PublishSingleFile=true -p:EnableSingleFileAnalyzer=false -p:BuildProjectReferences=false --no-restore -o \"{output}\"" ) )
						throw new InvalidOperationException( $"Failed to publish {project}" );

					var name = project switch
					{
						"Sbox/Sbox.csproj" => "sbox",
						"SboxDev/Sbox-Dev.csproj" => "sbox-dev",
						"SboxServer/Sbox-Server.csproj" => "sbox-server",
						_ => "benchmark"
					};
					var extension = OperatingSystem.IsWindows() ? ".exe" : "";
					File.Copy( Path.Combine( output, name + extension ), Path.Combine( rootDir, "game", name + extension ), true );
					BuildDisplay.Progress( Interlocked.Increment( ref completedLaunchers ), launcherProjects.Length );
				} );

				// On Windows the content worker only needs the engine and managed tools,
				// which are ready before the root launchers are published.
				if ( alongsideLaunchers is null )
					PublishLaunchers();
				else
				{
					var result = ExitCode.Failure;
					Parallel.Invoke( PublishLaunchers, () => result = alongsideLaunchers() );
					if ( result != ExitCode.Success ) return result;
				}

				if ( configuration == BuildConfiguration.Retail && OperatingSystem.IsWindows() )
				{
					// With the runtime build's crossgen2, which the build's restore put in place: the SDK's has the stock JIT.
					// The Linux images are made here too, as bin/managed is this build's on every platform and an image only
					// loads in place of the IL it was made from.
					var crossgen2Dir = DownloadThirdParty.InstalledDir( RemoteDeps.DotnetCrossgen2 );
					foreach ( var (rid, platform, runtime) in ReadyToRunTargets )
					{
						BuildDisplay.Status( $"Publish {rid} ReadyToRun assemblies" );
						var readyToRunDir = ReadyToRunDir( rootDir, platform );
						var dotnetDir = DownloadThirdParty.InstalledDir( runtime );
						var artifacts = Path.Combine( publishRoot, $"script-runtime-{rid}" );
						if ( !Utility.RunDotnetCommand( engineDir,
							$"publish Tools/ScriptRuntimeImages/ScriptRuntimeImages.csproj -c Release -r {rid} --artifacts-path \"{artifacts}\" " +
							$"-p:EngineCrossgen2Dir=\"{crossgen2Dir}\" -p:EngineDotnetDir=\"{dotnetDir}\" -p:ReadyToRunDir=\"{readyToRunDir}\"" ) )
						{
							return ExitCode.Failure;
						}

						BuildDisplay.Status( $"Check the {rid} ReadyToRun images' compiler" );
						var problems = ReadyToRunImages.Verify( readyToRunDir, managedDir, crossgen2Dir, dotnetDir );
						foreach ( var problem in problems )
							Log.Error( problem );
						if ( problems.Count > 0 )
						{
							// Nothing left for a launcher to load
							if ( Directory.Exists( readyToRunDir ) )
								Directory.Delete( readyToRunDir, true );
							return ExitCode.Failure;
						}
						Log.Info( $"ReadyToRun images in {readyToRunDir} are {ReadyToRunImages.IdentifierOf( Path.Combine( crossgen2Dir, "tools", "crossgen2.exe" ) )}'s, of runtime commit {ReadyToRunImages.CommitOf( Path.Combine( crossgen2Dir, "tools", "crossgen2.exe" ) )}" );
					}
				}

				if ( OperatingSystem.IsLinux() && !StageLinuxRuntime( rootDir ) )
					return ExitCode.Failure;

				// delete any old .runtimeconfig.json that are hanging around
				BuildDisplay.Status( "Remove old launcher files" );
				var staleFiles = new[] { "sbox", "sbox-dev", "sbox-launcher", "sbox-server", "benchmark" }
					.SelectMany( name => new[] { $"{name}.dll", $"{name}.runtimeconfig.json" } )
					// Older desktop launcher builds copied these managed dependencies into the game root.
					.Concat( new[]
					{
						"Borealis.Content", "Borealis.Drawing", "Borealis.Sdl", "Borealis.ShaderRuntime", "Borealis.Shaders",
						"Borealis.Vulkan", "Sandbox.Layout", "Sandbox.Reflection", "Topten.RichTextKit"
					}.SelectMany( name => new[] { $"{name}.dll", $"{name}.pdb", $"{name}.xml" } ) )
					// sbox-standalone belongs in bin/managed; a copy in the root would match the depot's *.exe
					.Concat( ["sbox-standalone", "sbox-standalone.exe", "sbox-standalone.dll", "sbox-standalone.runtimeconfig.json"] )
					// sbox-profiler was removed
					.Concat( new[] { "", ".exe", ".dll", ".pdb", ".deps.json", ".runtimeconfig.json" }.Select( x => Path.Combine( "bin", "managed", $"sbox-profiler{x}" ) ) );

				foreach ( var file in staleFiles )
				{
					var looseFile = Path.Combine( rootDir, "game", file );
					if ( File.Exists( looseFile ) ) File.Delete( looseFile );
				}
			}

			if ( OperatingSystem.IsMacOS() )
			{
				Log.Info( "Step 4: Wrap the game and editor in macOS app bundles" );
				BuildDisplay.Status( "Create app bundles" );
				foreach ( var (name, displayName, identifier, icon) in new[]
				{
					("sbox", "s&box", "com.facepunch.sbox", "engine/Launcher/Sbox/sbox.ico"),
					("sbox-dev", "s&box editor", "com.facepunch.sbox.dev", "engine/Launcher/SboxDev/sbox-dev.ico"),
				} )
				{
					if ( !CreateMacAppBundle( Path.Combine( rootDir, "game" ), name, displayName, identifier, Path.Combine( rootDir, icon ) ) )
						return ExitCode.Failure;
				}
			}

			Log.Info( "Build completed successfully!" );
			return ExitCode.Success;
		}
		catch ( Exception ex )
		{
			Log.Error( $"Build failed with error: {ex}" );
			return ExitCode.Failure;
		}
		finally
		{
			if ( publishRoot is not null )
			{
				try { Directory.Delete( publishRoot, true ); }
				catch ( Exception ex ) { Log.Warning( $"Could not clean up {publishRoot}: {ex.Message}" ); }
			}
		}
	} );

	/// <summary>
	/// Puts a copy of game/<paramref name="name"/> in game/<paramref name="name"/>.app, which launching the plain one re-runs
	/// (LauncherEnvironment.RelaunchInAppBundle). macOS gives Game Mode only to a full-screen process whose executable is the
	/// CFBundleExecutable of a bundle in the games category: the plain apphost is in no bundle, and an embedded
	/// __info_plist doesn't count. The copy's apphost is pointed back up to the managed dll beside the plain one, so the
	/// app's base directory stays game/.
	/// </summary>
	private static bool CreateMacAppBundle( string gameDir, string name, string displayName, string identifier, string iconPath )
	{
		var host = File.ReadAllBytes( Path.Combine( gameDir, name ) );

		// The SDK writes the app's dll into the apphost's path placeholder, zero padded to 1024 bytes
		var dll = System.Text.Encoding.UTF8.GetBytes( $"{name}.dll\0" );
		var relative = System.Text.Encoding.UTF8.GetBytes( $"../../../{name}.dll\0" );
		var at = host.AsSpan().IndexOf( dll );
		if ( at < 0 || host.AsSpan( at + 1 ).IndexOf( dll ) >= 0 || host.AsSpan( at + dll.Length, relative.Length - dll.Length ).ContainsAnyExcept( (byte)0 ) )
		{
			Log.Error( $"Couldn't find where game/{name}'s apphost names {name}.dll" );
			return false;
		}
		relative.CopyTo( host, at );

		var bundle = Path.Combine( gameDir, $"{name}.app" );
		var executable = Path.Combine( bundle, "Contents", "MacOS", name );
		if ( Directory.Exists( bundle ) ) Directory.Delete( bundle, true );
		Directory.CreateDirectory( Path.GetDirectoryName( executable ) );
		File.WriteAllBytes( executable, host );
		if ( !OperatingSystem.IsWindows() ) File.SetUnixFileMode( executable, File.GetUnixFileMode( Path.Combine( gameDir, name ) ) );

		var icns = IcnsFromIco( iconPath );
		if ( icns is null )
		{
			Log.Error( $"{iconPath} has no 256x256 PNG image to make {name}.app's icon from" );
			return false;
		}
		Directory.CreateDirectory( Path.Combine( bundle, "Contents", "Resources" ) );
		File.WriteAllBytes( Path.Combine( bundle, "Contents", "Resources", $"{name}.icns" ), icns );

		File.WriteAllText( Path.Combine( bundle, "Contents", "Info.plist" ), $"""
			<?xml version="1.0" encoding="UTF-8"?>
			<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
			<plist version="1.0">
			<dict>
				<key>CFBundleExecutable</key>
				<string>{name}</string>
				<key>CFBundleIconFile</key>
				<string>{name}</string>
				<key>CFBundleIdentifier</key>
				<string>{identifier}</string>
				<key>CFBundleName</key>
				<string>{System.Security.SecurityElement.Escape( displayName )}</string>
				<key>CFBundlePackageType</key>
				<string>APPL</string>
				<key>LSApplicationCategoryType</key>
				<string>public.app-category.games</string>
				<key>LSSupportsGameMode</key>
				<true/>
				<key>NSHighResolutionCapable</key>
				<true/>
			</dict>
			</plist>

			""" );

		// Patching the apphost broke the SDK's ad-hoc signature, and arm64 runs nothing unsigned
		return Utility.RunProcess( "codesign", $"--force --sign - \"{bundle}\"" );
	}

	/// <summary>
	/// An .icns holding the 256x256 PNG of an .ico, which the exe icons already carry, as its one image ('ic08').
	/// </summary>
	private static byte[] IcnsFromIco( string icoPath )
	{
		var ico = File.ReadAllBytes( icoPath );
		var count = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian( ico.AsSpan( 4 ) );
		for ( var i = 0; i < count; i++ )
		{
			var entry = ico.AsSpan( 6 + 16 * i, 16 );
			if ( entry[0] != 0 ) continue; // a width of 0 is 256

			var size = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian( entry[8..] );
			var png = ico.AsSpan( (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian( entry[12..] ), size );
			if ( !png.StartsWith( new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' } ) ) continue;

			var icns = new byte[16 + size];
			"icns"u8.CopyTo( icns );
			System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian( icns.AsSpan( 4 ), (uint)icns.Length );
			"ic08"u8.CopyTo( icns.AsSpan( 8 ) );
			System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian( icns.AsSpan( 12 ), (uint)(8 + size) );
			png.CopyTo( icns.AsSpan( 16 ) );
			return icns;
		}

		return null;
	}

	/// <summary>
	/// Makes sure game/bin/dotnet's shared framework has app-local ICU. The runtime's restore adds it
	/// (<see cref="DownloadThirdParty.AddLinuxIcu"/>); this covers a runtime copied over it by hand.
	/// </summary>
	private static bool StageLinuxRuntime( string rootDir )
	{
		Log.Info( "Step 5: Add app-local ICU to the .NET runtime in game/bin/dotnet" );
		BuildDisplay.Status( "Add ICU to the .NET runtime" );

		try
		{
			DownloadThirdParty.AddLinuxIcu( Path.Combine( rootDir, "game", "bin", "dotnet" ), [] );
			return true;
		}
		catch ( Exception e ) when ( e is InvalidDataException or IOException )
		{
			Log.Error( e.Message );
			return false;
		}
	}
}
