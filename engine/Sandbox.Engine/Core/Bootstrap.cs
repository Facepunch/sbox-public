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

	internal static StartupMenuTiming StartupMenu { get; private set; }

	static long startupTimestamp;
	static TimeSpan timeBeforeClock;
	static bool loadingFinished;

	internal static void StartStartupClock()
	{
		// The user started waiting when the process launched, not when we got here
		using var process = Process.GetCurrentProcess();
		timeBeforeClock = DateTime.UtcNow - process.StartTime.ToUniversalTime();
		loadingFinished = false;
		StartupMenu = null;
		startupTimestamp = Stopwatch.GetTimestamp();
	}

	/// <summary>
	/// Milliseconds since the process launched.
	/// </summary>
	internal static int TimeSinceLaunch => TimeSinceLaunchAt( Stopwatch.GetTimestamp() );

	static int TimeSinceLaunchAt( long timestamp ) => startupTimestamp == 0 ? 0
		: (int)(timeBeforeClock + Stopwatch.GetElapsedTime( startupTimestamp, timestamp )).TotalMilliseconds;

	/// <summary>
	/// Complete client startup when the first eligible frame has been queued for presentation.
	/// </summary>
	internal static Action<long> CaptureStartupMenuFrame( Scene scene )
	{
		if ( StartupMenu is not { } menu || !loadingFinished ) return null;
		var bypassMenu = scene is { IsSuspended: false } && Game.InGame && !Game.IsOnMenu && !LoadingScreen.IsVisible;
		var outcome = menu.OutcomeForFrame( Application.FrameCount, StartupReadiness.IsCovering, bypassMenu );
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
		Compiler.Profile = OpenCompilerScope;

		if ( startupTimestamp != 0 && !Application.IsEditor && !Application.IsHeadless && !Application.IsDedicatedServer && !Application.IsBenchmark && !Application.IsUnitTest )
		{
			var exportPath = StartupMenuTiming.ExportPathFromCommandLine();
			if ( Api.Events.Enabled || exportPath is not null )
				StartupMenu = new StartupMenuTiming( exportPath );
		}
	}

	static DisposeAction OpenCompilerScope( string name, string file, int line )
	{
		if ( !Sandbox.Diagnostics.Profiler.ScopesActive ) return default;
		return EndOnDispose( new ProfileScope( name, file, line ).BeginToken() );

		static DisposeAction EndOnDispose( ulong token ) => new( () => ProfileScope.End( token ) );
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

		using var schedule = ProfileScope.Open( "Bootstrap.PrepareTypeLibraries.Schedule" );

		preparedTypeLibraries = Task.Run( () =>
		{
			using var timing = ProfileScope.Open( "Bootstrap.PrepareTypeLibraries" );

			var culture = Thread.CurrentThread.CurrentCulture;
			Thread.CurrentThread.CurrentCulture = System.Globalization.CultureInfo.CreateSpecificCulture( "en-US" );

			try
			{
				using ( ProfileScope.Open( "Bootstrap.BuildTypeLibrary.Menu" ) )
				{
					BuildTypeLibrary( GlobalContext.Menu, menu );
				}

				using ( ProfileScope.Open( "Bootstrap.BuildTypeLibrary.Game" ) )
				{
					BuildTypeLibrary( GlobalContext.Game, game );
				}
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
			using var wait = ProfileScope.Open( "Bootstrap.WaitForTypeLibraries" );
			preparedTypeLibraries.GetAwaiter().GetResult();
		}
		catch ( Exception e )
		{
			log.Warning( e, "Couldn't prepare type libraries early" );
		}

		lock ( preparedContexts ) return preparedContexts.Remove( GlobalContext.Current );
	}

	/// <summary>
	/// Block until <see cref="PrepareTypeLibraries"/>' worker is done, so nothing changes the libraries while it builds them.
	/// Only waits on a worker. A failure is left for <see cref="ConsumePreparedTypeLibrary"/> to report.
	/// </summary>
	internal static void WaitForPreparedTypeLibraries()
	{
		if ( preparedTypeLibraries is not { IsCompleted: false } prepared ) return;

		using var wait = ProfileScope.Open( "Bootstrap.WaitForTypeLibraries" );
		try { prepared.Wait(); } catch { }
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
			using var worker = ProfileScope.Open( "Bootstrap.BeginResourceScan" );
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
			using var preinit = ProfileScope.Open( "Bootstrap.PreInit" );

			// The shader names standing for another shader (complex for standard), for materialsystem2's lookup of a shader's
			// module, before any material loads; and the engine's shaders that moved into a folder by role, under their old names
			foreach ( var (name, standsFor) in Borealis.Shaders.ShaderAliases.Names ) NativeEngine.MaterialSystem2.SetShaderAlias( name, standsFor );
			foreach ( var (name, now) in Borealis.Shaders.ShaderAliases.Moved ) NativeEngine.MaterialSystem2.SetShaderAlias( name, now );
			Borealis.Shaders.ShaderAliases.Warn = message => Log.Info( message );

			InitServices();
			Graphics.Initialize( Graphics.ProcessDraws );
			initializeWindow?.Invoke();
			GameWindow.Current?.UpdateStartupProgress( 0.16f, "Loading the engine" );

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

			EngineFileSystem.InitializeDataFolder();

			if ( !Application.IsStandalone )
			{
				EngineFileSystem.InitializeDownloadsFolder();

				string assetdownloadFolder = "/assets";
				EngineFileSystem.DownloadedFiles.CreateDirectory( assetdownloadFolder );

				AssetDownloadCache.Initialize( EngineFileSystem.DownloadedFiles.GetFullPath( assetdownloadFolder ) );
			}

			Api.Init();
			GameWindow.Current?.UpdateStartupProgress( 0.17f, "Loading the engine" );

			if ( Application.IsStandalone )
			{
				IGameInstanceDll.Current?.Bootstrap();
			}
			else
			{
				IMenuDll.Current?.Bootstrap();
				IGameInstanceDll.Current?.Bootstrap();
				IToolsDll.Current?.Bootstrap();

				if ( !Application.IsEditor )
				{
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
			using var timing = ProfileScope.Open( "Bootstrap.Init" );

			EngineMaterialServices.Preload();
			GameWindow.Current?.UpdateStartupProgress( 0.24f, "Starting the engine" );

			if ( IToolsDll.Current is { } tools )
			{
				using var stage = ProfileScope.Open( "ToolsDll.Spin" );
				tools.Spin();
			}

#pragma warning disable CS0612 // Type or member is obsolete

			// Look for a command line from Steam (this is for stuff like playing from https://sbox.game/)
			using ( ProfileScope.Open( "SteamNative.Apps.GetCommandLine" ) )
			{
				var steamCommandLine = SteamNative.Apps.GetCommandLine();
				if ( !Application.IsHeadless && !string.IsNullOrEmpty( steamCommandLine ) )
				{
					// Any web page or a friend's rich presence can set this, so only take what opening or joining a game needs
					CommandLine.AddSwitches( steamCommandLine, "rungame", "webreferrer", "connect", "connect_lobby" );
				}
			}

#pragma warning restore CS0612 // Type or member is obsolete

			using ( ProfileScope.Open( "ReflectionUtility.RunAllStaticConstructors" ) )
			{
				ReflectionUtility.RunAllStaticConstructors( "Sandbox.System" );
				ReflectionUtility.RunAllStaticConstructors( "Sandbox.Graphics" );
				ReflectionUtility.RunAllStaticConstructors( "Sandbox.UI" );
				ReflectionUtility.RunAllStaticConstructors( "Sandbox.Engine" );
			}

			Rendering.SceneRenderer.WarmUp();
			GameWindow.Current?.UpdateStartupProgress( 0.29f, "Loading the menu" );

			//log.Trace( "Bootstrap::Init" );
			//log.Trace( $"Current Directory is {System.IO.Directory.GetCurrentDirectory()}" );
			//log.Trace( $"RootFolder is {EngineFileSystem.RootFolder}" );
			//log.Trace( $"Command Line is {CommandLine.Full}" );

			// Add built in projects for game&tools
			// Game uses menu project but shouldn't be anything else
			// Load everything else in ToolsDll
			using ( ProfileScope.Open( "Project.InitializeBuiltIn" ) )
			{
				SyncContext.RunBlocking( Project.InitializeBuiltIn() );
			}

			GameWindow.Current?.UpdateStartupProgress( 0.30f, "Connecting to Steam" );

			using ( ProfileScope.Open( "Bootstrap.InitEngineConVars" ) )
			{
				InitEngineConVars();
			}

			using ( ProfileScope.Open( "ConsoleConfig.ExecuteAutoexec" ) )
			{
				ConsoleConfig.ExecuteAutoexec();
			}

			// After registration, or the managed half of every quality profile is dropped on the
			// floor and shadows and post-processing sit at their code defaults. A dedicated server
			// draws nothing, so it skips them; some of their convars only exist where there's a renderer.
			if ( !Application.IsDedicatedServer )
			{
				using ( ProfileScope.Open( "RenderSettings.ApplyQualityProfiles" ) )
				{
					Settings.RenderSettings.Instance.ApplyQualityProfiles();
				}
			}

			if ( IToolsDll.Current is not null )
			{
				using var scope = ProfileScope.Open( "ToolsDll.Initialize" );
				SyncContext.RunBlocking( IToolsDll.Current.Initialize() );
			}

			using ( ProfileScope.Open( "VRSystem.Init" ) )
			{
				VRSystem.Init();
			}

			using ( ProfileScope.Open( "Screen.UpdateFromEngine" ) )
			{
				Screen.UpdateFromEngine();
			}

			// Not in RenderSettings' constructor: SystemInfo is only filled in at the tail of SourceEngineInit.
			if ( Graphics.IsAvailable && !Application.IsEditor )
			{
				using var stage = ProfileScope.Open( "RenderSettings.EnsureFirstRunPreset" );
				Settings.RenderSettings.Instance.EnsureFirstRunPreset();
			}

			// The editor's asset system compiles shaders, nobody edits core shaders on a retail build
			if ( Graphics.IsAvailable && !Application.IsEditor && !Application.IsRetail )
			{
				using var stage = ProfileScope.Open( "ShaderHotload.Watch" );
				Sandbox.Engine.Shaders.ShaderHotload.Watch( EngineFileSystem.CoreContent );
			}

			if ( !Application.IsHeadless && !Application.IsStandalone )
			{
				using var stage = ProfileScope.Open( "Inventory.WaitForSteamInventoryItems" );
				using var timeout = new CancellationTokenSource( 5000 );
				SyncContext.RunBlocking( Services.Inventory.WaitForSteamInventoryItems( timeout.Token ) );
			}

			if ( !Application.IsStandalone )
			{
				// Know what's subscribed before the menu or a game asks for a package
				if ( Application.IsDedicatedServer )
				{
					using var stage = ProfileScope.Open( "WorkshopServerItems.InitializeAsync" );
					SyncContext.RunBlocking( WorkshopServerItems.InitializeAsync() );
				}
				else
				{
					using var stage = ProfileScope.Open( "Storage.InitializeSubscriptions" );
					Storage.InitializeSubscriptions();
				}
			}

			GameWindow.Current?.UpdateStartupProgress( 0.31f, "Loading the menu" );

			if ( IMenuDll.Current is not null )
			{
				using var stage = ProfileScope.Open( "MenuDll.Initialize" );
				SyncContext.RunBlocking( IMenuDll.Current.Initialize() );
			}

			GameWindow.Current?.UpdateStartupProgress( 0.38f, "Loading the menu" );

			if ( IGameInstanceDll.Current is not null )
			{
				using var stage = ProfileScope.Open( "GameInstanceDll.Initialize" );
				SyncContext.RunBlocking( IGameInstanceDll.Current.Initialize() );
			}

			GameWindow.Current?.UpdateStartupProgress( 0.385f, "Loading the menu" );

			if ( SteamClient.IsValid && ErrorReporter.IsUsingSentry )
			{
				using var stage = ProfileScope.Open( "SentrySdk.ConfigureScope" );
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
				using var scope = ProfileScope.Open( "ToolsDll.LoadProject" );
				SyncContext.RunBlocking( IToolsDll.Current.LoadProject() );
			}

			if ( !Application.IsHeadless )
			{
				using var stage = ProfileScope.Open( "Bootstrap.LoadingFinished" );
				LoadingFinished();
			}

			// Steam starts us with a friend's "connect" rich presence when joining them from Steam
			if ( CommandLine.HasSwitch( "+connect" ) )
				Api.Activity.GameRequested( new( "invite" ) );

			using ( ProfileScope.Open( "Bootstrap.RunCommands" ) )
			{
				foreach ( var sw in CommandLine.GetSwitches() )
				{
					var cmd = ConVarSystem.Find( sw.Key );
					if ( cmd is null || !cmd.IsConCommand ) continue;

					cmd.Run( sw.Value );
				}
			}

			if ( Application.IsEditor )
			{
				Log.Info( "Bootstrap Init Done" );
			}

			using ( ProfileScope.Open( "Networking.Bootstrap" ) )
			{
				Networking.Bootstrap();
			}

			// Local automation uses a separate same-user pipe for every process. Games opt in;
			// editors follow the project's AI preferences, including when launched with -mcp.
			if ( Application.IsEditor
				? Project.Current?.Config.AI?.EnableMcpCommunication != false
				: CommandLine.HasSwitch( "-mcp" ) )
			{
				using var stage = ProfileScope.Open( "McpPipeServer.Start" );
				Editor.Mcp.McpPipeServer.Start();
			}

			if ( Application.IsJoinLocal )
			{
				using var stage = ProfileScope.Open( "Bootstrap.JoinLocal" );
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
	/// Allow the next eligible frame to complete startup and start any requested benchmark.
	/// </summary>
	internal static void LoadingFinished()
	{
		loadingFinished = true;

		if ( Application.IsBenchmark )
			BenchmarkOrchestrator.InitFromCli();
	}

	static void InitEngineConVars()
	{
		ConVarSystem.AddAssembly( typeof( Bootstrap ).Assembly, "engine" );
		ConVarSystem.AddAssembly( typeof( UI.Panel ).Assembly, "engine" );
	}
}
