using System;
using System.Linq;
using System.Reflection;
using Sandbox.Internal;

namespace SceneTests.Components;

/// <summary>
/// MapInstance subscribes to the static SceneMap.OnMapUpdated so Hammer compiles can hot reload it.
/// That subscription has to stay balanced, or the static delegate keeps the component and its whole
/// scene alive after the scene is destroyed (editor play scenes leaked a full map every Play/Stop).
/// </summary>
[TestClass]
public class MapInstanceTests
{
	Action<string> _previousMapUpdated;

	[TestInitialize]
	public void Setup()
	{
		_previousMapUpdated = SceneMap.OnMapUpdated;
	}

	[TestCleanup]
	public void Cleanup()
	{
		SceneMap.OnMapUpdated = _previousMapUpdated;
	}

	static int SubscriptionCount( MapInstance instance )
	{
		return SceneMap.OnMapUpdated?.GetInvocationList().Count( x => ReferenceEquals( x.Target, instance ) ) ?? 0;
	}

	static bool Load( MapInstance instance, string mapName )
	{
		var method = typeof( MapInstance ).GetMethod( "LoadMapAsync", BindingFlags.NonPublic | BindingFlags.Instance, [typeof( string ), typeof( LoadingContext )] );
		var task = (Task<bool>)method.Invoke( instance, [mapName, null] );

		return Sandbox.Tasks.SyncContext.RunBlocking( task.WaitAsync( TimeSpan.FromSeconds( 5 ) ) );
	}

	[TestMethod]
	public void MapChangesOnlyRefreshRealtimeReflections()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		try
		{
			var map = scene.CreateObject().Components.Create<MapInstance>();
			var baked = scene.CreateObject().Components.Create<EnvmapProbe>();
			var custom = scene.CreateObject().Components.Create<EnvmapProbe>();
			custom.Mode = EnvmapProbe.EnvmapProbeMode.CustomTexture;
			var realtime = scene.CreateObject().Components.Create<EnvmapProbe>();
			realtime.Mode = EnvmapProbe.EnvmapProbeMode.Realtime;

			Assert.IsTrue( Load( map, "maps/error.vpk" ) );
			Assert.IsFalse( baked.Dirty );
			Assert.IsFalse( custom.Dirty );
			Assert.IsTrue( realtime.Dirty );

			realtime.Dirty = false;
			map.UnloadMap();
			Assert.IsFalse( baked.Dirty );
			Assert.IsFalse( custom.Dirty );
			Assert.IsTrue( realtime.Dirty );

			realtime.Mode = EnvmapProbe.EnvmapProbeMode.CustomTexture;
			Assert.IsFalse( realtime.Dirty );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// A map component accepts either Hammer extension, honors a launch override, and falls back to
	/// its configured map when the override cannot load. Only a loaded world belongs in a snapshot.
	/// </summary>
	[TestMethod]
	[DataRow( "maps/error.vpk", null, true, "maps/error.vpk" )]
	[DataRow( "maps/error.vmap", null, true, "maps/error.vmap" )]
	[DataRow( "maps/missing.scene", "maps/error.vmap", true, "maps/error.vmap" )]
	[DataRow( "maps/error.vpk", "maps/missing.scene", false, "maps/error.vpk" )]
	[DataRow( "maps/error.vpk", "maps/missing.vpk", true, "maps/error.vpk" )]
	[DataRow( "maps/missing.vpk", null, true, null )]
	public void LoadsConfiguredOrLaunchHammerMap( string configured, string launch, bool useLaunch, string expected )
	{
		var previousMap = LaunchArguments.Map;
		var scene = new Scene();
		using var sceneScope = scene.Push();

		try
		{
			LaunchArguments.Map = launch;
			var instance = scene.CreateObject().Components.Create<MapInstance>();
			instance.MapName = configured;
			instance.UseMapFromLaunch = useLaunch;
			int loads = 0;
			instance.OnMapLoaded += () => loads++;

			using ( CallbackBatch.Batch() )
			{
				instance.OnLoadInternal();
			}

			Sandbox.Tasks.SyncContext.RunBlocking( scene.WaitForLoading().WaitAsync( TimeSpan.FromSeconds( 10 ) ) );
			Assert.AreEqual( expected ?? configured, instance.MapName );
			Assert.AreEqual( expected is not null, instance.IsLoaded );
			Assert.AreEqual( expected is null ? 0 : 1, loads );
			Assert.AreEqual( expected is null ? null : "maps/error.vpk", instance.LoadedVpkPath );
		}
		finally
		{
			scene.Destroy();
			LaunchArguments.Map = previousMap;
		}
	}

	/// <summary>
	/// A scene loaded without the loading flow (like a standalone game's loading scene) ticks while its map's OnLoad
	/// is still loading the launch map. That tick mustn't swap the launch map for the configured one.
	/// </summary>
	[TestMethod]
	public void TickDuringLoadKeepsLaunchMap()
	{
		const string configured = "maps/dev/preview_flat.vmap";
		const string launch = "maps/error.vpk";

		var previousMap = LaunchArguments.Map;
		var scene = new Scene();
		using var sceneScope = scene.Push();

		try
		{
			LaunchArguments.Map = launch;

			var instance = LoadSceneWithLaunchMap( scene, configured, "___tick_during_load_launch_map.scene" );
			int loads = 0;
			instance.OnMapLoaded += () => loads++;

			// The launch map is still loading, and nothing gates the scene's tick
			Assert.IsFalse( instance.IsLoaded );
			Assert.IsFalse( scene.IsLoading );

			scene.GameTick( 0.1f );

			Sandbox.Tasks.SyncContext.RunBlocking( scene.WaitForLoading().WaitAsync( TimeSpan.FromSeconds( 10 ) ) );
			scene.GameTick( 0.1f );

			Assert.AreEqual( launch, instance.MapName );
			Assert.IsTrue( instance.IsLoaded );
			Assert.AreEqual( "maps/error.vpk", instance.LoadedVpkPath );
			Assert.AreEqual( 1, loads );

			// Once loaded, changing MapName still reloads
			instance.MapName = configured;
			scene.GameTick( 0.1f );
			WaitUntilLoaded( scene, instance );
			scene.GameTick( 0.1f );

			Assert.AreEqual( configured, instance.MapName );
			Assert.IsTrue( instance.IsLoaded );
			Assert.AreEqual( "maps/dev/preview_flat.vpk", instance.LoadedVpkPath );
			Assert.AreEqual( 2, loads );
		}
		finally
		{
			scene.Destroy();
			LaunchArguments.Map = previousMap;
		}
	}

	/// <summary>
	/// A MapName set while the launch map is still loading is a new request: it replaces the launch map,
	/// and the launch map finishing (or being cancelled) doesn't overwrite it.
	/// </summary>
	[TestMethod]
	public void MapNameChangedDuringLaunchLoadWins()
	{
		const string configured = "maps/missing.vpk";
		const string launch = "maps/error.vpk";
		const string replacement = "maps/dev/preview_flat.vmap";

		var previousMap = LaunchArguments.Map;
		var scene = new Scene();
		using var sceneScope = scene.Push();

		try
		{
			LaunchArguments.Map = launch;

			var instance = LoadSceneWithLaunchMap( scene, configured, "___launch_map_replaced_during_load.scene" );
			int loads = 0;
			instance.OnMapLoaded += () => loads++;

			Assert.IsFalse( instance.IsLoaded );
			Assert.IsFalse( scene.IsLoading );

			instance.MapName = replacement;
			scene.GameTick( 0.1f );
			WaitUntilLoaded( scene, instance );
			scene.GameTick( 0.1f );

			Assert.AreEqual( replacement, instance.MapName );
			Assert.IsTrue( instance.IsLoaded );
			Assert.AreEqual( "maps/dev/preview_flat.vpk", instance.LoadedVpkPath );
			Assert.AreEqual( 1, loads );
		}
		finally
		{
			scene.Destroy();
			LaunchArguments.Map = previousMap;
		}
	}

	/// <summary>
	/// MapName changed from the configured map to another and back again on successive ticks, before the launch
	/// map's load settles, is a request for the configured map: only it ends up loaded.
	/// </summary>
	[TestMethod]
	public void MapNameChangedAwayAndBackDuringLaunchLoadLoadsConfigured()
	{
		const string configured = "maps/dev/preview_flat.vmap";
		const string launch = "maps/error.vpk";
		const string other = "maps/missing.vpk";

		var previousMap = LaunchArguments.Map;
		var scene = new Scene();
		using var sceneScope = scene.Push();

		try
		{
			LaunchArguments.Map = launch;

			var instance = LoadSceneWithLaunchMap( scene, configured, "___launch_map_renamed_and_back.scene" );
			int loads = 0;
			instance.OnMapLoaded += () => loads++;

			Assert.IsFalse( instance.IsLoaded );
			Assert.IsFalse( scene.IsLoading );

			// Both changes before any continuation of the launch load runs
			instance.MapName = other;
			scene.GameTick( 0.1f );
			instance.MapName = configured;
			scene.GameTick( 0.1f );

			// Settle without ticking: whatever the ticks started is all that loads
			WaitUntilLoaded( scene, instance );

			Assert.AreEqual( configured, instance.MapName );
			Assert.IsTrue( instance.IsLoaded );
			Assert.AreEqual( "maps/dev/preview_flat.vpk", instance.LoadedVpkPath );
			Assert.AreEqual( 1, loads );

			// Nothing left to load
			scene.GameTick( 0.1f );
			Sandbox.Tasks.SyncContext.RunBlocking( scene.WaitForLoading().WaitAsync( TimeSpan.FromSeconds( 10 ) ) );

			Assert.AreEqual( configured, instance.MapName );
			Assert.AreEqual( "maps/dev/preview_flat.vpk", instance.LoadedVpkPath );
			Assert.AreEqual( 1, loads );
		}
		finally
		{
			scene.Destroy();
			LaunchArguments.Map = previousMap;
		}
	}

	/// <summary>
	/// A MapName set while the launch map is loading, with no tick before the launch map fails, is the map
	/// the scene's load falls back to - nothing else is going to load it.
	/// </summary>
	[TestMethod]
	public void FailedLaunchLoadFallsBackToMapNameSetDuringIt()
	{
		const string configured = "maps/error.vpk";
		const string launch = "maps/missing.vpk";
		const string replacement = "maps/dev/preview_flat.vmap";

		var previousMap = LaunchArguments.Map;
		var scene = new Scene();
		using var sceneScope = scene.Push();

		try
		{
			LaunchArguments.Map = launch;

			var instance = LoadSceneWithLaunchMap( scene, configured, "___launch_map_failed_after_rename.scene" );
			int loads = 0;
			instance.OnMapLoaded += () => loads++;

			Assert.IsFalse( instance.IsLoaded );

			// No tick: only the scene's load can load it
			instance.MapName = replacement;
			WaitUntilLoaded( scene, instance );

			Assert.AreEqual( replacement, instance.MapName );
			Assert.IsTrue( instance.IsLoaded );
			Assert.AreEqual( "maps/dev/preview_flat.vpk", instance.LoadedVpkPath );
			Assert.AreEqual( 1, loads );
		}
		finally
		{
			scene.Destroy();
			LaunchArguments.Map = previousMap;
		}
	}

	/// <summary>
	/// A map instance still loads through OnLoad in an editor scene. Only OnLoad reads the launch map, and there's
	/// no configured map for OnUpdate to load, so nothing else could have loaded it.
	/// </summary>
	[TestMethod]
	public void EditorSceneMapInstanceStillLoadsThroughOnLoad()
	{
		const string launch = "maps/error.vpk";

		var previousMap = LaunchArguments.Map;
		var scene = Scene.CreateEditorScene();
		using var sceneScope = scene.Push();

		try
		{
			LaunchArguments.Map = launch;

			var instance = LoadSceneWithLaunchMap( scene, "", "___editor_map_instance_on_load.scene" );

			// The editor has no loading phase to wait for
			for ( int i = 0; i < 500 && !instance.IsLoaded; i++ )
			{
				Sandbox.Tasks.SyncContext.RunBlocking( Task.Delay( 10 ) );
			}

			Assert.IsTrue( instance.IsLoaded, "The editor map instance never loaded its map" );
			Assert.AreEqual( launch, instance.LoadedVpkPath );
		}
		finally
		{
			scene.Destroy();
			LaunchArguments.Map = previousMap;
		}
	}

	/// <summary>
	/// A realtime envmap probe, like the ones maps create, still loads in an editor scene: it stays loading until it's
	/// rendered. Without graphics there's nothing to render, so its OnLoad finishes straight away.
	/// </summary>
	[TestMethod]
	public void EditorSceneEnvmapProbeStillLoads()
	{
		SceneFile file;
		var source = new Scene();
		try
		{
			using var sourceScope = source.Push();
			source.CreateObject().Components.Create<EnvmapProbe>().Mode = EnvmapProbe.EnvmapProbeMode.Realtime;
			file = source.CreateSceneFile();
		}
		finally
		{
			source.Destroy();
		}

		var scene = Scene.CreateEditorScene();
		using var sceneScope = scene.Push();
		try
		{
			Assert.IsTrue( scene.Load( file ) );

			var probe = scene.GetAllComponents<EnvmapProbe>().Single();
			Assert.IsInstanceOfType( probe, typeof( Component.ExecuteInEditor ) );
			Assert.AreEqual( Graphics.IsAvailable, probe.Dirty );
			Assert.AreEqual( Graphics.IsAvailable, probe.GameObject.Flags.Contains( GameObjectFlags.Loading ) );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// Load a scene holding a map that prefers the launch map, without the loading screen, the way a standalone
	/// game's loading scene is. Returns while the map's OnLoad is still loading.
	/// </summary>
	static MapInstance LoadSceneWithLaunchMap( Scene scene, string configured, string resourceName )
	{
		var sceneFile = new SceneFile
		{
			GameObjects =
			[
				System.Text.Json.Nodes.JsonNode.Parse( $$"""
				{
					"__guid": "7d1c4e2a-5b1f-4c7e-9a51-3f6d2b8e0c41",
					"__version": 2,
					"Name": "Map",
					"Enabled": true,
					"Components": [
						{
							"__type": "Sandbox.MapInstance",
							"__guid": "7d1c4e2a-5b1f-4c7e-9a51-3f6d2b8e0c42",
							"__enabled": true,
							"__version": 1,
							"MapName": "{{configured}}",
							"UseMapFromLaunch": true
						}
					]
				}
				""" ).AsObject()
			]
		};
		sceneFile.RegisterWeakResourceId( resourceName );

		var options = new SceneLoadOptions { ShowLoadingScreen = false };
		Assert.IsTrue( options.SetScene( sceneFile ) );
		Assert.IsTrue( scene.Load( options ) );

		var instance = scene.GetComponentInChildren<MapInstance>();
		Assert.IsNotNull( instance );
		return instance;
	}

	static void WaitUntilLoaded( Scene scene, MapInstance instance )
	{
		for ( int i = 0; i < 500 && !instance.IsLoaded; i++ )
		{
			Sandbox.Tasks.SyncContext.RunBlocking( Task.Delay( 10 ) );
		}

		Sandbox.Tasks.SyncContext.RunBlocking( scene.WaitForLoading().WaitAsync( TimeSpan.FromSeconds( 10 ) ) );
	}

	/// <summary>
	/// Scene maps and failed loads never set a vpk SceneMap, so unloading has to unsubscribe regardless,
	/// and repeated loads mustn't stack handlers.
	/// </summary>
	[TestMethod]
	public void FailedSceneMapLoadsDontLeakSubscription()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var instance = go.Components.Create<MapInstance>();

		Assert.IsFalse( Load( instance, "maps/does_not_exist.scene" ) );
		Assert.AreEqual( 1, SubscriptionCount( instance ) );

		Assert.IsFalse( Load( instance, "maps/does_not_exist_either.scene" ) );
		Assert.AreEqual( 1, SubscriptionCount( instance ) );

		instance.UnloadMap();
		Assert.AreEqual( 0, SubscriptionCount( instance ) );

		Assert.IsFalse( Load( instance, "maps/does_not_exist.scene" ) );
		Assert.AreEqual( 1, SubscriptionCount( instance ) );

		scene.Destroy();
		Assert.AreEqual( 0, SubscriptionCount( instance ) );
	}

	/// <summary>
	/// A component destroyed while it's disabled still unsubscribes.
	/// </summary>
	[TestMethod]
	public void DestroyedWhileDisabledUnsubscribes()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var instance = go.Components.Create<MapInstance>();

		Load( instance, "maps/does_not_exist.scene" );
		Assert.AreEqual( 1, SubscriptionCount( instance ) );

		go.Enabled = false;
		Load( instance, "maps/does_not_exist_either.scene" );

		go.Destroy();
		scene.ProcessDeletes();
		Assert.AreEqual( 0, SubscriptionCount( instance ) );

		scene.Destroy();
	}

	/// <summary>
	/// Ticks the scene, from inside its real update loop, until <paramref name="loading"/> has loaded, then a little more
	/// so any other in-flight map load also finishes.
	/// </summary>
	static void TickUntilLoaded( Scene scene, MapInstance loading )
	{
		for ( int i = 0; i < 10 && !loading.IsLoaded; i++ )
		{
			scene.GameTick();
			Sandbox.Tasks.SyncContext.RunBlocking( scene.WaitForLoading().WaitAsync( TimeSpan.FromSeconds( 10 ) ) );
		}

		for ( int i = 0; i < 2; i++ )
		{
			scene.GameTick();
			Sandbox.Tasks.SyncContext.RunBlocking( scene.WaitForLoading().WaitAsync( TimeSpan.FromSeconds( 10 ) ) );
		}

		scene.ProcessDeletes();
	}

	/// <summary>
	/// Physics traces right through a map's world bounds, along each axis. Any hit means collision is there.
	/// </summary>
	static bool HasCollision( Scene scene, BBox bounds )
	{
		var center = bounds.Center;
		var reach = bounds.Size.Length + 64;

		foreach ( var dir in new[] { Vector3.Up, Vector3.Forward, Vector3.Left } )
		{
			if ( scene.Trace.Ray( center + dir * reach, center - dir * reach ).Run().Hit )
				return true;
		}

		return false;
	}

	static int UpdateIndex( Scene scene, Component component )
	{
		var i = 0;
		foreach ( var c in scene.updateComponents.EnumerateLocked( true ) )
		{
			if ( c == component ) return i;
			i++;
		}

		return -1;
	}

	/// <summary>
	/// Swapping maps by toggling the GameObjects they're parented to, from a component's OnUpdate (issue #2440).
	/// The outgoing map is later in that frame's update snapshot, so it used to get OnUpdate after OnDisabled had
	/// unloaded it, and start loading again. Its own GameObject is still enabled under the disabled parent, so its
	/// tasks aren't cancelled: that load finished, and left the map's geometry and collision in the scene.
	/// </summary>
	[TestMethod]
	public void SwappingMapsFromGameCodeRemovesOutgoingCollision()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		try
		{
			// Registered first, so it updates before the maps every frame
			var swapper = scene.CreateObject().Components.Create<MapSwapComponent>();

			var firstObject = scene.CreateObject();
			var first = new GameObject( firstObject, true, "First Map" ).Components.Create<MapInstance>();
			first.MapName = "maps/error.vpk";

			var secondObject = scene.CreateObject();
			secondObject.WorldPosition = new Vector3( 16384, 0, 0 );
			var second = new GameObject( secondObject, true, "Second Map" ).Components.Create<MapInstance>();
			second.MapName = "maps/error.vpk";
			secondObject.Enabled = false;

			TickUntilLoaded( scene, first );
			Assert.IsTrue( first.IsLoaded, "the first map didn't load" );
			var firstBounds = first.Bounds;
			Assert.IsTrue( HasCollision( scene, firstBounds ), "the first map has no collision to begin with" );

			// Swap from inside the update loop, with the outgoing map scheduled after the swapper
			var swapperIndex = UpdateIndex( scene, swapper );
			Assert.IsTrue( swapperIndex >= 0 && swapperIndex < UpdateIndex( scene, first ), "the outgoing map must update after the swapper" );
			swapper.Pending = (firstObject, secondObject);

			TickUntilLoaded( scene, second );
			Assert.AreEqual( 1, swapper.Swaps );
			Assert.IsFalse( first.Active, "the outgoing map wasn't disabled" );
			Assert.IsFalse( HasCollision( scene, firstBounds ), "the disabled map left collision behind" );
			Assert.IsNull( first.GetNetworkMap(), "the disabled map left geometry behind" );
			Assert.IsFalse( first.IsLoaded, "the disabled map was reloaded" );
			Assert.IsTrue( second.IsLoaded, "the incoming map didn't load" );
			var secondBounds = second.Bounds;
			Assert.IsTrue( HasCollision( scene, secondBounds ), "the incoming map has no collision" );

			// And back again
			swapperIndex = UpdateIndex( scene, swapper );
			Assert.IsTrue( swapperIndex >= 0 && swapperIndex < UpdateIndex( scene, second ), "the outgoing map must update after the swapper" );
			swapper.Pending = (secondObject, firstObject);

			TickUntilLoaded( scene, first );
			Assert.AreEqual( 2, swapper.Swaps );
			Assert.IsFalse( HasCollision( scene, secondBounds ), "the disabled map left collision behind" );
			Assert.IsNull( second.GetNetworkMap(), "the disabled map left geometry behind" );
			Assert.IsFalse( second.IsLoaded, "the disabled map was reloaded" );
			Assert.IsTrue( first.IsLoaded, "the re-enabled map didn't load" );
			Assert.IsTrue( HasCollision( scene, firstBounds ), "the re-enabled map has no collision" );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// A map whose own GameObject is disabled from a component's OnUpdate loads again when it's re-enabled. Its
	/// tasks are cancelled with the object, so the load its leftover OnUpdate started never finished, but the map
	/// had already been noted as the one loaded, and nothing loaded it again.
	/// </summary>
	[TestMethod]
	public void MapDisabledFromGameCodeLoadsAgainWhenEnabled()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		try
		{
			// Registered first, so it updates before the map every frame
			var disable = false;
			var mapObject = scene.CreateObject();
			var disabler = scene.CreateObject().Components.Create<MapSwapComponent>();
			disabler.OnComponentUpdate = () =>
			{
				if ( disable ) mapObject.Enabled = false;
			};

			var map = mapObject.Components.Create<MapInstance>();
			map.MapName = "maps/error.vpk";

			TickUntilLoaded( scene, map );
			Assert.IsTrue( map.IsLoaded, "the map didn't load" );
			var bounds = map.Bounds;

			var disablerIndex = UpdateIndex( scene, disabler );
			Assert.IsTrue( disablerIndex >= 0 && disablerIndex < UpdateIndex( scene, map ), "the map must update after the disabler" );
			disable = true;
			scene.GameTick();
			Sandbox.Tasks.SyncContext.RunBlocking( scene.WaitForLoading().WaitAsync( TimeSpan.FromSeconds( 10 ) ) );
			Assert.IsFalse( map.Active, "the map wasn't disabled" );
			Assert.IsFalse( map.IsLoaded, "the disabled map is still loaded" );

			disable = false;
			mapObject.Enabled = true;
			TickUntilLoaded( scene, map );
			Assert.IsTrue( map.IsLoaded, "the re-enabled map didn't load" );
			Assert.IsTrue( HasCollision( scene, bounds ), "the re-enabled map has no collision" );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// A map whose GameObject is disabled by an earlier component's fixed update doesn't get that step's fixed
	/// update after it has been unloaded.
	/// </summary>
	[TestMethod]
	public void MapDisabledDuringFixedUpdateGetsNoFixedUpdate()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		try
		{
			// Subscribed first, so it runs before the map every step
			var disable = false;
			var mapObject = scene.CreateObject();
			var disabler = scene.CreateObject().Components.Create<MapSwapComponent>();
			disabler.OnComponentFixedUpdate = () =>
			{
				if ( disable ) mapObject.Enabled = false;
			};

			var fixedUpdates = 0;
			var map = mapObject.Components.Create<MapInstance>();
			map.OnComponentFixedUpdate = () => fixedUpdates++;

			scene.GameTick();
			Assert.IsTrue( fixedUpdates > 0, "the map never got a fixed update" );

			var beforeDisable = fixedUpdates;
			disable = true;
			scene.GameTick();

			Assert.IsFalse( map.Active, "the map wasn't disabled" );
			Assert.AreEqual( beforeDisable, fixedUpdates, "the disabled map got a fixed update" );
		}
		finally
		{
			scene.Destroy();
		}
	}

	static void OnLoad( MapInstance instance )
	{
		var method = typeof( MapInstance ).GetMethod( "OnLoad", BindingFlags.NonPublic | BindingFlags.Instance, [typeof( LoadingContext )] );
		var task = (Task)method.Invoke( instance, [new LoadingContext()] );

		Sandbox.Tasks.SyncContext.RunBlocking( Task.WhenAny( task, Task.Delay( TimeSpan.FromSeconds( 5 ) ) ) );
		Assert.IsTrue( task.IsCompleted, "The map never finished loading" );

		// its own exception, not wrapped
		task.GetAwaiter().GetResult();
	}

	/// <summary>
	/// We can't play without the map - a map that doesn't load fails the scene's load.
	/// </summary>
	[TestMethod]
	public void MissingMapFailsTheLoad()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var instance = scene.CreateObject().Components.Create<MapInstance>();
		instance.MapName = "maps/does_not_exist.scene";

		var exception = Assert.ThrowsException<Component.SceneLoadException>( () => OnLoad( instance ) );
		Assert.AreEqual( "Failed to load map: maps/does_not_exist.scene", exception.Message );

		scene.Destroy();
	}

	/// <summary>
	/// Touching PhysicsWorld on a destroyed scene (e.g. from an in-flight map load after Stop) used to
	/// create a new native world that nothing ever deleted.
	/// </summary>
	[TestMethod]
	public void DestroyedSceneDoesntCreatePhysicsWorld()
	{
		var scene = new Scene();
		Assert.IsNotNull( scene.PhysicsWorld );

		scene.Destroy();

		var count = PhysicsWorldInternal.All.Count;
		Assert.IsNull( scene.PhysicsWorld );
		Assert.AreEqual( count, PhysicsWorldInternal.All.Count );
	}

	/// <summary>
	/// Fit to Scene Bounds on an indirect light volume takes in a loaded map's world.
	/// </summary>
	[TestMethod]
	public void IndirectLightVolumeFitsLoadedMap()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		try
		{
			var mapObject = scene.CreateObject();
			mapObject.WorldPosition = new Vector3( 4096, 0, 0 );
			var map = mapObject.Components.Create<MapInstance>();
			Assert.IsTrue( Load( map, "maps/error.vpk" ) );
			Assert.IsTrue( map.Bounds.Mins.x > 2048, $"{map.Bounds}" );

			var volume = scene.CreateObject().Components.Create<IndirectLightVolume>();
			volume.ExtendToSceneBounds();

			var fitted = volume.Bounds.Translate( volume.WorldPosition );
			Assert.IsTrue( fitted.Contains( map.Bounds ), $"{fitted} doesn't contain {map.Bounds}" );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// A NetworkHelper pointed at a Hammer map's info_player_start in the editor spawns the player there in play. The map
	/// makes its entities again when the scene plays, so the saved reference is missing: joining threw "Exception when
	/// calling INetworkListener.OnActive" and nobody spawned (issue #10858).
	/// </summary>
	[TestMethod]
	public void NetworkHelperSpawnsPlayerAtHammerSpawnPoint()
	{
		var sceneFile = SaveSceneWithHammerSpawnPoint( "maps/dev/preview_flat.vmap" );

		var scene = new Scene();
		using var sceneScope = scene.Push();
		using var peers = new ClientAndHost( Game.TypeLibrary );
		peers.BecomeHost();

		try
		{
			var options = new SceneLoadOptions { ShowLoadingScreen = false };
			Assert.IsTrue( options.SetScene( sceneFile ) );
			Assert.IsTrue( scene.Load( options ) );

			// The host joins its own game as the scene finishes loading, once the map is in
			var map = scene.GetComponentInChildren<MapInstance>();
			WaitUntilLoaded( scene, map );
			Assert.IsTrue( map.IsLoaded );

			var spawnPoints = scene.GetAllComponents<SpawnPoint>().ToArray();
			Assert.IsTrue( spawnPoints.Length > 0, "Precondition: the map made its info_player_start in play" );

			var player = scene.Children.SingleOrDefault( x => x.Name.StartsWith( "Player - " ) );
			Assert.IsNotNull( player, "The host joined but no player spawned" );
			Assert.IsTrue( spawnPoints.Any( x => x.WorldPosition.AlmostEqual( player.WorldPosition ) ), $"The player spawned at {player.WorldPosition}, not at the map's spawn point" );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// What the editor saves for a scene with a Hammer map and a NetworkHelper using the map's info_player_start.
	/// </summary>
	static SceneFile SaveSceneWithHammerSpawnPoint( string mapName )
	{
		var scene = Scene.CreateEditorScene();
		using var sceneScope = scene.Push();

		try
		{
			var map = scene.CreateObject().Components.Create<MapInstance>();
			map.MapName = mapName;

			using ( CallbackBatch.Batch() )
			{
				map.OnLoadInternal();
			}

			WaitUntilLoaded( scene, map );

			var spawnPoint = scene.GetAllComponents<SpawnPoint>().FirstOrDefault();
			Assert.IsNotNull( spawnPoint, $"Precondition: {mapName} has an info_player_start" );

			// Away from the map, so spawning at the helper itself isn't mistaken for the spawn point
			var helper = scene.CreateObject().Components.Create<NetworkHelper>();
			helper.WorldPosition = new Vector3( 5000, 5000, 5000 );
			helper.PlayerPrefab = scene.CreateObject();
			helper.SpawnPoints = [spawnPoint.GameObject];

			return scene.CreateSceneFile();
		}
		finally
		{
			scene.Destroy();
		}
	}
}

/// <summary>
/// Swaps maps the way game code does: from its own OnUpdate, by toggling their GameObjects.
/// </summary>
public class MapSwapComponent : Component, IUpdateSubscriber
{
	/// <summary>
	/// The map objects to turn off and on in the next OnUpdate.
	/// </summary>
	public (GameObject Outgoing, GameObject Incoming)? Pending;

	public int Swaps;

	protected override void OnUpdate()
	{
		if ( Pending is not { } swap ) return;

		Pending = null;
		swap.Outgoing.Enabled = false;
		swap.Incoming.Enabled = true;
		Swaps++;
	}
}
