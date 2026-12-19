using NativeEngine;
using System.Threading;
using ObjectFlags = Sandbox.Rendering.SceneObjectFlags;

namespace Sandbox.Rendering;

/// <summary>
/// A game's own custom objects (<see cref="SceneCustomObject.RenderSceneObject"/> overrides and <see cref="SceneCustomObject.RenderOverride"/>s)
/// drawn on the render thread without running game code there (docs/reference/borealis-render-thread.md): in the extract,
/// on the main thread, each one a drawn camera sees runs its drawing once per layer kind it draws in (opaque or
/// translucent, the depth prepass, shadows, the overlay), with <see cref="Graphics"/> set up as that camera's view and
/// recording (<see cref="Graphics.RecordingScope"/>, <see cref="RecordingRenderBackend"/>) instead of drawing. Where the
/// frame draws the object, on the render thread, the recording for the view's camera and the layer's kind is replayed
/// (<see cref="Draws"/>).
/// </summary>
/// <remarks>
/// <para>
/// Which kinds an object draws in for a camera, and in which of the camera's views (its slots), comes from its flags and from
/// the frames that drew it. A slot is for one view of its camera (its view hash and cube face): the camera's own view, a planar
/// reflection or a water refraction drawn with it each have their own recording, made with what that view's block was when it
/// last drew. A frame that asks for a recording that isn't there (a view the extract doesn't know, a kind it didn't predict)
/// draws nothing, said once per object type, and the next extract records it; only an object whose drawing is the same from
/// every view (<see cref="SceneCustomObject.ViewIndependent"/>) replays another view's recording of the same kind instead. A custom
/// object new to the extract has its first frame drawn on the main thread, which runs its drawing as before and teaches
/// the extract its slots. Shadow kinds are recorded without a frustum test (shadow views see what the camera doesn't),
/// and so are views that aren't a drawn camera's.
/// </para>
/// <para>
/// The extract runs after the main thread has joined the render thread (<c>EngineLoop.OnClientOutput</c>), so the render
/// world is the main thread's while it runs (lighting reads its probe volumes), and a recording replayed in one frame is
/// recorded again only after that frame is drawn.
/// </para>
/// </remarks>
internal static class GameDrawExtract
{
	/// <summary>Record game custom objects in the extract; off (<c>BOREALIS_CUSTOMEXTRACT=0</c>), frames with one draw on the main thread.</summary>
	internal static bool Enabled { get; set; }

	static GameDrawExtract()
	{
		Enabled = System.Environment.GetEnvironmentVariable( "BOREALIS_CUSTOMEXTRACT" ) != "0";
	}

	/// <summary>What a recording's view answers a game's drawing with: what its block was when the slot last drew.</summary>
	internal struct ViewFacts
	{
		public bool Known;
		public RenderViewport Viewport;
		public bool PostProcessEnabled;
		public int ToolsVisMode;
		public int CubeFace;
		public bool IsCapture;
		public Texture DepthTexture;
		public Texture ColorTexture;
		public ImageFormat ColorFormat;
		public MultisampleAmount Msaa;
		public Borealis.RenderWorld LightingWorld;
		public ulong LightingSubWorlds;

		/// <summary>
		/// The view's camera (its frustum's origin, angles and projection), which the recording's view is set up from: a
		/// reflection's is mirrored, a cube face's turned to it. Not for shadows, recorded from the camera.
		/// </summary>
		public bool HasCamera;
		public Vector3 CameraPosition;
		public Angles CameraAngles;
		public float ZNear, ZFar, FieldOfView, Aspect;
		public bool Orthographic;
	}

	/// <summary>A custom object's drawing for one camera (its attributes, the root view's host) and one layer kind.</summary>
	internal sealed class Slot
	{
		public RenderAttributes Camera;
		public SceneLayerType Layer;
		public bool Overlay;
		public readonly DrawRecording Recording = new();
		public long RecordedFrame = -1;
		public ViewFacts Facts;

		/// <summary>
		/// Whether a frame drew it in a view, which it's then for (<see cref="ViewHash"/>, <see cref="CubeFace"/>). A slot
		/// predicted from the flags is for the camera's own view, which takes it the first time it asks.
		/// </summary>
		public bool ViewKnown;
		public int ViewHash;
		public int Instance;
		public int CubeFace = -1;

		/// <summary>The camera's own view's hash (<c>SceneCamera.MainView</c>), set as the extract records for it.</summary>
		public int MainHash;

		/// <summary>Whether it's for the camera's own view (or not yet for any): a view drawn with the camera's own projection.</summary>
		public bool IsMainView => !ViewKnown || (CubeFace < 0 && Instance == 0 && (ViewHash == 0 || ViewHash == MainHash));

		/// <summary>Whether a frame asked for it (not only predicted from the flags): recorded even when its world isn't the camera's.</summary>
		public bool Asked;

		/// <summary>The extract whose frame last asked for it.</summary>
		public long LastAsked = -1;

		/// <summary>
		/// Whether a frame asked for it lately: then it's recorded though the object is outside the camera's frustum (a shadow
		/// cast into view, a reflection), for longer for shadows, whose views come and go with the lights.
		/// </summary>
		public bool AskedLately( long now ) => LastAsked >= now - (Layer == SceneLayerType.Shadow ? 30 : 2);
	}

	/// <summary>A custom object's slots, kept on it (<see cref="SceneCustomObject.DrawSlots"/>).</summary>
	internal sealed class Slots
	{
		public readonly List<Slot> List = new();

		/// <summary>Whether a frame drawn on the main thread has run its drawing, so its slots are known.</summary>
		public bool Learned;

		/// <summary>The extract whose frame drew it on the main thread to learn its slots, or 0.</summary>
		public long LearnFrame;
	}

	// The extracts so far: a slot's recording replays only in the frame of the extract that recorded it
	static long frame;

	// Whether this frame's game custom objects are all recorded, and why not
	static bool covers;
	static string notCovered;

	// The objects with slots, and the game-drawn objects gathered this extract
	static readonly List<SceneCustomObject> tracked = new();
	static readonly List<SceneCustomObject> gathered = new();

	// The drawn cameras' keys this frame: a slot for another key is a view the extract doesn't know
	static readonly List<RenderAttributes> drawnKeys = new();

	static RecordingRenderBackend backend;
	static RecordingFrameView view;

	// What the frame being drawn is drawing a custom object for: the camera's key, and whether it's the overlay
	[ThreadStatic] static RenderAttributes drawingFor;
	[ThreadStatic] static int drawingView;
	[ThreadStatic] static int drawingInstance;
	[ThreadStatic] static int drawingFace;
	[ThreadStatic] static bool drawingOverlay;

	// Whether the frame drawn on the main thread now teaches slots (the window's inline frames)
	static bool learning;

	static long recorded, replays, misses, fallbacks, syncPoints;
	static readonly HashSet<string> syncSites = new();

	static readonly Sandbox.Diagnostics.PerformanceStats.Timings ExtractTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis custom object extract" );

	/// <summary>Drawings recorded in extracts so far.</summary>
	internal static long Recorded => Interlocked.Read( ref recorded );

	/// <summary>Recordings replayed where a frame drew a custom object.</summary>
	internal static long Replays => Interlocked.Read( ref replays );

	/// <summary>Draws of a custom object on the render thread with no recording to replay: nothing drawn, recorded next extract.</summary>
	internal static long Misses => Interlocked.Read( ref misses );

	/// <summary>Draws of a view-independent object that replayed the same kind's recording for another view (one the extract doesn't know).</summary>
	internal static long Fallbacks => Interlocked.Read( ref fallbacks );

	/// <summary>Synchronous readbacks a game's drawing made while recorded: each waits for the GPU on the main thread.</summary>
	internal static long SyncPoints => Interlocked.Read( ref syncPoints );

	/// <summary>Whether a drawing is being recorded on this thread.</summary>
	internal static bool IsRecording => Graphics.Recording is not null;

	/// <summary>What the view drawings are recorded with answers between drawings: nothing of the last slot's.</summary>
	internal static ViewFacts ViewFactsBetweenDrawings => view?.Facts ?? default;

	/// <summary>
	/// Whether this frame's game custom objects need no main thread: all recorded by its extract (or none). Null when they
	/// do, with why (<see cref="RenderSync.GameDrawsInFrame"/>).
	/// </summary>
	internal static string NotCovered => covers ? null : notCovered ?? "a custom object drawn by game code";

	/// <summary>A new frame: nothing it draws is covered until its extract records it.</summary>
	internal static void BeginFrame()
	{
		covers = false;
		notCovered = null;
	}

	/// <summary>The window's frame draws on the main thread from now (<paramref name="value"/>) or no longer: it teaches slots.</summary>
	internal static void Learning( bool value ) => learning = value && Enabled;

	/// <summary>A synchronous readback in a recorded drawing: counted, each call site logged once.</summary>
	internal static void CountSyncPoint( string what )
	{
		Interlocked.Increment( ref syncPoints );
		var site = new System.Diagnostics.StackTrace( 2, false ).ToString();
		lock ( syncSites )
		{
			if ( !syncSites.Add( site ) ) return;
		}

		Log.Info( $"A custom object's drawing read back ({what}) while recorded in the extract: a sync point, at {site}" );
	}

	/// <summary>
	/// The extract's part for game custom objects, on the main thread after the cameras are prepared (<paramref name="cameras"/>,
	/// in order) and the render thread has drawn the last frame: last frame's recordings are let go, then, when the frame may
	/// draw on the render thread (<paramref name="record"/>), each game custom object a camera draws is recorded for it, kind
	/// by kind. Afterwards <see cref="NotCovered"/> says whether the frame
	/// may draw on the render thread. Each camera's drawings run in its own scene's scope, as a camera drawn on the main
	/// thread runs them (<see cref="CameraComponent.DrawToRenderList"/>): <see cref="Time"/> is that scene's, not the engine's
	/// real time.
	/// </summary>
	internal static void Extract( List<CameraComponent> cameras, bool record )
	{
		sceneCameras.Clear();
		cameraScenes.Clear();
		foreach ( var camera in cameras )
		{
			if ( !camera.IsValid() || camera.SceneCamera is not { } sceneCamera ) continue;
			sceneCameras.Add( sceneCamera );
			cameraScenes.Add( camera.Scene );
		}

		try
		{
			Extract( sceneCameras, cameraScenes, record );
		}
		finally
		{
			sceneCameras.Clear();
			cameraScenes.Clear();
		}
	}

	static readonly List<SceneCamera> sceneCameras = new();

	// The scene each of sceneCameras belongs to, by index: its drawings run in that scene's scope
	static readonly List<Scene> cameraScenes = new();

	/// <summary><see cref="Extract(List{CameraComponent}, bool)"/> for the scene cameras the frame draws, in order, with no scene's scope.</summary>
	internal static void Extract( List<SceneCamera> cameras, bool record ) => Extract( cameras, null, record );

	// The scene of the camera at index, if known (null: no scope)
	static Scene SceneOf( List<Scene> scenes, int index ) => scenes is not null && index < scenes.Count ? scenes[index] : null;

	static void Extract( List<SceneCamera> cameras, List<Scene> scenes, bool record )
	{
		ThreadSafe.AssertIsMainThread();
		frame++;
		Retire();
		covers = false;
		notCovered = null;
		if ( !Enabled || !record ) return;

		SceneCustomObject.CopyGameDrawn( gathered );
		if ( gathered.Count == 0 )
		{
			covers = true;
			return;
		}

		using var timing = ExtractTiming.Scope();
		try
		{
			drawnKeys.Clear();
			foreach ( var camera in cameras ) drawnKeys.Add( camera.Attributes );

			// An object a camera draws for the first time draws on the main thread this frame, teaching its slots
			var learn = false;
			foreach ( var custom in gathered )
			{
				if ( custom.DrawSlots is null )
				{
					custom.DrawSlots = new Slots();
					tracked.Add( custom );
				}

				var slots = custom.DrawSlots;
				if ( slots.Learned ) continue;
				if ( slots.LearnFrame > 0 && slots.LearnFrame < frame )
				{
					slots.Learned = true;
					continue;
				}

				if ( !DrawnByAny( cameras, custom ) ) continue;
				slots.LearnFrame = frame;
				learn = true;
			}

			if ( learn )
			{
				notCovered = "a new custom object";
				return;
			}

			backend ??= new RecordingRenderBackend();
			view ??= new RecordingFrameView();

			// Each view's recording, its cost in a zone of its own, in its camera's scene's scope
			for ( int i = 0; i < cameras.Count; i++ )
			{
				using ( global::Borealis.Zones.CustomExtract.Start() )
				using ( new ScenePushScope( SceneOf( scenes, i ) ) )
					RecordFor( cameras[i] );
			}

			// Views the extract doesn't know (a reflection's, a nested camera's) that asked: recorded from the first camera
			if ( cameras.Count > 0 )
			{
				using ( new ScenePushScope( SceneOf( scenes, 0 ) ) )
					RecordUnknownViews( cameras[0] );
			}
			covers = true;
		}
		finally
		{
			gathered.Clear();
		}
	}

	/// <summary>Let go of what the last extract recorded, and of the objects gone.</summary>
	static void Retire()
	{
		for ( int i = tracked.Count - 1; i >= 0; i-- )
		{
			var custom = tracked[i];
			var slots = custom.DrawSlots;
			var gone = !custom.IsValid() || slots is null;
			if ( slots is not null )
			{
				foreach ( var slot in slots.List )
				{
					if ( slot.RecordedFrame < 0 ) continue;
					slot.Recording.Clear();
					slot.RecordedFrame = -1;
				}
			}

			if ( !gone ) continue;
			custom.DrawSlots = null;
			tracked[i] = tracked[^1];
			tracked.RemoveAt( tracked.Count - 1 );
		}
	}

	static bool DrawnByAny( List<SceneCamera> cameras, SceneCustomObject custom )
	{
		foreach ( var camera in cameras )
		{
			if ( DrawnBy( camera, custom ) ) return true;
		}

		return false;
	}

	// Whether the camera draws the object's world
	static bool DrawnBy( SceneCamera camera, SceneObject custom )
	{
		var world = custom.World;
		if ( world is null ) return false;
		return camera.World == world || (camera.Worlds?.Contains( world ) ?? false);
	}

	static void RecordFor( SceneCamera camera )
	{
		var key = camera.Attributes;
		var mainHash = camera.MainView.ViewHash;
		SetCamera( view.Frustum, camera );
		var frustum = Graphics.FrustumOf( view.Frustum );

		foreach ( var custom in gathered )
		{
			var slots = custom.DrawSlots;
			var drawn = DrawnBy( camera, custom );
			if ( drawn ) Predict( slots, key, mainHash, custom.CurrentFlags );

			// Infinite bounds (a custom object's until it sets its own) are always in view
			var bounds = custom.WorldBounds;
			var inView = bounds.Mins.x <= -float.MaxValue || frustum.IsInside( bounds, true );
			var list = slots.List;
			for ( int i = list.Count - 1; i >= 0; i-- )
			{
				var slot = list[i];
				if ( slot.Camera != key ) continue;
				slot.MainHash = mainHash;

				// Another of the camera's views (a reflection) no frame has asked for in a while is forgotten
				if ( !slot.IsMainView && slot.LastAsked < frame - 60 )
				{
					list.RemoveAt( i );
					continue;
				}

				if ( slot.RecordedFrame == frame ) continue;
				if ( !drawn && !slot.Asked ) continue;
				if ( !inView && !slot.AskedLately( frame ) ) continue;
				Record( slot, custom, camera );
			}
		}
	}

	static void RecordUnknownViews( SceneCamera first )
	{
		SetCamera( view.Frustum, first );
		foreach ( var custom in gathered )
		{
			var slots = custom.DrawSlots.List;
			for ( int i = slots.Count - 1; i >= 0; i-- )
			{
				var slot = slots[i];
				if ( slot.RecordedFrame == frame || drawnKeys.Contains( slot.Camera ) ) continue;

				// A view no frame has asked for in a while (a camera gone) is forgotten
				if ( slot.LastAsked < frame - 60 )
				{
					slots.RemoveAt( i );
					continue;
				}

				Record( slot, custom, first );
			}
		}
	}

	// The slots the object's flags say it draws in for a camera's own view, if it has none for it yet: one a frame drew in the
	// camera's own view counts whatever target that view went into (the window, a capture's texture: its Instance), and is
	// told by this extract's hash, which the slot only takes after this
	static void Predict( Slots slots, RenderAttributes key, int mainHash, ObjectFlags flags )
	{
		foreach ( var slot in slots.List )
		{
			if ( slot.Camera != key ) continue;
			if ( !slot.ViewKnown || slot.CubeFace < 0 && (slot.ViewHash == 0 || slot.ViewHash == mainHash) ) return;
		}

		if ( (flags & ObjectFlags.IsOpaque) != 0 ) slots.List.Add( new Slot { Camera = key, Layer = SceneLayerType.Opaque, MainHash = mainHash } );
		if ( (flags & ObjectFlags.IsTranslucent) != 0 ) slots.List.Add( new Slot { Camera = key, Layer = SceneLayerType.Translucent, MainHash = mainHash } );
		if ( (flags & ObjectFlags.CastShadows) == ObjectFlags.CastShadows ) slots.List.Add( new Slot { Camera = key, Layer = SceneLayerType.Shadow, MainHash = mainHash } );
	}

	// An orthographic view's camera at its own position and angles, the camera's projection (a frustum has no getter for its size)
	static void SetCamera( CFrustum frustum, SceneCamera camera, Vector3 position, Angles angles )
	{
		var size = camera.Size;
		var aspect = size.y > 0 ? size.x / size.y : 1;
		frustum.InitOrthoCamera( position, angles, camera.ZNear, camera.ZFar, camera.OrthoHeight * aspect, camera.OrthoHeight );
	}

	static void SetCamera( CFrustum frustum, SceneCamera camera )
	{
		var size = camera.Size;
		var aspect = size.y > 0 ? size.x / size.y : 1;
		if ( camera.Ortho ) frustum.InitOrthoCamera( camera.Position, camera.Rotation.Angles(), camera.ZNear, camera.ZFar, camera.OrthoHeight * aspect, camera.OrthoHeight );
		else frustum.InitCamera( camera.Position, camera.Rotation.Angles(), camera.ZNear, camera.ZFar, camera.FieldOfView, aspect );
	}

	// What a slot's view says before it has drawn.
	static ViewFacts Defaults( SceneCamera camera ) => new()
	{
		Viewport = new RenderViewport( new Rect( 0, 0, camera.Size.x, camera.Size.y ), 0, 1 ),
		PostProcessEnabled = camera.EnablePostProcessing,
		CubeFace = -1,
		ColorFormat = ImageFormat.RGBA16161616F,
	};

	static void Record( Slot slot, SceneCustomObject custom, SceneCamera camera )
	{
		var recording = slot.Recording;
		var facts = slot.Facts.Known ? slot.Facts : Defaults( camera );

		// Drawn from the view it's for: what the drawing reads of the camera (Graphics.CameraPosition, the frustum) is that view's
		if ( facts.HasCamera && !facts.Orthographic ) view.Frustum.InitCamera( facts.CameraPosition, facts.CameraAngles, facts.ZNear, facts.ZFar, facts.FieldOfView, facts.Aspect );
		else if ( facts.HasCamera ) SetCamera( view.Frustum, camera, facts.CameraPosition, facts.CameraAngles );
		else SetCamera( view.Frustum, camera );
		view.Into = recording;
		view.Facts = facts;
		backend.Begin( recording, facts.Viewport );
		try
		{
			using var scope = Graphics.RecordingScope.Create( backend, view, recording, slot.Layer, facts.ColorFormat, facts.Msaa );
			custom.RecordInternal();
		}
		finally
		{
			backend.End();
			view.Into = null;
			// The view is kept between extracts: its facts name the slot's lighting world and targets, which would keep a closed
			// game's render world, and through its objects its scene, alive
			view.Facts = default;
		}

		slot.RecordedFrame = frame;
		recorded++;
	}

	/// <summary>
	/// Around a custom object's drawing in a frame: the camera it's drawn for (the root view's host), which of the camera's
	/// views (its view hash; 0 for shadows, which are the camera's whichever view drew them) and whether it's the camera's
	/// overlay, which pick the recording a game custom object replays (<see cref="Draws"/>).
	/// </summary>
	/// <paramref name="instance"/> tells captures with one hash apart (their destinations), <paramref name="cubeFace"/> a cube
	/// capture's faces (<c>RenderView.HostViewInstance</c>, <c>HostCubeFace</c>).
	internal static DrawingScope DrawingFor( RenderAttributes camera, int viewHash, bool overlay, int instance = 0, int cubeFace = -1 )
	{
		var scope = new DrawingScope( drawingFor, drawingView, drawingInstance, drawingFace, drawingOverlay );
		drawingFor = camera;
		drawingView = viewHash;
		drawingInstance = instance;
		drawingFace = cubeFace;
		drawingOverlay = overlay;
		return scope;
	}

	internal readonly ref struct DrawingScope( RenderAttributes camera, int viewHash, int instance, int cubeFace, bool overlay )
	{
		public void Dispose()
		{
			drawingFor = camera;
			drawingView = viewHash;
			drawingInstance = instance;
			drawingFace = cubeFace;
			drawingOverlay = overlay;
		}
	}

	/// <summary>
	/// Draw a game custom object where a frame draws it, if it's done here: on the render thread its recording for this view
	/// and layer replays (or nothing draws, with none: a miss, said once per object type), and true; elsewhere false, and the
	/// caller runs its drawing (a frame on the main thread teaching its slots). Game code never runs on the render thread.
	/// </summary>
	internal static bool Draws( SceneCustomObject custom )
	{
		if ( !RenderSync.OnRenderThread )
		{
			if ( learning && drawingFor is not null ) Ask( custom, out _ );
			return false;
		}

		var exact = Ask( custom, out var other );
		var slot = exact is { RecordedFrame: var at } && at == frame ? exact : custom.ViewIndependent ? other : null;
		if ( slot is null )
		{
			Missed( custom );
			return true;
		}

		if ( slot != exact ) Interlocked.Increment( ref fallbacks );
		Interlocked.Increment( ref replays );
		slot.Recording.Replay();
		return true;
	}

	// The slot for this view and layer (made if there's none, and learned from the block it's drawn in), and another view's
	// slot of the same kind recorded this frame
	static Slot Ask( SceneCustomObject custom, out Slot other )
	{
		other = null;
		var slots = custom.DrawSlots;
		if ( slots is null ) return null;

		var key = drawingFor;
		var layer = Graphics.LayerType;
		var overlay = drawingOverlay;
		var shadow = layer == SceneLayerType.Shadow;
		var hash = shadow ? 0 : drawingView;
		var instance = shadow ? 0 : drawingInstance;
		var face = shadow ? -1 : drawingFace >= 0 ? drawingFace : Graphics.CurrentView is BorealisVulkanView gpu ? gpu.CubeFace : -1;
		Slot exact = null, unclaimed = null;
		foreach ( var slot in slots.List )
		{
			if ( slot.Layer != layer || slot.Overlay != overlay ) continue;
			if ( slot.Camera == key )
			{
				// Shadows are recorded once for the camera, without a frustum: one slot whichever view drew them
				if ( shadow || slot.ViewKnown && slot.ViewHash == hash && slot.Instance == instance && slot.CubeFace == face )
				{
					exact = slot;
					continue;
				}

				// A slot predicted for the camera's own view is taken by it
				if ( !slot.ViewKnown && unclaimed is null && face < 0 && (hash == 0 || hash == slot.MainHash) )
				{
					unclaimed = slot;
					continue;
				}
			}

			if ( slot.RecordedFrame == frame ) other ??= slot;
		}

		if ( exact is null && unclaimed is not null )
		{
			exact = unclaimed;
			exact.ViewKnown = true;
			exact.ViewHash = hash;
			exact.Instance = instance;
			exact.CubeFace = face;
		}

		if ( exact is null && key is not null )
		{
			exact = new Slot { Camera = key, Layer = layer, Overlay = overlay, ViewKnown = true, ViewHash = hash, Instance = instance, CubeFace = face };
			slots.List.Add( exact );
		}

		if ( exact is not null )
		{
			exact.Asked = true;
			exact.LastAsked = frame;
			Learn( ref exact.Facts, shadow, face );
		}

		return exact;
	}

	// Object types said, by name: a Type would keep an unloaded game's assembly alive
	static readonly HashSet<string> warnedMisses = new();

	// A draw with no recording for its view: nothing drawn this frame, recorded from the next. Said once per object type, with
	// the view, so a missing effect on the render thread can be traced (r_custom_extract counts them)
	internal static void Missed( SceneCustomObject custom )
	{
		Interlocked.Increment( ref misses );
		var type = custom.GetType();
		var name = type.FullName ?? type.Name;
		lock ( warnedMisses )
		{
			if ( !warnedMisses.Add( name ) ) return;
		}

		Log.Warning( $"A {type.Name} drew nothing in a view its drawing wasn't recorded for ({Graphics.LayerType}{(drawingOverlay ? " overlay" : "")}, view {drawingView:x8}{(drawingInstance != 0 ? $" capture {drawingInstance:x8}" : "")}{(drawingFace >= 0 ? $" face {drawingFace}" : "")}): its drawing runs on the main thread for the views the frame draws, and this one is recorded from the next frame. r_custom_extract counts these." );
	}

	// What the block the object is drawn in says, for its next recording's view
	static void Learn( ref ViewFacts facts, bool shadow, int face )
	{
		facts.Known = true;
		facts.Viewport = Graphics.Backend.GetViewport();
		facts.ColorFormat = Graphics.IdealColorFormat;
		facts.Msaa = Graphics.IdealMsaaLevel;

		// The view's own camera, which its recording is drawn from (a reflection's mirrored position, a cube face's turn)
		facts.HasCamera = !shadow && Graphics.CurrentView is not null;
		if ( facts.HasCamera )
		{
			var frustum = Graphics.ViewFrustum;
			facts.CameraPosition = frustum.GetCameraPosition();
			facts.CameraAngles = frustum.GetCameraAngles();
			facts.ZNear = frustum.GetCameraNearPlane();
			facts.ZFar = frustum.GetCameraFarPlane();
			facts.FieldOfView = frustum.GetCameraFOV();
			facts.Aspect = frustum.GetCameraAspect();
			facts.Orthographic = frustum.IsOrthographic();
		}

		if ( Graphics.CurrentView is not BorealisVulkanView gpu ) return;

		Graphics.IFrameView frameView = gpu;
		facts.PostProcessEnabled = gpu.PostProcessEnabled;
		facts.ToolsVisMode = gpu.ToolsVisMode;
		facts.CubeFace = gpu.CubeFace;
		facts.IsCapture = frameView.IsCapture;
		facts.DepthTexture = frameView.DepthTexture;
		facts.ColorTexture = frameView.ColorTexture;
		facts.LightingWorld = gpu.LightingWorld;
		facts.LightingSubWorlds = gpu.LightingSubWorlds;

		// A cube face's custom draws run in a view of their own that doesn't know the face; the drawing does
		if ( face >= 0 )
		{
			facts.CubeFace = face;
			facts.IsCapture = true;
		}
	}

	/// <summary>Let go of every recording and slot, at shutdown or when the game goes.</summary>
	internal static void Shutdown()
	{
		Retire();
		foreach ( var custom in tracked ) custom.DrawSlots = null;
		tracked.Clear();
		lock ( warnedMisses ) warnedMisses.Clear();
		backend = null;
		view?.Dispose();
		view = null;
	}

	[ConCmd( "r_custom_extract", Help = "How game custom objects were drawn on the render thread: recordings made in the extract, replays, misses, fallbacks and sync points" )]
	internal static void Print()
	{
		Log.Info( $"Custom object extract {(Enabled ? "on" : "off")}: {Recorded} recorded, {Replays} replayed, {Fallbacks} from another camera, {Misses} missed, {SyncPoints} sync points; {tracked.Count} objects tracked; last frame {(covers ? "covered" : NotCovered)}" );
	}
}
