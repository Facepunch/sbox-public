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
	StartupSplash startupWindow;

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

	protected virtual bool UsesNativeEngine => true;

	public virtual void Init()
	{
		if ( Application.IsStandalonePanelBuild ) throw new NotSupportedException( "Standalone panel builds require PanelAppSystem." );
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
	protected void CreateGame( bool deferPreJit = false )
	{
		GameInstanceDll.Create( deferPreJit );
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
		var quitting = false;
		try
		{
			SetupEnvironment();

			Application.TryLoadVersionInfo( Environment.CurrentDirectory );

			// Load the native runtime before managed error reporting: on Windows the managed Sentry.dll can shadow
			// tier0's native sentry.dll dependency. NetCore keeps the native runtime loaded across engine restarts.

			Init();

			if ( UsesNativeEngine ) NativeEngine.EngineGlobal.Plat_SetCurrentFrame( 0 );

			// Made once, the loop would otherwise allocate a closure every frame
			Action pumpFrame = () => RunFrame();
			while ( RunFrame() )
			{
				BlockingLoopPumper.Run( pumpFrame );
			}

			quitting = true;
			Shutdown();
		}
		catch ( System.Exception e )
		{
			if ( UsesNativeEngine )
			{
				ErrorReporter.Initialize();
				var sent = ErrorReporter.Report( e );
				ErrorReporter.Flush();

				// Closed already as far as the user can tell, the same as a native crash then
				if ( !quitting ) CrashDialog.Show( e, sent );
			}
			else log.Error( e, "Panel application failed" );

			Console.WriteLine( $"Error: ({e.GetType()}) {e.Message}" );

			if ( UsesNativeEngine ) CrashShutdown();

			// Only get here if native interop never came up, so Plat_ExitProcess wasn't available.
			// Rethrow so the real startup error is what the runtime reports.
			throw;
		}
	}

	protected virtual bool RunFrame()
	{
		if ( Application.IsStandalonePanelBuild ) throw new NotSupportedException( "Standalone panel builds do not run engine frames." );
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
		if ( Application.IsStandalonePanelBuild ) return;
		// Best effort to sve and flush things.
		// Might now work because we are in an unstable state.

		// The splash's thread presents on the device until it's stopped, and the early device may still be being made
		try { gameWindow?.StopStartup(); } catch { }
		try { startupWindow?.Dispose(); } catch { }
		try { Graphics.AbandonEarlyDevice(); } catch { }
		try { ConVarSystem.SaveAll(); } catch { }

		try { ErrorReporter.Flush(); } catch { }

		try { Api.Activity.SetExitReason( "crash" ); } catch { }

		try { Api.Shutdown(); } catch { }

		Diagnostics.Logging.Shutdown();

		try { NativeEngine.EngineGlobal.Plat_ExitProcess( 1 ); } catch { }
	}

	public virtual void Shutdown()
	{
		if ( Application.IsStandalonePanelBuild ) throw new NotSupportedException( "Standalone panel builds require PanelAppSystem shutdown." );
		// The render thread finishes the last frame handed to it and stops before anything it draws with is let go of
		gameWindow?.StopRenderThread();
		gameWindow?.StopStartup();

		Sandbox.Diagnostics.Profiler.Shutdown();

		// Quit before the engine took the window: the splash's thread stops and lets go of its swap chain before the device
		// goes, and a device still being made for it is waited for and let go of
		startupWindow?.Dispose();
		startupWindow = null;
		Graphics.AbandonEarlyDevice();

		Editor.Mcp.McpPipeServer.Stop();

		// Tag crash reports during shutdown so they can be filtered in Sentry
		NativeErrorReporter.SetTag( "shutdown_crash", "true" );

		Api.Activity.SetExitReason( "quit" );

		// Make sure game instance is closed
		IGameInstanceDll.Current?.CloseGame();

		// Mount DLLs may still be initializing on workers, with the Steam API that's cleaned up below
		Mounting.Directory.Shutdown();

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

		// Close capture and playback streams early so native SDL/ALSA audio threads
		// and PCM handles are released before GC, engine teardown, and any restarted process.
		VoiceManager.Shutdown();
		Audio.AudioOutput.Disconnect();
		SoundHandle.Shutdown();
		Audio.MixingThread.DrainDisposals();
		SoundFile.Shutdown();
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
		// Include references to every resource tier, including assemblies using UI without scenes.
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

		var resourceAssemblies = teardownTypes.Select( t => t.Assembly.GetName().Name ).ToHashSet();

		foreach ( var asm in AppDomain.CurrentDomain.GetAssemblies() )
		{
			var ownsResources = resourceAssemblies.Contains( asm.GetName().Name );

			// Dynamic assemblies have no manifest references but may still hold Panel statics
			// (Razor-generated panels compile to dynamic assemblies)
			var isDynamic = asm.IsDynamic;

			// Static assemblies qualify if they reference any resource tier.
			var referencesResources = !isDynamic && asm.GetReferencedAssemblies().Any( r => resourceAssemblies.Contains( r.Name ) );

			if ( !ownsResources && !isDynamic && !referencesResources )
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

		Audio.AudioOutput.Shutdown();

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

		// Launch any queued editor restart or launcher only after audio, SDL, and native engine handles are closed.
		IToolsDll.Current?.LaunchPendingRestart();
	}

	protected void InitGame( AppSystemCreateInfo createInfo, string commandLine = null )
	{
		Bootstrap.StartStartupClock();
		InstallRenderers();

		commandLine ??= Utility.CommandLine.CommandLineString ?? System.Environment.CommandLine;
		commandLine = commandLine.Replace( ".dll", ".exe" ); // uck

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
				throw new System.Exception( $"Couldn't initialize startup window: {Borealis.Sdl.SdlApi.GetError()}" );

			Bootstrap.InitApplication( _appSystem, Environment.CurrentDirectory );

			// Show the real window now; its splash starts drawing as soon as the Vulkan device is ready.
			try
			{
				startupWindow = new StartupSplash( createInfo.WindowTitle );
			}
			catch
			{
				Graphics.AbandonEarlyDevice();
				throw;
			}
		}


		Bootstrap.PrepareTypeLibraries();
		startupWindow?.UpdateProgress( 0.05f, "Starting graphics" );
		if ( !NativeEngine.EngineGlobal.SourceEnginePreInit( commandLine, _appSystem ) )
		{
			startupWindow?.Dispose();
			startupWindow = null;
			Graphics.AbandonEarlyDevice();
			throw new System.Exception( "SourceEnginePreInit failed" );
		}
		if ( !Application.IsInitialized ) Bootstrap.InitApplication( _appSystem );
		// Steam installs its Vulkan overlay/pipeline layers during native pre-init. Keep that ahead of instance creation.
		if ( startupWindow is not null ) Graphics.BeginEarlyDevice();
		startupWindow?.UpdateProgress( 0.16f, "Loading the engine" );

		Bootstrap.PreInit( () =>
		{
			WindowInput.Initialize();
			if ( createInfo.WantsGameWindow )
			{
				gameWindow = new GameWindow( createInfo.WindowTitle, startupWindow );
				startupWindow = null;
			}
		} );

		if ( createInfo.Flags.HasFlag( AppSystemFlags.IsStandaloneGame ) )
		{
			Standalone.Init();
		}

		if ( !NativeEngine.EngineGlobal.SourceEngineInit( _appSystem ) )
		{
			throw new System.Exception( "SourceEngineInit returned false" );
		}

		if ( !_appSystem.IsDedicatedServer() && !_appSystem.IsConsoleApp() )
		{
			Audio.AudioOutput.Initialize();
		}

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
