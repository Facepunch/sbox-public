using System;
using System.Linq;
using System.Reflection;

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
}
