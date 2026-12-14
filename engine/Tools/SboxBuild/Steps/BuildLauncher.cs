using System.Runtime.InteropServices;
using static Facepunch.Constants;

namespace Facepunch.Steps;

/// <summary>Publishes just the launcher after the managed engine has been built.</summary>
internal class BuildLauncher( bool aot, string output )
{
	internal ExitCode Run()
	{
		if ( aot && string.IsNullOrWhiteSpace( output ) )
		{
			Log.Error( "NativeAOT is experimental. Supply --output to keep it separate from the installed launcher." );
			return ExitCode.Failure;
		}

		var game = Path.GetFullPath( "game" );
		var shaderCompiler = Path.Combine( game, "bin", "managed", OperatingSystem.IsWindows() ? "ShaderCompiler.exe" : "ShaderCompiler" );
		if ( !File.Exists( shaderCompiler ) || !Utility.RunProcess( shaderCompiler, "-verify-drawing", game ) )
		{
			Log.Error( "Build the managed tools and offline drawing shaders before publishing the launcher." );
			return ExitCode.Failure;
		}

		var project = "Launcher/StandaloneTest/Sbox-Launcher.csproj";
		var destination = Path.GetFullPath( output ?? "game" );
		var rid = RuntimeInformation.RuntimeIdentifier;
		var properties = aot
			? $"-p:LauncherAot=true -p:LauncherAotBuildPath=\"{Path.Combine( destination, "managed-build" )}\" -p:SelfContained=true -p:TreatWarningsAsErrors=false -p:IlcTreatWarningsAsErrors=false"
			: "-p:PublishSingleFile=true -p:SelfContained=false -p:EnableSingleFileAnalyzer=false";

		// References were built by `build --skip-native`. Restoring only this project keeps its experiment's
		// RID and AOT properties from changing the engine's normal intermediate outputs.
		if ( aot ) Log.Warning( "NativeAOT compatibility experiment: warnings remain visible but do not stop analysis. A successful publish is not a compatibility guarantee." );
		if ( !Utility.RunDotnetCommand( "engine", $"restore {project} -r {rid} -p:Configuration=Release -p:RestoreRecursive=false {properties}" ) )
			return ExitCode.Failure;

		return Utility.RunDotnetCommand( "engine", $"publish {project} -c Release -r {rid} --no-restore -p:BuildProjectReferences=false {properties} -o \"{destination}\"" )
			? ExitCode.Success : ExitCode.Failure;
	}
}
