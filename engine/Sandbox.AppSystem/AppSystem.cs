using Sandbox.Diagnostics;
using Sandbox.Engine;
using Sandbox.Internal;
using Sandbox.Network;
using Sandbox.Rendering;
using System;
using System.Globalization;
using System.Linq;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace Sandbox;

public class AppSystem
{
	protected Logger log = new Logger( "AppSystem" );
	internal CMaterialSystem2AppSystemDict _appSystem { get; set; }
	GameWindow gameWindow;
	GameStartupWindow startupWindow;

	[DllImport( "user32.dll", CharSet = CharSet.Unicode )]
	private static extern int MessageBox( IntPtr hWnd, string text, string caption, uint type );

	/// <summary>
	/// We should check all the system requirements here as early as possible.
	/// </summary>
	public void TestSystemRequirements()
	{
		if ( !OperatingSystem.IsWindows() )
			return;

		// AVX is on any sane CPU since 2011
		if ( !Avx.IsSupported )
		{
			MessageBox( IntPtr.Zero, "Your CPU needs to support AVX instructions to run this game.", "Unsupported CPU", 0x10 );
			Environment.Exit( 1 );
		}

		// check core count, ram, os?
		// Borealis.Vulkan checks the GPU, driver and VRAM when it makes its device

	}

	public virtual void Init()
	{
		InstallRenderers();

		// No collection whose pause grows with the heap while the game runs. The stock collector does its gen2s in the
		// background. On Satori this is what turns on its low latency mode: concurrent marking except in a collection asked for
		// as blocking, and no compaction except a gen2's incremental relocation of a few regions (a few ms) or a compacting
		// collection asked for, such as ClosedGameMemory's.
		GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
		try
		{
			NetCore.InitializeInterop( Environment.CurrentDirectory );
		}
		catch
		{
			if ( OperatingSystem.IsWindows() )
			{
				MissingDependancyDiagnosis.Run();
			}
			throw;
		}
	}

	/// <summary>
	/// Sandbox.Rendering renders cameras through Borealis on the process's Borealis.Vulkan device. It references the engine, so
	/// it's registered with it here.
	/// </summary>
	protected static void InstallRenderers()
	{
		Application.IsShuttingDown = false;
		Rendering.EngineHooks.Install();
	}

	void SetupEnvironment()
	{
		CultureInfo culture = (CultureInfo)CultureInfo.CurrentCulture.Clone();

		//
		// force GregorianCalendar, because that's how we're going to be parsing dates etc
		//
		if ( culture.DateTimeFormat.Calendar is not GregorianCalendar )
		{
			culture.DateTimeFormat.Calendar = new GregorianCalendar();
		}

		// Read only, game code reads it too and could otherwise change it in place
		culture = CultureInfo.ReadOnly( culture );

		CultureInfo.DefaultThreadCurrentCulture = culture;
		CultureInfo.DefaultThreadCurrentUICulture = culture;
	}

	/// <summary>
	/// Create the Menu instance.
	/// </summary>
	protected void CreateMenu()
	{
		MenuDll.Create();
	}

	/// <summary>
	/// Create the Game (Sandbox.GameInstance)
	/// </summary>
	protected void CreateGame()
	{
		GameInstanceDll.Create();
	}

	/// <summary>
	/// Create the editor (Sandbox.Tools)
	/// </summary>
	protected void CreateEditor()
	{
		Editor.AssemblyInitialize.Initialize();
	}

	public void Run()
	{
		try
		{
			SetupEnvironment();

			Application.TryLoadVersionInfo( Environment.CurrentDirectory );

			//
			// Putting ErrorReporter.Initialize(); before Init here causes engine2.dll 
			// to be unable to load. I dont know wtf and I spent too much time looking into it.
			// It's finding the assemblies still, The last dll it loads is tier0.dll.
			//

			Init();

			NativeEngine.EngineGlobal.Plat_SetCurrentFrame( 0 );

			// Made once, the loop would otherwise allocate a closure every frame
			Action pumpFrame = () => RunFrame();
			while ( RunFrame() )
			{
				BlockingLoopPumper.Run( pumpFrame );
			}

			Shutdown();
		}
		catch ( System.Exception e )
		{
			ErrorReporter.Initialize();
			ErrorReporter.ReportException( e );
			ErrorReporter.Flush();

			Console.WriteLine( $"Error: ({e.GetType()}) {e.Message}" );

			CrashShutdown();

			// Only get here if native interop never came up, so Plat_ExitProcess wasn't available.
			// Rethrow so the real startup error is what the runtime reports.
			throw;
		}
	}

	protected virtual bool RunFrame()
	{
		EngineLoop.RunFrame( _appSystem, out bool wantsToQuit );

		return !wantsToQuit;
	}

	/// <summary>
	/// Emergency shutdown for crash scenarios. Uses Plat_ExitProcess to immediately
	/// terminate without running finalizers, DLL destructors, or creating dumps.
	/// Returns if native interop isn't initialized, so the caller can let the exception propagate.
	/// </summary>
	void CrashShutdown()
	{
		// Best effort to sve and flush things.
		// Might now work because we are in an unstable state.

		try { startupWindow?.Dispose(); } catch { }
		try { ConVarSystem.SaveAll(); } catch { }

		try { ErrorReporter.Flush(); } catch { }

		try { Api.Activity.SetExitReason( "crash" ); } catch { }

		try { Api.Shutdown(); } catch { }

		try { NLog.LogManager.Shutdown(); } catch { }

		try { NativeEngine.EngineGlobal.Plat_ExitProcess( 1 ); } catch { }
	}

	public virtual void Shutdown()
	{
		// The render thread finishes the last frame handed to it and stops before anything it draws with is let go of
		gameWindow?.StopRenderThread();

		Sandbox.Diagnostics.Profiler.Shutdown();
		startupWindow?.Dispose();
		startupWindow = null;

		Editor.Mcp.McpPipeServer.Stop();

		// Tag crash reports during shutdown so they can be filtered in Sentry
		NativeErrorReporter.SetTag( "shutdown_crash", "true" );

		Api.Activity.SetExitReason( "quit" );

		// Make sure game instance is closed
		IGameInstanceDll.Current?.CloseGame();

		// Send shutdown event, should allow us to track successful shutdown vs crash
		{
			var analytic = new Api.Events.EventRecord( "Exit" );
			analytic.SetValue( "uptime", RealTime.Now );
			// We could record a bunch of stats during the session and
			// submit them here. I'm thinking things like num games played
			// menus visited, time in menus, time in game, files downloaded.
			// Things to give us a whole session picture.
			analytic.Submit();
		}

		ConVarSystem.SaveAll();

		IToolsDll.Current?.Exiting();
		IMenuDll.Current?.Exiting();
		IGameInstanceDll.Current?.Exiting();
		TextureWebStreaming.ClearPrefetch();

		// Flush API
		Api.Shutdown();

		SoundFile.Shutdown();
		SoundHandle.Shutdown();
		DedicatedServer.Shutdown();

		if ( SteamApi.SteamClient.IsValid )
			SteamApi.SteamClient.Cleanup();

		// Game and menu code can keep scenes alive in statics, along with the models and textures they draw
		Scene.DestroyAll();

		// Flush queued scene object/world deletes that normally run at
		// end-of-frame. During shutdown no frame is rendered, so native
		// never fires FreeHandle for these — leaving HandleIndex entries
		// that root SceneWorld/SceneModel trees.
		SceneWorld.FlushQueuedDeletes();

		Engine.InputRouter.Shutdown();
		Diagnostics.Logging.ClearListeners();
		MenuUtility.ClearLoggers();

		// Flush mount utility preview cache — holds strong refs to textures
		Mounting.MountUtility.FlushCache();
		ThumbnailRenderQueue.Shared.Clear();

		ConsoleConfig.Shutdown();
		ConVarSystem.ClearNativeCommands();

		// Whatever package still exists needs to fuck off
		PackageManager.UnmountAll();

		// Release all cached stylesheets — their Styles hold Lazy<Texture> refs
		UI.StyleSheet.ReleaseAll();

		// The particle lighting's unlit texture lives as long as the process; the sweep below would only drop its reference
		ParticleLightingSystem.Shutdown();

		// Prevent static constructors triggered during the teardown sweep below from loading new resources
		Application.IsShuttingDown = true;

		// Null all static native-resource and Panel references across every assembly loaded
		// in this AppDomain — catches engine, base addon, menu addon, game dlls, etc.
		// Only scan assemblies that actually reference the engine assembly; anything that
		// doesn't reference it can't possibly hold statics of Texture, Panel, etc.
		var engineAsmName = typeof( Texture ).Assembly.GetName().Name;
		Type[] teardownTypes =
		[
			typeof( Texture ),
			typeof( GpuBuffer ),
			typeof( Model ),
			typeof( Material ),
			typeof( ComputeShader ),
			typeof( Rendering.CommandList ),
			typeof( UI.Panel )
		];

		foreach ( var asm in AppDomain.CurrentDomain.GetAssemblies() )
		{
			// The engine assembly itself always qualifies
			var isEngineAsm = asm.GetName().Name == engineAsmName;

			// Dynamic assemblies have no manifest references but may still hold Panel statics
			// (Razor-generated panels compile to dynamic assemblies)
			var isDynamic = asm.IsDynamic;

			// Static assemblies qualify only if they reference the engine
			var referencesEngine = !isDynamic && asm.GetReferencedAssemblies().Any( r => r.Name == engineAsmName );

			if ( !isEngineAsm && !isDynamic && !referencesEngine )
				continue;

			ReflectionUtility.NullStaticReferencesOfTypes( asm, teardownTypes );
		}

		Material.Shutdown();
		TextRendering.Shutdown();
		NativeResourceCache.ClearCache();

		// Borealis holds GPU resources on its Borealis.Vulkan device
		Rendering.SceneRenderer.Shutdown();

		// Destroy all cached render targets immediately — must happen before
		// GlobalContext.Shutdown() so ResourceSystem is still alive for Unregister calls.
		RenderTarget.Shutdown();

		// Drain the RenderAttributes pool — cleanup code above and GC
		// finalizers may have returned items to the pool. Clear last so
		// nothing can re-fill it.
		RenderAttributes.Pool.Clear();

		// Release all resources held by both contexts.
		GlobalContext.Menu.Shutdown();
		GlobalContext.Game.Shutdown();

		// Clear font manager cache, dispose native font handles
		FontManager.Instance.Clear( true );

		// Drain any disposables queued for end-of-frame — no more frames
		// will run during shutdown so these would otherwise leak.
		EngineLoop.DrainFrameEndDisposables();
		MainThread.RunQueues();

		// No more frames: the game window's frame target goes now, not after the leak check with the window
		gameWindow?.ReleaseFrameTarget();
		Graphics.ReleaseFrameState();

		// Run GC and finalizers to clear any resources held by managed
		GC.Collect();
		GC.WaitForPendingFinalizers();

		// Run the queue one more time, since some finalizers queue tasks
		EngineLoop.DrainFrameEndDisposables();
		MainThread.RunQueues();

		GC.Collect();
		GC.WaitForPendingFinalizers();

		NativeResourceCache.HandleShutdownLeaks();
		MainThread.RunQueues();
		SceneWorld.FlushQueuedDeletes();

		// Print each scene that is leaked
		foreach ( var leakedScene in Scene.AllIncludingUnlisted )
		{
			log.Warning( $"Leaked scene {leakedScene.Id} during shutdown." );
		}

		// Stop rendering before disposing the game window and its swap chain.
		Graphics.Shutdown();
		WindowInput.Shutdown();
		SdlGamepads.Shutdown();

		AsyncResourceLoader.Shutdown();

		// No task continuation runs from here on: one left queued (a menu's Workshop query, say) would run in a later
		// wait on this thread, the runtime's own at exit included, after the native dlls are unloaded
		Tasks.SyncContext.Shutdown();

		NativeEngine.EngineGlobal.SourceEngineShutdown( _appSystem, false );
		// Qt window destruction during PreShutdown can enqueue more frame-end cleanup.
		EngineLoop.DrainFrameEndDisposables();
		gameWindow?.Dispose();
		gameWindow = null;

		if ( _appSystem.IsValid )
		{
			_appSystem.Destroy();
			_appSystem = default;
		}

		// Shut down error reporting last before unloading native DLLs,
		// so crashpad stops monitoring. Any crash before this point
		// during shutdown will still be properly reported.
		NativeErrorReporter.Shutdown();

		if ( steamApiDll != IntPtr.Zero )
		{
			NativeLibrary.Free( steamApiDll );
			steamApiDll = default;
		}

		// Unload native dlls:
		// At this point we should no longer need them.
		// If we still hold references to native resources, we want it to crash here rather than on application exit.
		Managed.SandboxEngine.NativeInterop.Free();

		// No-ops if editor isn't loaded
		Managed.SourceTools.NativeInterop.Free();
		Managed.SourceAssetSytem.NativeInterop.Free();
		Managed.SourceHammer.NativeInterop.Free();
		Managed.SourceModelDoc.NativeInterop.Free();
		Managed.SourceAnimgraph.NativeInterop.Free();

		EngineFileSystem.Shutdown();
		Application.Shutdown();
	}

	protected void InitGame( AppSystemCreateInfo createInfo, string commandLine = null )
	{
		Bootstrap.StartStartupClock();
		InstallRenderers();

		commandLine ??= Utility.CommandLine.CommandLineString ?? System.Environment.CommandLine;
		commandLine = commandLine.Replace( ".dll", ".exe" ); // uck

		// Sound reads wave data from memory-mapped files instead of a 256 MiB arena native commits up front (S_Init)
		commandLine += " -memory_map_sound";

		_appSystem = CMaterialSystem2AppSystemDict.Create( createInfo.ToMaterialSystem2AppSystemDictCreateInfo() );

		if ( createInfo.Flags.HasFlag( AppSystemFlags.IsEditor ) )
		{
			_appSystem.SetInToolsMode();
		}

		if ( createInfo.Flags.HasFlag( AppSystemFlags.IsUnitTest ) )
		{
			_appSystem.SetInTestMode();
		}

		if ( createInfo.Flags.HasFlag( AppSystemFlags.IsStandaloneGame ) )
		{
			_appSystem.SetInStandaloneApp();
		}

		if ( createInfo.Flags.HasFlag( AppSystemFlags.IsDedicatedServer ) )
		{
			_appSystem.SetDedicatedServer( true );
		}

		_appSystem.SetSteamAppId( (uint)Application.AppId );
		if ( createInfo.WantsGameWindow && !Utility.CommandLine.HasSwitch( "-nowindow" ) )
		{
			if ( !NativeEngine.EngineGlobal.SourceEngineInitStartupWindow( _appSystem ) )
				throw new System.Exception( $"Couldn't initialize startup window: {NativeEngine.Sdl.GetError()}" );

			Bootstrap.InitApplication( _appSystem, Environment.CurrentDirectory );
			startupWindow = new GameStartupWindow( createInfo.WindowTitle );
		}


		Bootstrap.PrepareTypeLibraries();
		startupWindow?.UpdateProgress( 0.05f, "Starting graphics" );
		if ( !NativeEngine.EngineGlobal.SourceEnginePreInit( commandLine, _appSystem ) )
		{
			startupWindow?.Dispose();
			throw new System.Exception( "SourceEnginePreInit failed" );
		}
		if ( !Application.IsInitialized ) Bootstrap.InitApplication( _appSystem );
		startupWindow?.UpdateProgress( 0.16f, "Loading the engine" );

		Bootstrap.PreInit( () =>
		{
			WindowInput.Initialize();
			if ( createInfo.WantsGameWindow )
			{
				gameWindow = new GameWindow( createInfo.WindowTitle, startupWindow );
				startupWindow = null;
			}

			// Show the startup image before services initialize, and overlap their work with pipeline-cache loading.
			_appSystem.StartBackgroundSystems();
		} );

		if ( createInfo.Flags.HasFlag( AppSystemFlags.IsStandaloneGame ) )
		{
			Standalone.Init();
		}

		if ( !NativeEngine.EngineGlobal.SourceEngineInit( _appSystem ) )
		{
			throw new System.Exception( "SourceEngineInit returned false" );
		}

		Bootstrap.BeginResourceScan();
		gameWindow?.UpdateStartupProgress( 0.22f, "Loading shaders" );
		Bootstrap.Init();
		gameWindow?.UpdateStartupProgress( 0.4f, Application.IsStandalone ? "Loading the game" : "Building the menu" );
	}

	protected void SetWindowTitle( string title )
	{
		gameWindow?.Title = title;
	}

	IntPtr steamApiDll = IntPtr.Zero;

	/// <summary>
	/// Explicitly load the Steam Api dll from our bin folder, so that it doesn't accidentally
	/// load one from c:\system32\ or something. This is a problem when people have installed
	/// pirate versions of Steam in the past and have the assembly hanging around still. By loading
	/// it here we're saying use this version, and it won't try to load another one.
	/// </summary>
	protected void LoadSteamDll()
	{
		if ( !OperatingSystem.IsWindows() )
			return;

		var dllName = $"{Environment.CurrentDirectory}\\bin\\win64\\steam_api64.dll";
		if ( !NativeLibrary.TryLoad( dllName, out steamApiDll ) )
		{
			throw new System.Exception( "Couldn't load bin/win64/steam_api64.dll" );
		}
	}
}
