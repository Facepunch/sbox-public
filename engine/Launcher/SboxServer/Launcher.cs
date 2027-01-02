using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Sandbox;

public static class Launcher
{
	public static int Main()
	{
		var appSystem = new DedicatedServerAppSystem();
		try
		{
			appSystem.Run();
		}
		finally
		{
			appSystem.DisposeSignalHandler();
		}

		return 0;
	}
}

public class DedicatedServerAppSystem : AppSystem
{
	Sandbox.Diagnostics.Logger Log = new Diagnostics.Logger( "Console" );

	DedicatedServerConsole console;
	StdinConsole stdinConsole;
	ShutdownSignalHandler shutdownSignals;
	int pendingSignal;

	public override void Init()
	{
		DisposeSignalHandler();
		shutdownSignals = new ShutdownSignalHandler( OnShutdownSignal );

		// Redirected input or output (docker/wine/systemd/pipes) can't support the overlay, so read plain
		// lines from stdin instead. -nooverlay forces that in a terminal too.
		bool overlay = !Console.IsOutputRedirected && !Console.IsInputRedirected && !Utility.CommandLine.HasSwitch( "-nooverlay" );

		if ( overlay )
		{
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
		var signal = Interlocked.Exchange( ref pendingSignal, 0 );
		if ( signal != 0 )
		{
			Log.Info( $"Received {(PosixSignal)signal}, shutting down..." );
			Application.Exit();
		}

		console?.Update();
		stdinConsole?.Update();

		return base.RunFrame();
	}

	public override void Shutdown()
	{
		// Restore default OS signal handling once shutdown begins so a subsequent signal
		// can terminate immediately if teardown wedges.
		DisposeSignalHandler();

		var signal = Interlocked.Exchange( ref pendingSignal, 0 );
		if ( signal != 0 )
		{
			Log.Info( $"Received {(PosixSignal)signal}, shutting down..." );
		}

		base.Shutdown();
	}

	internal void DisposeSignalHandler()
	{
		var handler = Interlocked.Exchange( ref shutdownSignals, null );
		handler?.Dispose();
	}

	void OnShutdownSignal( PosixSignal signal )
	{
		Interlocked.Exchange( ref pendingSignal, (int)signal );
		Application.Exit();
	}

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
