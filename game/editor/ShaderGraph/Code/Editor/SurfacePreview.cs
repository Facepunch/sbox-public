using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;
using Sandbox.Rendering;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SocketValues = System.Collections.Generic.Dictionary<(string Node, string Port), Editor.ShaderGraph.SurfaceCompiler.PreviewValue>;

namespace Editor.ShaderGraph;

/// <summary>Keep the last good material visible. Only the newest requested source can replace it.</summary>
internal sealed partial class SurfacePreview : IDisposable
{
	private ModelRenderer previewMesh;
	// Sky passes read view attributes. Surface and post-process previews bind per model.
	private RenderAttributes Attributes => previewMesh?.Attributes ?? Scene.RenderAttributes;
	private AmbientLight ambient;
	private DirectionalLight light;
	private SkyBox2D sky;
	// SkyBox2D checks asset metadata that in-memory shaders lack. Use its renderer directly.
	private SceneSkyBox previewSky;
	private ModelRenderer ground;
	public PreviewSceneSettings SceneSettings { get; }
	private long modelRequest;
	private bool showingPrimitive;
	private readonly Action<string> modelError;
	// Distance is relative to the model, so an asynchronous model load keeps the chosen zoom.
	internal readonly record struct Orbit( float Pitch, float Yaw, float? Zoom, float ModelYaw = 0 );
	private float modelYaw;
	internal bool HasModelRotation => modelYaw != 0;
	internal Orbit? OpeningOrbit { get; set; }
	private float? zoom;
	private float cameraDistance;
	private readonly Viewport viewport;
	// Thumbnails draw into separate panels but use the same materials as the main preview.
	private readonly Viewport materialHost;
	public Scene Scene { get; private set; }
	public CameraComponent Camera { get; private set; }
	private CommandList postProcess;
	private readonly CancellationTokenSource lifetime = new();
	private CancellationTokenSource activeRequest;
	private readonly Action<string, GraphDiagnostic> status;
	private Dictionary<(string Node, string Port), string> bindings;
	private Dictionary<string, SurfaceCompiler.FunctionSlots> functionBindings;
	private readonly HashSet<string> dependencies = new( StringComparer.OrdinalIgnoreCase );
	private readonly GraphDocument document;
	internal string FunctionPath { get; set; }
	private bool hasFunctionError;
	private PreviewMaterial displayed;
	private Material instance;
	private int materialRequest;
	internal bool ShowingMaterial => instance != null;
	private readonly Lazy<PreviewGraph> previewGraph;
	private Task<Opening> opening;
	// First compile only. File notifications can invalidate a function before the worker reaches its call.
	private Dictionary<string, IShaderGraph> openingFunctions;
	private HashSet<string> referencedNodes;
	private SurfaceCompiler.PreviewProgram program;
	private Texture instructions;
	private bool uploadPending;
	private bool readsFrameBuffer;
	private readonly HashSet<string> changedNodes = new();
	// Each in-flight request only needs the last write to a socket. Node IDs are local to a graph.
	private readonly SocketValues changedValues = new();
	private Dictionary<string, SocketValues> pendingFunctionValues;
	private long revision;
	private bool compiling;
	private RealTimeUntil? showProgressAfter;
	private bool refreshPending;
	internal PreviewPlayback Playback { get; }
	private int lastRequest;
	private bool usesClock;
	private float lastTime = float.NaN;
	private (string Node, string Port) target;
	// The toolbar distinguishes graph and socket views even when both display the same value.
	private (string Node, string Port, int? Channel) inspection;
	public Action<string> TargetLabelChanged { get; set; }
	public string TargetLabel { get; private set; }

	private void SetTargetLabel( string label )
	{
		if ( TargetLabel == label ) return;
		TargetLabel = label;
		TargetLabelChanged?.Invoke( label );
	}

	private bool IsVisible => viewport.Current == this && viewport.IsVisible;

	public (string Node, string Port) Target => target;

	public bool IsWatching( string node, string port ) => !ShowingMaterial && target == (node, port);

	public string SocketLabel( string id, string port, string label )
	{
		var node = document.FindNode( id );
		var title = NodeView.Describe( node, document.Describe( node ), document ).Name;
		return title == label ? title : $"{title} - {label ?? port}";
	}

	/// <summary>Show the saved shader with its actual material features and overrides.</summary>
	internal async Task ShowMaterial( string file, string graph )
	{
		if ( !document.HasSurfaceSettings ) throw new InvalidOperationException( "Open a surface graph first." );
		var request = ++materialRequest;
		var path = AssetSystem.FindByPath( file )?.RelativePath ?? file;
		if ( Path.IsPathRooted( path ) ) path = Path.GetRelativePath( Project.Current.GetAssetsPath(), path );
		if ( path.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) path = path[..^2];
		var material = await Material.LoadAsync( path );
		if ( lifetime.IsCancellationRequested || request != materialRequest ) return;
		if ( material is not { IsError: false } ) throw new InvalidDataException( $"Could not load '{path}'." );
		var expected = Path.ChangeExtension( Path.GetRelativePath( Project.Current.GetAssetsPath(), graph ), ".shader" ).Replace( '\\', '/' );
		if ( !string.Equals( material.ShaderName.Replace( '\\', '/' ).TrimStart( '.', '/' ), expected, StringComparison.OrdinalIgnoreCase ) )
			throw new InvalidDataException( $"Choose a material that uses {expected}." );
		Watch( null, null );
		instance = material;
		if ( previewMesh != null ) previewMesh.MaterialOverride = instance;
		SetTargetLabel( Path.GetFileName( path ) );
	}

	public void Watch( string node, string port )
	{
		++materialRequest;
		if ( ShowingMaterial )
		{
			instance = null;
			if ( previewMesh != null ) previewMesh.MaterialOverride = displayed?.ForMesh( RenderBackfaces, program?.Blend ?? BlendMode.Opaque );
			SetTargetLabel( null );
		}
		if ( target == (node, port) ) return;
		target = (node, port);
		if ( node == null ) SetTargetLabel( null );
		ChangeInspection();
	}

	private void ChangeInspection()
	{
		var previous = inspection;
		RefreshInspection();
		bool sameNode = inspection.Node != null && previous.Node == inspection.Node;
		bool sameOutput = previous.Port == inspection.Port || (previous.Channel.HasValue && inspection.Channel.HasValue);
		if ( !sameNode || !sameOutput )
		{
			QueueCompile();
			return;
		}

		// A pending material picks up the latest channel when it is published.
		if ( compiling || refreshPending ) return;
		if ( bindings == null ) QueueCompile();
		else if ( inspection.Channel is {} index && previous.Channel != index ) ApplyChannel( index );
	}

	public SurfacePreview( Viewport viewport, GraphDocument document, string path, GraphSnapshot snapshot, bool preparePreview,
		Action<string, GraphDiagnostic> status, Action<string> modelError, SurfacePreview parent = null )
	{
		this.status = status;
		this.modelError = modelError;
		this.viewport = viewport;
		materialHost = parent?.materialHost ?? viewport;
		Playback = parent?.Playback ?? new();
		this.document = document;
		SceneSettings = new( document );
		FunctionPath = path.EndsWith( ".shdrfunc", StringComparison.OrdinalIgnoreCase ) ? path : null;
		previewGraph = new( () => new PreviewGraph( snapshot ) );
		document.ShaderNodeChanged += RememberChange;

		// Generate source while the file reader builds the canvas model. Functions need
		// the editor's current drafts, so they wait for activation like background tabs.
		if ( preparePreview && !document.IsSubgraph && !document.HasFunctionCalls )
		{
			var token = lifetime.Token;
			opening = Task.Run( () => PrepareOpening( token ), token );
		}
	}

	private sealed record Opening( int Generation, SurfaceCompiler Compiler, GraphShader Shader, GraphDiagnostic Diagnostic );

	private Opening PrepareOpening( CancellationToken token )
	{
		var generation = GraphAssets.CompilerGeneration;
		try
		{
			var graph = previewGraph.Value;
			var compiler = new SurfaceCompiler( graph, preview: true ) { ReferencedNodes = new(), Cancellation = token };
			return new( generation, compiler, compiler.BuildLivePreview( null, null ), graph.FirstWarning );
		}
		catch ( Exception e ) when ( e is not OperationCanceledException )
		{
			// An invalid document must still open for repair.
			return new( generation, null, default, GraphDiagnostic.From( e ) );
		}
	}

	// Background tabs accumulate document edits without loading a model or allocating a render scene.
	private void CreateScene()
	{
		Scene = EditorUtility.CreatePreviewScene();
		using ( Scene.Push() )
		{
			Camera = new GameObject().AddComponent<CameraComponent>();
			if ( document.Domain == NodeDomain.Sky )
			{
				Camera.WorldRotation = Rotation.From( OpeningOrbit?.Pitch ?? -12, OpeningOrbit?.Yaw ?? 0, 0 );
				zoom = OpeningOrbit?.Zoom is float f and >= 0.25f and <= 1.5f ? f : null;
				PositionCamera();
				return;
			}

			Camera.FieldOfView = 45;
			previewMesh = new GameObject().AddComponent<ModelRenderer>();
			// The model's built-in material would show a lit sphere even if the graph fails to compile.
			previewMesh.RenderOptions.Game = false;
			if ( (Flat || viewport.ReleaseThumbnail != null) && document.Domain != NodeDomain.PostProcess )
			{
				// Show one complete UV tile, independent of the orbit in the main preview.
				var plane = PreviewPrimitive.Find( "primitive:plane" ).Geometry;
				Camera.Orthographic = true;
				if ( Flat )
				{
					Camera.EnablePostProcessing = false;
					Camera.DisableAntiAliasing = true;
				}
				Camera.OrthographicHeight = plane.Bounds.Size.z;
				ApplyModel( plane );
				return;
			}
			Camera.WorldRotation = Rotation.From( 24, 30, 0 );
			if ( OpeningOrbit is {} orbit && float.IsFinite( orbit.Pitch ) && float.IsFinite( orbit.Yaw ) )
			{
				Camera.WorldRotation = Rotation.From( orbit.Pitch, orbit.Yaw, 0 );
				zoom = orbit.Zoom is >= 0.02f and <= 20 ? orbit.Zoom : null;
				if ( float.IsFinite( orbit.ModelYaw ) ) modelYaw = orbit.ModelYaw.NormalizeDegrees();
			}
			if ( document.Domain == NodeDomain.PostProcess )
			{
				postProcess = new CommandList( "ShaderGraph Preview" );
				Camera.AddCommandList( postProcess, Stage.AfterPostProcess, 1000 );
			}
			// Keep the shadow side readable while leaving highlight detail on white materials.
			ambient = new GameObject().AddComponent<AmbientLight>();
			light = new GameObject().AddComponent<DirectionalLight>();
			light.Intensity = 0.6f;
			light.WorldRotation = Rotation.From( 30, 20, 0 );
			RefreshSceneSettings( document.Preview, null );

			// Metals need a reflected environment even when the preview background is flat.
			var reflections = new GameObject().AddComponent<EnvmapProbe>();
			reflections.Mode = EnvmapProbe.EnvmapProbeMode.CustomTexture;
			reflections.Texture = Texture.Load( "textures/cubemaps/default2.vtex" );
			reflections.Bounds = BBox.FromPositionAndSize( Vector3.Zero, 100000 );
			reflections.TintColor = new Color( 0.45f, 0.45f, 0.45f );
		}
		SetModel( document.PreviewModel );
		document.PreviewModelChanged += SetModel;
		document.PreviewSettingsChanged += RefreshSceneSettings;
	}

	private bool RenderBackfaces => document.RenderFace == RenderFace.Both ||
		(document.RenderFace == RenderFace.Dynamic && document.Preview.RenderBackfaces);

	private void RefreshSceneSettings( PreviewState state, PreviewState? previous )
	{
		if ( state.BackgroundColor != previous?.BackgroundColor ) Camera.BackgroundColor = state.BackgroundColor;
		if ( state.Tint != previous?.Tint ) previewMesh.Tint = state.Tint;
		if ( state.AmbientColor != previous?.AmbientColor ) ambient.Color = state.AmbientColor;
		if ( state.SunColor != previous?.SunColor ) light.LightColor = state.SunColor;
		if ( state.EnableShadows != previous?.EnableShadows ) light.Shadows = state.EnableShadows;
		if ( state.ShowGround != previous?.ShowGround ) ShowGround( state.ShowGround );
		if ( state.ShowSkybox != previous?.ShowSkybox ) ShowSkybox( state.ShowSkybox );
		if ( state.RenderBackfaces != previous?.RenderBackfaces ) RefreshFaces();
	}

	private void RefreshFaces()
	{
		if ( displayed != null && previewMesh != null )
			previewMesh.MaterialOverride = instance ?? displayed.ForMesh( RenderBackfaces, program?.Blend ?? BlendMode.Opaque );
	}

	private void ShowGround( bool showGround )
	{
		if ( showGround && ground == null )
		{
			using ( Scene.Push() ) ground = new GameObject().AddComponent<ModelRenderer>();
			ground.Model = BuildGround( Material.Load( "materials/dev/simple/simple_tile.vmat" ) );
			PlaceGround();
		}
		if ( ground != null ) ground.Enabled = showGround;
	}

	private void ShowSkybox( bool showSky )
	{
		if ( showSky && sky == null )
		{
			using ( Scene.Push() ) sky = new GameObject().AddComponent<SkyBox2D>();
		}
		if ( sky != null ) sky.Enabled = showSky;
	}

	private async void SetModel( string asset )
	{
		var request = ++modelRequest;
		try
		{
			var primitive = PreviewPrimitive.Find( asset );
			// Only a custom asset needs a stand-in on first open. Later loads keep the current model.
			if ( primitive == null && previewMesh.Model == null ) ApplyModel( Model.Sphere );
			var model = primitive != null ? primitive.Geometry : await Model.LoadAsync( asset );
			if ( lifetime.IsCancellationRequested || request != modelRequest ) return;
			if ( model == null || model.IsError ) throw new System.IO.InvalidDataException( $"Could not load '{asset}'." );
			ApplyModel( model, primitive != null );
			modelError( null );
		}
		catch ( Exception e )
		{
			if ( lifetime.IsCancellationRequested || request != modelRequest ) return;
			ApplyModel( Model.Sphere );
			modelError( $"{e.Message} Showing the preview sphere." );
		}
	}

	private float FramingSize => showingPrimitive ? PreviewPrimitive.FramingSize : Math.Max( 1, previewMesh.LocalBounds.Size.Length );

	private void ApplyModel( Model model, bool primitive = true )
	{
		// Keep preset silhouettes and normals identical from the first frame to the last.
		previewMesh.LodOverride = primitive ? 0 : null;
		previewMesh.Model = model;
		if ( HasModelRotation ) ApplyModelRotation();

		// Presets share a frame, including the fallback sphere if a custom model fails.
		if ( showingPrimitive && primitive ) return;
		showingPrimitive = primitive;
		PlaceGround();
		PositionCamera();
	}

	private Model BuildGround( Material material, float size = 256f )
	{
		var polygonMesh = new Editor.MeshEditor.PrimitiveBuilder.PolygonMesh();
		var primitive = new Editor.MeshEditor.QuadPrimitive();
		primitive.SetFromBox( BBox.FromPositionAndSize( Vector3.Zero, size ) );
		primitive.Build( polygonMesh );

		var mesh = new PolygonMesh();
		var vertices = mesh.AddVertices( [.. polygonMesh.Vertices] );

		foreach ( var face in polygonMesh.Faces )
		{
			var corners = face.Indices.Select( x => vertices[x] ).ToArray();
			var index = mesh.AddFace( corners );
			mesh.SetFaceMaterial( index, material );
		}

		mesh.TextureAlignToGrid( Transform.Zero );
		mesh.SetSmoothingAngle( 40.0f );

		return mesh.Rebuild();
	}

	private void PlaceGround()
	{
		if ( ground == null || previewMesh.Model == null ) return;
		var bounds = previewMesh.Bounds;
		// Moving the floor before a new mesh is visible can clip the previous shape.
		var bottom = showingPrimitive ? -PreviewPrimitive.HalfHeight : bounds.Mins.z;
		ground.WorldScale = Math.Max( 1, FramingSize * 4 / ground.Model.Bounds.Size.x );
		ground.WorldPosition = bounds.Center.WithZ( bottom - 0.1f );
	}

	internal Orbit? CaptureOrbit()
	{
		if ( Camera == null ) return OpeningOrbit;
		var angles = Camera.WorldRotation.Angles();
		return new( angles.pitch, angles.yaw, zoom, modelYaw );
	}

	// Turn the model and camera together so the same face stays in view under the scene lights.
	internal void SetModelYaw( float yaw )
	{
		if ( previewMesh == null ) return;
		yaw = yaw.NormalizeDegrees();
		if ( modelYaw == yaw ) return;
		Camera.WorldRotation = Rotation.FromYaw( yaw - modelYaw ) * Camera.WorldRotation;
		modelYaw = yaw;
		ApplyModelRotation();
		PositionCamera();
	}

	private void ApplyModelRotation()
	{
		previewMesh.WorldTransform = Transform.Zero.RotateAround( previewMesh.LocalBounds.Center, Rotation.FromYaw( modelYaw ) );
	}

	internal void FrameModel()
	{
		zoom = null;
		if ( Camera != null ) PositionCamera();
	}

	private void PositionCamera()
	{
		if ( document.Domain == NodeDomain.Sky )
		{
			Camera.FieldOfView = 80 * (zoom ?? 1);
			return;
		}
		cameraDistance = zoom is {} factor ? factor * FramingSize :
			MathX.SphereCameraDistance( FramingSize * 0.5f, Camera.FieldOfView );
		Camera.WorldPosition = previewMesh.Bounds.Center + Camera.WorldRotation.Backward * cameraDistance;
	}

	// Start a selected tab's compile while its canvas is being built.
	// Only Activate attaches the scene to the viewport.
	internal void Prepare( Dictionary<string, IShaderGraph> functions )
	{
		openingFunctions = functions;
		CreateScene();
		_ = CompileLatest( preparing: true );
	}

	public void Activate()
	{
		viewport.ShowPreview( this );
		// Start the first visible compile alongside the canvas layout.
		if ( displayed == null && IsVisible ) PreFrame();
	}

	// Render state belongs to the material. Keep shared materials immutable and cache
	// each combination of blend mode and backface rendering on first use.
	internal sealed class PreviewMaterial( string name, Material material )
	{
		public string Name { get; } = name;
		public Material Default { get; } = material;
		private Dictionary<(bool Backfaces, BlendMode Blend), Material> variants;

		public Material ForMesh( bool backfaces, BlendMode blend )
		{
			if ( !backfaces && blend == BlendMode.Opaque ) return Default;
			variants ??= new();
			if ( variants.TryGetValue( (backfaces, blend), out var material ) ) return material;

			var copy = Default.CreateCopy();
			if ( backfaces ) copy.SetFeature( "F_RENDER_BACKFACES", 1 );
			if ( blend == BlendMode.Masked ) copy.SetFeature( "F_ALPHA_TEST", 1 );
			if ( blend == BlendMode.Translucent ) copy.SetFeature( "F_TRANSLUCENT", 1 );
			return variants[(backfaces, blend)] = copy;
		}
	}

	/// <summary>Tabs share the main viewport. Each visible node thumbnail has its own smaller target.</summary>
	internal sealed partial class Viewport : ScenePanel
	{
		public SurfacePreview Current { get; private set; }
		internal Action ReleaseThumbnail { get; set; }

		// Share the pending shader with the tab when the user finishes choosing a filename.
		internal async Task PrepareShader( NodeDomain domain )
		{
			// Skies compile their own shader and never use the shared preview kernel.
			if ( domain == NodeDomain.Sky ) return;

			try
			{
				var kernel = await System.Threading.Tasks.Task.Run( () => NodeCatalog.Preview( domain == NodeDomain.PostProcess ).Value );
				if ( IsValid ) await MaterialFor( kernel.Shader, null );
			}
			catch ( OperationCanceledException ) { }
			catch ( Exception e ) { Log.Warning( $"Could not prepare the shared preview shader. {e.Message}" ); }
		}

		private const int MaterialCacheSize = 4;
		private readonly struct Entry
		{
			public string Name { get; }
			public Task<PreviewMaterial> Material { get; }
			public HashSet<SurfacePreview> Tabs { get; }
			public CancellationTokenSource Request { get; }

			public Entry( GraphShader shader, SurfacePreview tab )
			{
				Name = shader.Name;
				Tabs = [tab];
				Request = new();
				Material = CompileMaterial( shader, Request.Token );
			}
		}

		private readonly List<Entry> materials = new( MaterialCacheSize );

		public Viewport()
		{
			StyleSheet.AddInline( """
				.comparison { position: absolute; left: 0; top: 0; bottom: 0; overflow: hidden; pointer-events: none; }
				.comparison image { position: absolute; left: 0; top: 0; height: 100%; object-fit: fill; }
				.comparison .divider { position: absolute; right: 0; top: 0; bottom: 0; width: 2px; background-color: white; }
				.pixel-readout { position: absolute; left: 10px; bottom: 10px; max-width: 95%; white-space: pre-wrap; padding: 5px 8px;
					border-radius: 4px; font-size: 12px; color: #f5f6fa; background-color: #16181de6; pointer-events: none; }
				.preview-progress { position: absolute; left: 10px; top: 10px; align-items: center; gap: 5px;
					padding: 4px 8px; border-radius: 4px; font-size: 12px; color: #f5f6fa; background-color: #16181de6; pointer-events: none; }
				.preview-progress .iconpanel { font-size: 15px; color: #80bcff; }
				.preview-message { flex-grow: 1; align-items: center; justify-content: center;
					padding: 12px; text-align: center; background-color: #1c1e22; color: #c9d0da; pointer-events: none; }
				""", "shadergraph-preview" );
			Style.FlexGrow = 1;
			Style.Position = PositionMode.Relative;
			Style.Overflow = OverflowMode.Hidden;
			Style.PointerEvents = PointerEvents.All;
			Style.Cursor = "default";
			CanDragScroll = false;
		}

		public void ShowPreview( SurfacePreview preview )
		{
			if ( Current == preview ) return;
			EndInspection();
			rotateModel = false;
			Current = preview;
			RenderScene = preview?.Scene;
			Style.Cursor = preview == null ? "default" : "grab";
		}

		private Sandbox.UI.Label notice;
		private Panel progress;

		public override void Tick()
		{
			Current?.PreFrame();
			if ( Current?.displayed != null )
			{
				SetNeedsFinalLayout();
				notice?.Parent.Delete( true );
				notice = null;
			}
			else
			{
				var preparing = Current is { refreshPending: true } or { compiling: true };
				if ( !preparing || notice != null || RenderTexture == null )
				{
					notice ??= Add.Panel( "preview-message" ).Add.Label();
					notice.Text = Current == null ? string.Empty
						: preparing ? "Preparing preview..."
						: "Preview unavailable. Check the graph for errors.";
				}
			}

			// A retained frame can belong to another tab. Mark it after the same delay as
			// the status bar while the new material compiles.
			var updating = notice == null && Current is { compiling: true, showProgressAfter: null };
			if ( updating && progress == null )
			{
				progress = Add.Panel( "preview-progress" );
				progress.Add.Icon( "hourglass_top" );
				progress.Add.Label( "Updating preview..." );
			}
			if ( progress != null ) progress.Style.Display = updating ? DisplayMode.Flex : DisplayMode.None;
		}

		// ScenePanel.Tick sizes and queues the render target. Wait for this frame's dock
		// bounds so the camera and the texture both match the rectangle being painted.
		public override void FinalLayout( Vector2 offset )
		{
			base.FinalLayout( offset );
			var size = Box.RectInner.Size;
			if ( Current == null || !IsVisible || size.x <= 0 || size.y <= 0 ) return;
			// A new tab has a scene before it has a material. Keep the last frame until
			// the first draw is ready instead of rendering the empty scene over it.
			if ( Current.displayed == null ) return;
			Current.Camera.CustomSize = size;
			Current.Camera.FovAxis = size.x > size.y ? CameraComponent.Axis.Vertical : CameraComponent.Axis.Horizontal;
			base.Tick();
		}

		// Stop work when the last interested tab changes its shader or closes.
		public void Release( SurfacePreview tab, string keep = null )
		{
			for ( int i = materials.Count - 1; i >= 0; --i )
			{
				var entry = materials[i];
				if ( entry.Name != keep && entry.Tabs.Remove( tab ) && entry.Tabs.Count == 0 &&
					(!entry.Material.IsCompleted || materials.Count > MaterialCacheSize) )
					Evict( i );
			}
		}

		public Task<PreviewMaterial> MaterialFor( GraphShader compiled, SurfacePreview tab )
		{
			if ( tab != null )
			{
				Release( tab, compiled.Name );
				if ( compiled.Name == tab.displayed?.Name ) return null;
			}

			for ( int i = materials.Count - 1; i >= 0; --i )
			{
				var entry = materials[i];
				if ( entry.Material.IsFaulted || entry.Material.IsCanceled )
				{
					Evict( i );
					continue;
				}

				if ( entry.Name == compiled.Name )
				{
					if ( !entry.Material.IsCompleted ) entry.Tabs.Add( tab );
					if ( i != materials.Count - 1 )
					{
						materials.RemoveAt( i );
						materials.Add( entry );
					}
					return entry.Material;
				}
			}

			// Limit cached results, never the number of visible previews. Cancelling a
			// pending entry would make thumbnails repeatedly evict each other.
			if ( materials.Count >= MaterialCacheSize )
			{
				int oldest = materials.FindIndex( static e => e.Material.IsCompleted );
				if ( oldest >= 0 ) Evict( oldest );
			}
			var next = new Entry( compiled, tab );
			materials.Add( next );
			return next.Material;
		}

		private void Evict( int index )
		{
			var entry = materials[index];
			materials.RemoveAt( index );
			if ( !entry.Material.IsCompleted ) entry.Request.Cancel();
			entry.Request.Dispose();
		}

		public override void OnDeleted()
		{
			EndInspection();
			ReleaseThumbnail?.Invoke();
			ReleaseThumbnail = null;
			while ( materials.Count > 0 ) Evict( materials.Count - 1 );
			base.OnDeleted();
		}

		private static async Task<PreviewMaterial> CompileMaterial( GraphShader compiled, CancellationToken token )
		{
			var shader = await compiled.CompileAsync( token );
			token.ThrowIfCancellationRequested();
			if ( shader is not { IsError: false } ) throw new InvalidOperationException( "Borealis could not create the preview shader." );
			var material = Material.Create( "ShaderGraph Preview", shader ) ?? throw new InvalidOperationException( "Could not create the preview material." );
			return new( compiled.Name, material );
		}

		public override bool WantsDrag => Current?.Camera != null;
		private bool rotateModel;

		protected override void OnMouseDown( MousePanelEvent e )
		{
			rotateModel = e.Button == "mouseleft" && e.HasCtrl && Current?.previewMesh != null;
			base.OnMouseDown( e );
		}

		protected override void OnDrag( DragEvent e )
		{
			if ( Current?.Camera == null ) return;
			if ( Comparing )
			{
				SetSplit( split + e.MouseDelta.x / Box.RectInner.Width );
				e.StopPropagation();
				return;
			}
			if ( rotateModel )
			{
				Current.SetModelYaw( Current.modelYaw - e.MouseDelta.x * ScaleFromScreen * 0.2f );
				e.StopPropagation();
				return;
			}
			var angles = Current.Camera.WorldRotation.Angles();
			var delta = e.MouseDelta * ScaleFromScreen * 0.3f;
			Current.Camera.WorldRotation = Rotation.From( Math.Clamp( angles.pitch + delta.y, -89, 89 ), angles.yaw - delta.x, 0 );
			Current.PositionCamera();
			e.StopPropagation();
		}

		protected override void OnDoubleClick( MousePanelEvent e )
		{
			if ( e.Button != "mouseleft" || Inspecting || Comparing ) return;
			Current?.FrameModel();
			e.StopPropagation();
		}

		public override void OnMouseWheel( Vector2 value )
		{
			if ( Current?.Camera == null || Comparing ) return;
			var factor = MathF.Pow( 0.85f, -value.y );
			Current.zoom = Current.document.Domain == NodeDomain.Sky
				? Math.Clamp( (Current.zoom ?? 1) * factor, 0.25f, 1.5f )
				: Math.Clamp( Current.cameraDistance / Current.FramingSize * factor, 0.02f, 20 );
			Current.PositionCamera();
		}
	}

	private void RememberChange( string id ) => changedNodes.Add( id );

	public void FunctionChanged( string path, List<GraphPage.FunctionValue> values )
	{
		// The worker may not have reached a draft captured at the start of this request yet.
		bool captured = compiling && functionDrafts?.ContainsKey( path ) == true;
		lock ( dependencies )
		{
			openingFunctions?.Remove( path );
			if ( !captured && !dependencies.Contains( path ) ) return;
		}

		if ( values == null ) { RefreshGraph(); return; }
		if ( refreshPending ) return;
		if ( compiling )
		{
			// The worker owns its snapshot. Resolve edits against the new layout just before publication.
			pendingFunctionValues ??= new( StringComparer.OrdinalIgnoreCase );
			if ( !pendingFunctionValues.TryGetValue( path, out var pending ) ) pendingFunctionValues.Add( path, pending = new() );
			foreach ( var edit in values ) pending[(edit.Node, edit.Port)] = edit.Value;
			return;
		}

		if ( hasFunctionError || bindings == null || functionBindings?.TryGetValue( path, out var slots ) != true )
		{
			RefreshGraph();
			return;
		}

		// Check the entire batch before changing the last valid material.
		if ( slots.VertexRestrictions is {} restricted )
		{
			foreach ( var edit in values )
			{
				if ( !restricted.Contains( (edit.Node, edit.Port) ) ) continue;
				RefreshGraph();
				return;
			}
		}

		foreach ( var (node, port, value) in values ) ApplyFunctionValue( slots, node, port, value );
	}

	private void ApplyFunctionValue( SurfaceCompiler.FunctionSlots slots, string node, string port, SurfaceCompiler.PreviewValue value )
	{
		if ( node != null )
		{
			if ( slots.Body.TryGetValue( (node, port), out var field ) ) Apply( field, value );
			return;
		}

		if ( slots.Defaults == null ) return;
		foreach ( var (fieldName, (call, input)) in slots.Defaults )
		{
			if ( input.Name != port ) continue;
			if ( call != null && document.FindNodeOrDefault( call )?.HasOverride( input ) != false ) continue;
			Apply( fieldName, value );
		}
	}

	private bool NeedsVertexCheck( SurfaceCompiler compiler )
	{
		if ( pendingFunctionValues == null ) return false;
		foreach ( var (path, values) in pendingFunctionValues )
		{
			var slots = compiler.FunctionBindings?.GetValueOrDefault( path );
			if ( slots?.VertexRestrictions?.Overlaps( values.Keys ) == true ) return true;
		}
		return false;
	}

	// Each preview owns its copies. Its worker can resolve unsaved functions without parsing their asset text.
	private Dictionary<string, GraphPage.FunctionDraft> functionDrafts;

	private bool SyncFunctionDrafts()
	{
		Dictionary<string, GraphPage.FunctionDraft> next = null;
		var changed = false;
		foreach ( var path in dependencies )
		{
			if ( ShaderGraphWindow.FindOpenGraph( path ) is not { Dirty: true } page ) continue;
			var previous = functionDrafts?.GetValueOrDefault( path );
			var draft = page.CaptureFunctionDraft( previous, pendingFunctionValues?.ContainsKey( path ) == true );
			changed |= !ReferenceEquals( draft, previous );
			(next ??= new( StringComparer.OrdinalIgnoreCase )).Add( path, draft );
		}
		changed |= next?.Count != functionDrafts?.Count;
		functionDrafts = next;
		return changed;
	}

	// Subscribe before opening the file. An earlier notification is already reflected in the read;
	// a later notification invalidates this request, including when the file was missing.
	private IShaderGraph ReadFunction( string path )
	{
		lock ( dependencies )
		{
			dependencies.Add( path );
			if ( openingFunctions?.TryGetValue( path, out var graph ) == true ) return graph;
		}
		return functionDrafts?.GetValueOrDefault( path ) is {} draft ? draft.Graph : GraphAssets.ReadShaderGraph( path );
	}

	// New nodes that feed no existing input cannot change the surface. A function still validates its entire interface.
	public void RefreshAfterEdit( GraphHistory.Edit edit )
	{
		if ( edit == null || edit.LayoutOnly || !edit.AffectsShader ) return;
		// The preview already supports both culling modes as material variants.
		if ( edit.ValueNode == null && edit.Port is nameof( RenderFace ) or nameof( BlendMode ) or nameof( ShadingModel ) )
		{
			RefreshFaces();
			if ( edit.Port == nameof( RenderFace ) ) return;
		}
		if ( edit.InsertedRoots is {} inserted && FunctionPath == null && !document.HasFunctionCalls && document.MaterialOutput is {} output &&
			!inserted.Contains( output.Id ) && (target.Node == null || document.Contains( target.Node )) ) return;
		// A wire changes its destination. Edits outside this traversal stay in changedNodes for the next target.
		// Unknown ports still need a refresh so repairing a legacy wire clears its diagnostic.
		if ( edit.Wire is {} wire && FunctionPath == null )
		{
			var outputWire = document.MaterialOutput?.Id == wire.Node;
			// Reconnecting an unlit color is equivalent to selecting its source in the toolbar.
			if ( outputWire && wire.Port == "Albedo" && target.Node == null )
			{
				ChangeInspection();
				return;
			}
			var used = outputWire ? target.Node == null : referencedNodes?.Contains( wire.Node ) != false;
			if ( !used && NodeCatalog.Find( document.FindNode( wire.Node ).Kind )?.Inputs.Contains( wire.Port ) == true ) return;
		}
		RefreshGraph();
	}

	private void ApplyChannel( int index ) => Attributes.Set( SurfaceCompiler.ChannelAttribute, (float)index );

	public void RefreshTargetLabel()
	{
		if ( target.Node == null ) return;
		if ( document.FindNodeOrDefault( target.Node ) is {} node )
		{
			var definition = document.Describe( node );
			bool isReturn = node.Kind == "FunctionResult";
			var ports = isReturn ? definition.Inputs : definition?.Outputs;
			if ( ports == null || ports.Contains( target.Port ) )
			{
				inspection = (node.Id, target.Port, definition?.PreviewChannel( target.Port ));
				var label = definition?.PortLabel( target.Port, !isReturn );
				SetTargetLabel( isReturn ? label : SocketLabel( node.Id, target.Port, label ) );
				return;
			}
		}
		target = default;
		SetTargetLabel( null );
	}

	private void RefreshInspection()
	{
		RefreshTargetLabel();
		if ( target.Node != null ) return;

		var output = document.MaterialOutput;
		inspection = default;
		if ( !SurfaceCompiler.ShowsAlbedoOnly( document.Surface, output ) ) return;

		// Unconnected Albedo uses the same vector shader, with the whole color selected.
		if ( output.Source( "Albedo" ) is not {} source ) { inspection = (null, null, 0); return; }
		var kind = document.FindNodeOrDefault( source.Node )?.Kind;
		inspection = (source.Node, source.Output, kind == null ? null : NodeCatalog.Find( kind )?.PreviewChannel( source.Output ));
	}

	public void RefreshGraph()
	{
		RefreshInspection();
		QueueCompile();
	}

	private void QueueCompile()
	{
		referencedNodes = null;
		revision++;
		refreshPending = true;
		activeRequest?.Cancel();
		if ( !Playback.Automatic && displayed != null ) status( "Preview out of date. Click Refresh to compile.", null );
	}

	public void SetRamp( GraphNode node ) => SetBinding( node.Id, "Gradient", new( node.ReadRamp() ) );

	public void SetValue( string node, ReadOnlySpan<float> values, string port = null ) =>
		SetBinding( node, port, new( values ) );

	private void SetBinding( string node, string port, SurfaceCompiler.PreviewValue value )
	{
		if ( compiling ) changedValues[(node, port)] = value;
		if ( bindings?.TryGetValue( (node, port), out var field ) == true ) Apply( field, value );
		if ( hasFunctionError || (!compiling && bindings == null) ) RefreshGraph();
	}

	private async Task CompileLatest( bool preparing = false )
	{
		// Retry a rejected shared shader once. The next edit can use it again.
		bool compileDirectly = false;
		lastRequest = Playback.Request;
		compiling = true;
		showProgressAfter = 0.2f;
		try
		{
			while ( !lifetime.IsCancellationRequested )
			{
				refreshPending = false;
				failedImages.Clear();
				imageWarning = null;
				SyncFunctionDrafts();
				lock ( dependencies ) dependencies.Clear();
				var output = target;
				var surface = Flat && document.HasSurfaceSettings
					? new SurfaceSettings( NodeDomain.OpaqueOrMasked, ShadingModel.Unlit, BlendMode.Opaque )
					: document.Surface;
				var functionPath = FunctionPath;
				var changes = new Dictionary<string, GraphNode>( changedNodes.Count );
				foreach ( var id in changedNodes )
					changes[id] = document.FindNodeOrDefault( id )?.Snapshot( document.History.Recording );
				changedNodes.Clear();
				changedValues.Clear();
				GraphDiagnostic functionError = null, diagnostic = null;
				using var request = CancellationTokenSource.CreateLinkedTokenSource( lifetime.Token );
				activeRequest = request;
				try
				{
					SurfaceCompiler compiler = null;
					GraphShader compiled;
					// Only one worker can use the private graph. Apply edits made during
					// opening before using it again, even if this request was superseded.
					var prepared = opening == null ? null : await opening;
					opening = null;
					if ( prepared != null && prepared.Generation == GraphAssets.CompilerGeneration && changes.Count == 0 &&
						surface == previewGraph.Value.Surface && output.Node == null && functionPath == null )
					{
						if ( prepared.Compiler == null )
						{
							if ( !request.IsCancellationRequested ) status( prepared.Diagnostic.Message, prepared.Diagnostic );
							break;
						}
						compiler = prepared.Compiler;
						compiled = prepared.Shader;
						diagnostic = prepared.Diagnostic;
					}
					else compiled = await Task.Run( () =>
					{
						var workerGraph = previewGraph.Value;
						workerGraph.Apply( surface, changes );
						// Keep every edit in the worker snapshot even if a newer request superseded this compile.
						request.Token.ThrowIfCancellationRequested();
						SurfaceCompiler validator = null;
						if ( functionPath != null )
						{
							validator = new SurfaceCompiler( workerGraph ) { ReadFunction = ReadFunction, Cancellation = request.Token };
							try { validator.ValidateFunction( functionPath ); }
							catch ( Exception e ) when ( e is not OperationCanceledException ) { functionError = GraphDiagnostic.From( e ); }
						}
						compiler = new SurfaceCompiler( workerGraph, preview: true )
						{
							PreviewLighting = validator?.PreviewLighting, ReadFunction = ReadFunction, Cancellation = request.Token,
							ReferencedNodes = functionPath == null ? new() : null
						};
						var generated = compileDirectly ? compiler.BuildPreview( output.Node, output.Port ) :
							compiler.BuildLivePreview( output.Node, output.Port );
						diagnostic = functionError ?? workerGraph.FirstWarning ?? compiler.FunctionWarning;
						return generated;
					}, lifetime.Token );
					if ( request.IsCancellationRequested ) return;
					// A selected tab can start material work before its first layout.
					if ( !IsVisible && !preparing )
					{
						refreshPending = true;
						return;
					}
					// A first traversal may discover a nested draft. Resolve it before displaying the material.
					if ( SyncFunctionDrafts() ) continue;
					referencedNodes = compiler.ReferencedNodes;
					// Start all inputs together. Publish the material and its bindings only once both are ready.
					var images = LoadImages( compiler.PreviewTextures );
					// Invalid images can fail immediately. Observe all loads below without
					// starting a shader compile that cannot produce a usable preview.
					var materialTask = images?.Values.Any( t => t.IsFaulted ) == true ? null : materialHost.MaterialFor( compiled, this );
					Task ready = materialTask ?? Task.CompletedTask;
					if ( images != null ) ready = Task.WhenAll( images.Values.Append( ready ) );
					try { await ready.WaitAsync( request.Token ); }
					catch ( OperationCanceledException ) when ( request.IsCancellationRequested )
					{
						// A superseded request can still share its material with another tab.
						// Observe a later failure without waiting for it here.
						_ = ready.ContinueWith( static t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted );
						return;
					}
					catch ( Exception ) when ( compiler.Program != null && materialTask?.IsFaulted == true )
					{
						// Retry the same snapshot with the normal shader if the shared program was rejected.
						compileDirectly = true;
						continue;
					}
					if ( request.IsCancellationRequested ) return;
					if ( functionError != null && (changedValues.Count > 0 || pendingFunctionValues?.Count > 0) ) continue;
					if ( NeedsVertexCheck( compiler ) ) continue;
					var blendChanged = compiler.Program?.Blend != program?.Blend;
					program = compiler.Program;
					if ( materialTask != null || blendChanged || readsFrameBuffer != compiler.ReadsFrameBuffer )
					{
						var material = materialTask == null ? displayed : await materialTask;
						if ( document.Domain == NodeDomain.Sky )
						{
							if ( previewSky == null ) previewSky = new SceneSkyBox( Scene.SceneWorld, material.Default );
							else previewSky.SkyMaterial = material.Default;
						}
						else if ( postProcess == null )
						{
							previewMesh.MaterialOverride = instance ?? material.ForMesh( RenderBackfaces, program?.Blend ?? BlendMode.Opaque );
							// A material override doesn't request a scene-color copy on its renderer.
							if ( previewMesh.SceneObject is { } sceneObject )
								sceneObject.Flags.WantsFrameBufferCopy = compiler.ReadsFrameBuffer;
						}
						else
						{
							postProcess.Reset();
							if ( compiler.ReadsFrameBuffer ) postProcess.Attributes.GrabFrameTexture( "ColorBuffer" );
							postProcess.Blit( material.Default, Attributes );
						}
						readsFrameBuffer = compiler.ReadsFrameBuffer;
						displayed = material;
					}
					bindings = compiler.PreviewBindings;
					functionBindings = compiler.FunctionBindings;
					await PublishImages( compiler.PreviewTextures, images );
					PublishValues( compiler );
					if ( program != null )
					{
						program.BindSamplers();
						instructions ??= Texture.Create( 2, PreviewKernel.Capacity, ImageFormat.RGBA32323232F ).Finish();
						Attributes.Set( PreviewKernel.Attribute, instructions );
						uploadPending = true;
					}
					UploadValues();
					usesClock = compiler.UsesClock;
					lastTime = float.NaN;
					// Direct channel switches can overtake compilation. A reroute inherits its source's channel.
					ApplyChannel( inspection.Channel ?? compiler.PreviewChannel );
					if ( previewMesh != null && !previewMesh.RenderOptions.Game ) previewMesh.RenderOptions.Game = true;
					hasFunctionError = functionError != null;
					diagnostic = functionError ?? imageWarning ?? diagnostic;
					status( diagnostic?.Message ?? "", diagnostic );
					break;
				}
				catch ( Exception e )
				{
					if ( request.IsCancellationRequested ) return;
					if ( pendingFunctionValues?.Count > 0 || SyncFunctionDrafts() ) continue;
					if ( changedNodes.Count > 0 || changedValues.Count > 0 ) { refreshPending = true; continue; }
					bindings = null;
					status( e.Message, GraphDiagnostic.From( e ) );
					break;
				}
				finally
				{
					openingFunctions = null;
					activeRequest = null;
					pendingFunctionValues?.Clear();
				}
			}
		}
		catch ( Exception e )
		{
			// Capturing an imported draft can fail before the worker starts.
			if ( !lifetime.IsCancellationRequested ) status( e.Message, GraphDiagnostic.From( e ) );
		}
		finally
		{
			// Only a visible tab can reuse pending material work next frame.
			if ( !refreshPending || !IsVisible ) materialHost.Release( this );
			compiling = false;
			showProgressAfter = null;
		}
	}

	private void PublishValues( SurfaceCompiler compiler )
	{
		// Replace the old layout only once the new material and its images are ready.
		pendingRamps?.Clear();
		foreach ( var (field, value) in compiler.PreviewValues ) Apply( field, value );
		ReleaseUnusedRamps();

		// Replay local edits first. A call may have acquired or reset an override during the same compile.
		foreach ( var (socket, value) in changedValues )
			if ( bindings.TryGetValue( socket, out var field ) ) Apply( field, value );

		if ( pendingFunctionValues == null || functionBindings == null ) return;
		foreach ( var (path, values) in pendingFunctionValues )
		{
			if ( !functionBindings.TryGetValue( path, out var slots ) ) continue;
			foreach ( var ((node, port), value) in values ) ApplyFunctionValue( slots, node, port, value );
		}
	}

	private void Apply( string field, SurfaceCompiler.PreviewValue value )
	{
		if ( value.IsTextureColor )
		{
			var image = boundImages[field];
			if ( UsesFallback( image ) ) BindImage( field, image with { Fallback = value.Components }, null );
			return;
		}
		if ( value.Ramp != null )
		{
			(pendingRamps ??= new())[field] = value.Ramp;
			return;
		}
		if ( program != null )
		{
			program.Set( field, value );
			uploadPending = true;
			return;
		}
		var attributes = Attributes;
		var v = value.Components;
		switch ( value.AttributeWidth )
		{
			case 1: attributes.Set( field, v.x ); break;
			case 2: attributes.Set( field, new Vector2( v.x, v.y ) ); break;
			case 4: attributes.Set( field, v ); break;
		}
	}

	// Coalesce all value edits in a frame into one upload. No GPU readback.
	private void UploadValues()
	{
		if ( pendingRamps is { Count: > 0 } )
		{
			foreach ( var (field, ramp) in pendingRamps ) UploadRamp( field, ramp.Gradient );
			pendingRamps.Clear();
		}

		if ( program == null ) return;
		if ( program.UpdateTextures( Attributes ) || uploadPending )
		{
			instructions.Update( program.Data, width: 2, height: program.Data.Length );
			uploadPending = false;
		}
	}

	private void PreFrame()
	{
		if ( Scene == null )
		{
			CreateScene();
			viewport.RenderScene = Scene;
		}

		// Only visible previews render. All edits since the previous frame share one compile.
		if ( refreshPending && !compiling && (Playback.Automatic || displayed == null || lastRequest != Playback.Request) )
			_ = CompileLatest();
		UploadValues();
		var seconds = usesClock ? Playback.Seconds : 0;
		if ( usesClock && seconds != lastTime )
		{
			lastTime = seconds;
			Attributes.Set( SurfaceCompiler.ClockAttribute, seconds );
		}
		// Fast and cached updates finish before the toolbar needs to change.
		if ( showProgressAfter is {} delay && delay )
		{
			showProgressAfter = null;
			status( "Updating preview...", null );
		}
	}

	// Stop work as soon as the tab closes. The panel may be deleted later.
	public void Cancel()
	{
		lifetime.Cancel();
		materialHost.Release( this );
	}

	public void Dispose()
	{
		document.PreviewModelChanged -= SetModel;
		document.PreviewSettingsChanged -= RefreshSceneSettings;
		document.ShaderNodeChanged -= RememberChange;
		Cancel();
		lifetime.Dispose();
		if ( viewport.IsValid && viewport.Current == this ) viewport.ShowPreview( null );
		Scene?.Destroy();
		instructions?.Dispose();
		foreach ( var owned in fallbackTextures.Values ) owned.Texture.Dispose();
		if ( ramps != null )
			foreach ( var ramp in ramps.Values ) ramp.Texture.Dispose();
	}
}
