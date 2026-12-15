using System.Runtime.InteropServices;
using static Facepunch.Constants;

namespace Facepunch.Steps;

/// <summary>Publishes just the launcher after the managed engine has been built.</summary>
internal class BuildLauncher( bool aot, string output )
{
	internal ExitCode Run()
	{
		var game = Path.GetFullPath( "game" );
		var shaderCompiler = Path.Combine( game, "bin", "managed", OperatingSystem.IsWindows() ? "ShaderCompiler.exe" : "ShaderCompiler" );
		if ( !File.Exists( shaderCompiler ) || !Utility.RunProcess( shaderCompiler, "-verify-drawing", game ) )
		{
			Log.Error( "Build the managed tools and offline drawing shaders before publishing the launcher." );
			return ExitCode.Failure;
		}

		return Publish( RuntimeInformation.RuntimeIdentifier, Path.GetFullPath( output ?? "game" ), aot )
			? ExitCode.Success : ExitCode.Failure;
	}

	/// <summary>Used by the normal build too, before shaders are cooked. Only installed outputs leave the temporary folder.</summary>
	internal static bool Publish( string rid, string destination, bool aot = true )
	{
		var temporary = Path.Combine( Path.GetTempPath(), $"sbox-launcher-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( temporary );
		try
		{
			var project = "Launcher/StandaloneTest/Sbox-Launcher.csproj";
			var publish = Path.Combine( temporary, "publish" );
			var properties = aot
				? "-p:LauncherAot=true -p:SelfContained=true"
				: "-p:PublishSingleFile=true -p:SelfContained=false -p:EnableSingleFileAnalyzer=false";
			properties += $" -p:LauncherBuildPath=\"{Path.Combine( temporary, "managed" )}\"";

			// Shared references were built by BuildManaged. Never propagate PublishAot into that graph.
			if ( !Utility.RunDotnetCommand( "engine", $"restore {project} -r {rid} -p:Configuration=Release -p:RestoreRecursive=false {properties}" )
				|| !Utility.RunDotnetCommand( "engine", $"publish {project} -c Release -r {rid} --no-restore -p:BuildProjectReferences=false {properties} -o \"{publish}\"" ) )
				return false;

			Directory.CreateDirectory( destination );
			var name = OperatingSystem.IsWindows() ? "sbox-launcher.exe" : "sbox-launcher";
			var source = Path.Combine( publish, name );
			var target = Path.Combine( destination, name );
			File.Copy( source, target, true );
			if ( !OperatingSystem.IsWindows() ) File.SetUnixFileMode( target, File.GetUnixFileMode( source ) );

			if ( aot )
			{
				var native = Path.Combine( destination, "bin", NativePlatform.Current.DirectoryName );
				Directory.CreateDirectory( native );
				var symbols = OperatingSystem.IsWindows() ? "sbox-launcher.pdb" : "sbox-launcher.dbg";
				if ( File.Exists( Path.Combine( publish, symbols ) ) )
					File.Copy( Path.Combine( publish, symbols ), Path.Combine( native, symbols ), true );

				// NativeAOT has no CoreCLR shared framework search path. Its ELF runpath finds ICU here.
				if ( OperatingSystem.IsLinux() ) DownloadThirdParty.CopyLinuxIcu( native, [] );
			}

			foreach ( var extension in new[] { ".dll", ".runtimeconfig.json", ".deps.json" } )
				File.Delete( Path.Combine( destination, "sbox-launcher" + extension ) );
			return true;
		}
		finally
		{
			Directory.Delete( temporary, true );
		}
	}
}
