global using Sandbox;
global using Sandbox.Utility;
global using System;
global using System.Collections.Generic;
global using System.Linq;
global using System.Threading.Tasks;
global using static Sandbox.Internal.GlobalSystemNamespace;
using System.Diagnostics;
using System.Threading;

namespace Sandbox;

public static class Launcher
{
	internal static bool SmokeTestFailed;
	public static int Main()
	{
		// CI can check the installed executable and its globalization libraries without a display or content.
		if ( Environment.GetEnvironmentVariable( "SBOX_LAUNCHER_VERIFY_AOT" ) == "1" )
		{
			if ( System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported ) return 1;
			var turkish = System.Globalization.CultureInfo.GetCultureInfo( "tr-TR" );
			if ( "i".ToUpper( turkish ) != "İ" ) return 1;
			Console.WriteLine( "NativeAOT launcher runtime verified." );
			return 0;
		}

		if ( FindExisting() )
			return 0;

		var application = new LauncherApplication();
		application.Run();

		return SmokeTestFailed ? 1 : 0;
	}

	/// <summary>
	/// Find an existing process with the same name. Bring it to front.
	/// </summary>
	static bool FindExisting()
	{
		using var current = Process.GetCurrentProcess();
		var existing = Process.GetProcessesByName( current.ProcessName );
		var found = false;
		try
		{
			// Bringing it to front is Windows only - MainWindowHandle is always zero elsewhere,
			// and User32 isn't there to call. We still want to bail out either way, so that we
			// don't end up running two launchers.
			foreach ( var p in existing )
			{
				if ( p.Id == current.Id ) continue;
				found = true;
				if ( OperatingSystem.IsWindows() )
				{
					IntPtr handle = p.MainWindowHandle;
					if ( IsIconic( handle ) )
					{
						ShowWindow( handle, SW_RESTORE );
					}

					SetForegroundWindow( handle );
				}
			}
		}
		finally
		{
			foreach ( var p in existing ) p.Dispose();
		}

		return found;
	}

	const int SW_RESTORE = 9;

	[System.Runtime.InteropServices.DllImport( "User32.dll" )]
	private static extern bool SetForegroundWindow( IntPtr handle );

	[System.Runtime.InteropServices.DllImport( "User32.dll" )]
	private static extern bool ShowWindow( IntPtr handle, int nCmdShow );

	[System.Runtime.InteropServices.DllImport( "User32.dll" )]
	private static extern bool IsIconic( IntPtr handle );
}

/// <summary>
/// The launcher hosted by the standalone desktop UI tier.
/// </summary>
public class LauncherApplication : DesktopApplication
{
	Editor.PanelWindow window;

	protected override int ActiveFrameMs => 16;
	protected override int MaxJobParallelism => 4;

	protected override void OnInitialized()
	{
		LauncherPreferences.Load();

		window = new Editor.PanelWindow( "Welcome to the s&box editor", new Vector2( 1100, 660 ), null, borderless: true, vsync: true );
		window.MinSize = new Vector2( 880, 540 );
		window.CanMaximize = false;
		var root = window.Root.AddChild( new Sandbox.LauncherUI.LauncherWindow( window ) );
		if ( Environment.GetEnvironmentVariable( "SBOX_LAUNCHER_SMOKE" ) == "1" ) _ = root.SmokeTest();
	}

	protected override void OnFirstFrame() => LauncherCatalog.Start();

	public override void Shutdown()
	{
		LauncherPreferences.Save();
		LauncherCatalog.Shutdown();

		base.Shutdown();
	}
}
