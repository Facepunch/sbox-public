using NativeEngine;
using Sandbox.Engine;
using Sandbox.Engine.Settings;
using Sandbox.Rendering;

namespace Sandbox;

/// <summary>
/// Represents a camera and holds render hooks. This camera can be used to draw tool windows and scene panels.
/// </summary>
[Expose]
public sealed partial class SceneCamera : IDisposable, IManagedCamera, Rendering.IStageContents
{
	// View-specific render state is owned by the scene renderer.
	private readonly Lazy<Cmaa2Renderer> _cmaa2Renderer = new( () => new Cmaa2Renderer(), isThreadSafe: true );

	/// <summary>
	/// This is a c++ object with a ton of useful shit.
	/// Don't access it directly because it might be dirty.
	/// </summary>
	CFrustum _frustum;

	internal Matrix ProjectionMatrix => Frustum.GetProj();

	/// <summary>
	/// World to projection matrix using the reverse-Z projection (matches the rendered depth buffer:
	/// far plane = 0, near plane = 1), transposed for row-vector use with <see cref="Matrix.Transform(Vector4)"/>.
	/// <para>
	/// The engine's native matrices are column-vector (GPU <c>mul( M, v )</c>) while
	/// <see cref="Matrix.Transform(Vector4)"/> is row-vector (<c>v · M</c>), so we hand back the transpose.
	/// Transform a homogeneous world point — <c>matrix.Transform( new Vector4( pos, 1 ) )</c> — to get its
	/// reverse-Z clip-space coordinate (before the perspective divide).
	/// </para>
	/// </summary>
	internal Matrix ReverseZViewProjectionMatrix => Frustum.GetReverseZViewProjTranspose();

	/// <summary>
	/// Returns the normalized screen coverage (0-1) of a sphere at the given origin and radius.
	/// </summary>
	internal float ComputeScreenSize( Vector3 origin, float radius ) => Frustum.ComputeScreenSize( origin, radius );

	/// <summary>
	/// Returns the screen width in pixels of a sphere at the given origin and radius.
	/// </summary>
	internal float ComputeScreenSizeInPixels( Vector3 origin, float radius ) => Frustum.ComputeScreenSize( origin, radius ) * Size.x;

	public RenderAttributes Attributes { get; }

	/// <summary>
	/// The name of this camera.. for debugging purposes.
	/// </summary>
	public string Name { get; set; }

	/// <summary>
	/// Scene objects with any of these tags won't be rendered by this camera.
	/// </summary>
	public ITagSet ExcludeTags { get; private set; } = new TokenBasedTagSet();

	/// <summary>
	/// Only scene objects with one of these tags will be rendered by this camera.
	/// </summary>
	public ITagSet RenderTags { get; private set; } = new TokenBasedTagSet();

	/// <summary>
	/// Keep hidden! CommandBuffers only!!
	/// </summary>
	internal Action<Rendering.Stage, SceneCamera> OnRenderStageHook;

	/// <summary>
	/// The command list registrations the camera component that prepared this camera copied onto it for its frame
	/// (<c>CameraComponent.TakeCommandLists</c>), which its stage hooks read.
	/// </summary>
	internal object TakenCommandLists;

	/// <summary>
	/// Whether this camera is being drawn once (<see cref="RenderToBitmap"/>), not every frame: its command lists and stage
	/// events wait for pipelines they ask for rather than skipping their draws while workers make them, as nothing draws them again.
	/// </summary>
	internal bool RendersOnce;

	/// <summary>
	/// Queries and runs the camera component's independent effects ahead of their normal stage.
	/// </summary>
	internal Func<Rendering.Stage, PostProcessQueue, bool> HasEarlyPostProcessHook;
	internal Action<Rendering.Stage, PostProcessQueue> RenderEarlyPostProcessHook;

	/// <summary>
	/// Whether something at <paramref name="stage"/> can run early on <paramref name="queue"/>
	/// (<see cref="BasePostProcess.EarlyQueue"/>).
	/// </summary>
	internal bool HasEarlyPostProcess( Rendering.Stage stage, PostProcessQueue queue ) => HasEarlyPostProcessHook?.Invoke( stage, queue ) ?? false;

	/// <summary>
	/// The tonemap and the first run after post processing the output copy can draw, from the camera component's post
	/// processing (<see cref="PostProcessLayers.DeferTonemap"/>, <see cref="PostProcessLayers.OutputRun"/>), for a view's
	/// <see cref="Rendering.StagePlan"/>.
	/// </summary>
	internal Func<SceneCamera, bool, PostProcessLayer> DeferTonemapHook;
	internal Func<bool, PostProcessLayer> OutputRunHook;

	/// <summary>
	/// The plan of the view this camera is drawing on this thread (set by the renderer around the view's steps): what its
	/// stages skip because the output copy draws it. Null outside a view's drawing.
	/// </summary>
	internal Rendering.StagePlan StagePlan { get; set; }

	/// <summary>
	/// The effects the output copy draws with the uber post shader, their parameters merged into <paramref name="into"/>
	/// (none: a plain copy): what <paramref name="plan"/> gave it.
	/// </summary>
	internal static UberPostEffect OutputPostProcess( Rendering.StagePlan plan, RenderAttributes into ) => PostProcessLayers.OutputPostProcess( plan, into );

	/// <summary>What the camera component's drawing at a stage reads (<see cref="Rendering.StageInputs"/>).</summary>
	internal Func<SceneCamera, Rendering.Stage, Rendering.StagePlan, Rendering.StageInputs> InputsAtHook;

	/// <summary>
	/// Whether the camera component has command lists at a stage.
	/// </summary>
	internal Func<SceneCamera, Rendering.Stage, bool> HasCommandListsHook;

	/// <summary>
	/// Whether command lists run at <paramref name="stage"/> (<see cref="CameraComponent.AddCommandList"/>), which can draw
	/// into the frame's colour there.
	/// </summary>
	internal bool HasCommandLists( Rendering.Stage stage ) => HasCommandListsHook?.Invoke( this, stage ) ?? false;

	/// <summary>
	/// Whether the camera component's stage hook would draw nothing at a stage, having left done what running it would.
	/// </summary>
	internal Func<SceneCamera, Rendering.Stage, bool> TrySkipStageHook;

	/// <summary>
	/// Whether <paramref name="stage"/>'s hook (<see cref="OnRenderStageHook"/>) can go unrun this frame: there's none, or
	/// nothing would draw there (and what running it leaves done is done). A stage hook set without this one always runs.
	/// For the stages drawn inside the scene's frame, whose hook is all that runs there.
	/// </summary>
	internal bool TrySkipStage( Rendering.Stage stage ) => OnRenderStageHook is null || (TrySkipStageHook?.Invoke( this, stage ) ?? false);

	/// <summary>Whether the camera component's stage hook may draw at a stage (no side effects).</summary>
	internal Func<SceneCamera, Rendering.Stage, Rendering.StagePlan, bool> MayDrawAtHook;

	/// <summary>
	/// Whether <paramref name="stage"/>'s hook may draw this frame, asked as the frame is planned: false when there's none or
	/// nothing would draw there. A stage hook set without this one may always draw. For the stages drawn inside the scene's frame.
	/// </summary>
	internal bool MayDrawAt( Rendering.Stage stage ) => OnRenderStageHook is not null && (MayDrawAtHook?.Invoke( this, stage, null ) ?? true);

	// What the camera's own events draw at a stage, beside its stage hook (OnRenderStage)
	bool EventsDrawAt( Rendering.Stage stage ) => stage switch
	{
		Rendering.Stage.EarlyUI => OnRenderUIBeforePostProcess is not null,
		Rendering.Stage.UI => OnRenderUI is not null,
		Rendering.Stage.AfterPostProcess => OnRenderOverlay is not null,
		_ => false,
	};

	// More than the camera component's own stage hook: something else (a volume's probe updater) added to it
	bool SharedStageHook => OnRenderStageHook is { } hook && hook.HasSingleTarget == false;

	/// <summary>
	/// Whether anything may draw at <paramref name="stage"/> in the view <paramref name="plan"/> is of: its stage hook (what the
	/// plan's output copy took left out), and the camera's UI and overlay events. For the view's plan (<see cref="Rendering.IStageContents"/>).
	/// </summary>
	bool Rendering.IStageContents.DrawsAt( Rendering.Stage stage, Rendering.StagePlan plan )
		=> EventsDrawAt( stage ) || SharedStageHook || (OnRenderStageHook is not null && (MayDrawAtHook?.Invoke( this, stage, plan ) ?? true));

	/// <summary>
	/// What the drawing at <paramref name="stage"/> reads: what the camera component's lists and effects record, the UI's
	/// backdrop filters the frame's colour, and anything that can't be told (overlays, a shared stage hook) all of it.
	/// </summary>
	Rendering.StageInputs Rendering.IStageContents.InputsAt( Rendering.Stage stage, Rendering.StagePlan plan )
	{
		var inputs = OnRenderStageHook is null ? Rendering.StageInputs.None : InputsAtHook?.Invoke( this, stage, plan ) ?? Rendering.StageInputs.Unknown;
		if ( SharedStageHook ) inputs |= Rendering.StageInputs.Unknown;
		if ( EventsDrawAt( stage ) ) inputs |= stage == Rendering.Stage.AfterPostProcess ? Rendering.StageInputs.Unknown : Rendering.StageInputs.Color;
		return inputs;
	}

	static readonly Rendering.Stage[] AllStages = [Rendering.Stage.AfterDepthPrepass, Rendering.Stage.AfterOpaque, Rendering.Stage.AfterSkybox, Rendering.Stage.AfterTransparent,
		Rendering.Stage.AfterViewmodel, Rendering.Stage.EarlyUI, Rendering.Stage.BeforePostProcess, Rendering.Stage.Tonemapping, Rendering.Stage.AfterPostProcess,
		Rendering.Stage.UI, Rendering.Stage.AfterUI];

	/// <summary>
	/// Whether anything the camera draws at any stage this frame reads the sun's shadow maps away from the surfaces its depth
	/// holds (<see cref="Rendering.StageInputs.SunShadows"/>: a command list's or post process's blit or dispatch of a shader that
	/// declares it), asked as Borealis plans the view, before its receiver masks: they then keep every caster for it.
	/// </summary>
	internal bool ReadsSunShadowsOffSurfaces => DrawsWith( Rendering.StageInputs.SunShadows );

	/// <summary>
	/// Whether anything the camera draws at any stage this frame uses a material that tests or writes stencil
	/// (<see cref="Rendering.StageInputs.Stencil"/>), asked as Borealis plans the view: its depth then has a stencil.
	/// </summary>
	internal bool NeedsStencil => DrawsWith( Rendering.StageInputs.Stencil );

	bool DrawsWith( Rendering.StageInputs inputs )
	{
		Rendering.IStageContents contents = this;
		foreach ( var stage in AllStages )
		{
			if ( contents.DrawsAt( stage, null ) && (contents.InputsAt( stage, null ) & inputs) != 0 ) return true;
		}

		return false;
	}

	PostProcessLayer Rendering.IStageContents.DeferredTonemap( bool allowed ) => DeferTonemapHook?.Invoke( this, allowed );

	PostProcessLayer Rendering.IStageContents.OutputRun( bool allowed ) => OutputRunHook?.Invoke( allowed );

	/// <summary>
	/// Whether the camera component's post processing this frame reads its motion.
	/// </summary>
	internal Func<bool> ReadsMotionVectorsHook;

	/// <summary>
	/// Whether the camera's post processing reads its motion this frame (<c>Motion::Get</c>: motion blur), so the renderer
	/// resolves objects' own motion for it.
	/// </summary>
	internal bool ReadsMotionVectors => ReadsMotionVectorsHook?.Invoke() ?? false;

	/// <summary>
	/// Run what <see cref="HasEarlyPostProcess"/> found, inside a <see cref="Graphics"/> block on the selected queue. The stage then
	/// skips it.
	/// </summary>
	internal void RenderEarlyPostProcess( Rendering.Stage stage, PostProcessQueue queue ) => RenderEarlyPostProcessHook?.Invoke( stage, queue );

	/// <summary>
	/// Compatibility property. This callback is not invoked; register an after-transparent command list instead.
	/// </summary>
	[Obsolete( "Use CameraComponent.AddCommandList at Stage.AfterTransparent." )]
	public Action OnRenderTransparent { get; set; }

	internal Action OnRenderOverlay { get; set; }

	internal Action OnRenderUI { get; set; }

	/// <summary>
	/// Called before post processing, for UI that wants bloom and color grading applied to it.
	/// </summary>
	internal Action OnRenderUIBeforePostProcess { get; set; }

	/// <summary>
	/// The size of the screen. Allows us to work out aspect ratio.
	/// For now will get updated automatically on render.
	/// </summary>
	public Vector2 Size
	{
		get => _size;
		set
		{
			if ( _size == value )
				return;

			_size = value;
			FrustumDirty = true;
		}
	}

	Vector2 _size = new Vector2( 512, 512 );

	/// <summary>
	/// Control volumetric fog parameters, expect this to take 1-2ms of your GPU frame time.
	/// </summary>
	public VolumetricFogParameters VolumetricFog { get; init; } = new();

	/// <summary>
	/// Control fog based on an image.
	/// </summary>
	public CubemapFogController CubemapFog { get; init; } = new();

	/// <summary>
	/// Camera-local fog resolved from Fog components. Null preserves the legacy gradient and
	/// cubemap fog. A disabled setup with full weight explicitly clears those fog layers.
	/// CameraComponent refreshes this value during rendering setup; use its Fog components
	/// for persistent settings or ViewSetup.Fog for an individual capture override.
	/// </summary>
	public FogSetup? Fog { get; set; }

	internal bool DisableFog { get; set; }

	/// <summary>
	/// Choose this view's fog without changing the camera or world. Explicit capture settings
	/// take precedence, including legacy gradient overrides authored before camera-local fog.
	/// </summary>
	internal FogSetup? ResolveFog( in ViewSetup setup )
	{
		if ( DisableFog )
			return setup.Fog ?? new FogSetup { Enabled = false };

		if ( !CanInheritFog( setup ) )
			return setup.Fog;

		return Fog;
	}

	internal FogSetup? ResolveFogForSkybox( in ViewSetup setup ) => ResolveFogForSkybox( setup, World?.GetRenderingSkybox() );

	internal FogSetup? ResolveFogForSkybox( in ViewSetup setup, SceneSkybox3D skybox )
		=> !DisableFog && CanInheritFog( setup ) ? skybox?.ResolveFog( this ) ?? Fog : ResolveFog( setup );

	// ViewSetup.EnablePostprocessing controls fullscreen effects only. The camera's switch
	// disables inherited camera fog, and explicit legacy captures keep their own fog settings.
	bool CanInheritFog( in ViewSetup setup ) =>
		!setup.Fog.HasValue && !setup.GradientFog.HasValue && EnablePostProcessing;

	/// <summary>
	/// Define the rotations for each of the 6 cube faces (right, left, up, down, front, back)
	/// </summary>
	internal static readonly Rotation[] CubeRotations =
	{
		Rotation.LookAt(Vector3.Backward, Vector3.Right), // Negative Z face
		Rotation.LookAt(Vector3.Forward, Vector3.Right),  // Positive Z face
		Rotation.LookAt(Vector3.Right, Vector3.Up),       // Positive X face
		Rotation.LookAt(Vector3.Left, Vector3.Down),      // Negative X face
		Rotation.LookAt(Vector3.Down, Vector3.Right),     // Negative Y face
		Rotation.LookAt(Vector3.Up, Vector3.Right)        // Positive Y face
	};

	public SceneCamera( string name = "Unnamed" )
	{
		Attributes = new RenderAttributes();
		Name = name;
		InitCommon();
	}

	~SceneCamera()
	{
		Dispose( disposing: false );
	}

	private bool disposedValue;

	private void Dispose( bool disposing )
	{
		if ( !disposedValue )
		{
			if ( _frustum.IsValid )
			{
				_frustum.Delete();
				_frustum = default;
			}

			if ( _cmaa2Renderer.IsValueCreated )
				EngineLoop.DisposeAtFrameEnd( _cmaa2Renderer.Value );

			// Release what our RenderAttributes hold now. Without this, it survives until
			// the RenderAttributes finalizer runs which may be after the
			// resource system has already reported leaks.
			// Not from our finalizer: the attributes can outlive the camera, and clearing them there frees their
			// native values on the finalizer thread while another thread may be reading them. Attributes nobody
			// holds are finalized with the camera: they let go of their textures and queue their native side's delete.
			if ( disposing ) Attributes?.Clear();

			// What a renderer keeps for this camera's views. A finalizer can't touch it: the renderer sweeps collected cameras itself
			if ( disposing && ThreadSafe.IsMainThread ) SceneRenderer.Forget( this );

			disposedValue = true;
		}
	}

	/// <summary>
	/// Whether <see cref="Dispose()"/> has run.
	/// </summary>
	internal bool IsDisposed => disposedValue;

	public void Dispose()
	{
		Dispose( disposing: true );
		GC.SuppressFinalize( this );
	}


	internal int _cameraId;

	/// <summary>Whether the camera requests screen-space reflections for its views.</summary>
	internal bool EnableScreenSpaceReflections { get; set; }

	/// <summary>
	/// False for cameras that shouldn't trace reflections, like a <see cref="UI.ScenePanel"/>'s: UI previews are often drawn
	/// once, so have no history to trace against, and their transparent backgrounds reflect as black.
	/// </summary>
	internal bool WantsScreenSpaceReflections { get; set; } = true;

	/// <summary>
	/// Whether the camera's views trace screen-space reflections: it requests them, wants them, and the graphics settings
	/// leave them on.
	/// </summary>
	internal bool TracesScreenSpaceReflections => EnableScreenSpaceReflections && WantsScreenSpaceReflections && ScreenSpaceReflectionsPass.IsEnabled;

	internal void InitCommon()
	{
		_cameraId = (this as IManagedCamera).AllocateCameraId();

		// TODO: lets expose these as properties
		Attributes.Set( "renderOpaque", true );
		Attributes.Set( "renderTranslucent", true );
		Attributes.Set( "directLighting", true );
		Attributes.Set( "indirectLighting", true );
		Attributes.Set( "renderSun", true );
		Attributes.Set( "drawShadows", true );
		Attributes.Set( "ParticleLighting", ParticleLightingSystem.Unlit );

		FieldOfView = 70.0f;

		Tonemap = new TonemapSystem();
		Bloom = new BloomAccessor( this );
	}

	CFrustum Frustum
	{
		get
		{
			if ( !_frustum.IsValid )
			{
				_frustum = CFrustum.Create();
				FrustumDirty = true;
			}

			if ( FrustumDirty )
			{
				if ( Size.y <= 0.0f )
					Size = new Vector2( 1, 1 );

				var aspect = Size.x / Size.y;

				if ( Ortho )
				{
					float orthoWidth = Size.x * (OrthoHeight / Size.y);
					_frustum.InitOrthoCamera( Position, Angles, ZNear, ZFar, orthoWidth, OrthoHeight );
				}
				else
				{
					_frustum.InitCamera( Position, Angles, ZNear, ZFar, FieldOfView, aspect );
					_frustum.SetCameraWidthHeight( Size.x, Size.y );
				}

				FrustumDirty = false;
			}

			return _frustum;
		}
	}

	bool FrustumDirty { get; set; } = true;



	public override string ToString() => $"SceneCamera:{Name}";

	HashSet<SceneWorld> _worlds = new HashSet<SceneWorld>();
	SceneWorld _world;

	/// <summary>
	/// The world we're going to render.
	/// </summary>
	public SceneWorld World //PaintDay: MainWorld?
	{
		get => _world;
		set
		{
			if ( _world == value ) return;

			_worlds?.Remove( _world );

			_world = value;

			if ( _world.IsValid() )
			{
				_worlds?.Add( _world );
			}
		}
	}

	/// <summary>
	/// Your camera can render multiple worlds.
	/// </summary>
	public HashSet<SceneWorld> Worlds => _worlds;

	/// <summary>
	/// Worlds holding debug drawing and editor gizmos. Views render them unless
	/// <see cref="ViewSetup.EnableDebugOverlays"/> is false, which renders the game only.
	/// </summary>
	internal HashSet<SceneWorld> DebugWorlds { get; } = new();

	Transform _transform = new Transform();

	/// <summary>
	/// The position of the scene's camera.
	/// </summary>
	public Vector3 Position
	{
		get => _transform.Position;
		set
		{
			if ( _transform.Position.Equals( value ) ) return;
			_transform.Position = value;
			FrustumDirty = true;
		}
	}

	/// <summary>
	/// The rotation of the scene's camera.
	/// </summary>
	public Rotation Rotation
	{
		get => _transform.Rotation;
		set
		{
			if ( _transform.Rotation.Equals( value ) ) return;
			_transform.Rotation = value;
			FrustumDirty = true;
		}
	}

	/// <summary>
	/// The rotation of the scene's camera.
	/// </summary>
	public Angles Angles
	{
		get => _transform.Rotation;

		set
		{
			Rotation = value;
		}
	}

	float _fov = 90;
	bool _verticalFov;

	/// <summary>
	/// The horizontal field of view of the Camera in degrees.
	/// </summary>
	public float FieldOfView
	{
		get => FieldOfViewForAspect( Size.y > 0 ? Size.x / Size.y : 1 );
		set => SetFieldOfView( value, vertical: false );
	}

	internal float FieldOfViewForAspect( float aspect ) => _verticalFov && aspect > 0
		? Screen.CreateVerticalFieldOfView( _fov, aspect )
		: _fov;

	internal void SetFieldOfView( float value, bool vertical )
	{
		if ( _fov == value && _verticalFov == vertical ) return;
		_fov = value;
		_verticalFov = vertical;
		FrustumDirty = true;
	}

	float _zfar = 100000;

	// Only the perspective projection extends to infinity. Frustum corners, picking and lighting need a finite ZFar.
	internal bool InfiniteFarPlane { get; set; }

	/// <summary>
	/// The camera's zFar distance. This is the furthest distance this camera will be able to render.
	/// This value totally depends on the game you're making. Shorter the better, sensible ranges would be
	/// between about 1000 and 30000, but if you want it to be further out you can balance that out by making
	/// znear larger.
	/// </summary>
	public float ZFar
	{
		get => _zfar;
		set
		{
			if ( _zfar == value ) return;
			_zfar = value;
			FrustumDirty = true;
		}
	}

	float _znear = 1;

	/// <summary>
	/// The camera's zNear distance. This is the closest distance this camera will be able to render.
	/// A good value for this is about 5. Below 5 and particularly below 1 you're going to start to see
	/// a lot of artifacts like z-fighting.
	/// </summary>
	public float ZNear
	{
		get => _znear;
		set
		{
			if ( _znear == value ) return;
			_znear = value;
			FrustumDirty = true;
		}
	}

	bool _ortho;

	/// <summary>
	/// Whether to use orthographic projection.
	/// </summary>
	public bool Ortho
	{
		get => _ortho;
		set
		{
			if ( _ortho == value ) return;
			_ortho = value;
			FrustumDirty = true;
		}
	}

	/// <summary>
	/// Height of the ortho when <see cref="Ortho"/> is enabled.
	/// </summary>
	public float OrthoHeight
	{
		get => Attributes.GetFloat( "cam.orthoHeight" );
		set
		{
			if ( OrthoHeight == value ) return;
			Attributes.Set( "cam.orthoHeight", value );
			FrustumDirty = true;
		}
	}

	/// <summary>
	/// Render this camera using a different render mode
	/// </summary>
	public SceneCameraDebugMode DebugMode
	{
		get => (SceneCameraDebugMode)Attributes.GetInt( "ToolsVisMode" );
		set => Attributes.Set( "ToolsVisMode", (int)value );
	}

	/// <summary>
	/// Render this camera using a wireframe view.
	/// </summary>
	public bool WireframeMode
	{
		get => Attributes.GetInt( "Wireframe" ) >= 1;
		set => Attributes.Set( "Wireframe", value ? 1 : 0 );
	}

	/// <summary>
	/// What kind of clearing should we do before we begin?
	/// </summary>
	public ClearFlags ClearFlags { get; set; } = ClearFlags.All;

	private Rect rect = new Rect( Vector2.Zero, Vector2.One );

	/// <summary>
	/// The rect of the screen to render to. This is normalized, between 0 and 1.
	/// </summary>
	public Rect Rect
	{
		get => rect;
		set
		{
			var newRect = value;
			newRect.Left = newRect.Left.Clamp( 0, 1 );
			newRect.Top = newRect.Top.Clamp( 0, 1 );

			rect = newRect;
		}
	}

	/// <summary>
	/// Color the scene camera clears the render target to.
	/// </summary>
	public Color BackgroundColor { get; set; }

	/// <summary>
	/// The color of the ambient light. Set it to black for no ambient light, alpha is used for lerping between IBL and constant color.
	/// </summary>
	public Color AmbientLightColor
	{
		get;
		set;
	} = Color.Transparent;

	/// <summary>
	/// Enable or disable anti-aliasing for this render.
	/// </summary>
	public bool AntiAliasing
	{
		get => Attributes.GetInt( "msaa", 4 ) == 4;
		set => Attributes.Set( "msaa", value ? 4 : 0 ); //  4 = RENDER_MULTISAMPLE_8X
	}

	/// <summary>
	/// Render without anti-aliasing: no MSAA, CMAA2 or temporal upscaling. The player's render resolution and FSR1 still apply.
	/// </summary>
	internal bool DisableAntiAliasing
	{
		get => Attributes.GetBool( "disableAntiAliasing" );
		set => Attributes.Set( "disableAntiAliasing", value );
	}

	/// <summary>
	/// Toggle all post processing effects for this camera. The default is on.
	/// </summary>
	public bool EnablePostProcessing { get; set; } = true;

	/// <summary>
	/// Should this camera render engine overlays, you'd only want this on the main camera.
	/// </summary>
	internal bool EnableEngineOverlays { get; set; } = false;

	/// <summary>
	/// Whether the UI stage layer should be created for this camera render.
	/// When false, the native pipeline will skip the UI layer entirely.
	/// </summary>
	internal bool RenderUI { get; set; } = true;

	/// <summary>
	/// Render as a tools view (<c>SVF_TOOL_VIEW</c>), as native's tools render theirs: tools materials draw in the pipeline's
	/// ToolsUtil layers. Off by default, as every camera has been.
	/// </summary>
	internal bool ToolsView { get; set; }

	private static readonly WeakReference<SceneCamera> _recordingCamera = new( null );

	/// <summary>
	/// The camera currently used for video/screenshot recording.
	/// </summary>
	internal static SceneCamera RecordingCamera
	{
		get => _recordingCamera.TryGetTarget( out var cam ) ? cam : null;
		set => _recordingCamera.SetTarget( value );
	}

	internal bool IsRecordingCamera => RecordingCamera == this;

	/// <summary>
	/// The HMD eye that this camera is targeting.
	/// Use <see cref="StereoTargetEye.None"/> for the user's monitor (i.e. the companion window).
	/// </summary>
	public StereoTargetEye TargetEye { get; set; } = StereoTargetEye.None;

	/// <summary>
	/// Set this to false if you don't want the stereo renderer to submit this camera's texture to the compositor.
	/// This option isn't considered if <see cref="TargetEye"/> is <see cref="StereoTargetEye.None"/>.
	/// </summary>
	public bool WantsStereoSubmit { get; set; } = false;

	/// <summary>
	/// Enable or disable direct lighting
	/// </summary>
	public bool EnableDirectLighting
	{
		get => Attributes.GetBool( "directLighting" );
		set => Attributes.Set( "directLighting", value );
	}

	/// <summary>
	/// Enable or disable indirect lighting
	/// </summary>
	public bool EnableIndirectLighting
	{
		get => Attributes.GetBool( "indirectLighting" );
		set => Attributes.Set( "indirectLighting", value );
	}

	/// <summary>
	/// This camera only draws UI - skip the scene rendering pipeline entirely and put the UI
	/// straight onto its target. For a window that is nothing but panels, which is what a
	/// launcher window is: the pipeline's passes and render targets are all for a scene that
	/// isn't there.
	/// </summary>
	internal bool UIOnly { get; set; }

	static readonly ProfileScope CpuPreRender = new( "Camera.PreRender" );

	/// <summary>
	/// Should be called before a render
	/// </summary>
	internal void OnPreRender( Vector2 size )
	{
		using var cpu = CpuPreRender.Start();
		Size = size;
	}

	void IManagedCamera.OnRenderStage( Rendering.Stage renderStage )
	{
		if ( renderStage == Rendering.Stage.BeforePostProcess )
			ApplyAntiAliasing();

		switch ( renderStage )
		{
			case Rendering.Stage.EarlyUI:
				{
					if ( RenderUI )
						OnRenderUIBeforePostProcess?.Invoke();
					break;
				}
			case Rendering.Stage.UI:
				{
					OnRenderUI?.Invoke();
					break;
				}

			case Rendering.Stage.AfterPostProcess:
				{
					OnRenderOverlay?.Invoke();
					break;
				}

		}

		// new stuff is commandlist based, so is total thread safe
		OnRenderStageHook?.InvokeWithWarning( renderStage, this );

		// A visibility ids view with no ids to show says so, over the frame
		if ( renderStage == Rendering.Stage.AfterUI )
			DebugOverlay.ToolsVisualization.DrawIdsViewNotice();

		if ( renderStage == Rendering.Stage.AfterUI && IsRecordingCamera && Application.IsEditor && !Game.IsPlaying )
		{
			ScreenCaptureUtility.CaptureFrame();
			ScreenCaptureUtility.DrawRecordingBorder();
		}
	}

	/// <summary>
	/// CMAA2 filters a camera's own frames. Cube faces, child views and reflections draw without it.
	/// </summary>
	/// <summary>
	/// The frame entering post processing is one colour: the renderer drew nothing into it (an empty scene) and nothing drew
	/// over it since. Set by the renderer around the frame's steps. Anti-aliasing finds no edges in it, so it's skipped.
	/// </summary>
	internal bool FrameUniform { get; set; }

	void ApplyAntiAliasing()
	{
		// Nothing to smooth; what it keeps stays for the next frame that draws
		if ( FrameUniform ) return;

		if ( !DisableAntiAliasing && !Graphics.IsCapture && RenderSettings.Instance.AntiAliasMode == AntiAliasMode.Cmaa2
			&& Graphics.ToolsVisMode == (int)SceneCameraDebugMode.Normal )
		{
			_cmaa2Renderer.Value.Render();
			return;
		}

		if ( _cmaa2Renderer.IsValueCreated )
			_cmaa2Renderer.Value.ReleaseResources();
	}

	/// <summary>
	/// Given a pixel rect return a frustum on the current camera.
	/// </summary>
	public Frustum GetFrustum( Rect pixelRect ) => GetFrustum( pixelRect, Size );

	/// <summary>
	/// Given a pixel rect return a frustum on the current camera. Pass in 1 to ScreenSize to use normalized screen coords.
	/// </summary>
	public Frustum GetFrustum( Rect pixelRect, Vector3 screenSize )
	{
		if ( Ortho )
		{
			var min = Vector2.Min( pixelRect.TopLeft, pixelRect.BottomRight );
			var max = Vector2.Max( pixelRect.TopLeft, pixelRect.BottomRight );

			return Sandbox.Frustum.FromOrtho( min, max, screenSize, Position, Rotation, OrthoHeight, ZNear, ZFar );
		}
		else
		{
			var c1 = pixelRect.TopLeft;
			var c2 = pixelRect.BottomRight;

			var tl = GetRay( new Vector2( MathF.Min( c1.x, c2.x ), MathF.Min( c1.y, c2.y ) ), screenSize );
			var tr = GetRay( new Vector2( MathF.Max( c1.x, c2.x ), MathF.Min( c1.y, c2.y ) ), screenSize );
			var bl = GetRay( new Vector2( MathF.Min( c1.x, c2.x ), MathF.Max( c1.y, c2.y ) ), screenSize );
			var br = GetRay( new Vector2( MathF.Max( c1.x, c2.x ), MathF.Max( c1.y, c2.y ) ), screenSize );

			return Sandbox.Frustum.FromCorners( tl, tr, br, bl, ZNear, ZFar );
		}
	}

	/// <summary>
	/// Given a cursor position get a scene aiming ray.
	/// </summary>
	public Ray GetRay( Vector3 cursorPosition ) => GetRay( cursorPosition, Size );

	/// <summary>
	/// Given a cursor position get a scene aiming ray.
	/// </summary>
	public Ray GetRay( Vector2 cursorPosition, Vector3 screenSize )
	{
		if ( screenSize.x <= 0.0f || screenSize.y <= 0.0f )
			return new Ray( Position, Rotation.Forward );

		if ( !Ortho )
		{
			var aspect = screenSize.x / screenSize.y;
			var posNormalized = new Vector2( (2.0f * cursorPosition.x / screenSize.x) - 1, (2.0f * cursorPosition.y / screenSize.y) - 1 ) * -1.0f;

			float halfWidth = MathF.Tan( FieldOfViewForAspect( aspect ) * MathF.PI / 360.0f );
			float halfHeight = halfWidth / aspect;

			var ray = new Vector3( 1.0f, posNormalized.x / (1.0f / halfWidth), posNormalized.y / (1.0f / halfHeight) ) * Rotation;
			return new Ray( Position, ray.Normal );
		}
		else
		{
			var screenX = cursorPosition.x;
			var screenY = cursorPosition.y;
			var halfScreenHeight = OrthoHeight / 2f;
			var halfScreenWidth = halfScreenHeight * screenSize.x / screenSize.y;
			var orthoX = (2f * screenX / screenSize.x - 1f) * halfScreenWidth;
			var orthoY = (1f - 2f * screenY / screenSize.y) * halfScreenHeight;
			var forward = Rotation.Forward;

			return new Ray
			{
				Position = Position + Rotation.Right * orthoX + Rotation.Up * orthoY + forward * ZNear,
				Forward = forward
			};
		}
	}

	/// <summary>
	/// Convert from world coords to screen coords. The results for x and y will be from 0 to <see cref="Size"/>.
	/// </summary>
	public Vector2 ToScreen( Vector3 world )
	{
		Frustum.WorldToView( world, out var result );

		result.x = result.x.Remap( -1, 1, 0, Size.x );
		result.y = result.y.Remap( -1, 1, Size.y, 0 );

		return result;
	}

	/// <summary>
	/// Convert from world coords to screen coords. The results for x and y will be from 0 to <see cref="Size"/>.
	/// </summary>
	public bool ToScreen( Vector3 world, out Vector2 screen )
	{
		var v = ToScreenWithDirection( world );
		screen = new Vector2( v.x, v.y ) * Size;
		return v.z > 0.0f;
	}

	/// <summary>
	/// Convert from world coords to normal screen corrds. The results will be between 0 and 1
	/// </summary>
	public Vector2 ToScreenNormal( Vector3 world )
	{
		Frustum.WorldToView( world, out var result );

		result.x = result.x.Remap( -1, 1, 0, 1 );
		result.y = result.y.Remap( -1, 1, 1, 0 );

		return result;
	}

	/// <summary>
	/// Convert from world coords to screen coords but the Z component stores whether this vector
	/// is behind the screen (&lt;0) or in front of it (&gt;0). The X and Y components are normalized
	/// from 0 to 1.
	/// </summary>
	/// <param name="world"></param>
	/// <returns></returns>
	internal Vector3 ToScreenWithDirection( Vector3 world )
	{
		var behind = Frustum.ScreenTransform( world, out var result );

		if ( !Ortho )
		{
			result.x = (result.x + 1f) / 2f;
			result.y = ((result.y * -1f) + 1f) / 2f;
			result.z = behind ? -1f : 1f;
		}
		else
		{
			result.x = (result.x + 1f) / 2f;
			result.y = (1f - result.y) / 2f;

			if ( result.x <= 0f || result.x >= 1f || result.y <= 0f || result.y >= 1f )
				result.z = -1f;
			else
				result.z = 1f;
		}

		return result;
	}

	/// <summary>
	/// Convert from screen coords to world coords on the near frustum plane.
	/// </summary>
	public Vector3 ToWorld( Vector2 screen )
	{
		screen.x = screen.x.Remap( 0, Size.x, -1, 1 );
		screen.y = screen.y.Remap( Size.y, 0, -1, 1 );

		Frustum.ViewToWorld( screen, out var result );

		return result;
	}

	/// <summary>
	/// The view a camera renders into its swap chain: keyed to the camera, as native keys a view's history (<c>ViewUniqueId</c>).
	/// </summary>
	internal ViewSetup MainView => new() { ViewHash = HashCode.Combine( this ) };

	// Every scene render ends in one of these. They render through the frame's renderer
	// (SceneRenderer.Current); tools that need native's pass it by name.

	internal void AddToRenderList( SwapChainHandle_t swapChain, Vector2? size ) => AddToRenderList( SceneRenderer.Current, swapChain, size );

	internal void AddToRenderList( ISceneRenderer renderer, SwapChainHandle_t swapChain, Vector2? size ) => renderer.Render( this, swapChain, size, MainView );

	internal void RenderToTexture( Texture texture, Vector2? size, in ViewSetup config ) => ChildRenderer.RenderToTexture( this, texture, size, config );

	/// <summary>
	/// Submit a view into colour and optional depth textures, as a child of the frame being drawn when there is one, and copy
	/// its resolved projection and viewport for whatever samples it.
	/// </summary>
	internal bool RenderToTexture( Texture target, Texture depthTarget, in ViewSetup config, out ViewData viewData )
		=> ChildRenderer.RenderToTexture( this, target, depthTarget, config, out viewData );

	/// <summary>
	/// What renders a view into a texture: this frame's renderer, which renders one asked for inside a frame of its own as a
	/// child view of it (a command list's <c>DrawView</c>, water's refraction).
	/// </summary>
	static ISceneRenderer ChildRenderer => SceneRenderer.Current;

	internal void RenderToBitmap( Bitmap bitmap, in ViewSetup config = default )
	{
		var once = RendersOnce;
		RendersOnce = true;
		try
		{
			SceneRenderer.Current.RenderToBitmap( this, bitmap, config );
		}
		finally
		{
			RendersOnce = once;
		}
	}

	internal void WarmupBitmapRender( Bitmap bitmap, Vector2 size, in ViewSetup config = default )
	{
		var once = RendersOnce;
		RendersOnce = true;
		try
		{
			SceneRenderer.Current.WarmupBitmapRender( this, bitmap, size, config );
		}
		finally
		{
			RendersOnce = once;
		}
	}

	internal Task<bool> StartRenderToBitmapAsync( Bitmap bitmap, in ViewSetup config = default, Vector2? renderSize = null, bool skipReadbackIfIncomplete = false, System.Threading.CancellationToken cancellation = default )
	{
		var once = RendersOnce;
		RendersOnce = true;
		try
		{
			return SceneRenderer.Current.StartRenderToBitmapAsync( this, bitmap, config, renderSize, skipReadbackIfIncomplete, cancellation );
		}
		finally
		{
			RendersOnce = once;
		}
	}

	/// <summary>
	/// Renders the scene from the camera position to a cube texture, capturing all 6 directions.
	/// </summary>
	internal void RenderToCubeTexture( Texture texture, in ViewSetup config = default, CubemapRendering.GGXFilterType? filter = null ) => SceneRenderer.Current.RenderToCube( this, texture, config, filter );

	/// <summary>
	/// Allows specifying a custom projection matrix for this camera
	/// </summary>
	public Matrix? CustomProjectionMatrix { get; set; }
}

/// <summary>
/// Flags for clearing a RT before rendering a scene using a SceneCamera
/// </summary>
[Flags, Expose]
public enum ClearFlags
{
	None = 0x00,

	[Icon( "palette" )]
	[Description( "The color buffer (the stuff you can see)" )]
	Color = 0xFF,

	[Icon( "table_rows" )]
	[Description( "The depth buffer" )]
	Depth = 0x100,

	[Icon( "interests" )]
	[Description( "The stencil" )]
	Stencil = 0x200,

	All = Color | Depth | Stencil
}

[Expose]
public enum SceneCameraDebugMode
{
	[Title( "Lit" ), Icon( "image" )]
	Normal = 0,

	[Title( "Full Bright" ), Icon( "lightbulb" )]
	FullBright = 1,

	[Title( "World-Space Normals" ), Icon( "shuffle" )]
	NormalMap = 21,

	[Title( "Albedo" ), Icon( "palette" )]
	Albedo = 10,

	[Title( "Roughness" ), Icon( "texture" )]
	Roughness = 12,

	[Title( "Diffuse" ), Icon( "cloud" )]
	Diffuse = 2,

	[Title( "Reflect" ), Icon( "flare" )]
	Reflect = 3,

	[Title( "Transmission" ), Icon( "deblur" )]
	Transmission = 4,

	[Title( "UV Maps" ), Icon( "gradient" )]
	ShowUV = 6,

	[Title( "Shader IDs" ), Icon( "sell" )]
	ShaderIDColor = 16,
	[Title( "Light Count" ), Icon( "lightbulb_circle" )]
	LightCount = 7,

	[Title( "Clustered Light Culling" ), Icon( "scatter_plot" )]
	ClusteredLightCulling = 50,

	[Title( "Quad Overdraw" ), Icon( "signal_cellular_null" )]
	QuadOverdraw = 100,
	[Title( "Overdraw" ), Icon( "layers" )]
	Overdraw = 101,
	[Title( "Ambient Occlusion" ), Icon( "radio_button_checked" )]
	AmbientOcclusion = 14,
	[Title( "Motion Vectors" ), Icon( "animation" )]
	MotionVectors = 102,
	[Title( "Visibility Triangles" ), Icon( "change_history" )]
	VisibilityTriangles = 110,
	[Title( "Visibility Instances" ), Icon( "category" )]
	VisibilityInstances = 111,
	[Title( "Visibility Draws" ), Icon( "view_in_ar" )]
	VisibilityDraws = 112,
}
