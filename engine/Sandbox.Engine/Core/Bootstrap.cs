using NativeEngine;
using Sandbox.Network;
using Sandbox.Utility;
using Sandbox.VR;
using Sentry;
using Sandbox.SteamApi;
using System.Diagnostics;
using System.Threading;

namespace Sandbox.Engine;

[SkipHotload]
internal static class Bootstrap
{
	/// <summary>
	/// The github SHA of the current build
	/// </summary>
	internal static string VersionSha { get; private set; }

	private static readonly Logger log = Logging.GetLogger();

	internal static Api.Events.EventRecord StartupTiming;
	internal static StartupMenuTiming StartupMenu { get; private set; }

	static long startupTimestamp;
	static TimeSpan timeBeforeClock;
	static int? timeToWindow;
	static int? timeToLoaded;

	internal static void StartStartupClock()
	{
		// The user started waiting when the process launched, not when we got here
		using var process = Process.GetCurrentProcess();
		timeBeforeClock = DateTime.UtcNow - process.StartTime.ToUniversalTime();
		timeToWindow = null;
		timeToLoaded = null;
		StartupTiming = null;
		StartupMenu = null;
		startupTimestamp = Stopwatch.GetTimestamp();
	}

	/// <summary>
	/// Milliseconds since the process launched.
	/// </summary>
	internal static int TimeSinceLaunch => TimeSinceLaunchAt( Stopwatch.GetTimestamp() );

	static int TimeSinceLaunchAt( long timestamp ) => startupTimestamp == 0 ? 0
		: (int)(timeBeforeClock + Stopwatch.GetElapsedTime( startupTimestamp, timestamp )).TotalMilliseconds;

	internal static void MarkStartupWindowVisible()
	{
		if ( startupTimestamp != 0 )
			timeToWindow = TimeSinceLaunch;
	}

	internal static void MarkMenuReady()
	{
		if ( startupTimestamp != 0 )
			StartupTiming?.SetValue( "TimeToMenu", TimeSinceLaunch );
	}

	/// <summary>
	/// Complete client startup when the first eligible frame has been queued for presentation.
	/// </summary>
	internal static Action<long> CaptureStartupMenuFrame( Scene scene )
	{
		if ( StartupMenu is not { } menu || timeToLoaded is null ) return null;
		var bypassMenu = scene is { IsSuspended: false } && Game.InGame && !Game.IsOnMenu && !LoadingScreen.IsVisible;
		var outcome = menu.OutcomeForFrame( Application.FrameCount, StartupScreen.IsCovering, bypassMenu );
		if ( outcome is null ) return null;

		return timestamp =>
		{
			if ( StartupMenu != menu ) return;
			var elapsed = TimeSinceLaunchAt( timestamp );
			StartupMenu = null;
			menu.Complete( outcome, elapsed );
		};
	}

	/// <summary>
	/// Set up application flags, the main thread and filesystems so the startup window can read its settings.
	/// </summary>
	internal static void InitApplication( CMaterialSystem2AppSystemDict appDict, string rootFolder = null )
	{
		Application.Initialize( appDict.IsDedicatedServer(), appDict.IsConsoleApp(), appDict.IsInToolsMode(), appDict.IsInTestMode(), EngineGlobal.IsRetail() );
		InitFileSystem( rootFolder ?? EngineGlobal.GetGameRootFolder() );
		DLLImportResolver.SetupResolvers();

		if ( startupTimestamp != 0 && Api.Events.Enabled && !Application.IsEditor && !Application.IsHeadless && !Application.IsDedicatedServer && !Application.IsBenchmark && !Application.IsUnitTest )
			StartupMenu = new StartupMenuTiming();
	}

	static Task preparedTypeLibraries;
	static readonly HashSet<GlobalContext> preparedContexts = new();

	/// <summary>
	/// Builds the menu and game type libraries on a worker, so the slow reflection work overlaps native startup.
	/// <see cref="Game.InitHost"/> picks the results up when the contexts bootstrap.
	/// </summary>
	internal static void PrepareTypeLibraries()
	{
		if ( !Application.IsInitialized || Application.IsEditor || Application.IsStandalone || Application.IsHeadless ) return;
		if ( IMenuDll.Current?.GetType().Assembly is not { } menu || IGameInstanceDll.Current?.GetType().Assembly is not { } game ) return;

		preparedTypeLibraries = Task.Run( () =>
		{
			var culture = Thread.CurrentThread.CurrentCulture;
			Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.CreateSpecificCulture( "en-US" );

			try
			{
				BuildTypeLibrary( GlobalContext.Menu, menu );
				BuildTypeLibrary( GlobalContext.Game, game );
			}
			finally
			{
				GlobalContext.Current = null;
				Thread.CurrentThread.CurrentCulture = culture;
			}
		} );
	}

	static void BuildTypeLibrary( GlobalContext context, System.Reflection.Assembly assembly )
	{
		GlobalContext.Current = context;
		context.LocalAssembly = assembly;
		Game.InitTypeLibrary();

		lock ( preparedContexts ) preparedContexts.Add( context );
	}

	/// <summary>
	/// True if the current context's type library was already built by <see cref="PrepareTypeLibraries"/>.
	/// Falls back to building it normally if preparation failed.
	/// </summary>
	internal static bool ConsumePreparedTypeLibrary()
	{
		if ( preparedTypeLibraries is null ) return false;

		try
		{
			preparedTypeLibraries.GetAwaiter().GetResult();
		}
		catch ( Exception e )
		{
			log.Warning( e, "Couldn't prepare type libraries early" );
		}

		lock ( preparedContexts ) return preparedContexts.Remove( GlobalContext.Current );
	}

	[Conditional( "DEBUG" )]
	internal static void AssertTypeLibraryReady()
	{
		global::System.Diagnostics.Debug.Assert( !ThreadSafe.IsMainThread || preparedTypeLibraries is null || preparedTypeLibraries.IsCompleted,
			"The main thread accessed shared startup state before the prepared type libraries finished building." );
	}

	static Task earlyResourceScan;

	/// <summary>
	/// Scanning the resource database walks every mounted file. Start it as soon as the native file system is
	/// ready, so it overlaps the rest of startup instead of blocking the menu from loading its resources.
	/// </summary>
	internal static void BeginResourceScan()
	{
		if ( preparedTypeLibraries is null ) return;

		earlyResourceScan = Task.Run( () =>
		{
			using var worker = ProfileScope.Open( "resources.scan" );
			g_pResourceSystem.InvalidateDatabase();
		} );
	}

	/// <summary>
	/// The scan started by <see cref="BeginResourceScan"/>, once, or null if the caller needs to scan itself.
	/// </summary>
	internal static Task TakeResourceScan()
	{
		var scan = earlyResourceScan;
		earlyResourceScan = null;
		return scan;
	}


	/// <summary>
	/// Bootstrap managed services after the startup window has been painted.
	/// </summary>
	internal static void PreInit( Action initializeWindow = null )
	{
		try
		{
			using var preinit = ProfileScope.Open( "bootstrap.preinitialize" );
			// The shader names standing for another shader (complex for standard), for materialsystem2's lookup of a shader's
			// module, before any material loads; and the engine's shaders that moved into a folder by role, under their old names
			foreach ( var (name, standsFor) in Borealis.Source2.Shaders.ShaderAliases.Names ) NativeEngine.MaterialSystem2.SetShaderAlias( name, standsFor );
			foreach ( var (name, now) in Borealis.Source2.Shaders.ShaderAliases.Moved ) NativeEngine.MaterialSystem2.SetShaderAlias( name, now );
			Borealis.Source2.Shaders.ShaderAliases.Warn = message => Log.Info( message );

			initializeWindow?.Invoke();
			InitServices();
			using ( ProfileScope.Open( "graphics.initialize" ) )
				Graphics.Initialize( Graphics.ProcessDraws );
			GameWindow.Current?.UpdateStartupProgress( 0.16f, "Loading the engine" );


			if ( Application.IsEditor )
				StartupTiming = new( "StartupTiming.Editor" );
			else if ( Application.IsHeadless || Application.IsDedicatedServer )
				StartupTiming = new( "StartupTiming.Server" );
			else if ( StartupProfiler.Enabled )
				StartupTiming = new( "startup.profile" ) { Mode = "game", Version = Application.Version };

			StartupTiming?.SetValue( "Launch", TimeSinceLaunch );
			if ( timeToWindow is { } windowTime )
				StartupTiming?.SetValue( "TimeToWindow", windowTime );

			// This also calls SetSynchronizationContext
			SyncContext.Init();

			if ( Thread.CurrentThread.CurrentCulture.Name != "en-US" )
			{
				// Read only, game code reads it too and could otherwise change it in place
				var culture = System.Globalization.CultureInfo.ReadOnly( System.Globalization.CultureInfo.CreateSpecificCulture( "en-US" ) );
				Thread.CurrentThread.CurrentCulture = culture;
				Thread.CurrentThread.CurrentUICulture = culture;
			}

			Logging.Enabled = true;
			Logging.OnException = ErrorReporter.ReportException;
			Logging.PrintToConsole = Application.IsHeadless;

			if ( Application.IsEditor || CommandLine.HasSwitch( "-mcp" ) )
			{
				Editor.Mcp.LogBuffer.StartCapture();
			}

			{
				using var timerFs = StartupTiming?.ScopeTimer( "FilesystemInit" );

				EngineFileSystem.InitializeDataFolder();

				if ( !Application.IsStandalone )
				{
					EngineFileSystem.InitializeDownloadsFolder();

					string assetdownloadFolder = "/assets";
					EngineFileSystem.DownloadedFiles.CreateDirectory( assetdownloadFolder );

					AssetDownloadCache.Initialize( EngineFileSystem.DownloadedFiles.GetFullPath( assetdownloadFolder ) );
				}
			}

			using ( ProfileScope.Open( "api.initialize" ) )
				Api.Init();
			GameWindow.Current?.UpdateStartupProgress( 0.17f, "Loading the engine" );

			if ( Application.IsStandalone )
			{
				IGameInstanceDll.Current?.Bootstrap();
			}
			else
			{
				using ( var _ = StartupTiming?.ScopeTimer( "Menu PreInit Bootstrap" ) )
				{
					IMenuDll.Current?.Bootstrap();
				}
				using ( var _ = StartupTiming?.ScopeTimer( "Game PreInit Bootstrap" ) )
				{
					IGameInstanceDll.Current?.Bootstrap();
				}
				using ( var _ = StartupTiming?.ScopeTimer( "Tools PreInit Bootstrap" ) )
				{
					IToolsDll.Current?.Bootstrap();
				}

				if ( !Application.IsEditor )
				{
					using var sources = ProfileScope.Open( "mount.load_sources" );
					Mounting.Directory.LoadSources();
				}
			}

			GameWindow.Current?.UpdateStartupProgress( 0.19f, "Starting the engine" );
		}
		catch ( Exception ex )
		{
			// Window creation can fail before services and the exception logger are initialized.
			try
			{
				ErrorReporter.Initialize();
				ErrorReporter.ReportException( ex );
				ErrorReporter.Flush();
			}
			catch { }
			Log.Error( ex );
			EngineGlobal.Plat_MessageBox( "Bootstrap::PreInit Error", $"Failed to bootstrap engine: {ex.Message}\n\n{ex.StackTrace}" );
			try { NLog.LogManager.Shutdown(); } catch { }
			EngineGlobal.Plat_ExitProcess( 1 );
		}
	}

	/// <summary>
	/// Let's native exit the C# app so AppDomain.ProcessExit gets called
	/// </summary>
	internal static void EnvironmentExit( int nCode )
	{
		// When we exit the process from C++, make sure we flush the C# Sdk
		try { ErrorReporter.Flush(); } catch { }
		try { NLog.LogManager.Shutdown(); } catch { }

		// Calling Environment.Exit would be ideal but it calls C++ global destructors which fucks everything up
		// Source 2 depends on the process just being terminated abruptly and doing no cleanup... :)
		// Environment.Exit( nCode );
	}

	/// <summary>
	/// Called on exceptions from a task (delayed, because it'll only get called when the exception gets collected)
	/// TODO: Move this somewhere else
	/// </summary>
	private static void TaskScheduler_UnobservedTaskException( object sender, UnobservedTaskExceptionEventArgs e )
	{
		var exception = e.Exception.Flatten();

		log.Error( exception );

		foreach ( var ex in exception.InnerExceptions )
		{
			log.Error( ex );
		}
	}

	/// <summary>
	/// Called to initialize the engine.
	/// </summary>
	internal static void Init()
	{
		try
		{
			using ( var _ = StartupTiming?.ScopeTimer( "Material Preload" ) )
				Material.Preload();
			GameWindow.Current?.UpdateStartupProgress( 0.24f, "Starting the engine" );

			IToolsDll.Current?.Spin();

#pragma warning disable CS0612 // Type or member is obsolete

			// Look for a command line from Steam (this is for stuff like playing from https://sbox.game/)
			var steamCommandLine = SteamNative.Apps.GetCommandLine();
			if ( !Application.IsHeadless && !string.IsNullOrEmpty( steamCommandLine ) )
			{
				// Any web page or a friend's rich presence can set this, so only take what opening or joining a game needs
				CommandLine.AddSwitches( steamCommandLine, "rungame", "webreferrer", "connect", "connect_lobby" );
			}

#pragma warning restore CS0612 // Type or member is obsolete

			using ( var _ = StartupTiming?.ScopeTimer( "Static Constructors" ) )
			{
				ReflectionUtility.RunAllStaticConstructors( "Sandbox.System" );
				ReflectionUtility.RunAllStaticConstructors( "Sandbox.Engine" );
				Rendering.SceneRenderer.WarmUp();
			}
			GameWindow.Current?.UpdateStartupProgress( 0.29f, "Loading the menu" );

			//log.Trace( "Bootstrap::Init" );
			//log.Trace( $"Current Directory is {System.IO.Directory.GetCurrentDirectory()}" );
			//log.Trace( $"RootFolder is {EngineFileSystem.RootFolder}" );
			//log.Trace( $"Command Line is {CommandLine.Full}" );

			// Add built in projects for game&tools
			// Game uses menu project but shouldn't be anything else
			// Load everything else in ToolsDll
			using ( var _ = StartupTiming?.ScopeTimer( $"BuiltIn Projects Init" ) )
			{
				SyncContext.RunBlocking( Project.InitializeBuiltIn() );
			}

			GameWindow.Current?.UpdateStartupProgress( 0.30f, "Connecting to Steam" );

			InitEngineConVars();
			ConsoleConfig.ExecuteAutoexec();

			// After registration, or the managed half of every quality profile is dropped on the
			// floor and shadows and post-processing sit at their code defaults.
			Settings.RenderSettings.Instance.ApplyQualityProfiles();

			if ( IToolsDll.Current is not null )
			{
				using var x = StartupTiming?.ScopeTimer( $"IToolsDll Bootstrap Init" );
				SyncContext.RunBlocking( IToolsDll.Current.Initialize() );
			}

			//
			// Init vr system
			//
			VRSystem.Init();

			Screen.UpdateFromEngine();

			// Not in RenderSettings' constructor: SystemInfo is only filled in at the tail of SourceEngineInit.
			if ( Graphics.IsAvailable && !Application.IsEditor )
			{
				Settings.RenderSettings.Instance.EnsureFirstRunPreset();
			}

			// The editor's asset system compiles shaders, nobody edits core shaders on a retail build
			if ( Graphics.IsAvailable && !Application.IsEditor && !Application.IsRetail )
			{
				Sandbox.Engine.Shaders.ShaderHotload.Watch( EngineFileSystem.CoreContent );
			}

			if ( !Application.IsHeadless && !Application.IsStandalone )
			{
				using var timeout = new CancellationTokenSource( 5000 );
				SyncContext.RunBlocking( Services.Inventory.WaitForSteamInventoryItems( timeout.Token ) );
			}

			if ( !Application.IsStandalone )
			{
				// Know what's subscribed before the menu or a game asks for a package
				if ( Application.IsDedicatedServer )
				{
					SyncContext.RunBlocking( WorkshopServerItems.InitializeAsync() );
				}
				else
				{
					Storage.InitializeSubscriptions();
				}
			}

			GameWindow.Current?.UpdateStartupProgress( 0.31f, "Loading the menu" );

			if ( IMenuDll.Current is not null )
			{
				using var stage = ProfileScope.Open( "menu.bootstrap" );
				using var x = StartupTiming?.ScopeTimer( $"MenuBootstrap" );
				SyncContext.RunBlocking( IMenuDll.Current.Initialize() );
				MarkMenuReady();
			}

			GameWindow.Current?.UpdateStartupProgress( 0.38f, "Loading the menu" );

			if ( IGameInstanceDll.Current is not null )
			{
				using var stage = ProfileScope.Open( "game_instance.bootstrap" );
				using var x = StartupTiming?.ScopeTimer( $"IGameMenuDll Bootstrap" );
				SyncContext.RunBlocking( IGameInstanceDll.Current.Initialize() );
			}

			GameWindow.Current?.UpdateStartupProgress( 0.385f, "Loading the menu" );

			if ( SteamClient.IsValid && ErrorReporter.IsUsingSentry )
			{
				SentrySdk.ConfigureScope( scope =>
				{
					scope.User = new SentryUser
					{
						Username = SteamClient.Name,
						Id = SteamClient.SteamId.ToString()
					};
				} );
			}

			if ( IToolsDll.Current is not null )
			{
				using var x = StartupTiming?.ScopeTimer( $"Load Project" );
				SyncContext.RunBlocking( IToolsDll.Current.LoadProject() );
			}

			if ( !Application.IsHeadless )
			{
				LoadingFinished();
			}

			// Steam starts us with a friend's "connect" rich presence when joining them from Steam
			if ( CommandLine.HasSwitch( "+connect" ) )
				Api.Activity.GameRequested( new( "invite" ) );

			// Run any commands
			foreach ( var sw in CommandLine.GetSwitches() )
			{
				var cmd = ConVarSystem.Find( sw.Key );
				if ( cmd is null || !cmd.IsConCommand ) continue;

				cmd.Run( sw.Value );
			}

			if ( Application.IsEditor )
			{
				Log.Info( "Bootstrap Init Done" );
			}

			//
			// Networking bootstrap
			//
			Networking.Bootstrap();

			// Local automation uses a separate same-user pipe for every process. Games opt in;
			// editors follow the project's AI preferences, including when launched with -mcp.
			if ( Application.IsEditor
				? Project.Current?.Config.AI?.EnableMcpCommunication != false
				: CommandLine.HasSwitch( "-mcp" ) )
			{
				Editor.Mcp.McpPipeServer.Start();
			}

			if ( Application.IsJoinLocal )
			{
				Api.Activity.GameRequested( new( "local" ) );
				NetworkConsoleCommands.ConnectToServer( "local" );
			}
		}
		catch ( Exception ex )
		{
			Log.Error( ex );

			var diagnostics = string.Join( "\n", Project.GetCompileDiagnostics()?.Where( x => x.Severity > Microsoft.CodeAnalysis.DiagnosticSeverity.Warning )
				.Select( x => x.FormatBuildDiagnostic() ) );

			EngineGlobal.Plat_MessageBox( "Bootstrap::Init Error", $"""
				Failed to bootstrap engine.
				
				{(string.IsNullOrEmpty( diagnostics ) ? ex : diagnostics)}

				This either means that we've messed something up, or you've edited a base addon - in that case, verify your game files.
				Take a look at your Log files if you're still having problems.
				""" );
			try { NLog.LogManager.Shutdown(); } catch { }
			EngineGlobal.Plat_ExitProcess( 1 );
		}
	}

	internal static void InitMinimal( string rootFolder )
	{
		InitFileSystem( rootFolder );
		InitServices();
	}

	static void InitFileSystem( string rootFolder )
	{
		Environment.CurrentDirectory = rootFolder;
		ThreadSafe.MarkMainThread();
		EngineFileSystem.Initialize( rootFolder );
		EngineFileSystem.InitializeConfigFolder();
	}

	static void InitServices()
	{
		if ( !Application.IsDedicatedServer )
			Sandbox.Utility.Steam.InitializeClient();

		ThreadPool.SetMinThreads( Environment.ProcessorCount, Environment.ProcessorCount );

		TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
		AppDomain.CurrentDomain.UnhandledException += ( _, args ) => Log.Error( args.ExceptionObject as Exception, "AppDomain unhandled exception" );

		//System.Net.ServicePointManager.ServerCertificateValidationCallback += ( sender, cert, chain, sslPolicyErrors ) => true;

		if ( !Application.IsStandalone )
		{
			ErrorReporter.Initialize();
		}
	}

	/// <summary>
	/// Should be called when the engine has finished loading. Startup carries on until the first frames
	/// have shown it, see <see cref="TryFinishStartup"/>.
	/// </summary>
	internal static void LoadingFinished()
	{
		if ( StartupMenu is not null || StartupTiming is not null )
		{
			timeToLoaded = TimeSinceLaunch;
			StartupTiming?.SetValue( "package.ident", Application.GameIdent );
		}

		if ( Application.IsBenchmark )
			BenchmarkOrchestrator.InitFromCli();
	}

	/// <summary>
	/// Called after every frame. Startup has finished once loading has and nothing covers it any more,
	/// as a game's startup screen stays over the menu until the menu has finished coming in.
	/// </summary>
	internal static void TryFinishStartup()
	{
		if ( StartupTiming is not { } timing || timeToLoaded is not { } loaded || StartupScreen.IsCovering )
			return;

		// Nothing should add to it once it's been submitted
		StartupTiming = null;

		var time = TimeSinceLaunch;
		timing.SetValue( "First Frames", time - loaded );
		timing.SetValue( "Time", time );
		if ( Application.IsEditor || Application.IsHeadless || Application.IsDedicatedServer )
			timing.Submit( true );

		try
		{
			StartupProfiler.Write( timing );
		}
		catch ( Exception ex )
		{
			Log.Warning( ex, "Couldn't write startup profile" );
		}
	}

	static void InitEngineConVars()
	{
		ConVarSystem.AddAssembly( typeof( Bootstrap ).Assembly, "engine" );
	}
}
