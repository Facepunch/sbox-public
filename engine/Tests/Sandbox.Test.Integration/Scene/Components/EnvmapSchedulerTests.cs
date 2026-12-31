using Sandbox.Rendering.Bridge;

namespace SceneTests.Components;

/// <summary>
/// Borealis's envmap scheduling (<see cref="EnvmapScheduler"/>): which dirty probe a camera needs captured next.
/// </summary>
[TestClass]
public class EnvmapSchedulerTests
{
	static EnvmapProbe Probe( Scene scene, Vector3 position )
	{
		var go = scene.CreateObject();
		go.WorldPosition = position;
		var probe = go.Components.Create<EnvmapProbe>();
		probe.Mode = EnvmapProbe.EnvmapProbeMode.Baked;
		probe.Bounds = BBox.FromPositionAndSize( 0, 200 );
		probe.Dirty = true;
		return probe;
	}

	/// <summary>
	/// A camera at the origin looking down +X needs the probes in front of it, the largest on screen first, and never the
	/// one behind it however long it's dirty; a probe's first capture goes before a refresh of one a little larger on
	/// screen. Before, every dirty probe captured in turn, seen or not.
	/// </summary>
	[TestMethod]
	public void PicksProbesTheCameraSees()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var camera = scene.CreateObject().Components.Create<CameraComponent>();
		camera.FieldOfView = 90;
		camera.CustomSize = new Vector2( 800, 600 );

		var near = Probe( scene, new Vector3( 500, 0, 0 ) );
		var middle = Probe( scene, new Vector3( 1100, 0, 0 ) );
		var far = Probe( scene, new Vector3( 5000, 0, 0 ) );
		var behind = Probe( scene, new Vector3( -2000, 0, 0 ) );
		var scheduler = new EnvmapScheduler( null );

		Assert.AreSame( near, scheduler.Pick( scene, camera ), "the largest on screen first" );
		near.Dirty = false;
		Assert.AreSame( middle, scheduler.Pick( scene, camera ) );
		middle.Dirty = false;
		Assert.AreSame( far, scheduler.Pick( scene, camera ) );
		far.Dirty = false;
		Assert.IsNull( scheduler.Pick( scene, camera ), "not the one behind the camera" );

		// The near one captured before: its refresh waits behind the middle one's first capture
		near.Dirty = true;
		middle.Dirty = true;
		scheduler.MarkCaptured( near );
		Assert.AreSame( middle, scheduler.Pick( scene, camera ), "a first capture before a refresh" );
		Assert.IsTrue( behind.Dirty, "the unseen probe is left dirty" );
	}

	/// <summary>
	/// Every probe gets its first capture, not only those the camera sees: the seen ones first, then the rest nearest first,
	/// and only then refreshes. Before, a probe the camera never looked at stayed black (Construct: 35 of 141 after 30 s).
	/// </summary>
	[TestMethod]
	public void FirstCapturesReachProbesTheCameraDoesNotSee()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var camera = scene.CreateObject().Components.Create<CameraComponent>();
		camera.FieldOfView = 90;
		camera.CustomSize = new Vector2( 800, 600 );

		var seen = Probe( scene, new Vector3( 1100, 0, 0 ) );
		var behindFar = Probe( scene, new Vector3( -5000, 0, 0 ) );
		var behindNear = Probe( scene, new Vector3( -2000, 0, 0 ) );
		var scheduler = new EnvmapScheduler( null );

		void Captured( EnvmapProbe probe )
		{
			probe.Dirty = false;
			scheduler.MarkCaptured( probe );
		}

		Assert.AreSame( seen, scheduler.Next( scene, camera ), "the one the camera sees first" );
		Captured( seen );
		Assert.AreSame( behindNear, scheduler.Next( scene, camera ), "then the nearest it doesn't" );
		Captured( behindNear );

		// A refresh of the seen one waits behind the last first capture
		seen.Dirty = true;
		Assert.AreSame( behindFar, scheduler.Next( scene, camera ), "a first capture before a refresh" );
		Captured( behindFar );
		Assert.AreSame( seen, scheduler.Next( scene, camera ), "then the refresh" );
		Captured( seen );
		Assert.IsNull( scheduler.Next( scene, camera ) );
	}

	/// <summary>
	/// Behind a loaded scene's screen only the probes the camera about to be shown sees are captured
	/// (<see cref="EnvmapScheduler.RevealNext"/>), what the screen waits for; one it doesn't see is left for after the screen,
	/// though <see cref="EnvmapScheduler.Next"/> gives it then. Before, the screen's frames went on to the unseen probes'
	/// first captures, and the screen waited for the pipelines those asked for too.
	/// </summary>
	[TestMethod]
	public void BehindTheScreenOnlyProbesTheCameraSeesAreCaptured()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var camera = scene.CreateObject().Components.Create<CameraComponent>();
		camera.FieldOfView = 90;
		camera.CustomSize = new Vector2( 800, 600 );

		var seen = Probe( scene, new Vector3( 1100, 0, 0 ) );
		var behind = Probe( scene, new Vector3( -2000, 0, 0 ) );
		var scheduler = new EnvmapScheduler( null );

		Assert.AreSame( seen, scheduler.RevealNext( scene, camera ), "the one the camera sees" );
		seen.Dirty = false;
		scheduler.MarkCaptured( seen );
		Assert.IsNull( scheduler.RevealNext( scene, camera ), "not the one behind the camera" );
		Assert.AreSame( behind, scheduler.Next( scene, camera ), "which is captured once the screen goes" );
		Assert.IsTrue( behind.Dirty );
	}

	/// <summary>
	/// The loading screen waits for the first captures of the probes the scene's camera sees
	/// (<see cref="BorealisVulkanRenderBackend.EnvmapsUncaptured"/>, by default: <see cref="BorealisVulkanRenderBackend.RevealCaptureSeconds"/>),
	/// not for those behind it. Before, it didn't wait for any, and Construct's view changed for 3.5-4.5 s after the screen went.
	/// </summary>
	[TestMethod]
	public void TheRevealWaitsForProbesTheCameraSees()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var camera = scene.CreateObject().Components.Create<CameraComponent>();
		camera.FieldOfView = 90;
		camera.CustomSize = new Vector2( 800, 600 );

		Assert.IsTrue( BorealisVulkanRenderBackend.RevealCaptureSeconds > 0, "the screen waits for them by default" );

		var behind = Probe( scene, new Vector3( -2000, 0, 0 ) );
		Assert.AreSame( camera, scene.Camera );
		Assert.IsFalse( BorealisVulkanRenderBackend.EnvmapsUncaptured( scene ), "not for a probe behind the camera" );

		var seen = Probe( scene, new Vector3( 1100, 0, 0 ) );
		Assert.IsTrue( BorealisVulkanRenderBackend.EnvmapsUncaptured( scene ), "for one it sees" );
		seen.Dirty = false;
		Assert.IsFalse( BorealisVulkanRenderBackend.EnvmapsUncaptured( scene ), "until it's captured" );
		Assert.IsTrue( behind.Dirty );
	}

	/// <summary>
	/// What counts as seen is what the window shows (<see cref="BorealisVulkanRenderBackend.ShownCamera"/>): with the main camera
	/// disabled, the other active camera.
	/// </summary>
	[TestMethod]
	public void ProbesAreSeenThroughTheShownCamera()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var main = scene.CreateObject().Components.Create<CameraComponent>();
		main.FieldOfView = 90;
		main.CustomSize = new Vector2( 800, 600 );
		var other = scene.CreateObject().Components.Create<CameraComponent>();
		other.FieldOfView = 90;
		other.CustomSize = new Vector2( 800, 600 );
		other.WorldRotation = Rotation.FromYaw( 180 );

		var behindMain = Probe( scene, new Vector3( -2000, 0, 0 ) );
		main.Enabled = false;

		Assert.AreSame( other, BorealisVulkanRenderBackend.ShownCamera( scene ), "the active camera, not the disabled main one" );
		Assert.IsTrue( BorealisVulkanRenderBackend.EnvmapsUncaptured( scene ), "the probe it sees waits for a capture" );
		Assert.IsTrue( behindMain.Dirty );
	}

	/// <summary>
	/// Looking for the shown camera of a scene without one allocates nothing: every scene is asked each frame, the game's
	/// dozens of prefab caches included, and a boxed component enumerator was 64 bytes each (3.9 KB a frame in the sandbox game).
	/// </summary>
	[TestMethod]
	[TestCategory( Allocations.Category )]
	public void LookingForNoShownCameraAllocatesNothing()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		scene.CreateObject();

		Assert.IsNull( BorealisVulkanRenderBackend.ShownCamera( scene ) );
		Allocations.AssertSettles( "looking for a scene's shown camera", () => BorealisVulkanRenderBackend.ShownCamera( scene ) );
	}

	/// <summary>
	/// A quick first capture (<see cref="SceneBridge.QuickCapture"/>) is refined by a full one once no probe waits for its first
	/// and no seen probe for a refresh, nearest first, seen or not.
	/// </summary>
	[TestMethod]
	public void QuickCapturesAreRefinedAfterFirstCaptures()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var camera = scene.CreateObject().Components.Create<CameraComponent>();
		camera.FieldOfView = 90;
		camera.CustomSize = new Vector2( 800, 600 );

		var seen = Probe( scene, new Vector3( 1100, 0, 0 ) );
		var behindFar = Probe( scene, new Vector3( -5000, 0, 0 ) );
		var behindNear = Probe( scene, new Vector3( -2000, 0, 0 ) );
		var scheduler = new EnvmapScheduler( null );

		// The two behind captured quickly, the seen one waiting for its first
		foreach ( var probe in new[] { behindFar, behindNear } )
		{
			probe.Dirty = false;
			scheduler.MarkCaptured( probe );
			scheduler.MarkQuick( probe );
		}

		Assert.AreSame( seen, scheduler.Next( scene, camera ), "a first capture before any refinement" );
		seen.Dirty = false;
		scheduler.MarkCaptured( seen );
		Assert.AreSame( behindNear, scheduler.Next( scene, camera ), "then the nearest quick one" );
	}

	/// <summary>
	/// While probes wait for their first capture a frame earns more: up to <see cref="EnvmapScheduler.FirstCaptureBudgetMs"/>
	/// while frames stay under <see cref="EnvmapScheduler.FirstCaptureFrameMs"/> (60 fps), and back to
	/// <see cref="EnvmapScheduler.FirstCaptureMinMs"/> while they're over, as a busy server's are.
	/// </summary>
	[TestMethod]
	public void FirstCapturesEarnMoreWhileFramesHaveRoom()
	{
		Assert.AreEqual( EnvmapScheduler.FirstCaptureBudgetMs, EnvmapScheduler.FrameBudget( inDrawing: true, firstCaptures: true ) );
		Assert.IsTrue( EnvmapScheduler.FirstCaptureMinMs > EnvmapScheduler.DrawingBudgetMs );
		Assert.IsTrue( EnvmapScheduler.FirstCaptureBudgetMs > EnvmapScheduler.FirstCaptureMinMs );

		var min = EnvmapScheduler.FirstCaptureMinMs;
		var max = EnvmapScheduler.FirstCaptureBudgetMs;

		// Light frames: it grows, frame by frame, to the most
		var budget = min;
		for ( int i = 0; i < 100; i++ ) budget = EnvmapScheduler.NextFirstCaptureBudget( budget, 1.5f, 5 );
		Assert.AreEqual( max, budget );

		// Frames over 60 fps's time, faces and all: back down to the least, never under it
		for ( int i = 0; i < 100; i++ ) budget = EnvmapScheduler.NextFirstCaptureBudget( budget, 1.5f, 30 );
		Assert.AreEqual( min, budget );

		// The usual budget when that's larger (just after a load), and no change before a frame's time is known
		Assert.AreEqual( 8, EnvmapScheduler.NextFirstCaptureBudget( min, 8, 30 ) );
		var between = (min + max) / 2;
		Assert.AreEqual( between, EnvmapScheduler.NextFirstCaptureBudget( between, 1.5f, 0 ) );

		// A frame right at the target keeps it
		Assert.AreEqual( between, EnvmapScheduler.NextFirstCaptureBudget( between, 1.5f, EnvmapScheduler.FirstCaptureFrameMs ), 0.001f );
	}

	/// <summary>
	/// Just after a loading screen goes, captures earn more time a frame: the load left every probe's bounces to capture, and
	/// the view settled seconds after native's while they trickled in at the usual budget (Construct: 2.4-4.3 s on bench-low).
	/// </summary>
	[TestMethod]
	public void CapturesEarnMoreJustAfterALoad()
	{
		var screenBefore = LoadingScreen.IsVisible;
		try
		{
			LoadingScreen.IsVisible = true;
			LoadingScreen.IsVisible = false;
			Assert.AreEqual( EnvmapScheduler.AfterLoadBudgetMs, EnvmapScheduler.FrameBudget( inDrawing: true ) );
			Assert.AreEqual( EnvmapScheduler.AfterLoadBudgetMs, EnvmapScheduler.FrameBudget( inDrawing: false ) );
			Assert.IsTrue( EnvmapScheduler.AfterLoadBudgetMs > EnvmapScheduler.DrawingBudgetMs );
		}
		finally
		{
			LoadingScreen.IsVisible = screenBefore;
		}
	}

	/// <summary>
	/// The scene's camera without a scene camera (not made yet, or already disposed) has nothing to see from: the scheduler
	/// captures in native's order rather than asking it for a frustum. Before, it threw every frame (Mouse Fishing).
	/// </summary>
	[TestMethod]
	public void CameraWithoutASceneCameraCapturesInNativeOrder()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var camera = scene.CreateObject().Components.Create<CameraComponent>();
		Assert.AreSame( camera, scene.Camera );

		// As a camera between being destroyed and leaving the scene's index has it, or one not awake yet
		var field = typeof( CameraComponent ).GetField( "sceneCamera", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance );
		camera.SceneCamera.Dispose();
		field.SetValue( camera, null );

		Probe( scene, new Vector3( 500, 0, 0 ) );
		new EnvmapScheduler( null ).Run( scene );
	}

	/// <summary>
	/// A world's renderer that counts what its cubemaps ask for: each time one asks for its cube, its settings were written.
	/// </summary>
	sealed class CubeRecorder : Sandbox.Rendering.ISceneWorldRender
	{
		public int CubesAsked;
		public Borealis.RenderWorld World { get; } = new();
		public bool OnDevice => false;
		public Borealis.GpuTexture Texture( Texture texture ) => null;
		public Borealis.GpuTexture TextureWhenRead( Texture texture, SceneObject waiting, Sandbox.Rendering.SceneObjectChange change ) => null;
		public Borealis.GpuTexture ProbeCube( SceneCubemap cubemap )
		{
			CubesAsked++;
			return null;
		}

		public void WriteMesh( SceneObject sceneObject, Borealis.MeshObject mesh, Sandbox.Rendering.SceneObjectChange change ) { }
		public Borealis.AggregateObject MakeAggregate( SceneObject sceneObject, out bool waiting )
		{
			waiting = false;
			return null;
		}

		public void WriteAggregate( SceneObject sceneObject, Borealis.AggregateObject aggregate, Sandbox.Rendering.SceneObjectChange change ) { }
		public void WriteInstances( SceneObject sceneObject, Borealis.InstancedMeshObject instances, Sandbox.Rendering.SceneObjectChange change ) { }
		public void WriteLighting( SceneObject sceneObject, Sandbox.Rendering.SceneObjectChange change ) { }
		public void Made( SceneObject sceneObject ) { }
		public void Deleted( SceneObject sceneObject ) { }
		public void Destroyed( SceneObject sceneObject ) { }
		public void Later( SceneObject sceneObject, Sandbox.Rendering.SceneObjectChange change ) { }
	}

	/// <summary>
	/// A probe's scene object writes its render object when its texture or settings change, as when a realtime probe makes its
	/// cube anew once a native tool draws. Before, only its creation did: the renderer kept the old cube, freed with the old
	/// texture, and the probe reflected black.
	/// </summary>
	[TestMethod]
	public void CubemapChangesReachTheRenderer()
	{
		typeof( ThreadSafe ).GetMethod( "MarkMainThread", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static ).Invoke( null, null );

		var world = new SceneWorld();
		var recorder = new CubeRecorder();
		world.Render = recorder;
		var cubemap = new SceneCubemap( world, null, BBox.FromPositionAndSize( 0, 200 ) );
		cubemap.RenderObject = cubemap.MakeRenderObject( recorder );
		recorder.World.Add( cubemap.RenderObject );

		cubemap.TintColor = Color.Red;
		Assert.AreEqual( Color.Red, ((Borealis.EnvMapObject)cubemap.RenderObject).Tint, "a setting" );

		var asked = recorder.CubesAsked;
		using var texture = Texture.CreateCube( 16, 16 ).WithUAVBinding().WithMips( 1 ).WithFormat( ImageFormat.RGBA16161616F ).Finish();
		cubemap.Texture = texture;
		Assert.IsTrue( recorder.CubesAsked > asked, "its texture" );

		world.Render = null;
		cubemap.Delete();
		world.Delete();
	}
}
