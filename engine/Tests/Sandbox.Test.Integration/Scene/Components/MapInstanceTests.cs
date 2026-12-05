using System;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;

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
	/// A scene map's objects light from the bake saved with it, which the host scene doesn't have.
	/// </summary>
	[TestMethod]
	public void SceneMapObjectsUseItsLightmap()
	{
		const string path = "maps/lightmap_test.scene_c";
		var file = new SceneFile
		{
			SceneProperties = new JsonObject { ["Lightmap"] = new JsonObject { ["LuxelSize"] = 4 } },
			GameObjects = [Json.ParseToJsonObject( """{ "__guid": "6f1c0a52-1d0e-4b8e-9a51-0c9e5d1b7a01", "Name": "Lit", "Components": [ { "__type": "Sandbox.MeshComponent", "__guid": "6f1c0a52-1d0e-4b8e-9a51-0c9e5d1b7a02", "LightmapOffset": "0,0" } ] }""" )]
		};
		file.Register( path );

		var scene = new Scene();
		using var sceneScope = scene.Push();

		try
		{
			var instance = scene.CreateObject().Components.Create<MapInstance>();
			var load = typeof( MapInstance ).GetMethod( "LoadMapSceneGameObjects", BindingFlags.NonPublic | BindingFlags.Instance );
			Assert.IsTrue( (bool)load.Invoke( instance, ["maps/lightmap_test.scene", path] ) );

			var mapMesh = instance.GameObject.Components.Get<MeshComponent>( FindMode.EverythingInDescendants );
			Assert.IsNotNull( instance.Lightmap );
			Assert.AreSame( instance.Lightmap, mapMesh.Lightmap );

			var hostMesh = scene.CreateObject().Components.Create<MeshComponent>();
			hostMesh.LightmapOffset = Vector2.Zero;
			Assert.IsNull( hostMesh.Lightmap, "the host scene has no bake of its own" );

			instance.UnloadMap();
			Assert.IsNull( instance.Lightmap );
		}
		finally
		{
			scene.Destroy();
			Game.Resources.Unregister( file );
		}
	}
}
