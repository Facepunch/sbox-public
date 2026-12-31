using Editor;
using Sandbox.Engine;
using Sandbox.Engine.Settings;
using Sandbox.Utility;
using Sandbox.VR;
using System.Globalization;

namespace Sandbox;

public static class Application
{
	/// <summary>
	/// Prevent double initialization
	/// </summary>
	internal static bool IsInitialized { get; private set; }

	/// <summary>Panel applications that run directly on Borealis, without the Source 2 engine.</summary>
	[System.Diagnostics.CodeAnalysis.FeatureSwitchDefinition( "Sandbox.Application.IsManagedOnly" )]
	internal static bool IsManagedOnly => IsStandalonePanelBuild || isManagedOnly;
	private static bool isManagedOnly;
	internal static void SetManagedOnly( bool value ) => isManagedOnly = value;

	/// <summary>Publish-time restriction for apps containing only precompiled panels, without scenes or addon code.</summary>
	[System.Diagnostics.CodeAnalysis.FeatureSwitchDefinition( "Sandbox.Application.IsStandalonePanelBuild" )]
	internal static bool IsStandalonePanelBuild => AppContext.TryGetSwitch( "Sandbox.Application.IsStandalonePanelBuild", out var enabled ) && enabled;

	/// <summary>
	/// True while AppSystem.Shutdown is tearing down static resource references and native subsystems.
	/// </summary>
	internal static bool IsShuttingDown { get; set; }

	/// <summary>
	/// Steam AppId of S&amp;box.
	/// </summary>
	public static ulong AppId { get; internal set; } = 590830;

	/// <summary>
	/// True if we're running the engine as part of a unit test
	/// </summary>
	public static bool IsUnitTest { get; internal set; }

	/// <summary>
	/// True if running without a graphics window, such as in a terminal.
	/// </summary>
	public static bool IsHeadless { get; private set; }

	/// <summary>
	/// True if running in a terminal like console, instead of a game window or editor.
	/// </summary>
	public static bool IsConsoleApp => IsHeadless;

	/// <summary>
	/// True if this process is a dedicated server.
	/// To check if the current game is hosted on a dedicated server, use <seealso cref="Networking.IsDedicatedServer"/> instead.
	/// </summary>
	public static bool IsDedicatedServer { get; private set; }

	/// <summary>
	/// True if running a benchmark
	/// </summary>
	internal static bool IsBenchmark { get; private set; }

	/// <summary>
	/// True if running with the tools or editor attached
	/// </summary>
	public static bool IsEditor { get; private set; }

	/// <summary>
	/// True if running with -joinlocal. This is an instance that launches and joins
	/// an in process editor session.
	/// </summary>
	internal static bool IsJoinLocal { get; private set; }

	/// <summary>
	/// A local instance Id assigned when the instance is spawned with -joinlocal. We can use
	/// this to create a deterministic fake SteamId for example.
	/// </summary>
	internal static int LocalInstanceId { get; private set; }

	/// <summary>
	/// Number of engine frames since startup. Increments once at the start of every frame.
	/// Starts at 1, so a default frame stamp of 0 always reads as a frame that has passed.
	/// </summary>
	public static ulong FrameCount
	{
		// The render thread draws the frame handed over while the main thread counts on into the next
		get => renderThreadFrame != 0 ? renderThreadFrame : frameCount;
		internal set => frameCount = value;
	}

	static ulong frameCount = 1;

	/// <summary>The frame the render thread is drawing, which <see cref="FrameCount"/> is on that thread; 0 elsewhere.</summary>
	[ThreadStatic] static ulong renderThreadFrame;

	/// <summary>Set the frame this thread (the render thread) draws, which <see cref="FrameCount"/> says on it; 0 for none.</summary>
	internal static void DrawingFrame( ulong frame ) => renderThreadFrame = frame;

	/// <summary>
	/// The engine's version string
	/// </summary>
	public static string Version { get; internal set; }

	/// <summary>
	/// True if this is compiled and published on steam
	/// </summary>
	internal static bool IsRetail { get; private set; }

	/// <summary>
	/// The date of this version, as a UTC datetime.
	/// </summary>
	public static DateTime VersionDate { get; internal set; }

	/// <summary>
	/// Number of exceptions we've had. Resets on game exit.
	/// </summary>
	internal static int ExceptionCount { get; set; }

	/// <summary>
	/// True if the game is running in standalone mode
	/// </summary>
	public static bool IsStandalone { get; internal set; }

	/// <summary>
	/// The language code for the current language
	/// </summary>
	[ConVar( "language", ConVarFlags.Saved | ConVarFlags.Protected, Name = "Language" )]
	public static string LanguageCode { get; internal set; } = "en";

	/// <summary>
	/// True if the game is running in VR mode
	/// </summary>
	public static bool IsVR => VRSystem.IsActive; // garry: I think this is right? But feels like this should be set at startup and never change?

	internal static void Initialize( bool dedicated, bool headless, bool toolsMode, bool testMode, bool isRetail )
	{
		if ( IsInitialized )
			throw new InvalidOperationException( "Already Initialized" );

		IsInitialized = true;

		IsDedicatedServer = dedicated;
		IsRetail = isRetail;
		IsUnitTest = testMode;
		IsHeadless = headless;
		IsEditor = toolsMode;
		IsJoinLocal = CommandLine.HasSwitch( "-joinlocal" );

		// The game window's render thread takes a core of its own: the job workers leave it one
		if ( !dedicated && !testMode && !headless && !toolsMode && BorealisVulkanFrameThread.Draws ) JobDispatcher.Workers.ReserveForRenderThread();

		// Retail workers accept explicit game source or a job owned by the current loading screen.
		if ( isRetail && !toolsMode && !dedicated && !testMode ) Borealis.Backend.OfflineShaders.RestrictClientCompiles = true;

		if ( !toolsMode && !dedicated && !headless && !testMode ) Borealis.Slang.SlangCompiler.ConfigureGameClient();
		IsBenchmark = Environment.GetEnvironmentVariable( "SBOX_MODE" ) == "BENCHMARK";
		LocalInstanceId = CommandLine.GetSwitchInt( "+instanceid", 1 );
	}

	/// <summary>
	/// Gives a booted unit-test host the editor's resource identity, after a boot as the game's. Only the flag changes: the
	/// tool framework and editor were never loaded, and what <see cref="Initialize"/> set up for the game stays.
	/// </summary>
	internal static void EnterToolsModeForTests()
	{
		if ( !IsInitialized || !IsUnitTest )
			throw new InvalidOperationException( "Only a booted unit-test host can enter tools mode" );

		IsEditor = true;
	}

	/// <summary>
	/// Runs a booted unit-test host as the editor (or the game) until the returned scope is disposed, which puts the flag back.
	/// Only the flag changes, as with <see cref="EnterToolsModeForTests"/>.
	/// </summary>
	internal static IDisposable EditorScopeForTests( bool isEditor )
	{
		if ( !IsInitialized || !IsUnitTest )
			throw new InvalidOperationException( "Only a booted unit-test host can switch tools mode" );

		var scope = new EditorFlagScope( IsEditor );
		IsEditor = isEditor;
		return scope;
	}

	sealed class EditorFlagScope : IDisposable
	{
		readonly bool previous;
		public EditorFlagScope( bool previous ) => this.previous = previous;
		public void Dispose() => IsEditor = previous;
	}

	internal static void Shutdown()
	{
		IsInitialized = false;
	}

	internal static void TryLoadVersionInfo( string gameFolder )
	{
		Version = "0000000";
		VersionDate = DateTime.Now;

		var versionPath = System.IO.Path.Combine( gameFolder, ".version" );

		if ( System.IO.File.Exists( versionPath ) )
		{
			var text = System.IO.File.ReadAllText( versionPath );
			var split = text.Split( "\n" );

			Version = split[0].Trim();
			VersionDate = DateTime.ParseExact( split[4], "dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal );
		}
	}

	/// <summary>
	/// The currently loaded game package. May be null if no game loaded. 
	/// Controlled by GameMenuDll.
	/// </summary>
	internal static Package GamePackage
	{
		get;
		set
		{
			if ( ReferenceEquals( field, value ) ) return;
			field = value;
			GameWindow.Current?.SetGameTitle( value?.Title );
		}
	}

	/// <summary>
	/// The currently loaded game package's ident - if applicable.
	/// </summary>
	internal static string GameIdent { get; set; }

	/// <summary>
	/// The running game's Workshop item ID, which the backend's game services (stats, leaderboards, achievements,
	/// database) know it by. 0 if no game is running or it isn't on the Workshop - it gets no services.
	/// </summary>
	internal static ulong GameId => GamePackage?.WorkshopId ?? 0;

	/// <summary>
	/// The current map
	/// </summary>
	internal static MapReference Map { get; set; }

#if DEBUG
	public static bool IsDebug => true;
#endif

#if !DEBUG
	public static bool IsDebug => false;
#endif

	/// <summary>
	/// Returns true if the microphone is currently listening, for voice chat or speech recognition
	/// </summary>
	public static bool IsMicrophoneListening => VoiceManager.IsListening || Speech.Recognition.IsListening;

	/// <summary>
	/// Returns true if the microphone is currently listening and actually hearing/capturing sounds
	/// </summary>
	public static bool IsMicrophoneRecording => VoiceManager.IsRecording || Speech.Recognition.IsHearingSound;

	/// <summary>
	/// Is the game window in focus?
	/// </summary>
	public static bool IsFocused => WindowInput.HasMouseFocus();

	internal static bool WantsExit { get; set; }

	/// <summary>
	/// Exits the application if we're running in standalone mode or we are a Dedicated Server.
	/// </summary>
	internal static void Exit()
	{
		WantsExit = true;
	}

	internal static void ClearGame()
	{
		TextureWebStreaming.ClearPrefetch();
		GameIdent = default;
		GamePackage = default;
		ExceptionCount = default;
		ExceptionThrottle.Clear();
		Map = default;

		// Cheats, and anything they allowed, shouldn't carry over into the next game
		ConVarSystem.ResetCheats();
	}

	public static bool CheatsEnabled
	{
		get => ConVarSystem.GetValue( ConVarSystem.CheatsVariableName, "false", true ).ToBool();
	}

	/// <summary>
	/// Allows access to the RenderSettings singleton, which contains settings related to rendering in the game.
	/// You're only able to access this when in standalone mode. When accessing in the editor, or in sbox it will return null.
	/// </summary>
	public static RenderSettings RenderSettings
	{
		get
		{
			if ( !IsStandalone ) return null;
			return RenderSettings.Instance;
		}
	}

	/// <summary>
	/// Gets the active scene - the game's, as the menu has none of its own. This is provided for internal engine, and
	/// should never be accessible to the user code.
	/// </summary>
	internal static Scene GetActiveScene()
	{
		if ( IGameInstance.Current?.Scene is Scene gameScene && gameScene.IsValid() )
		{
			return gameScene;
		}

		return null;
	}

	/// <summary>
	/// Get the current editor if any. Will return null if we're not in the editor, or there is no active editor session.
	/// </summary>
	public static EditorSystem Editor => IToolsDll.Current?.ActiveEditor;


	[ConCmd( "version", Help = "Print info about the game version" )]
	internal static void PrintVersion()
	{
		Log.Info( $"s&box version {Version} ({VersionDate})" );

		if ( GamePackage is { } game )
		{
			Log.Info( $"Game: {game.GetVersionedIdent()} ({game.Revision?.Created})" );
		}

		if ( Map is { } map )
		{
			Log.Info( $"Map: {map.Title ?? map.Text} ({map.Text})" );
		}
	}
}
