using Sandbox.Internal;
using System;
using Sandbox.Diagnostics;

namespace Editor;


internal static class ManagedTools
{
	static readonly ProfileScope CpuFrame = new( "Editor.ManagedFrame" );
	static readonly ProfileScope CpuApplication = new( "Editor.ApplicationStartFrame" );
	static readonly ProfileScope CpuFrameEvents = new( "Editor.FrameEvents" );
	static readonly ProfileScope CpuThumbnails = new( "Editor.Thumbnails" );

	/// <summary>
	/// This gets set when the assemblies are changed, which means we may have new tools and menu options.
	/// This ultimately triggers a tools.refresh on the next frame.
	/// </summary>
	public static bool AssembliesDirty { get; internal set; }

	/// <summary>
	/// On startup we start logging in. We can continue to log in during startup, in the background.
	/// But we really want to have been logged in by the time we start accessing the API properly.
	/// </summary>
	internal static Task AccountLoginTask;

	public static void InitStart()
	{
		Log.Info( $"Editor Startup version {Sandbox.Application.Version}" );
		//
		// Init steam and log into the api
		//
		{
			Sandbox.SteamApi.SteamClient.Init();
		}

		InitFilesystem();

		Logging.SetRule( "*", EditorCookie.Get<LogLevel>( "DefaultLoggingLevel", LogLevel.Info ) );

		ConVarSystem.AddAssembly( Global.Assembly, "editor" );

		BindSystem = new Sandbox.Bind.BindSystem( "Tools" );
		BindSystem.ThrottleUpdates = true;
		BindSystem.CatchExceptions = true;

		InitQt();

		// Makes sure we have a Filesystem.Content early, even if projects aren't added yet
		FileSystem.RebuildContentPath();
	}

	public static void InitFilesystem()
	{
		FileSystem.Root.CreateDirectory( "/.source2/http" );
		FileSystem.WebCache = new LocalFileSystem( FileSystem.Root.GetFullPath( "/.source2/http" ) );

		FileSystem.Temporary = new LocalFileSystem( FileSystem.Root.GetFullPath( "/.source2" ) );
	}

	public static void InitQt()
	{
		// Qt needs real paths on disk, but which case those are spelled in is the filesystem's
		// business, not ours - so ask it rather than gluing strings onto the working directory.
		QDir.addSearchPath( "toolimages", FileSystem.Root.GetFullPath( "/core/tools/images" ) );
		QDir.addSearchPath( "toolimages", FileSystem.Root.GetFullPath( "/addons/tools/assets" ) );

		// Same for the fonts, which is what bit: this folder is really called Assets, so
		// enumerating a spelled-out path found nothing and Qt never got a font.
		const string fontFolder = "/core/fonts";

		foreach ( var file in FileSystem.Root.FindFile( fontFolder, "*.ttf" ) )
		{
			QFontDatabase.addApplicationFont( FileSystem.Root.GetFullPath( $"{fontFolder}/{file}" ) );
		}
	}

	private static FileWatch stylesWatcher;

	public static void InitFinish()
	{
		stylesWatcher = FileSystem.Root.Watch( "/addons/tools/assets/styles/*" );
		stylesWatcher.OnChangedFile += ( x ) => Application.ReloadStyles();

		//
		// Wait for tools addons to finish compiling
		//
		Log.Info( "Compiling Tools" );
		RunFrame();

		// start log in now we start firing Steam callbacks
		AccountLoginTask = AccountInformation.Update();

		while ( !AccountLoginTask.IsCompleted )
		{
			// The normal engine frame hasn't started pumping the login ticket callback yet.
			SteamNative.Runtime.RunCallbacks();
			Sandbox.Engine.IToolsDll.Current?.Spin();
			System.Threading.Thread.Sleep( 16 );
		}
	}

	static bool _wasActiveWindow;

	static readonly ProfileScope CpuAsyncTasks = new( "Editor.AsyncTasks" );

	public static void RunFrame()
	{
		using var cpu = CpuFrame.Start();
		using ( CpuApplication.Start() ) Application.StartFrame();

		// Release all shortcut key states when the editor loses focus (alt-tab)
		var isActive = EditorMainWindow.Current?.IsActiveWindow ?? false;
		if ( _wasActiveWindow && !isActive )
		{
			EditorShortcuts.ReleaseAll();
		}
		_wasActiveWindow = isActive;

		if ( AssembliesDirty )
		{
			AssembliesDirty = false;
			EditorEvent.Run( "refresh" );
		}

		using ( CpuAsyncTasks.Start() )
			EngineLoop.RunAsyncTasks();

		using ( Performance.Scope( "Tool Binds" ) )
		{
			BindSystem.Tick();
		}

		using ( CpuFrameEvents.Start() ) EditorEvent.Run( "tool.frame" );
		using ( CpuThumbnails.Start() ) AssetThumbnail.Frame();
		IdleMemory.Frame();
	}

	public static void Shutdown()
	{
		stylesWatcher?.Dispose();

		// Panel UI windows and their swap chains, before the render device goes away
		PanelWindow.DisposeAll();
		SceneRenderingWidget.ShutdownRendering();
		ToolSceneViews.ShutdownRendering();
		PanelSurfaceWidget.ShutdownRendering();
		EngineLoop.DrainFrameEndDisposables();

		AssetSystem.Shutdown();
	}

	internal static void NativeHook( string name, IntPtr arg0, IntPtr arg1, IntPtr arg2 )
	{
		// Native tool views on Borealis.Vulkan, every frame: no reflection
		switch ( name )
		{
			case "RenderToolScene":
				ToolSceneViews.Render( arg0 );
				return;

			case "ReleaseToolSceneView":
				ToolSceneViews.Release( arg0 );
				return;

			case "ReadTexturePixels":
				ToolTexturePixels.Read( arg0 );
				return;

			case "GetToolSceneHost":
				unsafe
				{
					if ( arg0 != IntPtr.Zero ) *(IntPtr*)arg0 = (IntPtr)ToolSceneHost.Get();
				}
				return;
		}

		var method = typeof( ManagedTools ).GetMethod( name, System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic );
		if ( method == null )
		{
			Log.Warning( $"Unknown tool hook: {name}" );
			return;
		}

		var parameters = method.GetParameters();

		if ( parameters.Length == 0 )
		{
			method?.Invoke( null, null );
			return;
		}

		if ( parameters.Length == 1 )
		{
			method?.Invoke( null, new object[] { (Native.QWidget)arg0 } );
			return;
		}
	}

	internal static void GlobalMousePressed( int button )
	{
		EditorEvent.Run( "qt.mousepressed" );
	}

	internal static void GlobalMouseReleased( int button )
	{
		if ( button == 1 )
		{
			Widget.CurrentlyPressedWidget = null;
		}
	}

	internal static void GlobalMouseWheel( int x, int y, int modifiers )
	{
		if ( EditorShortcuts.InvokeWheel( y, QtHelpers.Translate( (QtKeyboardModifiers)modifiers ) ) )
			return;

		Application.accumulatedCursorDelta += new Vector2( x / 120, y / 120 );
	}

	internal static bool GlobalKeyPressed( bool press, QKeyEvent keyEvent )
	{
		var ev = new KeyEvent( keyEvent );

		// Held state is tracked by the key's physical position, and released even while the
		// game has focus, so a key held down at the moment of a focus/layout change can't stick.
		if ( !press )
			EditorShortcuts.Release( ev.PhysicalName.ToUpperInvariant() );

		// The play widget passes its keys to the game while it has focus, so the editor's shortcuts must not take them
		if ( PlayWidgetInput.HasGameFocus )
			return false;

		KeyCode key = ev.Key;

		if ( key == KeyCode.AsciiTilde || key == KeyCode.QuoteLeft )
		{
			EditorWindow.Focus();
			return true;
		}
		else if ( press )
		{
			var modifiers = ev.KeyboardModifiers;
			var baseKey = ev.Name.ToUpperInvariant();
			var physicalBaseKey = ev.PhysicalName.ToUpperInvariant();

			var withShift = modifiers.HasFlag( KeyboardModifiers.Shift ) && ev.Key != KeyCode.Shift;
			var withAlt = modifiers.HasFlag( KeyboardModifiers.Alt ) && ev.Key != KeyCode.Alt;
			var withCtrl = modifiers.HasFlag( KeyboardModifiers.Ctrl ) && ev.Key != KeyCode.Control;

			var modifiedKey = baseKey;
			if ( withShift ) modifiedKey = "SHIFT+" + modifiedKey;
			if ( withAlt ) modifiedKey = "ALT+" + modifiedKey;
			if ( withCtrl ) modifiedKey = "CTRL+" + modifiedKey;

			var physicalModifiedKey = physicalBaseKey;
			if ( withShift ) physicalModifiedKey = "SHIFT+" + physicalModifiedKey;
			if ( withAlt ) physicalModifiedKey = "ALT+" + physicalModifiedKey;
			if ( withCtrl ) physicalModifiedKey = "CTRL+" + physicalModifiedKey;

			// Held state (IsDown, e.g. the viewport's WASD flight keys) follows the physical
			// position, so it works on any keyboard layout. Typing in a text field isn't flying.
			if ( !EditorShortcuts.HasTextFocus )
				EditorShortcuts.Press( physicalBaseKey );

			// If we're "in game" these will be passed by the InputRouter whilst we're not focused
			if ( EditorShortcuts._timeSinceGlobalShortcut <= 0.05f && ev.Key >= KeyCode.F1 && ev.Key <= KeyCode.F12 )
				return false;

			// Try the key as the active layout makes it first, with modifier then without, so
			// character shortcuts mean what they type; fall back to the physical position so
			// position-based shortcuts (WASD flight, gizmo W/E/R) work on every layout.
			if ( modifiers != KeyboardModifiers.None && EditorShortcuts.Invoke( modifiedKey ) )
				return true;

			if ( modifiers != KeyboardModifiers.None && physicalModifiedKey != modifiedKey && EditorShortcuts.Invoke( physicalModifiedKey ) )
				return true;

			if ( EditorShortcuts.Invoke( baseKey ) )
				return true;

			if ( physicalBaseKey != baseKey && EditorShortcuts.Invoke( physicalBaseKey ) )
				return true;
		}

		return false;
	}

	internal static bool GlobalShortcutPressed()
	{
		return !EditorShortcuts.AllowShortcuts || PlayWidgetInput.HasGameFocus;
	}

	internal static void RunConsoleCommand( string command ) => Sandbox.ConVarSystem.Run( command );

	internal static void OnToolCommand( string v )
	{
		var parts = v.SplitQuotesStrings();
		if ( parts.Length == 0 )
			return;

		EditorEvent.Run( $"command {parts[0]}" );
	}

	internal static void StartSplashScreen()
	{
		// Panel UI is drawn before Bootstrap.Init gets to its normal material preload.
		EngineMaterialServices.Preload();
		FontManager.Instance.LoadAll( EngineFileSystem.CoreContent );
		EditorSplashScreen.Singleton = new EditorSplashScreen();
		HoldHeartbeat( true );
		EditorSplashScreen.Pump();

		g_pToolFramework2.Spin();
	}
	static int heartbeatHolds;

	/// <summary>
	/// Qt's heartbeat timer (<see cref="OnQtHeartbeat"/>) runs only while something needs pumping from it: the splash
	/// screen, or a blocking call such as a drag (<see cref="BlockingLoopPumper"/>). Otherwise it would do nothing,
	/// and each of its ticks costs the main thread Qt's timer dispatch.
	/// </summary>
	internal static void HoldHeartbeat( bool hold )
	{
		heartbeatHolds = Math.Max( 0, heartbeatHolds + (hold ? 1 : -1) );
		Native.QApp.SetHeartbeat( heartbeatHolds > 0 );
	}

	/// <summary>
	/// Attempted to be called every 16ms, even when Qt is blocking
	/// </summary>
	public static void OnQtHeartbeat()
	{
		EditorSplashScreen.Pump();
		BlockingLoopPumper.Pump();
	}
}
