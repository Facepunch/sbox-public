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

	/// <summary>
	/// Everything the editor does between the native engine coming up and the rest of the managed engine starting.
	/// </summary>
	internal static void Startup()
	{
		StartSplashScreen();
		StartStallMonitor();
		InitStart();

		var loadDependencies = !Sandbox.Utility.CommandLine.HasSwitch( "-disableassetsystem" );
		if ( !loadDependencies ) Log.Warning( "The asset system is disabled (-disableassetsystem). Assets won't know what they're made from." );

		IAssetSystem.InitializeAssetSystem( loadDependencies, !Sandbox.Utility.CommandLine.HasSwitch( "-disable_asset_autorecompile" ) );

		InitFinish();
	}

	/// <summary>
	/// The window that says the editor's busy once the main thread hasn't answered for 5 seconds.
	/// </summary>
	static unsafe void StartStallMonitor()
	{
		NativeEngine.EngineGlobal.ToolsStallMonitor_Initialize( 5000 );

		using var image = Bitmap.CreateFromBytes( FileSystem.Root.ReadAllBytes( "/core/tools/images/common/hang_detected.png" ).ToArray() );
		var pixels = image.GetPixels32();
		var bgra = new byte[pixels.Length * 4];
		for ( int i = 0; i < pixels.Length; i++ )
		{
			bgra[i * 4] = pixels[i].b;
			bgra[i * 4 + 1] = pixels[i].g;
			bgra[i * 4 + 2] = pixels[i].r;
			bgra[i * 4 + 3] = pixels[i].a;
		}

		fixed ( byte* data = bgra )
			NativeEngine.EngineGlobal.ToolsStallMonitor_SetDisplayImageRGBA( image.Width, image.Height, (IntPtr)data );
	}

	static void InitStart()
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

		// Makes sure we have a Filesystem.Content early, even if projects aren't added yet
		FileSystem.RebuildContentPath();

		GameData.Initialize( IAssetSystem.LoadGameData() );
	}

	public static void InitFilesystem()
	{
		FileSystem.Root.CreateDirectory( "/.source2/http" );
		FileSystem.WebCache = new LocalFileSystem( FileSystem.Root.GetFullPath( "/.source2/http" ) );

		FileSystem.Temporary = new LocalFileSystem( FileSystem.Root.GetFullPath( "/.source2" ) );
	}

	public static void InitQt()
	{
#if PANEL_WIDGETS
		// Fonts were loaded for every panel by FontManager
		ToolImages.AddFolder( FileSystem.Root.GetFullPath( "/core/tools/images" ) );
		ToolImages.AddFolder( FileSystem.Root.GetFullPath( "/addons/tools/assets" ) );
#else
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
#endif
	}

	private static FileWatch stylesWatcher;

	static void InitFinish()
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

		// Nothing else says so while a game's being played, and it'd be taken for a hang
		NativeEngine.EngineGlobal.ToolsStallMonitor_IndicateActivity();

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
		PanelSurfaceWidget.ShutdownRendering();
		EngineLoop.DrainFrameEndDisposables();

		AssetSystem.Shutdown();
		NativeEngine.EngineGlobal.ToolsStallMonitor_Shutdown();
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
		HandleWheel( new Vector2( x, y ), QtHelpers.Translate( (QtKeyboardModifiers)modifiers ) );
	}

	/// <summary>
	/// The wheel turned over any of the editor's windows: 120 a notch.
	/// </summary>
	internal static void HandleWheel( Vector2 delta, KeyboardModifiers modifiers )
	{
		if ( EditorShortcuts.InvokeWheel( (int)delta.y, modifiers ) )
			return;

		Application.accumulatedCursorDelta += new Vector2( (int)delta.x / 120, (int)delta.y / 120 );
	}

#if PANEL_WIDGETS
	// Only Qt's own windows get here, and shortcuts come from the widgets' windows
	internal static bool GlobalKeyPressed( bool press, QKeyEvent keyEvent ) => false;
#else
	internal static bool GlobalKeyPressed( bool press, QKeyEvent keyEvent ) => HandleKey( press, new KeyEvent( keyEvent ) );
#endif

	/// <summary>
	/// A key went down or up in any of the editor's windows. Returns whether it was a shortcut.
	/// </summary>
	internal static bool HandleKey( bool press, KeyEvent ev )
	{
		// The play widget passes its keys to the game while it has focus, so the editor's shortcuts must not take them
		if ( PlayWidgetInput.HasGameFocus )
			return false;

		KeyCode key = ev.Key;

		if ( key == KeyCode.AsciiTilde || key == KeyCode.QuoteLeft )
		{
			EditorWindow.Focus();
			return true;
		}
		else
		{
			if ( press )
			{
				var modifiers = ev.KeyboardModifiers;
				var baseKey = ev.Name.ToUpperInvariant();
				var modifiedKey = baseKey;

				if ( modifiers != KeyboardModifiers.None )
				{
					EditorShortcuts.Press( baseKey );
					if ( modifiers.HasFlag( KeyboardModifiers.Shift ) && ev.Key != KeyCode.Shift ) modifiedKey = "SHIFT+" + modifiedKey;
					if ( modifiers.HasFlag( KeyboardModifiers.Alt ) && ev.Key != KeyCode.Alt ) modifiedKey = "ALT+" + modifiedKey;
					if ( modifiers.HasFlag( KeyboardModifiers.Ctrl ) && ev.Key != KeyCode.Control ) modifiedKey = "CTRL+" + modifiedKey;
				}

				// If we're "in game" these will be passed by the InputRouter whilst we're not focused
				if ( EditorShortcuts._timeSinceGlobalShortcut <= 0.05f && ev.Key >= KeyCode.F1 && ev.Key <= KeyCode.F12 )
					return false;

				// Try with modifier first.
				if ( modifiers != KeyboardModifiers.None && EditorShortcuts.Invoke( modifiedKey ) )
					return true;

				// If no shortcut was invoked with modifier, try without.
				if ( EditorShortcuts.Invoke( baseKey ) )
					return true;
			}
			else
			{
				EditorShortcuts.Release( ev.Name.ToUpperInvariant() );
			}
		}

		return false;
	}

	internal static bool GlobalShortcutPressed()
	{
		return !EditorShortcuts.AllowShortcuts || PlayWidgetInput.HasGameFocus;
	}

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

#if PANEL_WIDGETS
		NestedLoop.Spin();
#else
		g_pToolFramework2.Spin();
#endif
	}
	static int heartbeatHolds;

	/// <summary>
	/// The heartbeat timer (<see cref="OnQtHeartbeat"/>) runs only while something needs pumping from it: the splash
	/// screen, or a blocking call such as a drag (<see cref="BlockingLoopPumper"/>). Otherwise it would do nothing,
	/// and each of its ticks costs the main thread a timer dispatch.
	/// </summary>
	internal static void HoldHeartbeat( bool hold )
	{
		heartbeatHolds = Math.Max( 0, heartbeatHolds + (hold ? 1 : -1) );
#if PANEL_WIDGETS
		Heartbeat.Set( heartbeatHolds > 0 );
#else
		Native.QApp.SetHeartbeat( heartbeatHolds > 0 );
#endif
	}

	/// <summary>
	/// Attempted to be called every 16ms, even when Qt or the system is blocking
	/// </summary>
	public static void OnQtHeartbeat()
	{
		EditorSplashScreen.Pump();
		BlockingLoopPumper.Pump();
	}
}
