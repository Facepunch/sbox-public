using Borealis.Content;
using Sandbox.Engine;
using Sandbox.Internal;
using Sandbox.Rendering;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace Sandbox;

/// <summary>A desktop panel application using SDL and Borealis without the game engine.</summary>
public class DesktopApplication : IUIContext
{
	public static DesktopApplication Current { get; private set; }
	public BaseFileSystem Root { get; private set; }
	public BaseFileSystem Config { get; private set; }
	public BaseFileSystem FileMount { get; private set; }
	public string Version { get; private set; } = "0000000";
	public static JsonSerializerOptions JsonOptions => DesktopJsonContext.WithFallback;
	TypeLibrary IUIContext.TypeLibrary => typeLibrary ?? throw new NotSupportedException( "Dynamic UI type discovery is disabled in this compiled application." );
	UISystem IUIContext.UISystem => uiSystem;

	readonly Logger log = new( "AppSystem" );
	readonly CancellationTokenSource cancellation = new();
	readonly ConcurrentQueue<IDisposable> frameDisposals = new();
	readonly Stopwatch boot = new();
	DrawingDevice device;
	DesktopImages images;
	TaskSource tasks;
	TypeLibrary typeLibrary;
	UISystem uiSystem;
	CookieContainer cookies;
	BaseFileSystem core;
	ulong frame;
	long phaseAt;
	int memorySample;
	bool firstFrame, shuttingDown, sdlInitialized, syncInitialized, uiBound;

	protected virtual int ActiveFrameMs => 16;
	protected virtual int MaxJobParallelism => 4;
	protected virtual void OnInitialized() { }
	protected virtual void OnFirstFrame() { }

	public void Run()
	{
		if ( TaskServices.EngineHostBound ) throw new InvalidOperationException( "DesktopApplication cannot run inside an engine host. Use PanelAppSystem for engine-hosted panel applications." );
		if ( Current is not null ) throw new InvalidOperationException( "A desktop application is already running." );
		Current = this;
		boot.Start();
		try
		{
			Initialize();
			while ( RunFrame() ) { }
		}
		catch ( Exception error )
		{
			log.Error( error, "Desktop application failed" );
			throw;
		}
		finally { Shutdown(); }
	}

	void Initialize()
	{
		ThreadSafe.MarkMainThread();
		DLLImportResolver.SetupResolvers();
		if ( MaxJobParallelism > 0 )
		{
			JobDispatcher.MaxDegreeOfParallelism = Math.Min( JobDispatcher.MaxDegreeOfParallelism, MaxJobParallelism );
			JobDispatcher.Workers.LimitCount( Math.Max( 0, JobDispatcher.MaxDegreeOfParallelism - 1 ) );
		}
		var culture = CultureInfo.ReadOnly( CultureInfo.CreateSpecificCulture( "en-US" ) );
		CultureInfo.DefaultThreadCurrentCulture = culture;
		CultureInfo.DefaultThreadCurrentUICulture = culture;
		Thread.CurrentThread.CurrentCulture = culture;
		Thread.CurrentThread.CurrentUICulture = culture;
		Logging.Enabled = true;
		TaskScheduler.UnobservedTaskException += UnobservedTask;
		AppDomain.CurrentDomain.UnhandledException += UnhandledException;
		TaskServices.Current = () => this;
		TaskServices.SetCurrent = _ => { };
		TaskServices.CancellationSource = () => cancellation;
		tasks = TaskSource.Create( cancellation.Token );
		TaskServices.Source = () => tasks;
		TaskServices.Pump = PumpTasks;
		TaskServices.Spin = () => DesktopEvents.Poll();
		SyncContext.Init();
		syncInitialized = true;
		Borealis.Sdl.Sdl.Init();
		sdlInitialized = true;
		SdlCursors.Initialize();
		Phase( "Desktop services" );

		Root = new LocalFileSystem( Environment.CurrentDirectory );
		Root.CreateDirectory( "/config" );
		Config = Root.CreateSubSystem( "/config" );
		FileMount = new AggregateFileSystem();
		FileMount.CreateAndMount( Root, "/core/" );
		FileMount.CreateAndMount( Root, "/addons/editor/assets/" );
		core = Root.CreateSubSystem( "/core/" );
		if ( Root.FileExists( "/.version" ) ) Version = Root.ReadAllText( "/.version" ).Split( '\n' )[0].Trim();
		BaseFileSystem.JsonSerializerOptions = JsonOptions;
		Phase( "Managed filesystem" );

		Environment.SetEnvironmentVariable( "DISABLE_LAYER_AMD_SWITCHABLE_GRAPHICS_1", "1" );
		var files = new ContentFiles( Path.Combine( Environment.CurrentDirectory, "core" ) );
		device = new DrawingDevice( files, Path.Combine( Environment.CurrentDirectory, ".source2", "cache", "desktop-vulkan" ) );
		device.Install();
		ShaderServices.Content = () => files;
		ShaderServices.FileSystem = () => FileMount;
		StartupProfile.GpuMemory = () => device.Gpu.DescribeMemory();
		BindUi();
		images = new DesktopImages( FileMount, cancellation.Token );
		images.Install();
		if ( UIContext.DynamicTypeLibrary ) typeLibrary = new TypeLibrary( typeof( Panel ) );
		uiSystem = new UISystem();
		Phase( "Graphics init" );
		FontManager.Instance.LoadAll( core, isMenu: true );
		Material.Preload();
		Phase( "Fonts and UI materials" );
		OnInitialized();
		Phase( "App init" );
	}

	void BindUi()
	{
		UIContext.GetCurrent = UIContext.GetGame = UIContext.GetMenu = () => this;
		UIHost.CreateCommands = _ => new BorealisPaintCommandList( device );
		UIHost.BeginTexturePaint = ( texture, selected ) => DrawingTexturePaintContext.Begin( texture, selected ?? device );
		UIHost.FrameCount = () => frame;
		UIHost.GraphicsAvailable = () => !shuttingDown;
		UIHost.DrawAttributes = () => device.Attributes;
		UIHost.AssertRenderBlock = () => { if ( !device.IsDrawing ) throw new InvalidOperationException( "No drawing operation is active." ); };
		UIHost.FinishDrawing = () => device.Context.Finish();
		UIHost.UploadContext = () => new IntPtr( 1 );
		UIHost.ConfigFileSystem = () => Config;
		UIHost.JsonOptions = () => JsonOptions;
		UIHost.OpenUrl = url => OpenUrl( url, Open );
		UIHost.ScreenSize = () => SurfaceWindow.Focused?.Surface.Size ?? new Vector2( 1920, 1080 );
		UIHost.WindowCookies = panel => SurfaceWindow.FromPanel( panel )?.ControlCookies;
		UIHost.IsInWindow = panel => SurfaceWindow.FromPanel( panel ) is not null;
		UIHost.CapturedDelta = surface => PanelWindows.CaptureWindow is { } window && window.Surface == surface ? window.ToSurface( PanelWindows.CaptureDelta ) : null;
		UIHost.StartDrag = StartDrag;
		UIHost.MousePosition = () => SurfaceWindow.Focused?.Surface.MousePosition ?? default;
		UIHost.MouseDelta = () => PanelWindows.CaptureDelta;
		UIHost.SetCursor = name => SdlCursors.SetCursor( name );
		cookies = new CookieContainer( "desktop", fileSystem: Config );
		UIHost.Cookies = () => cookies;
		DesktopServices.WindowCookies = () => cookies;
		DesktopServices.CreateWindowRenderer = ( window, vsync ) => new DesktopWindowRenderer( device, window, vsync );
		DesktopServices.IsDrawing = () => device.IsDrawing;
		DesktopServices.FrameEnd = DrainDisposals;
		DesktopServices.DisposeAtFrameEnd = DisposeAtFrameEnd;
		MaterialServices.DisposeAtFrameEnd = DisposeAtFrameEnd;
		ResourceServices.QueueDispose = MainThread.QueueDispose;
		DesktopServices.Capture = ( window, selected ) => Capture( window, selected as DrawingDevice ?? device );
		uiBound = true;
	}

	internal static void OpenUrl( string url, Action<string> open )
	{
		if ( ExternalUrl.TryNormalize( url, out var safeUrl ) )
			open( safeUrl );
	}

	/// <summary>Open a trusted URL or filesystem path with its registered desktop application.</summary>
	public static void Open( string target )
	{
		if ( string.IsNullOrWhiteSpace( target ) ) return;
		using var process = Process.Start( new ProcessStartInfo( target ) { UseShellExecute = true } );
	}

	static DropAction StartDrag( Panel panel, List<string> files, string text )
	{
		var window = SurfaceWindow.FromPanel( panel );
		if ( window is not null ) window.AllowNestedFrame = true;
		try { return (DropAction)Borealis.Sdl.SdlApi.BeginExternalDrag( window?.Handle ?? IntPtr.Zero, string.Join( '\n', files ), text ?? "" ); }
		finally { if ( window is not null ) window.AllowNestedFrame = false; }
	}

	static Color32[] Capture( SurfaceWindow window, DrawingDevice selected )
	{
		var size = window.Surface.Size;
		using var target = Texture.CreateRenderTarget().WithSize( (int)size.x, (int)size.y ).WithFormat( ImageFormat.RGBA8888 ).Create();
		selected.Begin();
		try
		{
			selected.Target( target );
			var background = window.BackgroundColor;
			selected.Context.Clear( new System.Numerics.Vector4( background.r, background.g, background.b, background.a ) );
			window.Surface.Render();
		}
		finally { selected.End(); }
		return selected.ReadPixels( target );
	}

	void PumpTasks()
	{
		SyncContext.MainThread?.ProcessQueue();
		MainThread.RunQueues();
	}

	bool RunFrame()
	{
		var start = Stopwatch.GetTimestamp();
		frame++;
		RealTime.Update( RealTime.NowDouble );
		Time.Update( RealTime.Now, RealTime.Delta );
		PanelRealTime.Update();
		device.BeginFrame();
		if ( !DesktopEvents.Poll() ) return false;
		PumpTasks();
		TextRendering.Tick();
		images.Tick();
		var presented = PanelWindows.FrameAll();
		PanelWindows.FrameEnd();
		if ( !firstFrame && presented )
		{
			firstFrame = true;
			Phase( "First frame" );
			OnFirstFrame();
		}
		if ( StartupProfile.Enabled && memorySample < 2 && boot.Elapsed.TotalSeconds >= (memorySample == 0 ? 15 : 50) )
		{
			StartupProfile.Memory( $"at {boot.Elapsed.TotalSeconds:0}s" );
			memorySample++;
		}
		var active = PanelWindows.All.Any( w => w.IsOpen && (w.IsFocused || w.MouseInside || w.AlwaysFullFrameRate) );
		var interval = !presented ? 30 : active ? ActiveFrameMs : 100;
		var elapsed = (int)Stopwatch.GetElapsedTime( start ).TotalMilliseconds;
		if ( elapsed < interval ) Thread.Sleep( interval - elapsed );
		return !shuttingDown && PanelWindows.All.Count > 0;
	}

	void Phase( string name )
	{
		var now = boot.ElapsedMilliseconds;
		log.Info( $"{name} took {now - phaseAt}ms (at {now}ms)" );
		phaseAt = now;
		StartupProfile.Memory( name );
	}
	internal void DisposeAtFrameEnd( IDisposable value ) => frameDisposals.Enqueue( value );

	internal void DrainDisposals()
	{
		while ( frameDisposals.TryDequeue( out var value ) ) value.Dispose();
	}
	void UnobservedTask( object sender, UnobservedTaskExceptionEventArgs args ) => log.Error( args.Exception, "Unobserved task exception" );
	void UnhandledException( object sender, UnhandledExceptionEventArgs args ) => log.Error( args.ExceptionObject as Exception, "Unhandled exception" );

	public virtual void Shutdown()
	{
		if ( shuttingDown ) return;
		shuttingDown = true;
		cancellation.Cancel();
		TaskScheduler.UnobservedTaskException -= UnobservedTask;
		AppDomain.CurrentDomain.UnhandledException -= UnhandledException;
		if ( uiBound )
		{
			SurfaceWindow.DisposeAll();
			StyleSheet.ReleaseAll();
			uiSystem?.DeleteAllRoots();
			uiSystem?.GlobalCommandList.DisposePainter();
			Material.Shutdown();
			TextRendering.Shutdown();
			FontManager.Instance.Clear( true );
			cookies?.Dispose();
		}
		images?.Dispose();
		DrainDisposals();
		if ( syncInitialized ) MainThread.RunQueues();
		device?.Dispose();
		if ( sdlInitialized ) { SdlCursors.Shutdown(); Borealis.Sdl.Sdl.Quit(); }
		if ( syncInitialized ) SyncContext.Shutdown();
		FileMount?.Dispose(); core?.Dispose(); Config?.Dispose(); Root?.Dispose();
		StartupProfile.GpuMemory = null;
		Current = null;
	}
}
