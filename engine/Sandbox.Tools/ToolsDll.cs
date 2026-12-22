using NativeEngine;
using Sandbox.Audio;
using Sandbox.Engine;
using Sandbox.Engine.Settings;
using Sandbox.Diagnostics;
using Sandbox.Internal;
using Sandbox.Modals;
using System;

namespace Sandbox;

internal class ToolsDll : IToolsDll
{
	static readonly ProfileScope CpuNativeFrame = new( "Editor.NativeFrame" );
	static readonly ProfileScope CpuAssetSystem = new( "Editor.AssetSystem" );

	static Logger log = new Logger( "ToolsDll" );

	PackageLoader.Enroller AssemblyEnroller { get; set; }

	/// <summary>
	/// The tool and project assemblies the editor compiled and loaded, with their compiled bytes and code archives.
	/// </summary>
	internal static LoadedAssembly[] LoadedAssemblies => (IToolsDll.Current as ToolsDll)?.AssemblyEnroller?.GetLoadedAssemblies() ?? [];

	public ToolsDll()
	{
		Global.Assembly = GetType().Assembly;
	}

	/// <inheritdoc />
#if PANEL_WIDGETS
	// SDL hides the cursor itself
	public void SetRelativeMouseOverride( bool relative ) { }
#else
	public void SetRelativeMouseOverride( bool relative ) => g_pToolFramework2.SetOverrideCursor( relative );
#endif

	/// <inheritdoc />
#if PANEL_WIDGETS
	public bool IsApplicationActive => Borealis.Sdl.SdlApi.GetKeyboardFocus() != 0;
#else
	public bool IsApplicationActive => Native.QApp.IsApplicationActive();
#endif

	async Task<Bitmap> IToolsDll.LoadTextureThumbnailAsync( string path, System.Threading.CancellationToken token )
	{
		var asset = AssetSystem.FindByPath( path );
		if ( asset is null || (asset.AssetType != AssetType.ImageFile && asset.AssetType != AssetType.Texture) ) return null;

		var thumbnail = await AssetThumbnail.GetThumbnailFileAsync( asset, generateIfMissing: true ).WaitAsync( token );
		if ( thumbnail is null ) return null;

		try
		{
			return await Task.Run( () => Bitmap.CreateFromBytes( System.IO.File.ReadAllBytes( thumbnail ) ), token );
		}
		catch ( System.IO.FileNotFoundException )
		{
			// The Asset Browser can invalidate a thumbnail while we're opening it.
			return null;
		}
	}

	/// <inheritdoc />
	public void Startup() => ManagedTools.Startup();

	/// <inheritdoc />
	public void Shutdown() => ManagedTools.Shutdown();

	/// <summary>
	/// Initialize editor services and register the tools assembly.
	/// </summary>
	public void Bootstrap()
	{
		using var timing = ProfileScope.Open( "ToolsDll.Bootstrap" );

		EditorEvent.Init();
		EditorEvent.RegisterAssembly( Global.Assembly );

		Game.IsPlaying = false;

		CreateEditorTypeLibrary();

		Sandbox.Generator.Processor.DefaultPackageAssetResolver = ResolvePackageAsset;

		EditorCookie = new CookieContainer( "tools" );

		// make sure mixer is initialized at least once
		Mixer.ResetToDefault();

		EditorShortcuts.RegisterShortcuts();

		// A lost Borealis.Vulkan device saves copies of unsaved scenes before the editor exits
		BorealisVulkanDeviceLost.SaveRecoveryCopies = SceneRecovery.SaveCopies;
	}

	/// <summary>
	/// The type library of the editor and its compilers: the engine, the tools, and the tool and project assemblies
	/// added to it later.
	/// </summary>
	internal static void CreateEditorTypeLibrary()
	{
		EditorTypeLibrary = new Sandbox.Internal.TypeLibrary();
		EditorTypeLibrary.AddIntrinsicTypes();
		EditorTypeLibrary.AddAssembly( typeof( Vector3 ).Assembly, false );
		EditorTypeLibrary.AddAssembly( typeof( BaseFileSystem ).Assembly, false );
		EditorTypeLibrary.AddAssembly( typeof( Sandbox.Internal.TypeLibrary ).Assembly, false );
		EditorTypeLibrary.AddAssembly( typeof( ToolsDll ).Assembly, true ); // editor can access everything anyway
		EditorTypeLibrary.AddAssembly( typeof( PanelWindow ).Assembly, true );
		EditorTypeLibrary.AddAssembly( typeof( EngineLoop ).Assembly, false );
		EditorTypeLibrary.AddAssembly( typeof( Facepunch.ActionGraphs.ActionGraph ).Assembly, false );
		EditorTypeLibrary.AddAssembly( typeof( Mounting.BaseGameMount ).Assembly, false );

		Sandbox.Internal.TypeLibrary.Editor = EditorTypeLibrary;
	}

	public void Exiting()
	{
		EditorEvent.Run( "app.exit" );
		EditorScene.SaveState();
		EditorCookie?.Save();
		ProjectCookie?.Save();

		EditorUtility.RestartIfRequested();
	}

	public void RunEvent( string name ) => EditorEvent.Run( name );
	public void RunEvent( string name, object argument ) => EditorEvent.Run( name, argument );
	public void RunEvent( string name, object arg0, object arg1 ) => EditorEvent.Run( name, arg0, arg1 );
	public void RunEvent<T>( Action<T> action ) => EditorEvent.RunInterface<T>( action );

	/// <summary>
	/// Called from <see cref="EngineLoop.OnClientOutput"/>,
	/// this method exists because we can't access the scene editor session from GameMenuDll to render cameras in the game viewport FROM the editor scene
	/// and we probably don't want to either
	/// </summary>
	public void OnRenderAhead() => SceneRenderingWidget.PreFrameAhead();

	public void OnRender()
	{
		// Panel surfaces first: the game view's frame, drawn last, goes to the render thread
		PanelSurfaceWidget.RenderAll();
		SceneRenderingWidget.RenderAll();
	}

	public bool ConsoleFocus()
	{
		EditorWindow.ConsoleFocus();
		return true;
	}

	public void ExitPlaymode()
	{
		if ( !Game.IsPlaying )
			return;

		EditorScene.Stop();
	}

	public void SetPlaying()
	{
		if ( Game.ActiveScene is null || !Game.ActiveScene.IsValid() )
		{
			return;
		}

		// Just incase we are ingame currently using the "connect" command we just stop the current session and start a new one, 
		// so we dont end up with dupe GameSession
		var sceneEditorSession = SceneEditorSession.All.FirstOrDefault( x => x.IsPlaying );
		sceneEditorSession?.StopPlaying();

		EditorScene.Play( true );
	}

	/// <summary>
	/// Bootstrapping has finished. Close the splash screen and show the editor.
	/// </summary>
	public async Task Initialize()
	{
		// Associate .sbproj with the editor
		FileAssociations.Create();

		Log.Info( "Compiling base projects" );

		//
		// Compile our base projects first
		//
		if ( !await Project.CompileAsync() )
		{
			// If we can't compile base projects, bail - everything will be fucked
			// Doesn't need to be descriptive because it's either we've fucked it, or the user has edited base files and fucked it.
			throw new System.Exception( "Base projects failed to compile. Can't continue. (Check log file)" );
		}

		// Rebuild content path now because some projects are added during bootstrap
		Editor.FileSystem.RebuildContentPath();
		Editor.Application.ReloadStyles();

		Assert.NotNull( GameInstanceDll.PackageLoader );
		Assert.NotNull( GlobalGameNamespace.TypeLibrary );

		Sandbox.GameInstanceDll.PackageLoader.ToolsMode = true;

		AssemblyEnroller = Sandbox.GameInstanceDll.PackageLoader.CreateEnroller( "tools" );

		Sandbox.GameInstanceDll.PackageLoader.HotloadWatch( GetType().Assembly );
		Sandbox.GameInstanceDll.PackageLoader.OnAfterHotload = () =>
		{
			// here we're overriding what the GameMenu set,
			// so we're gonna do that stuff too.
			GlobalContext.Current.OnHotload();

			foreach ( var session in SceneEditorSession.All )
			{
				session.Scene.OnHotload();
			}

			Event.Run( "hotloaded" );

			// editor stuff
			EditorEvent.Run( "hotloaded" );
		};

		AssemblyEnroller.OnAssemblyAdded = ( assembly ) =>
		{
			Log.Trace( $"Tools - Loading Assembly {assembly.Assembly} ({assembly.IsEditorAssembly})" );

			if ( assembly.IsEditorAssembly )
			{
				EditorEvent.RegisterAssembly( assembly.Assembly );
				ConVarSystem.AddAssembly( assembly.Assembly, $"editor.{assembly.Name.Replace( ".editor", "" )}" );
			}

			EditorTypeLibrary.AddAssembly( assembly.Assembly, true );
			GameData.AddAssembly( assembly.Assembly );
			Sandbox.Mounting.Directory.AddAssembly( assembly.Assembly, (assembly.Package as LocalPackage)?.Project?.FileSystem, exposeMountTypes: !assembly.IsEditorAssembly );

			if ( !StartupLoadProject.IsLoading )
			{
				// Can't do this during bootstrapping in case a resource references a
				// type that hasn't been loaded yet.
				if ( AssetType.UpdateCustomTypes() )
				{
					// If the types changed, re-import all the custom types from disk
					AssetType.ImportCustomTypeFiles();
				}
			}
		};

		AssemblyEnroller.OnAssemblyRemoved = ( outgoing ) =>
		{
			if ( outgoing.IsEditorAssembly )
			{
				EditorEvent.UnregisterAssembly( outgoing.Assembly );
				ConVarSystem.RemoveAssembly( outgoing.Assembly );
			}

			EditorTypeLibrary.RemoveAssembly( outgoing.Assembly );
			GameData.RemoveAssembly( outgoing.Assembly );
			Sandbox.Mounting.Directory.RemoveAssembly( outgoing.Assembly );
			ManagedTools.AssembliesDirty = true;
		};

		GameResourceProcessor.Initialize();
		PackageManager.OnPackageInstalledToContext += OnPackageInstalled;

		// Hammer entity definitions: prop_static, etc.
		GameData.AddAssembly( Global.Assembly );
		GameData.AddAssembly( typeof( Model ).Assembly );

		//
		// Add all game addons to be compiled in tools mode, making them accessible for Hammer, Asset Editor, etc.
		//
		ManagedTools.AssembliesDirty = true;
	}

	/// <summary>
	/// Load the startup project for the first time
	/// </summary>
	public async Task LoadProject()
	{
		await StartupLoadProject.Run();
	}

	/// <summary>
	/// Called from the code generator, the job of this function is:
	/// 1. Make sure the package is downloaded and installed
	/// 2. Return the relative path to the primary asset
	/// </summary>
	string ResolvePackageAsset( string packageName )
	{
		Package package = Package.FetchAsync( packageName, false ).Result;
		if ( package == null )
		{
			return null;
		}

		if ( StartupLoadProject.IsLoading )
		{
			StartupLoadProject.QueuePackageDownload( packageName );
		}
		else
		{
			MainThread.Queue( () => AssetSystem.InstallAsync( package ).Wait() );
		}

		return package?.PrimaryAsset;
	}


	private void OnPackageInstalled( PackageManager.ActivePackage package, string context )
	{
		log.Trace( $"OnPackageInstalled: {package.Package.FullIdent} {context}" );

		// A game's packages stay out of the editor, except local addon and mount projects. The game install of the open
		// project enrolls the assemblies it compiled after its local install, and the editor registers a mount's mounts.
		if ( context == "game" && package.Package is not LocalPackage { TypeName: "addon" or "mount" } ) return;

		// only load if a tools context
		if ( context != "tools" && package.Package is not LocalPackage ) return;

		// The menu addon should never leak into other projects, its loading is handled in MenuDll.
		if ( package.Package is LocalPackage { Project.Config.Ident: "menu" } && Project.Current?.Config?.Ident != "menu" ) return;

		log.Trace( $" - Loading: {package.Package.FullIdent}" );

		// make sure it's loaded into our context
		AssemblyEnroller.LoadPackage( package.Package.FullIdent );
	}

	public void OnFunctionKey( ButtonCode key, KeyboardModifiers modifiers )
	{
		var keys = Sandbox.Engine.KeyTranslation.CodeToString( key ).ToUpperInvariant();
		if ( modifiers.HasFlag( KeyboardModifiers.Shift ) ) keys = "SHIFT+" + keys;
		if ( modifiers.HasFlag( KeyboardModifiers.Alt ) ) keys = "ALT+" + keys;
		if ( modifiers.HasFlag( KeyboardModifiers.Ctrl ) ) keys = "CTRL+" + keys;

		EditorShortcuts.Invoke( keys, true );

		// This is really just here for F5, if we stop the game session and defocus the game window, Qt is going to then run it's event
		// The other option is, do we need to run EditorShortcuts from game mode? What is there other than F5?
		EditorShortcuts._timeSinceGlobalShortcut = 0;
	}

	public void Spin()
	{
		BindSystem?.Tick();
		Editor.Application.Spin();
		EngineLoop.RunAsyncTasks();

		NativeEngine.EngineGlobal.ToolsStallMonitor_IndicateActivity();
	}

	public void Tick()
	{
		// close progress windows if compile has finished

		// Only a game scene's tick starts a frame for Task.Frame(), and none ticks while the editor isn't playing,
		// so start it here or anything awaiting the next frame in the editor waits until play mode.
		if ( !Game.IsPlaying )
		{
			Sandbox.Tasks.SyncContext.FrameStage.Update.Trigger();
		}

		// Make sure we agree about Time.Now during editor events while in play mode
		if ( Game.IsPlaying && Game.ActiveScene is { } scene )
		{
			Time.Update( scene.TimeNow, scene.TimeDelta );
		}

		// Shift+Escape toggles the platform menu without releasing game focus.
		if ( Game.IsPlaying && InputRouter.EditorPauseMenuWasPressed )
		{
			InputRouter.EditorPauseMenuWasPressed = false;
			Input.EscapePressed = false;

			using var scope = GlobalContext.MenuScope();
			IModalSystem.Current?.PauseMenu();

			return;
		}

		// Escape was pressed in game and wasn't swallowed. Return focus to the editor
		// to release the captured mouse.
		if ( Game.IsPlaying && Input.EscapePressed )
		{
			Input.EscapePressed = false;
			EditorWindow.Focus();
		}
	}

	/// <summary>
	/// Registers exclusive Sandbox.Tools <see cref="Sandbox.IHandle"/> types
	/// </summary>
	public int RegisterHandle( IntPtr ptr, uint type ) => -1;

	public object InspectedObject
	{
		get => EditorUtility.InspectorObject;
		set => EditorUtility.InspectorObject = value;
	}

	/// <summary>
	/// Return true if the GameFrame is visible
	/// </summary>
	[Obsolete]
	public bool IsGameViewVisible => false;
	public GameSurface GameSurface
	{
		get
		{
			var playWidget = GameMode.PlayWidget;

#if PANEL_WIDGETS
			// The game is part of its window
			var host = (playWidget ?? (Widget)EditorMainWindow.Current)?.GetWindow().Host?.Native as WidgetWindow;
			var handle = host?.Handle ?? IntPtr.Zero;
			if ( playWidget is null ) return new( handle, RenderSettings.Instance.VSync );
			return new( handle, RenderSettings.Instance.VSync, playWidget.PixelSize, playWidget.DpiScale );
#else
			var window = playWidget is not null ? GameMode.PlayWindow : WindowInput.GetEditorMainWindow();

			// No SDL window wraps the play widget here (Linux, macOS): its size and scale are Qt's to give
			if ( playWidget is not null && window == IntPtr.Zero )
				return new( window, RenderSettings.Instance.VSync, playWidget.Size * playWidget.DpiScale, playWidget.DpiScale );

			return new( window, RenderSettings.Instance.VSync );
#endif
		}
	}

	public async Task OnInitializeHost()
	{
		await CloudAsset.AddNewServerPackages();
	}

	void IToolsDll.RunFrame()
	{
		using ( Sandbox.Diagnostics.PerformanceStats.Timings.Editor.Scope() )
		{
			Editor.Application.IsInFrame = true;
			try
			{
				ManagedTools.RunFrame();
				using ( CpuNativeFrame.Start() ) g_pToolFramework2.Tools_RunFrame();
				using ( CpuAssetSystem.Start() ) IAssetSystem.RunFrame();
			}
			finally
			{
				Editor.Application.IsInFrame = false;
			}
		}
	}

	/// <summary>
	/// Public access to the editor system, from Game-side
	/// </summary>
	public EditorSystem ActiveEditor { get; } = new EditorSystemPublic();

}
