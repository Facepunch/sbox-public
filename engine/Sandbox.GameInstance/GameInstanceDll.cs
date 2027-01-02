using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Audio;
using Sandbox.Diagnostics;
using Sandbox.Internal;
using Sandbox.Modals;
using Sandbox.UI;
using Sandbox.Utility;
using Sandbox.VR;
using System;
using System.IO;

namespace Sandbox;

internal partial class GameInstanceDll : Engine.IGameInstanceDll
{
	static readonly ProfileScope ResetEnvironmentScope = new( "GameInstanceDll.ResetEnvironment" );

	public static GameInstanceDll Current { get; private set; }

	public static GameInstance gameInstance;

	public static PackageLoader PackageLoader { get; set; }
	PackageLoader.Enroller AssemblyEnroller { get; set; }

	/// <summary>
	/// A game has started loading since the environment was last reset - even one that was cancelled part way through
	/// can have mounted and loaded things
	/// </summary>
	bool gameLoadStarted;

	private bool _isAssemblyLoadingPaused;

	// Nothing but the engine has been added to the type library since it was last built
	bool typeLibraryEngineOnly;

	// PackageManager.MountGeneration when the last reset finished
	int resetMountGeneration = -1;
	private CancellationTokenSource _loadGameCts;
	private CancellationTokenSource _serverRetryCts;
	private Task<bool> _loadGameTask;

	/// <summary>
	/// Set up the game context, file mounts and package loader.
	/// </summary>
	public void Bootstrap()
	{
		using var timing = ProfileScope.Open( "GameInstanceDll.Bootstrap" );

		Current = this;
		Sandbox.WorkshopItems.Current = WorkshopItems;

		GlobalContext.Current.Reset();
		GlobalContext.Current.LocalAssembly = GetType().Assembly;

		Game.InitHost();

		SetupInputContext();

		JsonUpgrader.UpdateUpgraders( TypeLibrary );

		Sandbox.Generator.Processor.DefaultPackageAssetResolver = ResolvePackageAsset;

		PackageManager.OnPackageInstalledToContext += OnPackageInstalled;

		//
		// Files accessible by game instance
		//
		GlobalContext.Current.FileMount = new AggregateFileSystem();
		{
			FileSystem.Mounted.CreateAndMount( EngineFileSystem.Root, "/core/" );

			if ( !Application.IsStandalone )
			{
				FileSystem.Mounted.CreateAndMount( EngineFileSystem.Root, "/addons/citizen/Assets/" );
				FileSystem.Mounted.CreateAndMount( EngineFileSystem.Root, "/addons/content/Assets/" );
			}

			// The editor's UI assets - stylesheets and the like - are visible while editing
			if ( Application.IsEditor )
				FileSystem.Mounted.CreateAndMount( EngineFileSystem.Root, "/addons/editor/assets/" );
		}

		PackageLoader?.Dispose();
		PackageLoader = new PackageLoader( "GameMenu", typeof( GameInstanceDll ).Assembly );
		GlobalContext.Current.ReplaceScriptAssembly = PackageLoader.ReplaceScriptAssembly;
		PackageLoader.HotloadWatch( Game.GameAssembly ); // Sandbox.Game is per instance
		PackageLoader.OnAfterHotload = OnAfterHotload;

		ConVarSystem.AddAssembly( Game.GameAssembly, "game" );
	}

	public async Task Initialize()
	{
		ResetEnvironment();

		Networking.StartThread();

		if ( !Application.IsStandalone && !Application.IsEditor )
		{
			await Mounting.Directory.MountFromConfig();
		}
	}

	public void Exiting()
	{
		CancelServerLoadRetry();
		Networking.Disconnect();
		Networking.StopThread();

		Event.Run( "app.exit" );
		Game.Cookies?.Save();

		// Release InputContext references so the UISystem
		// chain (and any RenderAttributes it holds) can be collected.
		if ( InputContext is not null )
		{
			InputContext.KeyboardFocusPanel = null;
			InputContext.MouseFocusPanel = null;
			InputContext = null;
		}
	}

	static int Counter;

	void OnAfterHotload()
	{
		GlobalContext.Current.OnHotload();
		Game.ActiveScene?.OnHotload();
		Event.Run( "hotloaded" );
	}

	/// <summary>
	/// Called from the code generator. The game package should already contain this package's content
	/// so we just need to work out where it's meant to point to
	/// </summary>
	private string ResolvePackageAsset( string packageName )
	{
		Package package = Package.FetchAsync( packageName, false ).Result;
		return package?.PrimaryAsset;
	}

	/// <summary>
	/// This should reset our environment to a clean state.
	/// </summary>
	public void ResetEnvironment()
	{
		using var timing = ResetEnvironmentScope.Start();

		var hadPreviousEnvironment = gameLoadStarted || gameInstance is not null || DidMountNetworkedFiles
			|| AssemblyEnroller?.GetLoadedAssemblies().Length > 0;
		gameLoadStarted = false;

		// The menu's resources after the last close, before anything is unmounted or mounted again
		IMenuDll.Current?.FinishReset();

		// The menu loaded its resources moments ago during startup, so there is nothing to reset yet. Nor when no package
		// has been mounted or unmounted since the last reset: closing a game resets and starting the next one does again.
		var menuResourcesCurrent = !Application.IsEditor && (!hadPreviousEnvironment
			|| (!DidMountNetworkedFiles && PackageManager.MountGeneration == resetMountGeneration));
		// Bootstrap and the menu just built their type libraries, so the first game start has none to rebuild.
		var firstStartup = !hadPreviousEnvironment && !Application.IsEditor;

		using var scope = GlobalContext.GameScope();

		Log.Trace( "Game Menu - ResetEnvironment" );


		// Use a new package loader for every game if we're not in editor
		// The editor is only going to load 1 game and ToolsDll has a reference to it
		if ( !PackageLoader.ToolsMode )
		{
			PackageLoader?.Dispose();
			PackageLoader = null;

			PackageLoader = new PackageLoader( "GameMenu", typeof( GameInstanceDll ).Assembly );
			GlobalContext.Current.ReplaceScriptAssembly = PackageLoader.ReplaceScriptAssembly;
			PackageLoader.HotloadWatch( Game.GameAssembly ); // Sandbox.Game is per instance
			PackageLoader.OnAfterHotload = OnAfterHotload;
		}

		if ( !menuResourcesCurrent ) ResourceLoader.Clear();
		WorkshopItems.Clear();

		if ( DidMountNetworkedFiles )
		{
			EngineFileSystem.Mounted.UnMount( NetworkedLargeFiles.Files );
			EngineFileSystem.Mounted.UnMount( NetworkedSmallFiles.Files );
			EngineFileSystem.ProjectSettings.UnMount( NetworkedConfigFiles.Files );
			Game.Language?.FileSystem.UnMount( NetworkedLangFiles.Files );
			DidMountNetworkedFiles = false;
		}

		FontManager.Instance.Clear( false );
		FontManager.Instance.LoadAll( FileSystem.Mounted );

		AssemblyEnroller?.Dispose();
		AssemblyEnroller = null;

		ReleaseNetworkCompilers();
		CodeArchiveTable.Reset();
		ScriptTable.Reset();
		_initialNetworkScriptsPublished = false;
		DidLoadNetworkedResources = false;
		NetworkedSmallFiles.Reset();
		NetworkedConfigFiles.Reset();
		NetworkedLangFiles.Reset();
		NetworkedLargeFiles.Reset();
		ReplicatedConvars.Reset();
		ServerPackages.Clear();

		FileWatchers.ForEach( w => w.Dispose() );
		FileWatchers.Clear();

		NetworkedFileSystem?.Dispose();
		NetworkedFileSystem = null;

		Screen.UpdateFromEngine();

		// Closing a game resets, and so does starting the next one: the second finds the type library as the first left it,
		// with nothing but the engine in it, and building that again is a third of a second and 100 MB of garbage.
		var typeLibraryCurrent = typeLibraryEngineOnly && !Application.IsEditor;

		if ( !firstStartup && !typeLibraryCurrent )
		{
			Game.InitTypeLibrary();

			// The upgraders are the last game's until an assembly loads, and they hold on to its whole type library.
			JsonUpgrader.UpdateUpgraders( TypeLibrary );
		}

		typeLibraryEngineOnly = true;

		UserPermission.Load();

		Input.ReadConfig( null );
		StyleSheet.ResetStyleSheets();
		Networking.Reset();
		Connection.Reset();
		GlobalContext.Current.Reset();
		PartyRoom.Current?.ClearCallbacks();
		NativeResourceCache.ClearCache();
		Speech.Recognition.Reset();
		Json.Initialize();
		VRSystem.Reset();

		if ( !Application.IsEditor )
		{
			Mixer.ResetToDefault();
		}

		Sound.Clear();
		Application.ClearGame();

		ReflectionQueryCache.ClearTypeCache();

		EngineFileSystem.ProjectSettings?.Dispose();
		EngineFileSystem.ProjectSettings = null;

		ProjectSettings.ClearCache();
		ErrorReporter.ResetCounters();

		AssemblyEnroller = PackageLoader.CreateEnroller( $"gamedll{Counter++}" );

		AssemblyEnroller.OnAssemblyAdded += ( a ) =>
		{
			Assert.NotNull( a.Assembly );

			if ( a.IsEditorAssembly )
				return;

			typeLibraryEngineOnly = false;
			Game.TypeLibrary.AddAssembly( a.Assembly, true );
			GlobalContext.Current.AddNodeAssemblyLater( a.Assembly, logErrors: false );
			ConVarSystem.AddAssembly( a.Assembly, "game" );
			Cloud.UpdateTypes( a.Assembly );
			JsonUpgrader.UpdateUpgraders( TypeLibrary );

			if ( !a.IsEditorAssembly && a.CodeArchiveBytes is not null )
			{
				AddArchiveToCodeArchiveTable( a );
			}

			ReplicatedConvars.OnAssembliesLoaded();
		};

		AssemblyEnroller.OnAssemblyRemoved += ( a ) =>
		{
			if ( a.IsEditorAssembly )
				return;

			Assert.NotNull( a.Assembly );

			GlobalContext.Current.RemoveNodeAssembly( a.Assembly );
			Game.TypeLibrary.RemoveAssembly( a.Assembly );
			ConVarSystem.RemoveAssembly( a.Assembly );
			JsonUpgrader.UpdateUpgraders( TypeLibrary );

			// Replacing the client's local assembly can trigger this callback. Keep the archive received from the host.
			if ( !Networking.IsClient )
				CodeArchiveTable.Remove( a.Name );
		};

		AssemblyEnroller.OnAssemblyFastHotload += ( a ) =>
		{
			if ( !a.IsEditorAssembly && a.CodeArchiveBytes is not null )
			{
				AddArchiveToCodeArchiveTable( a );
			}
		};

		if ( !menuResourcesCurrent ) IMenuDll.Current?.Reset();
		resetMountGeneration = PackageManager.MountGeneration;

		if ( hadPreviousEnvironment )
		{
			// Its type library's strings needn't be kept around for the next game
			DisplayInfo.ClearTitleCache();
			StringPool.Clear();

			// Start collecting what the last game left, in the background: a blocking collection of the whole heap freezes
			// every managed thread, the audio mixer included, for a third of a second. It returns at once, so the last
			// game's finalizers run during the next load and the native releases they queue run between its frames.
			_ = ManagedHeap.CollectFullAsync();
		}
	}

	/// <summary>
	/// This method grabs the currently loaded assembly's code archive, strips serverside code and spits it back out into the 
	/// CodeArchiveTable.
	/// </summary>
	/// <param name="a"></param>
	private void AddArchiveToCodeArchiveTable( LoadedAssembly a )
	{
		if ( Networking.IsClient || a?.CodeArchiveBytes is null )
			return;

		//
		// If we're not a dedicated server OR this isn't a game assembly,
		// just use the original archive bytes
		//
		if ( !Application.IsDedicatedServer || !a.IsGame )
		{
			CodeArchiveTable.Set( a.Name, a.CodeArchiveBytes );
			return;
		}

		//
		// Find matching compiler
		//
		var compiler = Project.All
			.Select( x => x.Compiler )
			.FirstOrDefault( x => x is not null && x.AssemblyName.Equals( a.Name ) );

		if ( compiler?.Output?.Archive is null )
		{
			CodeArchiveTable.Set( a.Name, a.CodeArchiveBytes );
			return;
		}

		var config = compiler.GetConfiguration();

		//
		// Strip the SERVER define from the archive's DefineConstants
		//
		var parts = config.GetPreprocessorSymbols();
		parts.RemoveWhere( x => x.Equals( "SERVER", StringComparison.OrdinalIgnoreCase ) );

		var newConfig = config with { DefineConstants = string.Join( ";", parts ) };

		var strippedArchive = new CodeArchive
		{
			CompilerName = compiler.Name,
			Configuration = newConfig
		};

		foreach ( var file in compiler.Output.Archive.Sources )
		{
			var newTree = CSharpSyntaxTree.ParseText( file.Text, path: file.FilePath, encoding: System.Text.Encoding.UTF8, options: newConfig.GetParseOptions() );

			//
			// Make sure we strip any disabled text trivia from the tree
			//
			newTree = Compiler.StripDisabledTextTrivia( newTree );
			strippedArchive.SyntaxTrees.Add( newTree );
		}

		//
		// Need to maintain all the extra stuff in the original archive
		//
		foreach ( var f in compiler.Output.Archive.AdditionalFiles )
		{
			strippedArchive.AdditionalFiles.Add( f );
		}

		foreach ( var kv in compiler.Output.Archive.FileMap )
		{
			strippedArchive.FileMap[kv.Key] = kv.Value;
		}

		foreach ( var r in compiler.Output.Archive.References )
		{
			strippedArchive.References.Add( r );
		}

		var bytes = strippedArchive.Serialize();
		CodeArchiveTable.Set( a.Name, bytes );
	}

	/// <summary>
	/// Don't attempt to load new assemblies during <see cref="Tick"/> inside this scope.
	/// </summary>
	private DisposeAction PauseLoadingAssemblies()
	{
		if ( _isAssemblyLoadingPaused )
		{
			// Don't unpause after this scope if we're already paused

			return default;
		}

		_isAssemblyLoadingPaused = true;

		return new DisposeAction( () =>
		{
			_isAssemblyLoadingPaused = false;
		} );
	}

	public void FinishLoadingAssemblies()
	{
		PackageLoader.Tick();

		// we send table updates right after packageloader has run
		// so that any further messages will be read with the same
		// assemblies
		Networking.System?.SendTableUpdates();
	}

	public void CloseGame()
	{
		Api.Activity.LoadAbandoned( null );
		CancelLoad();

		if ( gameInstance is null ) return;

		using var scope = GlobalContext.GameScope();

		LeaveGame( disconnect: true );

		LoadingScreen.IsVisible = false;
		LoadingScreen.Media = null;

		ResetEnvironment();

		Mounting.MountUtility.TickPreviewRenders();

		ClosedGameMemory.GameClosed();
	}

	/// <summary>
	/// Shut the running game down so nothing of it carries over: its scene, its sounds, its settings and,
	/// unless we're joining a session that's already open, its network session.
	/// </summary>
	private void LeaveGame( bool disconnect )
	{
		// The game's last frame is drawn before anything it draws goes (docs/reference/borealis-render-thread.md)
		Sandbox.Engine.GameWindow.Current?.JoinRenderThread();
		Analytics.GameClosed();
		using var scope = GlobalContext.GameScope();

		// A capture the game left armed - the pause menu took escape, or we got dropped
		InputContext?.ResetTrapping();

		if ( gameInstance is not null )
		{
			ConVarSystem.SaveAll();

			// Scope disconnect so we can shutdown game before disconnect and stop game objects from sending network destroy,
			// orphaned action should take care of it.
			using ( disconnect ? Networking.DisconnectScope() : null )
			{
				gameInstance.Shutdown();
				gameInstance = null;
				IGameInstance.Current = null;
			}

			Sound.StopAll( 0.2f );
		}
		else if ( disconnect )
		{
			Networking.Disconnect();
		}

		Application.ClearGame();
	}

	internal Input.Context _perFrameInput = Input.Context.Create( "ClientPerFrame" );

	public void Tick()
	{
		var scene = Game.ActiveScene;

		using var sceneScope = new ScenePushScope( scene );

		if ( scene is not null )
		{
			// Update the time now that we're in the scene scope
			scene.UpdateTime( RealTime.Delta );

			// If we're a client then advance server time
			scene.SyncServerTime();

			// push this time scope now that the scene has updated time
			Time.Update( scene.TimeNow, scene.TimeDelta );
		}

		if ( gameInstance?.WantsToQuit ?? false )
		{
			CloseGame();
		}
		else
		{
			//
			// Update input
			//
			{
				_perFrameInput.Flip();
				_perFrameInput.Push();
				Input.Process();
			}

			//
			// Recieve incoming network messages, send heartbeat and other outgoing messages
			//
			Networking.PreFrameTick();

			//
			// We may have got new assemblies in the network update,
			// so finish loading them now before running updates
			//
			if ( !_isAssemblyLoadingPaused )
			{
				FinishLoadingAssemblies();
			}

			//
			// Run the actual game scene tick
			//
			using ( Performance.Scope( "GameFrame" ) )
			{
				// The old scene could be invalid here as a network message may end
				// up destroying it (such as changing a scene)
				if ( scene.IsValid() )
				{
					RunGameFrame( scene );
				}
			}

			Networking.PostFrameTick();

			Connection.ClearUpdateContextInput();
		}

		StandaloneLoadingScene.Tick();

		if ( !Application.IsDedicatedServer )
		{
			RichPresenceSystem.Tick();
			Services.Achievements.Tick();
		}

		// Advance per frame scene metrics
		TickSceneStats( scene );

		Analytics.Tick();

		// Run any pending queue'd mainthread tasks here
		// so they're in the same scene scope
		MainThread.RunQueues();
		GlobalContext.Current.TickScripting();
	}

	private void RunGameFrame( Scene activeScene )
	{
		if ( !Game.IsPlaying ) return;
		if ( activeScene is null ) return;
		if ( Networking.IsConnecting ) return;

		activeScene.GameTick( 0 ); // we already advanced time 

		// Run any pending queue'd mainthread tasks here
		// so they're in the same scene scope
		MainThread.RunQueues();
	}

	public void SimulateUI()
	{
		bool mouseIsAllowed = true;
		if ( IMenuDll.Current is not null )
		{
			mouseIsAllowed = !IMenuDll.Current.HasOverlayMouseInput();
		}

		using ( new ScenePushScope( Game.ActiveScene ) )
		{
			Game.Language?.Tick();
			GlobalContext.Current.UISystem.Simulate( mouseIsAllowed );

			Game.ActiveScene?.ProcessDeletes();
		}
	}

	public void ClosePopups( object panelClickedOn )
	{
		using var scope = GlobalContext.GameScope();
		BasePopup.CloseAll( panelClickedOn as Panel );
	}

	public void Disconnect( string message = null )
	{
		if ( !string.IsNullOrEmpty( message ) )
		{
			if ( Networking.System is { } system ) system.FailureReason ??= message;
			Log.Warning( $"Disconnected: {message.Replace( "\n", "" )}" );
		}

		if ( Networking.IsMatchmaking )
		{
			// don't want any disconnection popups, or to close the game or loading ui - matchmaking should handle all that
			return;
		}

		Api.Activity.SetExitReason( string.IsNullOrEmpty( message ) ? "leave" : "disconnect", message );
		Api.Activity.CancelRequest( Api.Activity.PendingRequest );
		Api.Activity.LoadAbandoned( string.IsNullOrEmpty( message ) ? null : message );

		// cancel any in-progress load right now instead of waiting for tick
		CancelServerLoadRetry();
		CancelLoad();
		Game.CloseGame();

		if ( !string.IsNullOrEmpty( message ) )
		{
			using var scope = GlobalContext.MenuScope();
			IModalSystem.Current?.Notice( "Disconnected", message, "wifi_off" );
		}

		LoadingScreen.IsVisible = false;
	}

	private void CancelLoad()
	{
		_loadGameCts?.Cancel();
		_loadGameCts?.Dispose();
		_loadGameCts = null;
	}

	private void CancelServerLoadRetry()
	{
		_serverRetryCts?.Cancel();
		_serverRetryCts?.Dispose();
		_serverRetryCts = null;
	}

	internal static readonly TimeSpan[] DedicatedServerRetryDelays =
	[
		TimeSpan.FromSeconds( 5 ),
		TimeSpan.FromSeconds( 15 ),
		TimeSpan.FromSeconds( 30 ),
		TimeSpan.FromSeconds( 60 ),
		TimeSpan.FromSeconds( 60 ),
	];

	/// <summary>
	/// Loads a game on a dedicated server and retries with backoff (or immediately when Steam
	/// finishes installing a Workshop item) if startup loading fails transiently.
	/// </summary>
	internal async Task<bool> LoadDedicatedServerGameAsync( string gameIdent, string mapIdent )
	{
		ThreadSafe.AssertIsMainThread();

		CancelServerLoadRetry();
		var retryCts = new CancellationTokenSource();
		_serverRetryCts = retryCts;

		try
		{
			return await RunDedicatedServerLoadWithRetryAsync(
				gameIdent,
				token =>
				{
					LaunchArguments.Map = mapIdent;
					return LoadGamePackageCoreAsync( gameIdent, GameLoadingFlags.Host, token, solo: false );
				},
				static ( delay, token ) => Task.Delay( delay, token ),
				static handler =>
				{
					Storage.ItemInstalled += handler;
					return new DisposeAction( () => Storage.ItemInstalled -= handler );
				},
				retryCts.Token );
		}
		finally
		{
			if ( _serverRetryCts == retryCts )
				_serverRetryCts = null;

			retryCts.Dispose();
		}
	}

	internal static async Task<bool> RunDedicatedServerLoadWithRetryAsync(
		string gameIdent,
		Func<CancellationToken, Task<bool>> loadAttempt,
		Func<TimeSpan, CancellationToken, Task> waitDelay,
		Func<Action<ulong>, IDisposable> subscribeItemInstalled,
		CancellationToken token )
	{
		if ( await loadAttempt( token ) )
			return true;

		for ( var i = 0; i < DedicatedServerRetryDelays.Length; i++ )
		{
			if ( token.IsCancellationRequested || Application.WantsExit )
				return false;

			var delay = DedicatedServerRetryDelays[i];
			Log.Warning( $"Dedicated server failed to load '{gameIdent}'; retrying in {delay.TotalSeconds:0}s (attempt {i + 1}/{DedicatedServerRetryDelays.Length}) or sooner when a Workshop item finishes installing." );

			var itemInstalled = new TaskCompletionSource<ulong>( TaskCreationOptions.RunContinuationsAsynchronously );
			using var waitCts = CancellationTokenSource.CreateLinkedTokenSource( token );
			using ( subscribeItemInstalled( id => itemInstalled.TrySetResult( id ) ) )
			{
				var delayTask = waitDelay( delay, waitCts.Token );
				var completed = await Task.WhenAny( delayTask, itemInstalled.Task );

				if ( completed == itemInstalled.Task )
				{
					waitCts.Cancel();
					try { await delayTask; }
					catch ( OperationCanceledException ) { }

					Log.Info( $"Workshop item {itemInstalled.Task.Result} finished installing; retrying dedicated server load for '{gameIdent}'." );
				}
				else
				{
					try
					{
						await delayTask;
					}
					catch ( OperationCanceledException )
					{
						return false;
					}
				}
			}

			if ( token.IsCancellationRequested || Application.WantsExit )
				return false;

			if ( await loadAttempt( token ) )
				return true;
		}

		Log.Error( $"Dedicated server gave up loading '{gameIdent}' after {DedicatedServerRetryDelays.Length} retries." );
		return false;
	}

	public bool IsSoloLaunch => gameInstance?.IsSoloLaunch == true;

	/// <summary>
	/// Loads the game asynchronously. Only one game loads at a time: any load still in
	/// flight is cancelled, and this one waits for it to finish tearing down before it starts.
	/// </summary>
	public Task<bool> LoadGamePackageAsync( string ident, GameLoadingFlags flags, CancellationToken ct, bool solo = false )
	{
		ThreadSafe.AssertIsMainThread();
		CancelServerLoadRetry();
		return LoadGamePackageCoreAsync( ident, flags, ct, solo );
	}

	private async Task<bool> LoadGamePackageCoreAsync( string ident, GameLoadingFlags flags, CancellationToken ct, bool solo )
	{
		ThreadSafe.AssertIsMainThread();
		ClosedGameMemory.GameLoading();

		var previous = _loadGameTask;

		CancelLoad();
		_loadGameCts = CancellationTokenSource.CreateLinkedTokenSource( ct );

		_loadGameTask = LoadGamePackageInternalAsync( previous, ident, flags, solo, _loadGameCts.Token );
		return await _loadGameTask;
	}

	/// <summary>
	/// Waits for any previous load to finish tearing down, then runs the load and handles its failure.
	/// </summary>
	private async Task<bool> LoadGamePackageInternalAsync( Task previous, string ident, GameLoadingFlags flags, bool solo, CancellationToken token )
	{
		// What we download goes from the loading screen as we're cancelled, rather than once we've unwound: a replacement
		// connection keeps it up meanwhile. That's from before we wait, as the join we're for can have listed some already,
		// and be cancelled or replaced by another before it's our turn.
		var downloads = LoadingScreen.BeginDownloads( token, flags.Contains( GameLoadingFlags.Remote ) ? LoadingScreen.Join : null );

		if ( previous is { IsCompleted: false } )
		{
			try
			{
				await previous;
			}
			catch ( System.Exception )
			{
				// The previous load reports its own failures
			}
		}

		// We may have been superseded ourselves while waiting
		if ( token.IsCancellationRequested )
		{
			// A thread that's cancelling us might not have got to them yet
			LoadingScreen.AbandonDownloads( downloads );
			return false;
		}

		// The previous load hid the loading screen on its way out, it's ours now
		LoadingScreen.IsVisible = true;

		var launch = Api.Activity.LoadBegin( ident, flags.Contains( GameLoadingFlags.Remote ), flags.Contains( GameLoadingFlags.Menu ) );

		try
		{
			PreJitEngine();
			Graphics.WarmGameShaders();
			await DoLoadGamePackageAsync( ident, flags, solo, token );
			token.ThrowIfCancellationRequested();

			// Hosts finish when the startup scene has loaded, clients when the server lets them in
			launch.Stage( flags.Contains( GameLoadingFlags.Host ) ? "scene" : "join" );
			return true;
		}
		catch ( System.Exception e )
		{
			var cancelled = e is OperationCanceledException;
			string message = null;

			if ( !cancelled )
			{
				try { message = e.Message; }
				catch { message = e.GetType().FullName; }
			}

			launch.End( cancelled ? "cancel" : "fail", message );

			// A new package load waits for this one, but a replacement connection can already be joining.
			var joiningReplacement = cancelled && flags.Contains( GameLoadingFlags.Host ) && Networking.IsJoining;
			if ( cancelled ) LeaveGame( disconnect: !flags.Contains( GameLoadingFlags.Remote ) && !joiningReplacement );

			// Failing cancels nothing, and a thread that's cancelling us might not have got to them yet
			LoadingScreen.AbandonDownloads( downloads );
			if ( joiningReplacement ) return false;

			ResetEnvironment();
			if ( !cancelled )
			{
				using ( IMenuDll.Current?.PushScope() )
				{
					IModalSystem.Current?.Notice( "Loading Error", $"An error occurred when loading this game.\n\n{message}", "error" );
				}

				Log.Warning( e, message );

				if ( Application.IsEditor )
				{
					// raise in editor, load has failed and we should alert the user
					throw;
				}
			}

			LoadingScreen.IsVisible = false;
			LoadingScreen.Media = null;
		}

		return false;
	}

	private async Task DoLoadGamePackageAsync( string ident, GameLoadingFlags flags, bool solo, CancellationToken ct )
	{
		//
		// We might not need to reload if this is the same package.
		//
		if ( gameInstance is not null && !flags.Contains( GameLoadingFlags.Reload ) )
		{
			Package.TryParseIdentParts( ident, out var iparts );
			Package.TryParseIdentParts( gameInstance?.Ident, out var oparts );

			// No need to recreate - this is the same package (and the same version)
			if ( iparts.package == oparts.package && iparts.org == oparts.org && iparts.version == oparts.version )
				return;
		}

		// Leave the current game first, fully. If this is part of a remote connection the
		// session we're on is the one we're joining, so that stays.
		Api.Activity.LoadStage( "teardown" );
		LeaveGame( disconnect: !flags.Contains( GameLoadingFlags.Remote ) );

		if ( !Application.IsDedicatedServer && !Application.IsStandalone )
		{
			await Task.Yield();
			LoadingScreen.Title ??= "Loading..";

			if ( !Application.IsEditor )
			{
				var package = await Package.FetchAsync( ident, false ).WaitAsync( ct );
				if ( ct.IsCancellationRequested ) return;

				if ( package is { TypeName: "game" } )
				{
					LoadingScreen.Media = package.LoadingScreen.MediaUrl;
					LoadingScreen.Package = package;
				}
			}

			// Get the stats ready. They find the game by its Workshop ID, so this needs the fetched package.
			var s = Sandbox.Services.Stats.GetGlobalStats( ident );
			if ( !s.IsRefreshing )
			{
				_ = s.Refresh();
			}

			// get the local stats too
			var playerStats = Sandbox.Services.Stats.GetLocalPlayerStats( ident );
			if ( !playerStats.IsRefreshing )
			{
				_ = playerStats.Refresh();
			}
		}

		GameInstance newInstance = default;

		try
		{
			if ( Application.IsStandalone )
			{
				newInstance = new StandaloneGameInstance( ident, flags, solo );
			}
			else
			{
				newInstance = new GameInstance( ident, flags, solo );
			}

			using var _ = GlobalContext.GameScope();

			Api.Activity.LoadStage( "reset" );
			ResetEnvironment();
			gameLoadStarted = true;

			NativeErrorReporter.Breadcrumb( true, "game", $"Loading game package {ident}" );
			NativeErrorReporter.SetTag( "game", ident );
			NativeErrorReporter.SetTag( "map", LaunchArguments.Map );

			if ( !Application.IsDedicatedServer && !Application.IsStandalone )
			{
				await Task.Yield();
			}

			await Mounting.Directory.PrepareGameTypesAsync( ct );
			ct.ThrowIfCancellationRequested();

			if ( !await newInstance.LoadAsync( AssemblyEnroller, ct ) )
			{
				if ( ct.IsCancellationRequested )
					return;

				throw new Exception( "GameInstance load failed" );
			}

			Json.PopulateReflectionCache( Game.TypeLibrary );

			if ( ct.IsCancellationRequested )
				return;

			await Task.Yield();
			GC.Collect( GC.MaxGeneration, GCCollectionMode.Optimized, false, false );
			await Task.Yield();
			ct.ThrowIfCancellationRequested();

			if ( Package.TryParseIdentParts( ident, out var parsed ) )
			{
				EngineFileSystem.Data.CreateDirectory( parsed.org );

				GlobalContext.Current.FileOrg = EngineFileSystem.Data.CreateSubSystem( parsed.org );
				GlobalContext.Current.FileOrg.CreateDirectory( parsed.package );

				GlobalContext.Current.FileData = FileSystem.OrganizationData.CreateSubSystem( parsed.package );
			}
			else if ( Application.IsStandalone && ident == Standalone.Manifest.Ident )
			{
				GlobalContext.Current.FileOrg = EngineFileSystem.Data;
				GlobalContext.Current.FileData = EngineFileSystem.Data;
			}
			else
			{
				EngineFileSystem.Data.CreateDirectory( ".local" );

				GlobalContext.Current.FileOrg = EngineFileSystem.Data.CreateSubSystem( ".local" );
				GlobalContext.Current.FileOrg.CreateDirectory( ident );

				GlobalContext.Current.FileData = FileSystem.OrganizationData.CreateSubSystem( ident );
			}

			Game.Cookies = new CookieContainer( "cookies", false, GlobalContext.Current.FileData );

			IGameInstance.Current = newInstance;
			gameInstance = newInstance;
			newInstance = default;

			//
			// Boot up
			//
			if ( flags.Contains( GameLoadingFlags.Host ) )
			{
				Api.Activity.LoadStage( "scene" );

				if ( !Application.IsEditor ) Game.IsPlaying = true;

				if ( !await gameInstance.LoadSceneAsync( ct ) )
				{
					throw new Exception( Game.ActiveScene?.LoadingFailure ?? "Failed to load startup scene" );
				}
			}

			if ( Application.IsEditor )
			{
				Game.CheatsEnabled = true; // auto-enable cheats in the editor
			}

			//
			// If we're the game, start it straight away.
			// In editor we're going to start in editor mode
			//
			if ( !Application.IsEditor )
			{
				Game.IsPlaying = true;

				LoadingScreen.Title = flags.Contains( GameLoadingFlags.Host ) ? "Starting Game" : "Joining Game..";
				await Task.Yield();
			}
		}
		finally
		{
			// Loading failed
			if ( newInstance is not null )
			{
				using var _ = GlobalContext.GameScope();

				newInstance.Close();
				newInstance.Shutdown();
				newInstance = default;
			}
		}
	}

	private void OnPackageInstalled( PackageManager.ActivePackage package, string context )
	{
		if ( context != "game" ) return;
		Log.Trace( $"OnPackageInstalled: {package.Package.FullIdent} {context}" );

		FileSystem.Mounted.Mount( package.FileSystem );
		System.Threading.Interlocked.Increment( ref PackageManager.MountGeneration );
	}

	/// <summary>
	/// Called when the game menu is closed
	/// </summary>
	/// <param name="instance"></param>
	public void Shutdown( IGameInstance instance )
	{
		NativeErrorReporter.Breadcrumb( true, "game", "Closed game instance" );
		NativeErrorReporter.SetTag( "game", null );
		NativeErrorReporter.SetTag( "map", null );

		if ( gameInstance == instance ) gameInstance = null;
		if ( IGameInstance.Current == instance ) IGameInstance.Current = null;
	}

	public void OnRender( SwapChainHandle_t swapChain )
	{
		Game.Render( swapChain );
	}

	/// <summary>
	/// The play button was pressed in the editor
	/// </summary>
	public bool EditorPlay()
	{
		if ( gameInstance is null )
		{
			Log.Warning( "Tried to editor play but we don't have a game instance" );
			return false;
		}

		Game.IsPlaying = true;

		if ( !gameInstance.LoadScene() )
		{
			Log.Warning( "There was a problem opening the StartupScene" );
			Game.ActiveScene?.Destroy();
			Game.ActiveScene = null;
			Game.IsPlaying = false;
			return false;
		}

		return true;
	}

	public TypeLibrary TypeLibrary => Sandbox.Internal.GlobalGameNamespace.TypeLibrary;

	/// <summary>
	/// Pushes the game scope. This will push the active scene and the right time.
	/// </summary>
	public ScenePushScope PushScope()
	{
		return new ScenePushScope( Game.ActiveScene );
	}

	/// <summary>
	/// Called per frame to add scene's stats to our analytics
	/// </summary>
	void TickSceneStats( Scene scene )
	{
		var sceneValid = scene.IsValid();

		// Counted with direct queries, this runs every frame
		int cameraCount = 0, particleCount = 0;
		if ( sceneValid )
		{
			foreach ( var _ in scene.Query<CameraComponent>() ) cameraCount++;
			foreach ( var effect in scene.Query<ParticleEffect>() ) particleCount += effect.Particles.Count;
		}

		Api.Performance.CollectStats( [
			("GameObjectCount", sceneValid ? scene.Directory.GameObjectCount : 0),
			("ComponentCount", sceneValid ? scene.Directory.ComponentCount : 0),
			("RootGameObjects", sceneValid ? scene.Children.Count : 0),
			("CameraCount", cameraCount),
			("ColliderCount", sceneValid ? scene.PhysicsWorld.BodyCount : 0),
			("Particles", particleCount),
			("GameObjectsDestroyed", SceneMetrics.GameObjectsDestroyed),
			("ParticlesCreated", SceneMetrics.ParticlesCreated),
			("ParticlesDestroyed", SceneMetrics.ParticlesDestroyed),
			("GameObjectsCreated", SceneMetrics.GameObjectsCreated),
			("ComponentsCreated", SceneMetrics.ComponentsCreated),
			("ComponentsDestroyed", SceneMetrics.ComponentsDestroyed),
			("RayTrace", SceneMetrics.RayTrace),
			("RayTraceAll", SceneMetrics.RayTraceAll),
		] );

		SceneMetrics.Flip();
	}

	void IGameInstanceDll.ResetSceneListenerMetrics()
	{
		Game.ActiveScene.ResetListenerMetrics();
	}

	object IGameInstanceDll.GetSceneListenerMetrics()
	{
		return Game.ActiveScene.GetListenerMetrics();
	}

	public static void Create( bool deferPreJit = false )
	{
		var game = new GameInstanceDll();
		IGameInstanceDll.Current = game;
		if ( !deferPreJit ) game.PreJitEngine();
	}

	bool preJitStarted;

	// The player opens on a menu. Prepare the rest of the engine in parallel with
	// the first game load, without compiling every gameplay method at menu startup.
	void PreJitEngine()
	{
		if ( preJitStarted ) return;
		preJitStarted = true;

		_ = Sandbox.ReflectionUtility.PreJITAsync( typeof( GameInstanceDll ).Assembly );
		_ = Sandbox.ReflectionUtility.PreJITAsync( typeof( Vector3 ).Assembly );
		_ = Sandbox.ReflectionUtility.PreJITAsync( typeof( Bootstrap ).Assembly );
	}

	/// <summary>
	/// Try to get the replicated var value from the host
	/// </summary>
	public bool TryGetReplicatedVarValue( string name, out string value )
	{
		value = default;

		if ( !Networking.IsActive ) return false;
		if ( Networking.IsHost ) return false;

		return ReplicatedConvars.TryGetValue( name, out value );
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
