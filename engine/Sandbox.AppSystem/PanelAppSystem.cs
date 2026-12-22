using Editor;
using Sandbox.Engine;
using Sandbox.UI;
using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Sandbox;

/// <summary>
/// An app whose UI is panel windows. Pure panel apps use Borealis and SDL without loading Source 2;
/// apps that draw scenes opt into the native engine. Closing the last window exits the app.
/// </summary>
public class PanelAppSystem : AppSystem
{
	Stopwatch bootTimer;
	long lastPhaseMs;

	void Phase( string name )
	{
		var now = bootTimer.ElapsedMilliseconds;
		log.Info( $"{name} took {now - lastPhaseMs}ms (at {now}ms)" );
		lastPhaseMs = now;
		StartupProfile.Memory( name );
	}

	public override void Init()
	{
		bootTimer = Stopwatch.StartNew();
		if ( MaxJobParallelism > 0 )
		{
			JobDispatcher.MaxDegreeOfParallelism = Math.Min( JobDispatcher.MaxDegreeOfParallelism, MaxJobParallelism );
			JobDispatcher.Workers.LimitCount( JobDispatcher.MaxDegreeOfParallelism - 1 );
		}

		Application.SetManagedOnly( !UsesNativeEngine );
		if ( !Application.IsStandalonePanelBuild && UsesNativeEngine ) base.Init();
		else Borealis.Sdl.Sdl.Init();
		Phase( "Interop" );

		InitManagedMinimal();
		Phase( "Managed init" );

		if ( !Application.IsStandalonePanelBuild && UsesNativeEngine )
		{
			var createInfo = new AppSystemCreateInfo
			{
				WindowTitle = "s&box",
				Flags = AppSystemFlags.IsEditor,
			};

			_appSystem = CMaterialSystem2AppSystemDict.Create( createInfo.ToMaterialSystem2AppSystemDictCreateInfo() );
			_appSystem.SetModGameSubdir( "core" );
			_appSystem.SetInToolsMode();
			_appSystem.SetSteamAppId( (uint)Application.AppId );

			// No Steam - it costs startup time and injects the Fossilize pipeline layer into the
			// device. No VR - nothing here renders in stereo. -panelapp tells the engine nobody here
			// is drawing a scene, so the fixed buffers and atlases that exist for one are sized down
			// to what a scene panel might want instead of what a map needs.
			var commandLine = (Utility.CommandLine.CommandLineString ?? Environment.CommandLine).Replace( ".dll", ".exe" ) + " -nosteam -novr" + (DrawsScenes ? "" : " -panelapp");

			// Tools mode creates the render device but no window - our windows are our own
			if ( !NativeEngine.EngineGlobal.SourceEnginePreInit( commandLine, _appSystem ) )
			{
				throw new Exception( "SourceEnginePreInit failed" );
			}
			Phase( "SourceEnginePreInit" );
		}

		WindowInput.Initialize();
		Phase( "Window input" );

		Graphics.Initialize( draw: true, scenes: DrawsScenes );
		Phase( "Graphics init" );

		if ( !Application.IsStandalonePanelBuild && UsesNativeEngine && !NativeEngine.EngineGlobal.SourceEnginePanelAppInit( _appSystem, DrawsScenes ) )
		{
			throw new Exception( "SourceEnginePanelAppInit failed" );
		}

		Phase( "Scene systems" );

		// The UI reads fonts from core content, and nothing else in this app loads them
		FontManager.Instance.LoadAll( EngineFileSystem.CoreContent );
		Phase( "Fonts" );

		EngineMaterialServices.Preload();
		if ( !Application.IsStandalonePanelBuild && DrawsScenes ) WarmRenderLayers();
		Phase( "Warm render layers" );

		OnInitialized();
		Phase( "App init" );
	}

	public override void Shutdown()
	{
		if ( !Application.IsStandalonePanelBuild && UsesNativeEngine )
		{
			base.Shutdown();
			return;
		}

		Application.IsShuttingDown = true;
		SurfaceWindow.DisposeAll();
		Api.Shutdown();
		UI.StyleSheet.ReleaseAll();
		Material.Shutdown();
		TextRendering.Shutdown();
		RenderTarget.Shutdown();
		RenderAttributes.Pool.Clear();
		GlobalContext.Menu.Shutdown();
		GlobalContext.Game.Shutdown();
		FontManager.Instance.Clear( true );
		EngineLoop.DrainFrameEndDisposables();
		MainThread.RunQueues();
		Graphics.ReleaseFrameState();
		Graphics.Shutdown();
		WindowInput.Shutdown();
		Borealis.Sdl.Sdl.Quit();
		Tasks.SyncContext.Shutdown();
		EngineFileSystem.Shutdown();
		Application.Shutdown();
	}

	/// <summary>
	/// The slice of <see cref="Bootstrap.PreInit"/> an app like this needs. No Steam, no api, no
	/// menu/game/tools bootstraps, no mounting - just filesystem, logging and threading.
	/// </summary>
	void InitManagedMinimal()
	{
		Application.Initialize( dedicated: false, headless: false, toolsMode: true, testMode: false, isRetail: !Application.IsStandalonePanelBuild && UsesNativeEngine && NativeEngine.EngineGlobal.IsRetail() );
		// A panel app has only a handful of UI shaders. Each concurrent Slang session retains its own core module.
		if ( !DrawsScenes )
		{
			Borealis.Slang.SlangCompiler.CompileThreads = 1;
			Borealis.Slang.SlangCompiler.KeepCompilerWarm = false;
		}

		DLLImportResolver.SetupResolvers();
		Sandbox.Tasks.SyncContext.Init();
		ThreadSafe.MarkMainThread();

		// Same as Bootstrap.PreInit - the engine formats and parses in one culture everywhere,
		// so an app that boots its own way rather than through PreInit has to say so too
		if ( CultureInfo.CurrentCulture.Name != "en-US" )
		{
			var culture = CultureInfo.ReadOnly( CultureInfo.CreateSpecificCulture( "en-US" ) );

			// Default* covers the thread pool as well, so work that ran off the main thread comes
			// back with numbers the rest of the engine can read
			CultureInfo.DefaultThreadCurrentCulture = culture;
			CultureInfo.DefaultThreadCurrentUICulture = culture;
			Thread.CurrentThread.CurrentCulture = culture;
			Thread.CurrentThread.CurrentUICulture = culture;
		}

		if ( DrawsScenes ) ThreadPool.SetMinThreads( Environment.ProcessorCount, Environment.ProcessorCount );

		TaskScheduler.UnobservedTaskException += ( _, args ) => log.Error( args.Exception, "Unobserved task exception" );
		AppDomain.CurrentDomain.UnhandledException += ( _, args ) => log.Error( args.ExceptionObject as Exception, "AppDomain unhandled exception" );

		Diagnostics.Logging.Enabled = true;
		if ( !Application.IsStandalonePanelBuild && UsesNativeEngine ) Diagnostics.Logging.OnException = ErrorReporter.ReportException;
		EngineFileSystem.Initialize( Environment.CurrentDirectory );
		EngineFileSystem.InitializeConfigFolder();
		EngineFileSystem.InitializeDataFolder();
		Phase( "Managed filesystem" );

		// The UI reads files - stylesheets, images - through the context's mount. Core has
		// the engine styles, and this is an editor app so the editor's assets are part of it
		Sandbox.Engine.GlobalContext.Current.FileMount = new AggregateFileSystem();
		FileSystem.Mounted.CreateAndMount( EngineFileSystem.Root, "/core/" );
		FileSystem.Mounted.CreateAndMount( EngineFileSystem.Root, "/addons/editor/assets/" );

		// Engine controls find their [StyleSheet] attributes through the type library
		Game.TypeLibrary = new Sandbox.Internal.TypeLibrary( !Application.IsStandalonePanelBuild && FullTypeLibrary ? null : typeof( Panel ) );
		if ( Application.IsStandalonePanelBuild || !FullTypeLibrary ) BaseFileSystem.JsonSerializerOptions = PanelAppJsonContext.WithFallback;
		if ( !Application.IsStandalonePanelBuild && FullTypeLibrary )
		{
			Game.TypeLibrary.AddIntrinsicTypes();
			Game.TypeLibrary.AddAssembly( typeof( Vector3 ).Assembly, false );
			Game.TypeLibrary.AddAssembly( typeof( Sandbox.Internal.TypeLibrary ).Assembly, false );
			Game.TypeLibrary.AddAssembly( typeof( Panel ).Assembly, false );
			Game.TypeLibrary.AddAssembly( typeof( GameObject ).Assembly, false );
		}
		Phase( "Managed types" );

		Application.TryLoadVersionInfo( Environment.CurrentDirectory );

		if ( !Application.IsStandalonePanelBuild && UsesNativeEngine ) ErrorReporter.Initialize();
		Phase( "Managed diagnostics" );
	}

	/// <summary>
	/// Whether this app draws whole scenes, not just UI - then the engine keeps its scene buffers (the
	/// transform and instance id buffers, atlases) at the size a map needs rather than shrinking them, and
	/// loads the native modules a game does (world renderer, physics, animation, sound), so maps load.
	/// </summary>
	protected virtual bool DrawsScenes => false;

	protected override bool UsesNativeEngine => DrawsScenes;

	/// <summary>Whether controls inspect arbitrary engine types, rather than just the app's panels.</summary>
	protected virtual bool FullTypeLibrary => true;

	/// <summary>Minimum time between active frames, in milliseconds. Zero follows the display.</summary>
	protected virtual int ActiveFrameMs => 0;

	/// <summary>Maximum job threads including the caller, also limiting the worker pool. Zero keeps the engine default.</summary>
	protected virtual int MaxJobParallelism => 0;

	/// <summary>
	/// The app is up - make your windows. Runs before the first frame.
	/// </summary>
	protected virtual void OnInitialized()
	{
	}

	/// <summary>
	/// Register an app's own assembly with the type library and mount the folder it was compiled
	/// from, so its panels find their stylesheets the way an addon's do. Everything in it is
	/// exposed - it's the app's own code, not something being sandboxed, so its types don't have
	/// to be attributed to be edited or serialized.
	/// </summary>
	protected static void RegisterCompiledPanelCode( System.Reflection.Assembly assembly, string path )
	{
		Game.TypeLibrary.AddAssembly( assembly, true );
		FileSystem.Mounted.CreateAndMount( path );
	}

	/// <summary>
	/// The scene renderer makes what it renders with on the main thread, before anything renders.
	/// </summary>
	static void WarmRenderLayers()
	{
		Sandbox.Rendering.SceneRenderer.WarmUp();
	}

	/// <summary>
	/// Completes when the backend api client is up. Boot doesn't wait for it - anything that
	/// wants the backend (package thumbnails, news) awaits this and fills in afterwards.
	/// </summary>
	public static Task ApiReady => apiReady.Task;
	static readonly TaskCompletionSource apiReady = new();

	bool loggedFirstFrame;
	int memorySample;

	/// <summary>
	/// How long an idle frame takes, in milliseconds. A window nobody is looking at doesn't
	/// need the display's frame rate - it just has to stay responsive.
	/// </summary>
	const int IdleFrameMs = 100;

	/// <summary>
	/// Whether anything is going on that deserves the display's full frame rate - the app has
	/// the keyboard, the cursor is over one of its windows, or a window has asked to keep
	/// drawing regardless.
	/// </summary>
	static bool IsBeingUsed()
	{
		foreach ( var window in PanelWindows.All )
		{
			if ( !window.IsOpen ) continue;
			if ( window.IsFocused || window.MouseInside || window.AlwaysFullFrameRate ) return true;
		}

		return false;
	}

	protected override bool RunFrame()
	{
		if ( StartupProfile.Enabled && memorySample < 2 && bootTimer.Elapsed.TotalSeconds >= (memorySample == 0 ? 15 : 50) )
		{
			StartupProfile.Memory( $"at {bootTimer.Elapsed.TotalSeconds:0}s" );
			memorySample++;
		}
		var frameStart = Stopwatch.GetTimestamp();
		Application.FrameCount++;

		// The clocks the UI runs on - EngineLoop drives these in a full app, here it's on us.
		// Without them every animation and transition sits frozen at time zero
		RealTime.Update( RealTime.NowDouble );
		Time.Update( RealTime.Now, RealTime.Delta );
		Sandbox.UI.PanelRealTime.Update();

		SdlEvents.Poll();
		if ( !Application.IsStandalonePanelBuild && UsesNativeEngine ) NativeEngine.EngineGlobal.SourceEnginePanelAppFrame();

		// Await continuations queue for the main thread - without this pump they'd wait forever
		Sandbox.Tasks.SyncContext.MainThread?.ProcessQueue();

		// Expire caches and release resources finalized off-thread.
		if ( !Application.IsStandalonePanelBuild && UsesNativeEngine ) NativeResourceCache.Tick();
		TextRendering.Tick();
		MainThread.RunQueues();

		// Background videos need the same presentation pump as the full engine UI.
		Sandbox.TextureLoader.VideoTextureLoader.TickVideoPlayers();

		var presented = PanelWindows.FrameAll();

		// The temporaries the render pipeline borrows go back in the pool here - without this
		// every frame allocates fresh render targets until the device runs out of memory
		PanelWindows.FrameEnd();

		if ( !loggedFirstFrame && presented )
		{
			loggedFirstFrame = true;
			Phase( "First frame" );
			if ( DrawsScenes ) SdlGamepads.Initialize();

			// The backend comes up after the window is on screen, so it never costs startup
			// time. It's an http client - no Steam, no auth needed for public reads
			_ = Task.Run( () =>
			{
				try
				{
					Api.Init();
				}
				finally
				{
					apiReady.TrySetResult();
				}
			} );
		}

		// The window's present blocks for the display, which paces us. When nothing presented -
		// everything minimized - there's nothing to pace on, so don't spin
		if ( !presented )
		{
			Thread.Sleep( 30 );
		}
		else
		{
			// Sitting in the background. Presenting at the display's rate the whole time costs
			// real CPU for frames nobody asked for, so idle frames are paced out to something
			// that still feels awake when the cursor comes back.
			var elapsed = (int)Stopwatch.GetElapsedTime( frameStart ).TotalMilliseconds;
			var target = IsBeingUsed() ? ActiveFrameMs : IdleFrameMs;
			if ( elapsed < target ) Thread.Sleep( target - elapsed );
		}

		return !Application.WantsExit && PanelWindows.All.Count > 0;
	}
}
