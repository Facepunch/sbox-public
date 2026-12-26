using static Facepunch.Constants;

namespace Facepunch.Steps;

/// <summary>
/// Fetches what the standalone exporter needs to export for a platform other than this one: the engine's native
/// binaries in game/bin, and its .NET runtime and standalone launcher apphost in game/bin/export.
/// </summary>
internal class ExportPlatform( string platform )
{
	internal ExitCode Run()
	{
		var rid = platform switch
		{
			"win64" => "win-x64",
			"linuxsteamrt64" => "linux-x64",
			_ => null
		};

		if ( rid is null )
		{
			Log.Error( $"Can't export for '{platform}': expected win64 or linuxsteamrt64" );
			return ExitCode.Failure;
		}

		var host = NativePlatform.Current;
		if ( host.DirectoryName == platform )
		{
			Log.Info( $"{platform} is this platform: a normal build already has what exporting for it needs" );
			return ExitCode.Success;
		}

		try
		{
			// The downloads are chosen by the platform being built
			NativePlatform.Current = NativePlatform.Find( platform );

			var result = new DownloadPublicArtifacts( nativeBinariesOnly: true ).Run();
			if ( result != ExitCode.Success ) return result;

			// Beside this platform's runtime in game/bin/dotnet, not over it
			var runtime = RemoteDeps.DotnetRuntime with { Dir = $"../game/bin/export/{platform}/dotnet" };
			result = new DownloadThirdParty( dependencies: [runtime] ).Run();
			if ( result != ExitCode.Success ) return result;
		}
		finally
		{
			NativePlatform.Current = host;
		}

		return BuildDisplay.Run( $"Publish the {platform} standalone launcher", () => PublishLauncher( platform, rid ) );
	}

	private static ExitCode PublishLauncher( string platform, string rid )
	{
		var launcherDir = Path.Combine( Directory.GetCurrentDirectory(), "engine", "Launcher" );
		const string project = "SboxStandalone/Sbox-Standalone.csproj";
		var output = Path.Combine( Path.GetTempPath(), $"sbox-standalone-{Guid.NewGuid():N}" );

		try
		{
			if ( !Utility.RunDotnetCommand( launcherDir,
				$"publish {project} -c Release -r {rid} -p:SelfContained=false -p:BuildProjectReferences=false -p:ExportPlatformOutput=\"{output}/\" -o \"{output}/publish\"" ) )
				return ExitCode.Failure;

			var name = rid.StartsWith( "win" ) ? "sbox-standalone.exe" : "sbox-standalone";
			var destination = Path.Combine( "game", "bin", "export", platform );
			Directory.CreateDirectory( destination );
			File.Copy( Path.Combine( output, "publish", name ), Path.Combine( destination, name ), true );
			return ExitCode.Success;
		}
		finally
		{
			if ( Directory.Exists( output ) ) Directory.Delete( output, recursive: true );
		}
	}
}
