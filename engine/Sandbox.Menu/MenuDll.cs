using NativeEngine;
using Sandbox.Engine;
using Sandbox.Diagnostics;
using Sandbox.Services;
using Sandbox.Tasks;
using Sandbox.UI;
using Sandbox.Utility;
using Sandbox.SteamApi;
using System;
using Profiler = Sandbox.Diagnostics.Profiler;
using IMenuSystem = Sandbox.Internal.IMenuSystem;
using IModalSystem = Sandbox.Modals.IModalSystem;

namespace Sandbox;

internal sealed partial class MenuDll : IMenuDll
{
	/// <summary>
	/// Called by AppSystem to create the MenuDll instance.
	/// </summary>
	public static void Create()
	{
		IMenuDll.Current = new MenuDll();
	}

	private PackageLoader Loader { get; set; }
	private PackageLoader.Enroller Enroller { get; set; }
	private Task AccountUpdateTask { get; set; }

	/// <summary>
	/// Runs menu async tasks, so they execute in the same context as the menu.
	/// </summary>
	public static ExpirableSynchronizationContext AsyncContext { get; } = new ExpirableSynchronizationContext( false );

	/// <summary>
	/// Set up the menu context, file mounts and package enroller.
	/// </summary>
	public void Bootstrap()
	{
		using var timing = ProfileScope.Open( "MenuDll.Bootstrap" );

		using var scope = EnterScope();

		GlobalContext.Current.Reset();
		GlobalContext.Current.LocalAssembly = GetType().Assembly;

		Game.InitHost();

		SetupInputContext();

		//
		// Init Steam
		//
		if ( !Application.IsEditor )
		{
			SteamClient.Init();
		}

		//
		// Files accessible by menu addon
		//
		GlobalContext.Current.FileMount = new AggregateFileSystem();
		{
			// Built-in addons aren't mounted in standalone games.
			if ( !Application.IsStandalone )
			{
				FileSystem.Mounted.CreateAndMount( EngineFileSystem.Root, "/addons/menu/Code/" );
				FileSystem.Mounted.CreateAndMount( EngineFileSystem.Root, "/addons/menu/Assets/" );
				FileSystem.Mounted.CreateAndMount( EngineFileSystem.Root, "/addons/citizen/Assets/" );
				FileSystem.Mounted.CreateAndMount( EngineFileSystem.Root, "/addons/content/Assets/" );
			}

			FileSystem.Mounted.CreateAndMount( EngineFileSystem.Root, "/core/" );
			FileSystem.Mounted.CreateAndMount( EngineFileSystem.Root, "/thirdpartylegalnotices/" );

			// The editor's UI assets - stylesheets and the like - are visible while editing
			if ( Application.IsEditor )
				FileSystem.Mounted.CreateAndMount( EngineFileSystem.Root, "/addons/editor/assets/" );
		}

		//
		// Localization from menu 
		//
		Game.Language = new LanguageContainer();
		Game.Language.FileSystem.CreateAndMount( EngineFileSystem.Root, "/addons/menu/localization/" );


		//
		// Give the GAM an early init, because we might want to load an assembly before
		// it's actually initialized properly
		//
		Loader = new PackageLoader( "Menu", GetType().Assembly ) { MenuMode = true };
		Loader.HotloadWatch( Game.GameAssembly ); // Sandbox.Game is per instance
		Loader.OnAfterHotload = () =>
		{
			GlobalContext.Current.OnHotload();
			Game.ActiveScene?.OnHotload();
			Event.Run( "hotloaded" );
		};

		Enroller = Loader.CreateEnroller( "menu" );

		Enroller.OnAssemblyAdded += ( a ) =>
		{
			GlobalContext.Menu.TypeLibrary.AddAssembly( a.Assembly, true );
			GlobalContext.Current.AddNodeAssemblyLater( a.Assembly, logErrors: false );
			ConVarSystem.AddAssembly( a.Assembly, "menu", "menu" );
			Event.RegisterAssembly( a.Assembly );
			Cloud.UpdateTypes( a.Assembly );

			// While this technically doesn't belong here, it means that there will be upgraders available
			// in the menu, before the game has even started. It should get over-ridden by the game's typelibrary.
			JsonUpgrader.UpdateUpgraders( GlobalContext.Menu.TypeLibrary );
		};

		Enroller.OnAssemblyRemoved += ( a ) =>
		{
			ConVarSystem.RemoveAssembly( a.Assembly );
			Event.UnregisterAssembly( a.Assembly );
			GlobalContext.Current.RemoveNodeAssembly( a.Assembly );
			GlobalContext.Menu.TypeLibrary.RemoveAssembly( a.Assembly );
		};

		ConVarSystem.AddAssembly( Game.GameAssembly, "menu", "menu" );

		Json.Initialize();
	}

	public async Task Initialize()
	{
		using var scope = EnterScope();

		//
		// LoopEvent.Init
		//
		{
			StyleSheet.ResetStyleSheets();
			GlobalContext.Current.Reset();
		}

		Game.Cookies = new CookieContainer( "menu" );
		steamCallbacksReady = true;

		// start log in now we start firing Steam callbacks
		if ( !Application.IsEditor )
			AccountUpdateTask = AccountInformation.Update();

		// start listening to backend messages
		Sandbox.Services.Messaging.OnMessage += OnMessageFromBackend;

		// We shouldn't actually have anything to compile on retail
		await Project.CompileAsync();

		Enroller.LoadPackage( "local.menu" );

		if ( IMenuSystem.Current != null )
		{
			Log.Info( "Aready inited?" );
			return;
		}

		FontManager.Instance.LoadAll( FileSystem.Mounted );

		if ( !Application.IsEditor )
		{
			await LoadResourcesAsync();
		}

		// The account request has been in flight since the start of Initialize, so loading resources hides most of its latency.
		if ( AccountUpdateTask is not null )
		{
			using var wait = new DisposeAction( Profiler.StartAnalyticWait( "await AccountUpdateTask" ) );
			await AccountUpdateTask;
		}

		if ( !string.IsNullOrWhiteSpace( AccountInformation.AvatarJson ) )
			Avatar.AvatarJson = AccountInformation.AvatarJson;

		using ( ProfileScope.Open( "TypeLibrary.Create<IMenuSystem>" ) )
		{
			IMenuSystem.Current = GlobalContext.Menu.TypeLibrary.Create<IMenuSystem>( "MenuSystem", true );
		}

		if ( IMenuSystem.Current == null )
		{
			NativeEngine.EngineGlobal.Plat_MessageBox( "Menu Load Error", "Couldn't create MenuSystem!" );
			throw new System.Exception( "Menu couldn't load. Can't continue." );
		}

		// Allow tasks in menu assembly to persist when game sessions end
		ExpirableSynchronizationContext.AllowPersistentTaskMethods( IMenuSystem.Current.GetType().Assembly );

		IMenuSystem.Current.Init();

		SetupFileWatch();
	}

	public void Exiting()
	{
		// Not with a rescan still walking the file system
		try { resetScan?.Wait(); }
		catch ( Exception ) { }
		resetScan = null;
		steamCallbacksReady = false;

		using ( EnterScope() )
		{
			// Shutdown menu system
			IMenuSystem.Current?.Shutdown();
			Discovery.Shutdown();
			IMenuSystem.Current = null;

			// Unregister messaging
			Sandbox.Services.Messaging.OnMessage -= OnMessageFromBackend;

			// Save and dispose cookies
			Game.Cookies?.Save();
			Game.Cookies = null;

			// Dispose package loader and enroller
			Enroller?.Dispose();
			Enroller = null;

			Loader?.Dispose();
			Loader = null;

			// Expire async context to prevent lingering tasks
			AsyncContext.Expire( null );

			// Release panel references held by input context — these keep
			// the entire menu panel tree (and its TextBlock textures) alive.
			if ( InputContext is not null )
			{
				InputContext.KeyboardFocusPanel = null;
				InputContext.MouseFocusPanel = null;
				InputContext = null;
			}

			// Clear global context
			GlobalContext.Current.Reset();

			IMenuDll.Current = null;
		}
	}

	// The resource database rescan a game's close started on a worker (Reset), until the menu's resources have loaded after it
	Task resetScan;

	/// <summary>
	/// The menu's resources again after a close's rescan (<see cref="Reset"/>), waiting for the scan if it's still running:
	/// from the menu's tick once it's done, or before anything else is mounted or loaded (a game starting).
	/// </summary>
	public void FinishReset()
	{
		if ( resetScan is not { } scan ) return;
		resetScan = null;

		try { scan.Wait(); }
		catch ( Exception e )
		{
			Log.Warning( e, "Resource scan failed, scanning again" );
			g_pResourceSystem.InvalidateDatabase();
		}

		using var _ = EnterScope();
		ResourceLoader.LoadAllGameResource( FileSystem.Mounted );
	}

	// Nothing in the menu draws decals, so they can finish loading after it is on screen.
	static bool IsDeferredResource( string extension ) => extension.Equals( ".decal_c", StringComparison.OrdinalIgnoreCase );

	Func<Task> startDeferredResources;

	async Task LoadResourcesAsync()
	{
		using var timing = new DisposeAction( Profiler.StartAnalyticWait( "MenuDll.LoadResourcesAsync" ) );

		// Listing the files doesn't depend on the resource database, so overlap it with the rescan.
		var fileSystem = FileSystem.Mounted;
		var files = Task.Run( () =>
		{
			using var worker = ProfileScope.Open( "BaseFileSystem.FindFile" );
			return fileSystem.FindFile( "/", "*", true ).ToList();
		} );

		// The scan normally started when the native file system came up, so it is usually already finished.
		var scan = Sandbox.Engine.Bootstrap.TakeResourceScan();
		if ( scan is null ) g_pResourceSystem.InvalidateDatabase();
		else
		{
			try { await scan; }
			catch ( Exception e )
			{
				Log.Warning( e, "Resource scan failed, scanning again" );
				g_pResourceSystem.InvalidateDatabase();
			}
		}

		await ResourceLoader.LoadAllGameResourceAsync( fileSystem, new() { PreEnumeratedFiles = files, IncludeExtension = e => !IsDeferredResource( e ) } );

		startDeferredResources = () => ResourceLoader.LoadAllGameResourceAsync( fileSystem, new() { PreEnumeratedFiles = files, IncludeExtension = IsDeferredResource } );
	}

	/// <summary>
	/// A message has come in from the web pubsub protbuf stuff
	/// </summary>
	private void OnMessageFromBackend( Messaging.Message message )
	{
		using var scope = EnterScope();
		BackendMessageDispatcher.Dispatch( message.Data, Event.EventSystem );
	}

	public IDisposable PushScope() => EnterScope();

	MenuScope EnterScope() => new( GlobalContext.Menu );

	/// <summary>
	/// The menu context, with no active scene - the menu has none of its own. Entered without allocating; use with
	/// <c>using var</c>. <see cref="PushScope"/> boxes one.
	/// </summary>
	struct MenuScope : IDisposable
	{
		GlobalContext.GlobalContextScope _context;
		ScenePushScope _scene;

		public MenuScope( GlobalContext context )
		{
			_context = new GlobalContext.GlobalContextScope( context );
			_scene = new ScenePushScope( null );
		}

		public void Dispose()
		{
			// Context first, then the scene, as the DisposeAction this replaced did
			_context.Dispose();
			_scene.Dispose();
		}
	}

	public void Tick()
	{
		using var _ = EnterScope();

		if ( resetScan is { IsCompleted: true } ) FinishReset();

		if ( startDeferredResources is { } startDeferred && Application.FrameCount > 120 )
		{
			startDeferredResources = null;
			var loading = startDeferred();
		}

		try
		{
			IMenuSystem.Current?.Tick();
		}
		catch ( System.Exception e )
		{
			Log.Error( e, "Error in MenuSystem tick" );
		}

		try
		{
			Loader.Tick();
		}
		catch ( System.Exception e )
		{
			Log.Error( e, "Error in PackageLoader tick" );
		}

		MenuUtility.CheckGameLaunchAuthority();
		MenuUtility.Tick?.Invoke();

		// Run any pending queue'd mainthread tasks here
		// so they're in the same scene scope
		MainThread.RunQueues();
		AsyncContext.ProcessQueue();
	}

	void IMenuDll.LateTick()
	{
		using var _ = EnterScope();

		if ( Input.EscapePressed && !Application.IsEditor )
		{
			Input.EscapePressed = false;
			IModalSystem.Current?.PauseMenu();
		}
	}

	public void Reset()
	{
		if ( Application.IsEditor )
			return;

		FinishReset();

		// Rescanning walks every mounted file, half a second after Construct: on a worker, as startup's scan is
		// (Bootstrap.BeginResourceScan), so closing a game doesn't hold the menu's first frame for it
		resetScan = Task.Run( () => g_pResourceSystem.InvalidateDatabase() );
	}


	public void SimulateUI()
	{
		using var _ = EnterScope();

		Game.Language.Tick();
		GlobalContext.Current.UISystem.Simulate( true );
	}

	public void ClosePopups( object panelClickedOn )
	{
		using var scope = GlobalContext.MenuScope();
		BasePopup.CloseAll( panelClickedOn as Panel );
	}

	[MenuConCmd( "menu_reload", ConVarFlags.Protected )]
	public static void Recreate()
	{
		(IMenuDll.Current as MenuDll)?.Restart();
	}

	/// <summary>
	/// Shut the menu system down and start it again
	/// </summary>
	void Restart()
	{
		using var _ = EnterScope();

		IMenuSystem.Current?.Shutdown();
		IMenuSystem.Current?.Init();
	}

	[MenuConCmd( "lobbies", ConVarFlags.Protected )]
	public static async void ListLobbies()
	{
		Log.Info( "Querying.." );
		var list = await SteamMatchmaking.LobbyList.WithMaxResults( 1000 ).RequestAsync( default );

		foreach ( var item in list )
		{
			Log.Info( $"{item}: {string.Join( ";", item.Data.Select( x => $"{x.Key}={x.Value}" ) )}" );
		}

		Log.Info( "End." );
	}

	bool IMenuDll.HasOverlayMouseInput()
	{
		using var _ = EnterScope();

		if ( GlobalContext.Current.UISystem.Input.Hovered is null )
			return false;

		for ( int i = GlobalContext.Current.UISystem.RootPanels.Count() - 1; i >= 0; i-- )
		{
			if ( GlobalContext.Current.UISystem.RootPanels[i].RenderedManually || GlobalContext.Current.UISystem.RootPanels[i].IsWorldPanel )
				continue;

			if ( GlobalContext.Current.UISystem.RootPanels[i] == GlobalContext.Current.UISystem.Input.Hovered.FindRootPanel() )
				return true;
		}

		return false;
	}

	// A Borealis.Vulkan game window draws the overlay itself, last in its frame
	public void OnRender( SwapChainHandle_t swapChain ) { }

	void SetupFileWatch()
	{
		using var _ = EnterScope();

		var watcher = FileSystem.Mounted.Watch();
		watcher.OnChanges += x =>
		{
			foreach ( var file in x.Changes )
			{
				Texture.Hotload( FileSystem.Mounted, file );
			}
		};
	}

	public void RunEvent( string name )
	{
		Event.Run( name );
	}

	public void RunEvent( string name, object argument )
	{
		Event.Run( name, argument );
	}

	public void RunEvent( string name, object arg0, object arg1 )
	{
		Event.Run( name, arg0, arg1 );
	}

	public void RunEvent<T>( Action<T> action )
	{
		Event.EventSystem.RunInterface<T>( action );
	}

	public InputContext InputContext { get; private set; }

	internal void SetupInputContext()
	{
		var uiSystem = new UISystem();

		var input = new InputContext();
		input.Name = GetType().Name;
		input.TargetUISystem = uiSystem;
		input.OnGameMouseWheel += Sandbox.Input.AddMouseWheel;
		input.OnMouseMotion += Sandbox.Input.AddMouseMovement;
		input.OnGameButton += Input.OnButton;

		InputContext = input;

		GlobalContext.Current.UISystem = uiSystem;
		GlobalContext.Current.InputContext = input;
	}
}
