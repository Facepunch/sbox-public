using Sandbox.Engine;
using System;
using System.Diagnostics;
using System.Linq;

namespace Sandbox;

public static class Launcher
{
	public static int Main()
	{
		if ( HasCommandLineSwitch( "-generatesolution" ) )
		{
			CrashDialog.LaunchedUnattended = true;
			NetCore.InitializeInterop( Environment.CurrentDirectory );

			// Tools mode, so the editor addons in editor/ and addons/tools are in the solution like they are in the editor's
			Application.Initialize( dedicated: false, headless: true, toolsMode: true, testMode: false, isRetail: NativeEngine.EngineGlobal.IsRetail() );
			Bootstrap.InitMinimal( Environment.CurrentDirectory );
			Project.InitializeBuiltIn( false ).GetAwaiter().GetResult();
			Project.GenerateSolution().GetAwaiter().GetResult();

			// Stop crashpad and sentry's worker thread before unloading the native dlls they live in
			NativeErrorReporter.Shutdown();
			Managed.SandboxEngine.NativeInterop.Free();
			EngineFileSystem.Shutdown();
			return 0;
		}

		if ( !HasCommandLineSwitch( "-project" ) && !HasCommandLineSwitch( "-test" ) )
		{
			// we pass the command line, so we can pass it on to the sbox-launcher (for -game etc)
			ProcessStartInfo info = new ProcessStartInfo( NetCore.GetExecutablePath( "sbox-launcher" ), Environment.CommandLine );

			// Only let the shell start it on Windows - on Linux UseShellExecute goes through
			// xdg-open, which opens the launcher in a web browser rather than running it.
			info.UseShellExecute = OperatingSystem.IsWindows();
			info.CreateNoWindow = true;
			info.WorkingDirectory = System.Environment.CurrentDirectory;

			Process.Start( info );
			return 0;
		}

		var appSystem = new EditorAppSystem();
		appSystem.Run();

		return 0;
	}

	private static bool HasCommandLineSwitch( string switchName )
	{
		return Environment.GetCommandLineArgs().Any( arg => arg.Equals( switchName, StringComparison.OrdinalIgnoreCase ) );
	}
}
