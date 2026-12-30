using System;
using System.IO;
using System.Runtime;

namespace Sandbox;

public class TestAppSystem : AppSystem
{
	public override void Init()
	{
		// An exception during startup is logged and then ends the process (Bootstrap.PreInit). Of a host that has gone, vstest
		// shows only the standard error, so say it there too: otherwise it's just "Test host process crashed".
		Diagnostics.Logging.OnEmitted += ReportStartupError;
		try
		{
			Start();
		}
		finally
		{
			Diagnostics.Logging.OnEmitted -= ReportStartupError;
		}
	}

	static void ReportStartupError( LogEvent e )
	{
		if ( e.Level != LogLevel.Error ) return;

		// Not Console.Error: MSTest replaces it while a test assembly initializes
		using var error = new StreamWriter( Console.OpenStandardError() );
		error.WriteLine( $"Startup error: {e.Message}\n{e.Exception}" );
	}

	/// <summary>The settings this host saves: video, convars, the menu's cookies.</summary>
	static readonly MemoryFileSystem settings = new();

	/// <summary>
	/// Several test hosts boot at the same time from one game folder. On a clean checkout each saves its first settings into
	/// game/config as it starts, and one that finds another's file open fails to boot.
	/// </summary>
	static void KeepSettingsPrivate( string gameFolder )
	{
		UI.UIHost.ConfigFileSystem = () => settings;

		// Written during startup when it's missing (Mounting.Directory.LoadConfig)
		var mounts = Path.Combine( gameFolder, "config", "mounts.json" );
		if ( File.Exists( mounts ) ) return;

		try
		{
			Directory.CreateDirectory( Path.GetDirectoryName( mounts ) );
			File.WriteAllText( mounts, "{}" );
		}
		catch ( IOException )
		{
			// Another host is writing it
		}
	}

	void Start()
	{
		// The latency mode the game sets (AppSystem.Init). Test hosts don't get the launchers' collector settings
		// (Launcher/Shared/LaunchShared.projitems), so they collect with the runtime's defaults otherwise.
		GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
		var gameFolder = GameFolder();

		// bin/win64/engine2.dll, bin/linuxsteamrt64/libengine2.so, ...
		var nativeDllPath = Path.GetFullPath( Path.Combine( gameFolder, NetCore.DefaultNativeDllPath ) );
		var engine2 = Path.Combine( nativeDllPath, Interop.GetNativeLibraryName( "engine2" ) );

		// Some tests would set FACEPUNCH_ENGINE to a temp dir that got deleted, make it really clear if that happened

		if ( !File.Exists( engine2 ) )
		{
			throw new Exception( $"FACEPUNCH_ENGINE ({gameFolder}) doesn't contain {Path.GetRelativePath( gameFolder, engine2 )}" );
		}

		// InitGame sets this as well, but interop would have installed crash handling by then
		Application.IsUnitTest = true;
		NetCore.InitializeInterop( gameFolder );
		KeepSettingsPrivate( gameFolder );

		//
		// Put our native dll path first so that when looking up native dlls we'll
		// always use the ones from our folder first
		//
		var path = Environment.GetEnvironmentVariable( "PATH" );
		path = $"{nativeDllPath};{path}";
		Environment.SetEnvironmentVariable( "PATH", path );

		CreateGame();

		var createInfo = new AppSystemCreateInfo()
		{
			Flags = AppSystemFlags.IsGameApp | AppSystemFlags.IsUnitTest
		};

		// Opt in to the real renderer for bitmap comparisons; ordinary tests stay headless. SBOX_TEST_GRAPHICS=1 draws on
		// Borealis.Vulkan, as the game and the editor do
		var arguments = Environment.GetEnvironmentVariable( "SBOX_TEST_GRAPHICS_ARGS" );
		switch ( Environment.GetEnvironmentVariable( "SBOX_TEST_GRAPHICS" ) )
		{
			case "1":
				// Draws wait for their shaders and models load at once, so what a test renders is all there the first time
				Graphics.DrawsInTests = true;
				Utility.CommandLine.CommandLineString = (Utility.CommandLine.CommandLineString ?? Environment.CommandLine) + " -wait-for-shaders -borealisvulkan-syncload";
				Utility.CommandLine.Parse();
				InitGame( createInfo, "-wait-for-shaders -borealisvulkan-syncload -noassert -novr " + arguments );
				break;
			default:
				InitGame( createInfo, "" );
				break;
		}

		// SBOX_TEST_TOOLS_MODE=1 gives resources the editor's identity: a reference's GUID finds its file and follows renames.
		// The host boots as the game does and switches after, because booting with IsEditor loads the tool framework, which
		// creates Qt and calls into Sandbox.Tools before anything here could bind it. Native reads tools mode per lookup and
		// builds its GUID index on first use. Tests of the editor's behaviour ([TestCategory( "ToolsMode" )]) run in a host of
		// their own; the default host keeps the game's path-authoritative behaviour.
		if ( ToolsMode )
		{
			_appSystem.SetInToolsMode();
			Application.EnterToolsModeForTests();
		}
	}

	/// <summary>
	/// True when this test host gives resources the editor's GUID identity (<c>SBOX_TEST_TOOLS_MODE=1</c>).
	/// </summary>
	public static bool ToolsMode => Environment.GetEnvironmentVariable( "SBOX_TEST_TOOLS_MODE" ) == "1";

	/// <summary>
	/// The game folder whose native engine the tests load: the game folder of the checkout the tests were built in, when it has
	/// a built native engine, else FACEPUNCH_ENGINE. FACEPUNCH_ENGINE is a user-wide variable the launcher of whichever
	/// checkout ran last writes, and a shell keeps the value it started with; another build's native dlls don't match this
	/// build's interop and crash the test host in NativeInterop.Initialize. The process's FACEPUNCH_ENGINE is set to the
	/// result, so tests that read it agree.
	/// </summary>
	public static string GameFolder()
	{
		var set = Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE", EnvironmentVariableTarget.Process );
		var gameFolder = CheckoutGameFolder( AppContext.BaseDirectory ) ?? set;
		if ( gameFolder is null ) throw new Exception( "FACEPUNCH_ENGINE not found" );

		if ( set is null || !SamePath( set, gameFolder ) )
		{
			if ( set is not null ) Console.WriteLine( $"FACEPUNCH_ENGINE is {set}, another build's folder: loading this checkout's {gameFolder}" );
			Environment.SetEnvironmentVariable( "FACEPUNCH_ENGINE", gameFolder );
		}

		return gameFolder;
	}

	/// <summary>The game folder of the checkout <paramref name="directory"/> is in, when it has a built native engine; else null.</summary>
	public static string CheckoutGameFolder( string directory )
	{
		for ( var dir = new DirectoryInfo( directory ); dir is not null; dir = dir.Parent )
		{
			var game = Path.Combine( dir.FullName, "game" );
			if ( File.Exists( Path.Combine( game, NetCore.DefaultNativeDllPath, Interop.GetNativeLibraryName( "engine2" ) ) ) ) return game;
		}

		return null;
	}

	static bool SamePath( string a, string b )
		=> string.Equals( Path.TrimEndingDirectorySeparator( Path.GetFullPath( a ) ), Path.TrimEndingDirectorySeparator( Path.GetFullPath( b ) ),
			OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal );
}
