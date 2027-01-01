using Sandbox.Utility;
using Sandbox.Volumes;
using System.Text.Json.Serialization;

namespace Sandbox;

public partial class Scene : GameObject
{
	internal Queue<Particle> ParticlePool { get; } = new();

	public bool IsEditor { get; private set; }

	/// <summary>
	/// Pause scene updates, rendering, UI and spatial audio without destroying their state.
	/// Overlays, local audio and external async work remain active.
	/// </summary>
	internal bool IsSuspended { get; set; }

	/// <summary>
	/// A snapshot is currently creating objects whose map content it already supplies.
	/// </summary>
	internal bool IsLoadingSnapshot { get; private set; }

	internal IDisposable LoadingSnapshotScope()
	{
		var previous = IsLoadingSnapshot;
		IsLoadingSnapshot = true;
		return new DisposeAction( () => IsLoadingSnapshot = previous );
	}

	bool _destroyed;
	SceneWorld _sceneWorld;

	/// <summary>
	/// True if the scene world has been created. Reading <see cref="SceneWorld"/> creates
	/// it - check this first when you only want to act on a world that already exists.
	/// </summary>
	internal bool HasSceneWorld => _sceneWorld is not null;

	/// <summary>
	/// True if the physics world has been created. Reading <see cref="PhysicsWorld"/> creates
	/// it - check this first when you only want to act on a world that already exists.
	/// </summary>
	internal bool HasPhysicsWorld => _physicsWorld.IsValid();

	/// <summary>
	/// The scene world, holding this scene's renderables. Created on first access, so
	/// scenes that never render anything (like prefab caches or tests) never create one.
	/// </summary>
	public SceneWorld SceneWorld
	{
		get
		{
			if ( _sceneWorld is null && !_destroyed )
			{
				_sceneWorld = new SceneWorld();
			}

			return _sceneWorld;
		}
		private set => _sceneWorld = value;
	}

	public SceneWorld DebugSceneWorld => gizmoInstance?.World;

	[System.Obsolete( "Use Scene.Editor.HasUnsavedChanges" )]
	public bool HasUnsavedChanges { get; private set; }

	public GameResource Source { get; internal set; }

	/// <summary>
	/// For scenes within a hammer MapWorld, for action graph stack traces,
	/// and so the editor knows the map must be saved when editing graphs from it.
	/// </summary>
	internal Facepunch.ActionGraphs.ISourceLocation OverrideSourceLocation { get; set; }

	public GameObjectDirectory Directory { get; private set; }

	Gizmo.Instance gizmoInstance = new();

	[JsonIgnore]
	[System.Obsolete( "please use the SceneInformation component" )]
	public string Title { get; set; }

	[JsonIgnore]
	[System.Obsolete( "please use the SceneInformation component" )]
	public string Description { get; set; }

	/// <summary>
	/// If true we'll additive load the system scene when this scene is loaded. Defaults
	/// to true. You might want to disable this for specific scenes, like menu scenes etc.
	/// </summary>
	[Property]
	public bool WantsSystemScene { get; set; } = true;

	/// <summary>
	/// Global render attributes accessible on any renderable in this Scene.
	/// </summary>
	public RenderAttributes RenderAttributes { get; }

	private PhysicsWorld _physicsWorld;
	private ScenePhysicsMode _physicsMode;

	/// <summary>
	/// Which physics simulation this scene runs. The physics world is built for one mode, so this
	/// is chosen once when the scene is authored and can't be changed while the scene is running.
	/// </summary>
	[Property]
	public ScenePhysicsMode PhysicsMode
	{
		get => _physicsMode;
		set
		{
			if ( _physicsMode == value )
				return;

			// The editor picks this up through ReloadHash and rebuilds the scene. At runtime nothing
			// reloads, and tearing down a live world would take every body in the scene with it.
			if ( HasPhysicsWorld && !IsEditor )
			{
				Log.Warning( $"Can't change {nameof( PhysicsMode )} once the physics world exists - reload the scene instead" );
				return;
			}

			_physicsMode = value;
		}
	}

	internal bool Is2D => PhysicsMode == ScenePhysicsMode.Physics2D;

	/// <summary>
	/// Hash of scene settings that require a world reload when changed.
	/// </summary>
	internal int ReloadHash => HashCode.Combine( PhysicsMode );

	public PhysicsWorld PhysicsWorld => _physicsWorld ??= _destroyed ? null : CreatePhysicsWorld();

	/// <summary>
	/// Creates the physics world for this scene, matching <see cref="PhysicsMode"/>.
	/// </summary>
	PhysicsWorld CreatePhysicsWorld()
	{
		if ( PhysicsMode == ScenePhysicsMode.Physics2D )
		{
			var world = new PhysicsWorld2d
			{
				Gravity = Vector2.Down * 850,
				Scene = this,
				CollisionRules = ProjectSettings.Collision,
			};

			return world.Owner;
		}
		else
		{
			var world = PhysicsWorldInternal.Create3d();
			world.Gravity = Vector3.Down * 850;
			world.SimulationMode = PhysicsSimulationMode.Continuous;
			world.DebugSceneWorld = DebugSceneWorld;
			world.Scene = this;
			world.CollisionRules = ProjectSettings.Collision;

			return world.Owner;
		}
	}

	protected Scene( bool isEditor ) : this( isEditor, true ) { }

	internal Scene( bool isEditor, bool includeGameSystems ) : base( true, "Scene" )
	{
		_all.Add( this );

		Directory = new GameObjectDirectory( this );
		NavMesh.scene = this;

		RenderAttributes = new();
		IsEditor = isEditor;

		if ( this is not PrefabCacheScene )
		{
			InitSystems( includeGameSystems );
		}
	}

	public Scene() : this( false ) { }

	~Scene()
	{
		MainThread.Queue( DestroyInternal );
	}

	/// <summary>
	/// Returns true if this scene has not been destroyed
	/// </summary>
	public override bool IsValid => !_destroyed;

	/// <summary>
	/// Destroy this scene. After this you should never use it again.
	/// </summary>
	public override void Destroy()
	{
		DestroyInternal();
	}

	internal virtual void DestroyInternal()
	{
		// A frame the render thread draws may be this scene's: it's drawn before the scene goes
		if ( ThreadSafe.IsMainThread && !ThreadSafe.IsRenderThread ) BorealisVulkanRenderBackend.JoinRenderThread();
		_all.Remove( this );

		// Clearing the object index now means we can save time
		// because we don't have to do it for each object.
		// Note that we can't do this in Clear because we don't want to
		// remove any GameObjectSystem's from the index - because they're
		// persistent between the clears.
		ClearObjectIndex();

		// A component callback can destroy another scene. Finish that scene's
		// teardown callbacks while its GameObjects and systems are still available.
		var running = CallbackBatch.Detach();
		try
		{
			Clear();
			ProcessDeletes();
		}
		finally
		{
			CallbackBatch.Reattach( running );
		}

		ShutdownSystems();

		// nothing's using its maps now
		ReleaseMaps();

		GC.SuppressFinalize( this );

		// the lazy world properties stop creating once this is set, so tearing
		// down a world that was never created stays a no-op
		_destroyed = true;

		_physicsWorld?.Delete();
		_physicsWorld = default;

		SceneWorld?.Delete();
		SceneWorld = default;

		gizmoInstance?.Dispose();
		gizmoInstance = default;

		NavMesh?.Dispose();
		NavMesh = default;

		Lightmap = null;

		RenderAttributes.Clear();

		DisposeListeners();

		if ( this is not PrefabScene && !Application.IsUnitTest ) _ = WarnIfStillReferenced( new WeakReference( this ), Name );
	}

	/// <summary>Seconds after a scene is destroyed before a reference still holding it is reported.</summary>
	internal const float LeakCheckSeconds = 30;

	/// <summary>
	/// A destroyed scene should go with the next collections. One still reachable long after is held by something that
	/// outlives it - most often a static field or a static dictionary keyed by <see cref="Scene"/>, <see cref="GameObject"/>
	/// or a component - and keeps every object, model and texture it had alive. On Satori, reported only once two full
	/// collections have finished since, as it can let a request come to nothing; the stock collector's second collection gets
	/// 5 seconds.
	/// </summary>
	static async System.Threading.Tasks.Task WarnIfStillReferenced( WeakReference scene, string name )
	{
		for ( int i = 0; i < 2; i++ )
		{
			await System.Threading.Tasks.Task.Delay( TimeSpan.FromSeconds( LeakCheckSeconds / 2 ) );
			if ( !scene.IsAlive ) return;
			if ( !await ManagedHeap.CollectFullAsync() ) return;
		}

		if ( !ManagedHeap.IsSatori ) await System.Threading.Tasks.Task.Delay( TimeSpan.FromSeconds( 5 ) );
		if ( !scene.IsAlive ) return;

		Log.Warning( $"Scene '{name}' is still referenced {LeakCheckSeconds:0} s after it was destroyed, so everything in it stays in memory. "
			+ "Something outliving it holds it: a static field, or a static dictionary keyed by Scene, GameObject or Component. "
			+ "Use a WeakReference or ConditionalWeakTable, or clear it in OnDestroy." );
	}

	public static Scene CreateEditorScene()
	{
		return new Scene( true );
	}

	/// <summary>
	/// Create a GameObject on this scene. This doesn't require the scene to be the active scene.
	/// </summary>
	public GameObject CreateObject( bool enabled = true )
	{
		using ( Push() )
		{
			var go = new GameObject( enabled );
			go.Enabled = enabled;
			go.Parent = this;
			return go;
		}
	}


	/// <summary>
	/// Push this scene as the active scene, for a scope
	/// </summary>
	public IDisposable Push()
	{
		return new ScenePushScope( this );
	}

	/// <summary>
	/// <see cref="Push"/> without boxing the scope. Use with <c>using var</c>.
	/// </summary>
	internal ScenePushScope PushScope() => new( this );

	/// <summary>
	/// Collects anything inside into a batch group. A batchgroup is used with GameObject and Components to
	/// make sure that their OnEnable/OnDisable and other callbacks are called in a deterministic order,
	/// and that they can find each other during creation. <see cref="GameObject.NetworkSpawn()"/> calls will also be batched.
	/// </summary>
	public IDisposable BatchGroup()
	{
		var networkScope = SceneNetworkSystem.Instance?.NetworkSpawnBatch();
		var callbackScope = CallbackBatch.Isolated();

		return DisposeAction.Create( () =>
		{
			callbackScope?.Dispose();
			networkScope?.Dispose();
		} );
	}

	[System.Obsolete]
	public void ClearUnsavedChanges()
	{
	}

	internal override void OnHotload()
	{
		base.OnHotload();

		SceneNetworkSystem.Instance?.OnHotload();

		foreach ( var obj in Directory.AllGameObjects )
		{
			if ( obj == this ) continue;

			obj.OnHotload();
		}

		foreach ( var obj in networkedObjects )
		{
			obj.OnHotload();
		}

		foreach ( var obj in systems.Values )
		{
			obj.OnHotload();
		}

		HotloadObjectIndex();
	}

	static readonly ProfileScope _renderTimer = new( "Scene.Render" );
	static readonly ProfileScope _cameraRenderTimer = new( "Scene.Camera" );

	internal void Render( SwapChainHandle_t swapChain, Vector2? size )
	{
		if ( IsSuspended ) return;

		using var _renderScope = _renderTimer.Start();

		PrepareSceneForRendering();

		// Get all cameras sorted by render priority
		var cameras = RentSortedCameras();
		try
		{
			foreach ( var cc in cameras ) cc.InitializeRendering();

			foreach ( var cc in cameras )
			{
				if ( cc.Active == false ) continue;
				if ( cc.IsSceneEditorCamera ) continue;

				using var _cam = _cameraRenderTimer.Start( cc.GameObject?.Name );
				if ( cc.PrepareForRenderList( initialize: false ) ) cc.DrawToRenderList( swapChain, size );
			}
		}
		finally
		{
			ReturnSortedCameras( cameras );
		}
	}

	/// <summary>
	/// On the main thread, with nothing drawing this scene, before a frame of it is prepared: the post processing the update
	/// built for each camera becomes what its drawing reads, and the next update builds into the other set
	/// (<see cref="CameraComponent.TakePostProcess"/>). Every path that draws the scene takes it, or a frame handed to the
	/// render thread reads layers the next update is clearing.
	/// </summary>
	internal void TakePostProcess()
	{
		foreach ( var cc in Cameras ) cc.TakePostProcess();
	}

	/// <summary>
	/// The game's half of a frame the game window draws (<c>GameWindow.Render</c>), on the main thread at the sync point: the
	/// scene and camera snapshots; each camera that draws is added to <paramref name="drawn"/> in priority order. What
	/// draws them (<see cref="DrawRender"/>) then reads only what they prepared, on whichever thread draws the frame.
	/// </summary>
	internal void ExtractRender( List<CameraComponent> drawn )
	{
		drawn.Clear();
		if ( IsSuspended ) return;

		using var _extractScope = _extractTimer.Start();

		// The post processing the update built for each camera is what this frame draws; the next builds into the other set
		TakePostProcess();
		PrepareSceneForRendering();

		var cameras = RentSortedCameras();
		try
		{
			foreach ( var cc in cameras )
			{
				cc.InitializeRendering();
				if ( cc.Active == false ) continue;
				if ( cc.IsSceneEditorCamera ) continue;
				if ( cc.PrepareForRenderList( initialize: false ) ) drawn.Add( cc );
			}
		}
		finally
		{
			ReturnSortedCameras( cameras );
		}
	}

	/// <summary>
	/// Draw the cameras <see cref="ExtractRender"/> prepared, in order, into the frame being drawn: on the main thread, in the
	/// scene's scope as <see cref="Render"/> draws them, or on the render thread, which runs no game code and doesn't push it.
	/// </summary>
	internal void DrawRender( List<CameraComponent> drawn, SwapChainHandle_t swapChain, Vector2? size )
	{
		using var _renderScope = _renderTimer.Start();

		// The camera drawn into the window last leads: the texture cameras before it may draw its sun's cascades
		CameraComponent lead = null;
		foreach ( var cc in drawn )
		{
			if ( cc.IsValid() && cc.DrawsIntoWindow ) lead = cc;
		}

		Rendering.SceneRenderer.Lead = lead is null ? default : (lead.SceneCamera, lead.DrawSize( size ));
		try
		{
			foreach ( var cc in drawn )
			{
				if ( !cc.IsValid() ) continue;
				using var _cam = _cameraRenderTimer.Start( cc.GameObject?.Name );
				cc.DrawToRenderList( swapChain, size );
			}
		}
		finally
		{
			Rendering.SceneRenderer.Lead = default;
		}
	}

	static readonly ProfileScope _extractTimer = new( "Scene.ExtractRender" );

	List<CameraComponent> _sortedCameraScratch;

	/// <summary>
	/// <see cref="Cameras"/> in draw order: by priority, then set order, with the main camera last of its priority. A snapshot,
	/// since rendering a camera can add or remove cameras. A nested call gets its own list.
	/// </summary>
	List<CameraComponent> RentSortedCameras()
	{
		var cameras = _sortedCameraScratch ?? new();
		_sortedCameraScratch = null;

		foreach ( var camera in Cameras )
		{
			int i = cameras.Count;
			while ( i > 0 && DrawsAfter( cameras[i - 1], camera ) ) i--;
			cameras.Insert( i, camera );
		}

		return cameras;
	}

	bool DrawsAfter( CameraComponent a, CameraComponent b ) => a.Priority != b.Priority ? a.Priority > b.Priority : a == Camera;

	void ReturnSortedCameras( List<CameraComponent> cameras )
	{
		cameras.Clear();
		_sortedCameraScratch = cameras;
	}

	internal void RenderEnvmaps()
	{
		if ( IsSuspended ) return;

		// Can't render envmaps while already inside a render pass
		if ( Graphics.IsActive )
		{
			if ( !Application.IsRetail ) Log.Error( "Attempted to render envmaps while inside a render pass!" );
			return;
		}

		// The renderer is still making a loaded scene's models: they'd be missing from the capture, and every face would wait on them
		if ( Rendering.SceneRenderer.Current.HoldsCaptures ) return;

		Rendering.SceneRenderer.Current.RenderEnvmaps( this );
	}

	/// <summary>The scene's dirty envmap probes, for the renderer to choose which to capture this frame.</summary>
	internal SceneObjectQuery<EnvmapProbe> EnvmapProbes() => Query<EnvmapProbe>();

	/// <summary>Whether the scene has active envmap probes, without enumerating them (the index holds only active ones).</summary>
	internal bool HasEnvmapProbes => GetIndexSet( typeof( EnvmapProbe ) ) is { Count: > 0 };

	/// <summary>
	/// The scene's active envmap probes as the index holds them, unfiltered (a destroyed one can be in it until it's removed),
	/// or null for none: for a caller that looks at every probe each frame and checks its own condition first. Not to be kept,
	/// or read while probes are added or removed.
	/// </summary>
	internal IReadOnlyList<object> EnvmapProbeList => GetIndexSet( typeof( EnvmapProbe ) )?.List;

	/// <summary>
	/// Cache all enabled and disabled cameras in the scene.
	/// Registered/Deregistered in CameraComponent.OnAwake and OnDestroy.
	/// </summary>
	internal HashSet<CameraComponent> Cameras { get; } = new HashSet<CameraComponent>();

	/// <summary>
	/// Should be called before rendering. This allows things like reflections to render.
	/// </summary>
	internal void PreCameraRender()
	{
		PrepareSceneForRendering();
		var cameras = RentSortedCameras();
		try
		{
			foreach ( var cc in cameras ) cc.InitializeRendering();
		}
		finally
		{
			ReturnSortedCameras( cameras );
		}
	}

	internal void PrepareSceneForRendering()
	{
		// Prepare scene-owned rendering data before cameras copy it. Child views reuse the snapshot.
		var onMainThread = ThreadSafe.IsMainThread && !ThreadSafe.IsRenderThread;
		if ( onMainThread )
		{
			BorealisVulkanRenderBackend.JoinRenderThread();
			CaptureRenderSnapshots();
			Signal( GameObjectSystem.Stage.PrepareRender );
		}

		// Alpha is used to lerp between IBL and fixed ambient light
		Color ambientLight = Color.Transparent;

		foreach ( var light in Query<DirectionalLight>() )
		{
			if ( Camera.IsValid() && light.Tags.HasAny( Camera.RenderExcludeTags ) )
				continue;

			ambientLight += light.SkyColor;
		}

		foreach ( var light in Query<AmbientLight>() )
		{
			if ( Camera.IsValid() && light.Tags.HasAny( Camera.RenderExcludeTags ) )
				continue;

			ambientLight += light.Color;
		}

		if ( SceneWorld.IsValid() )
		{
			SceneWorld.AmbientLightColor = ambientLight;
		}

		// What the stage changed (a game's viewmodel bounds, modulated lights) and the ambient light are for this frame, and
		// the frame's sync point has run: write them now, or a frame handed to the render thread draws them a frame late,
		// after the next update has changed them again
		if ( onMainThread ) Rendering.RenderSync.Run();
	}

	private VolumeSystem _volumeSystem;

	/// <summary>
	/// Allows quickly finding components that have a volume
	/// </summary>
	public VolumeSystem Volumes => _volumeSystem ??= VolumeSystem.Get( this );

	/// <summary>
	/// Adds the "system" scene, which is defined in the project settings.
	/// </summary>
	internal void AddSystemScene()
	{
		if ( !WantsSystemScene )
			return;

		var systemScene = Application.GamePackage?.GetMeta( "SystemScene", "" ) ?? null;

		if ( string.IsNullOrWhiteSpace( systemScene ) )
			return;

		var slo = new SceneLoadOptions()
		{
			IsSystemScene = true,
			IsAdditive = true,
			ShowLoadingScreen = false,
		};
		if ( slo.SetScene( systemScene ) )
			Load( slo );
	}

	/// <summary>
	/// Find objects with all tags
	/// </summary>
	public IEnumerable<GameObject> FindAllWithTags( IEnumerable<string> tags )
	{
		foreach ( var go in Directory.AllGameObjects )
		{
			if ( go.Tags.HasAll( tags ) )
			{
				yield return go;
			}
		}
	}

	/// <summary>
	/// Find objects with tag
	/// </summary>
	public IEnumerable<GameObject> FindAllWithTag( string tag )
	{
		return Directory.AllGameObjects.Where( x => x.Tags.Has( tag ) );
	}
}

/// <summary>
/// Allocation-free scope returned by <see cref="Scene.Push"/>.
/// Use with <c>using var</c> to keep it stack-allocated; storing as <c>IDisposable</c> will box it.
/// </summary>
internal struct ScenePushScope : IDisposable
{
	Scene _pushed;
	Scene _prev;
	double _prevNowDouble;
	float _prevDelta;
	float _prevNow;

	/// <summary>
	/// A null scene makes a scope that does nothing, so callers don't need a nullable scope.
	/// </summary>
	internal ScenePushScope( Scene scene )
	{
		if ( scene is null ) return;

		ThreadSafe.AssertIsMainThread();
		_pushed = scene;
		_prev = Game.ActiveScene;
		_prevNowDouble = Time.NowDouble;
		_prevDelta = Time.Delta;
		_prevNow = Time.Now;
		Game.ActiveScene = scene;
		Time.Update( scene.TimeNow, scene.TimeDelta );
	}

	public void Dispose()
	{
		if ( _pushed is null ) return;
		ThreadSafe.AssertIsMainThread();
		if ( Game.ActiveScene == _pushed ) Game.ActiveScene = _prev;
		Time.NowDouble = _prevNowDouble;
		Time.Delta = _prevDelta;
		Time.Now = _prevNow;
		_pushed = null;
	}
}
