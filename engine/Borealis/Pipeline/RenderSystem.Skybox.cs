namespace Borealis;

/// <summary>
/// Renders the 3D skybox through a child system after <c>AfterOpaque</c> (<c>CRenderingPipelineStandard::Add3DSkyboxLayers</c>).
/// Shares the parent recorder and output; the skybox supplies the 2D sky.
/// </summary>
public sealed partial class RenderSystem
{
	/// <summary>
	/// Upper bound of skybox depth, starting at zero (<c>DEPTH_RANGE_3D_SKYBOX</c>).
	/// </summary>
	internal const float SkyboxMaxZ = MainWorldMinZ;

	static readonly uint SkyboxTag = new StringToken( "skybox" ).Value;
	static readonly StringToken SkyboxCombo = new( "D_SKYBOX" );

	/// <summary>
	/// Enable the world's 3D skybox. Defaults to true, matching <c>r_3d_skybox</c>.
	/// </summary>
	public bool Draw3DSkybox { get; set; } = true;

	/// <summary>
	/// Enable the 3D skybox depth prepass, matching <c>Skybox3DPipeline</c> and <c>r.skybox3d.depthprepass</c>.
	/// </summary>
	internal bool SkyboxDepthPrepass { get; set; } = true;

	/// <summary>
	/// Lazily created skybox system and view.
	/// </summary>
	RenderSystem skybox;
	RenderView skyboxView;

	/// <summary>
	/// Whether this system draws a 3D skybox for another, into the skybox's depth range.
	/// </summary>
	bool isSkybox;

	// The depth range this system's world draws into, within the viewport's
	float depthMin = MainWorldMinZ;
	float depthMax = 1;

	/// <summary>
	/// Viewport depth range for this world.
	/// </summary>
	internal float DepthMin => depthMin;
	internal float DepthMax => depthMax;

	/// <summary>
	/// Whether this system draws a 3D skybox for another.
	/// </summary>
	internal bool IsSkyboxSystem => isSkybox;

	/// <summary>
	/// Last skybox statistics, or null if no skybox rendered.
	/// </summary>
	internal RenderStats? SkyboxStats => lastDrewSkybox ? skybox.Stats : null;
	bool lastDrewSkybox;

	/// <summary>
	/// Skybox system for tests; null until first use.
	/// </summary>
	internal RenderSystem SkyboxSystem => skybox;

	/// <summary>
	/// Apply native's <c>skybox</c> tag filter (<c>Add2DSkyboxLayers</c>, <c>Add3DSkyboxLayers</c>).
	/// </summary>
	internal static bool ShowsSkies( RenderView view )
	{
		if ( view.RenderTags.Length > 0 && Array.IndexOf( view.RenderTags, SkyboxTag ) < 0 ) return false;
		return Array.IndexOf( view.ExcludeTags, SkyboxTag ) < 0;
	}

	/// <summary>
	/// Collect and prepare the skybox using the main view transformed into skybox space.
	/// </summary>
	void PrepareSkybox( RenderWorld world, RenderView view )
	{
		if ( !StartSkybox( world, view ) ) return;
		CollectSkybox();
		FinishSkybox( world, view );
	}

	// A 3D skybox system's frame (HostFrame): its view's, set on the thread drawing that view
	ulong skyboxFrame;

	// The skybox's collect and prepare on a worker, from BeginSkybox until EndSkybox
	JobHandle skyboxJob;
	bool skyboxBegun, skyboxStarted;
	RenderWorld skyboxWorld;

	/// <summary>
	/// Collect and prepare the skybox on a worker using its own world, view and renderer state.
	/// <see cref="Prepare(RenderWorld, RenderView)"/> joins it before attaching the skybox frame.
	/// </summary>
	void BeginSkybox( RenderWorld world, RenderView view )
	{
		if ( !ParallelRecording || JobDispatcher.MaxDegreeOfParallelism <= 1 ) return;

		skyboxBegun = true;
		skyboxStarted = StartSkybox( world, view );
		if ( !skyboxStarted ) return;

		skyboxJob = JobDispatcher.Begin( 1, this, static ( system, _ ) =>
		{
			using var rendering = RenderHost.Rendering( system.Host );
			using var zone = Zones.SkyboxCollect.Start();
			system.CollectSkybox();
		} );
	}

	/// <summary>Join the skybox's work begun by <see cref="BeginSkybox"/> and take it into the frame.</summary>
	void EndSkybox( RenderWorld world, RenderView view )
	{
		JoinSkybox();
		if ( skyboxStarted ) FinishSkybox( world, view );
		skyboxStarted = false;
	}

	/// <summary>Wait for the skybox's work if it's still begun: a frame that throws before its prepare joins it here.</summary>
	void JoinSkybox()
	{
		if ( !skyboxBegun ) return;
		skyboxBegun = false;
		var job = skyboxJob;
		skyboxJob = default;
		job.Join();
	}

	readonly ref struct SkyboxHeld( RenderSystem system )
	{
		public void Dispose()
		{
			system.JoinSkybox();
			system.skyboxStarted = false;

			// A frame that ended before its setup (a throw in collect or prepare) never reaches EndFrame; one left to finish
			// keeps the skybox's world rendering until it's finished
			if ( system.unfinished.World is null ) system.ReleaseSkyboxWorld();
		}
	}

	/// <summary>
	/// The skybox's world while this system's frame draws it: rendering (<see cref="RenderWorld.Rendering"/>) from its collect
	/// until the frame's recording is done (<see cref="EndFrame"/>), so a host waits to change its objects meanwhile, as it
	/// does for the frame's own world.
	/// </summary>
	RenderWorld skyboxRendering;

	void ReleaseSkyboxWorld()
	{
		if ( skyboxRendering is null ) return;
		skyboxRendering.Rendering--;
		skyboxRendering = null;
	}

	/// <summary>Whether the frame draws a 3D skybox, with its system and view ready to collect if so.</summary>
	bool StartSkybox( RenderWorld world, RenderView view )
	{
		frame.Skybox = null;
		lastDrewSkybox = false;
		skyboxWorld = null;
		var sky = world.Skybox3D;
		if ( isSkybox || !Draw3DSkybox || sky is null || sky.Scale <= 0 || !ShowsSkies( view ) ) return false;

		skybox ??= new RenderSystem( Host )
		{
			isSkybox = true,
			depthMin = 0,
			depthMax = SkyboxMaxZ,

			// Baked lighting needs no shadows (C3DSkyboxRenderer::Render); foliage still needs a prepass.
			Shadows = false,
			DepthPrepass = SkyboxDepthPrepass,
		};
		skybox.aggregates.Skybox = true;
		skybox.ParallelRecording = ParallelRecording;
		skybox.KeepsResidentLists = KeepsResidentLists;
		skybox.DrawSky = DrawSky;
		skybox.DepthPrepass = SkyboxDepthPrepass;

		skyboxView ??= new RenderView { Name = "3D Skybox" };
		FillSkyboxView( skyboxView, view, sky );
		skyboxView.Update();

		skybox.frame.Begin( sky.World, skyboxView, frame.Output, null );
		skybox.RenderNumber = RenderNumber;
		skybox.skyboxFrame = HostFrame;
		skyboxWorld = sky.World;
		ReleaseSkyboxWorld();
		skyboxRendering = sky.World;
		skyboxRendering.Rendering++;
		return true;
	}

	/// <summary>The skybox system's collect and prepare: only its own state, so it may run on a worker.</summary>
	void CollectSkybox()
	{
		var world = skyboxWorld;
		var stats = new RenderStats { Objects = world.Count };
		skybox.Collect( world, skyboxView, ref stats );
		skybox.Prepare( world, skyboxView );
		stats.Lights = skybox.lightBinner.Count;
		skybox.Stats = stats;
	}

	/// <summary>Take the prepared skybox into the frame, once this system's lights and fog are chosen.</summary>
	void FinishSkybox( RenderWorld world, RenderView view )
	{
		var sky = world.Skybox3D;

		// Inherit main-world ambient and scaled fog.
		var skyFrame = skybox.frame;
		skyFrame.Space = new ViewEnvironment.ViewSpace { Lighting = world.Lighting, Scale = sky.Scale, OffsetZ = sky.Origin.z, Fog = fog, FogView = view, Origin = sky.Origin };
		frame.Skybox = skyFrame;
		lastDrewSkybox = true;
	}

	/// <summary>Mixed into the main view's host hash for its 3D skybox view (<see cref="RenderView.HostViewHash"/>).</summary>
	internal const int SkyboxViewHash = 0x5b3d;

	/// <summary>
	/// Transform the camera into skybox space and disable screen-size culling, matching <c>CCameraRenderer::CreateView</c>.
	/// </summary>
	internal static void FillSkyboxView( RenderView into, RenderView main, Skybox3D sky )
	{
		var turn = sky.Rotation.Inverse;
		into.Position = sky.Origin + turn * main.Position / sky.Scale;
		into.Rotation = turn * main.Rotation;
		into.FieldOfView = main.FieldOfView;
		into.Orthographic = main.Orthographic;
		into.ToolsVisMode = main.ToolsVisMode;
		into.Wireframe = main.Wireframe;
		into.Capture = main.Capture;
		into.OrthoSize = main.OrthoSize;
		into.ZNear = main.ZNear;
		into.ZFar = main.ZFar;
		into.Viewport = main.Viewport;
		into.Jitter = main.Jitter;
		into.ClearColor = main.ClearColor;
		into.ToneMapScalar = main.ToneMapScalar;
		into.Fog = main.SkyboxFog ?? sky.Fog ?? main.Fog;
		into.CubemapFog = main.CubemapFog;
		into.SizeCullThreshold = 0;
		into.LodScale = main.LodScale;
		into.UpscaledSize = main.UpscaledSize;
		into.RefractionBlur = main.RefractionBlur;
		into.SimpleEnvMaps = main.SimpleEnvMaps;
		into.BloomObjects = main.BloomObjects;

		// The host's camera, and a view of it of its own: what the host draws in the skybox is the main view's camera's, but
		// isn't drawn from the main view's position
		into.HostView = main.HostView;
		into.HostViewHash = HashCode.Combine( main.HostViewHash, SkyboxViewHash );
		into.HostViewInstance = main.HostViewInstance;
		into.HostCubeFace = main.HostCubeFace;

		// Native's template frustum takes the main view's clip-space bounds but not its projection override
		// (UpdateFrustumFromViewSetup), and the skybox view the main view's ambient light, fog and render time
		// (CRenderingPipelineStandard::Add3DSkyboxLayers)
		into.ClipSpaceBounds = main.ClipSpaceBounds;
		into.AmbientLight = main.AmbientLight;
		into.GradientFog = main.GradientFog;
		into.Time = main.Time;
		into.Projection = ClippedSkyboxProjection( into, main, sky );
	}

	/// <summary>
	/// A clipped view's skybox projection: its own, made oblique at the main view's <see cref="RenderView.ClipPlane"/> taken into
	/// skybox space, so the skybox is clipped and culled where the world is (a planar refraction sees only what's beyond its
	/// surface). Null for other views, which keep native's template frustum.
	/// </summary>
	static Matrix? ClippedSkyboxProjection( RenderView into, RenderView main, Skybox3D sky )
	{
		if ( main.ClipPlane is not { } plane || main.Orthographic ) return null;

		var turn = sky.Rotation.Inverse;
		var clip = new Sandbox.Plane( sky.Origin + turn * plane.Position / sky.Scale, turn * plane.Normal );
		var aspect = into.Viewport.Width > 0 && into.Viewport.Height > 0 ? into.Viewport.Width / into.Viewport.Height : 1.0f;
		var projection = Matrix.CreateProjection( into.ZNear, into.ZFar, into.FieldOfView, aspect, into.ClipSpaceBounds );
		return Matrix.CreateObliqueProjection( new Transform( into.Position, into.Rotation ), clip, projection );
	}
}
