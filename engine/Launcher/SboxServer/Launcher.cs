using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Sandbox;

public static class Launcher
{
	public static int Main()
	{
		var appSystem = new DedicatedServerAppSystem();
		appSystem.Run();

		return 0;
	}
}

public class DedicatedServerAppSystem : AppSystem
{
	Sandbox.Diagnostics.Logger Log = new Diagnostics.Logger( "Console" );

	DedicatedServerConsole console;
	StdinConsole stdinConsole;

	public override void Init()
	{
		// Redirected input or output (docker/wine/systemd/pipes) can't support the overlay, so read plain
		// lines from stdin instead. -nooverlay forces that in a terminal too.
		bool overlay = !Console.IsOutputRedirected && !Console.IsInputRedirected && !Utility.CommandLine.HasSwitch( "-nooverlay" );

		if ( overlay )
		{
			DisableQuickEdit();
			Console.Clear();

			console = new DedicatedServerConsole();
			console?.Update();
		}
		else
		{
			stdinConsole = new StdinConsole();
		}

		Log.Info( $"Welcome to the s&box Dedicated server ({Application.Version})" );
		Log.Info( "Submit any issues to https://github.com/facepunch/sbox-public/issues" );

		Log.Info( "Initializing s&box.." );

		LoadSteamDll();
		TestSystemRequirements();

		Sandbox.Engine.CrashDialog.LaunchedUnattended = true;
		base.Init();

		CreateGame();

		var createInfo = new AppSystemCreateInfo()
		{
			WindowTitle = "s&box server",
			Flags = AppSystemFlags.IsDedicatedServer | AppSystemFlags.IsGameApp | AppSystemFlags.IsConsoleApp
		};

		InitGame( createInfo );

		// No game specified, show some help
		if ( !Environment.CommandLine.Contains( "game " ) )
		{
			PrintHelp();
		}

		console?.Update();
	}

	protected override bool RunFrame()
	{
		console?.Update();
		stdinConsole?.Update();

		return base.RunFrame();
	}

	public override void Shutdown()
	{
		base.Shutdown();
	}

	/// <summary>
	/// A click in a Windows console with Quick Edit on starts a selection, and while it's there every write to the
	/// console blocks. The main thread writes the log and the status bar, so the whole server stops until the selection
	/// is cleared. Turn Quick Edit off for this console; Edit > Mark in the window menu can still select text.
	/// </summary>
	static void DisableQuickEdit()
	{
		if ( !OperatingSystem.IsWindows() ) return;

		var input = GetStdHandle( StdInputHandle );
		if ( !GetConsoleMode( input, out var mode ) ) return;

		SetConsoleMode( input, (mode & ~EnableQuickEditMode) | EnableExtendedFlags );
	}

	const int StdInputHandle = -10;
	const uint EnableQuickEditMode = 0x0040;
	const uint EnableExtendedFlags = 0x0080;

	[DllImport( "kernel32.dll", SetLastError = true )]
	static extern IntPtr GetStdHandle( int nStdHandle );

	[DllImport( "kernel32.dll", SetLastError = true )]
	static extern bool GetConsoleMode( IntPtr hConsoleHandle, out uint lpMode );

	[DllImport( "kernel32.dll", SetLastError = true )]
	static extern bool SetConsoleMode( IntPtr hConsoleHandle, uint dwMode );

	void PrintHelp()
	{
		Log.Error( "Server is idle. Start a game to start hosting:" );
		Log.Info( "game <gameident> - load a game" );
		Log.Info( "game <gameident> <map> - load a game with a map, by Workshop ID, ident or path" );
		Log.Info( "find <text> - find a concommand or convar" );
		Log.Info( "kick <id> - kick a player by name or steam id" );
		Log.Info( "status - current game status" );
		Log.Info( "quit - quit" );
		Log.Info( "" );
	}
}
