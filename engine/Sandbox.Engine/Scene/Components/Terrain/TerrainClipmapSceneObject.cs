using GpuDevice = Borealis.Vulkan.Device;
using Sandbox.Rendering;
using static Sandbox.TerrainClipmap;

namespace Sandbox;

/// <summary>
/// Renders the terrain's quadtree nodes (<see cref="TerrainLodSelection"/>) as instanced meshlets, picked per camera by
/// screen-space error and frustum culled on the CPU.
/// </summary>
internal sealed class TerrainClipmapSceneObject : SceneCustomObject
{
	public float UnitsPerTexel;
	public float HeightScale;

	// A queued normal bake, run on the render thread before we draw so every pass this frame samples fresh data
	public void QueueBake( CommandList bake )
	{
		lock ( _bakeLock )
		{
			_pendingBake = bake;
			_pendingBakeEpoch = RenderSync.Overlapping && !RenderSync.OnRenderThread ? RenderSync.Epoch : -1;
		}
	}

	// The bake, and the hand-over it was queued after while a frame handed over could be drawing (else -1): that frame's
	// drawing leaves it to the next frame, whose height map updates it reads are written once the frame is drawn
	private CommandList _pendingBake;
	private long _pendingBakeEpoch = -1;
	private readonly System.Threading.Lock _bakeLock = new();

	/// <summary>The queued bake the frame drawing on this thread runs, taken once; null if none, or it's the next frame's.</summary>
	internal CommandList TakeBake()
	{
		lock ( _bakeLock )
		{
			if ( _pendingBake is null ) return null;
			if ( _pendingBakeEpoch >= 0 && _pendingBakeEpoch == RenderSync.Epoch && RenderSync.OnRenderThread ) return null;

			var bake = _pendingBake;
			_pendingBake = null;
			return bake;
		}
	}

	/// <summary>
	/// Run the queued bake this frame takes, if any. It's one-off work inside a draw redrawn every frame, so it waits for its
	/// compute pipeline: a dispatch skipped while a worker made it would leave the normal map empty for good, the terrain
	/// and what reads its normals lit edge-on.
	/// </summary>
	internal void RunQueuedBake()
	{
		if ( TakeBake() is not { } bake ) return;
		using ( Borealis.RedrawnEveryFrame.OneOff() ) bake.ExecuteOnRenderThread();
	}

	/// <summary>The heightmap's tile heights, which bound the nodes. Nothing draws without them.</summary>
	public TerrainHeightBounds HeightBounds { get; set; }

	/// <summary>The nodes' errors. Null until built, when nodes are judged by their height range.</summary>
	public TerrainLodTree LodTree { get; set; }

	/// <summary>How far vertex displacement can move the surface off the heightmap: node bounds grow by it, and nodes within
	/// <see cref="DisplacementDistance"/> count it as error.</summary>
	public float HeightMargin { get; set; }

	public float DisplacementDistance { get; set; }

	/// <summary>The main camera's screen height in pixels over 2 tan(fov/2), which shadow passes pick nodes for. A camera pass
	/// uses its own view's.</summary>
	public float ProjectionScale { get; set; } = 1000.0f;

	/// <summary>How many pixels of error a node may show before it's split.</summary>
	public float PixelError { get; set; } = 1.0f;

	/// <summary>A texel region edited on the GPU whose heights the CPU doesn't have yet: drawn in full detail, unculled by height.</summary>
	public RectInt? Dirty { get; set; }

	// The view's frustum in terrain-local space, refreshed whenever the view is culled
	private readonly Plane[] _cullPlanes = new Plane[6];

	// The main camera in terrain-local space, which shadow passes pick nodes for. A camera pass uses its own camera.
	private Vector3 _clipCameraLocal;

	// A view's passes - its prepass, then its opaque pass - reuse its selection and cull
	// Native records a view's passes on job threads at once, so one culls while the others wait for it
	private readonly TerrainLodSelection _viewSelection = new(), _shadowSelection = new();
	private (TerrainLodSelection.View View, TerrainHeightBounds Bounds, TerrainLodTree Tree)? _viewSelectedFor, _shadowSelectedFor;
	private int _viewSelectionVersion;
	private (Frustum Frustum, Transform Transform, int Version)? _culledFor;
	private readonly System.Threading.Lock _cullLock = new();

	private Material _material;
	private ShadowFrame[] _shadowFrames;

	// Buffers outgrown on the render thread, disposed on the main thread (ReleaseRetired)
	private readonly List<GpuBuffer<Meshlet>> _retired = new();

	// Nodes finer than this level draw the subdivided mesh
	private int _tierLevel, _density;

	private struct ShadowFrame
	{
		public ulong Number;
		public int Used;
		public List<GpuBuffer<Meshlet>[]> Views;
	}

	// Fine (subdivided, null without subdivision), then coarse
	private Tier[] _tiers = [];

	private struct Tier
	{
		public Model Mesh;
		public GpuBuffer<Meshlet> VisibleBuffer; // camera culls, grown to fit
		public GpuBuffer<Meshlet> AllBuffer;     // shadow passes of shaders with unknown bounds, grown to fit
		public Meshlet[] Visible;                // the camera cull, kept for the view's later passes
		public int VisibleCount;
		public Meshlet[] ShadowVisible;          // a shadow view's cull, uploaded at once
	}

	public TerrainClipmapSceneObject( SceneWorld world ) : base( world ) { }

	/// <summary>
	/// Make the block meshes. Nodes finer than <paramref name="displacedLevels"/> get a mesh subdivided
	/// <paramref name="density"/> times for displacement detail. Lists and buffers grow to what selections need.
	/// </summary>
	public void Build( int density, int displacedLevels, Material material )
	{
		DisposeBuffers();
		_material = material;
		_tierLevel = displacedLevels;
		_density = Math.Max( density, 1 );

		Tier Make( int meshDensity ) => new()
		{
			Mesh = Model.Builder.AddMesh( BuildBlockMesh( TerrainLodSelection.Cells, meshDensity, material ) ).Create(),
			Visible = new Meshlet[MinCapacity],
			ShadowVisible = new Meshlet[MinCapacity],
		};

		_tiers = [displacedLevels > 0 ? Make( density ) : default, Make( 1 )];
		lock ( _cullLock )
		{
			_viewSelectedFor = _shadowSelectedFor = null;
			_culledFor = null;
		}
	}

	internal void UpdateClipCamera( Vector3 cameraWorld )
	{
		var cameraLocal = Transform.PointToLocal( cameraWorld );
		lock ( _cullLock ) _clipCameraLocal = cameraLocal;
		Attributes.Set( "ClipCameraLocal", new Vector2( cameraLocal.x, cameraLocal.y ) );
	}

	private TerrainLodSelection.View ViewFor( Vector3 cameraLocal, float projectionScale, bool orthographic ) =>
		new( cameraLocal, UnitsPerTexel, HeightScale, HeightMargin, projectionScale, PixelError, DisplacementDistance, Dirty, orthographic );

	private const int MinCapacity = 256;

	// Make a tier's list hold count nodes. The fine tier has no lists without subdivision: nothing goes to it then.
	private void Grow( ref Meshlet[] list, int count )
	{
		if ( list is not null && list.Length < count ) list = new Meshlet[System.Numerics.BitOperations.RoundUpToPowerOf2( (uint)count )];
	}

	// Upload into a buffer, replacing it when it's too small. The caller holds the cull lock.
	private void Upload( ref GpuBuffer<Meshlet> buffer, ReadOnlySpan<Meshlet> data, string name )
	{
		if ( buffer is null || buffer.ElementCount < data.Length )
		{
			if ( buffer is not null ) _retired.Add( buffer );
			int capacity = (int)System.Numerics.BitOperations.RoundUpToPowerOf2( (uint)Math.Max( data.Length, MinCapacity ) );
			buffer = new GpuBuffer<Meshlet>( capacity, GpuBuffer.UsageFlags.Structured, name );
		}

		buffer.SetData( data );
	}

	/// <summary>Dispose the buffers drawing outgrew. Main thread: a frame still drawing with one keeps it until it's done.</summary>
	public void ReleaseRetired()
	{
		lock ( _cullLock )
		{
			foreach ( var buffer in _retired ) buffer.Dispose();
			_retired.Clear();
		}
	}

	/// <summary>
	/// A view's pixels per unit at unit distance (screen height over 2 tan(fov/2)), from its frustum's top and bottom planes
	/// and its height in pixels. Orthographic (parallel planes): pixels per unit at any distance.
	/// </summary>
	internal static (float Scale, bool Orthographic) Projection( in Frustum frustum, float heightPixels )
	{
		var top = frustum.TopPlane;
		var bottom = frustum.BottomPlane;
		float lt = MathF.Max( top.Normal.Length, 1e-6f ), lb = MathF.Max( bottom.Normal.Length, 1e-6f );
		float dot = (top.Normal / lt).Dot( bottom.Normal / lb );

		if ( dot < -0.99999f )
			return (heightPixels / MathF.Max( MathF.Abs( top.Distance / lt + bottom.Distance / lb ), 1e-3f ), true);

		// The planes' inward normals are pi - fov apart
		float tanHalf = MathF.Sqrt( MathF.Max( 1.0f + dot, 1e-8f ) / MathF.Max( 1.0f - dot, 1e-8f ) );
		return (heightPixels / (2.0f * tanHalf), false);
	}

	// Pick nodes for a camera if what they're picked by changed. The caller holds the cull lock.
	private static bool Reselect( TerrainLodSelection selection, ref (TerrainLodSelection.View, TerrainHeightBounds, TerrainLodTree)? selectedFor,
		TerrainLodSelection.View view, TerrainHeightBounds bounds, TerrainLodTree tree )
	{
		var key = (view, bounds, tree);
		if ( selectedFor == key ) return false;

		selection.Select( bounds, tree, view );
		selectedFor = key;
		return true;
	}

	/// <summary>
	/// The camera pass's nodes: picked for its camera and culled by its frustum, once for all its passes. Without a
	/// projection scale, nodes are picked for <see cref="ProjectionScale"/>.
	/// </summary>
	internal Vector2 UpdateView( Frustum frustum, Vector3 cameraWorld, Span<int> counts, float? projectionScale = null, bool orthographic = false )
	{
		var cameraLocal = Transform.PointToLocal( cameraWorld );
		var clipCamera = new Vector2( cameraLocal.x, cameraLocal.y );

		lock ( _cullLock )
		{
			counts.Clear();
			if ( HeightBounds is not { } bounds || _tiers.Length == 0 ) return clipCamera;

			if ( Reselect( _viewSelection, ref _viewSelectedFor, ViewFor( cameraLocal, projectionScale ?? ProjectionScale, orthographic ), bounds, LodTree ) )
				_viewSelectionVersion++;

			var key = (frustum, Transform, _viewSelectionVersion);
			if ( _culledFor != key )
			{
				int nodes = _viewSelection.Nodes.Count;
				Grow( ref _tiers[0].Visible, nodes );
				Grow( ref _tiers[1].Visible, nodes );

				TerrainLodSelection.ToLocalPlanes( frustum, Transform, _cullPlanes );
				var (fine, coarse) = TerrainLodSelection.Cull( _viewSelection.Nodes, _cullPlanes, _tierLevel, _density, _tiers[0].Visible, _tiers[1].Visible );
				_tiers[0].VisibleCount = fine;
				_tiers[1].VisibleCount = coarse;
				_culledFor = key;
			}

			// Every pass uploads the list itself. An upload runs where its pass does on the GPU, so one recorded by a
			// later pass comes too late for an earlier pass, which then draws the list of the view before
			for ( int i = 0; i < _tiers.Length; i++ )
			{
				ref var tier = ref _tiers[i];
				counts[i] = tier.VisibleCount;

				if ( counts[i] > 0 )
					Upload( ref tier.VisibleBuffer, tier.Visible.AsSpan( 0, counts[i] ), "TerrainMeshlets" );
			}

			return clipCamera;
		}
	}

	public override void RenderSceneObject()
	{
		base.RenderSceneObject();

		// Run a queued normal bake once, before anything draws this frame
		RunQueuedBake();

		// Graphics.Attributes belongs to this pass. Use the same clipmap centre for both its cull and its shader.
		bool shadow = Graphics.LayerType == SceneLayerType.Shadow;

		Span<int> counts = stackalloc int[2];
		Vector2 clipCamera;
		if ( shadow )
		{
			lock ( _cullLock ) clipCamera = new Vector2( _clipCameraLocal.x, _clipCameraLocal.y );
		}
		else
		{
			// Nodes are picked for this view's own projection: a zoomed or orthographic view needs other detail than the main camera
			var frustum = Graphics.Frustum;
			var (scale, orthographic) = Projection( frustum, Graphics.Viewport.Height );
			clipCamera = UpdateView(
				frustum.Scaled( Terrain.MeshletFrustumScale, Graphics.CameraPosition, Graphics.FieldOfView > 0.0f ),
				Graphics.CameraPosition, counts, scale, orthographic );
		}

		Attributes.MergeTo( Graphics.Attributes );
		Graphics.Attributes.Set( "ClipCameraLocal", clipCamera );
		Graphics.Attributes.Set( "TerrainShadowPass", shadow );

		if ( shadow )
		{
			// Built-in terrain shaders skip vertex displacement in shadow passes. Other shaders may move vertices
			// outside the node bounds, so their shadow passes draw every node.
			bool known = Graphics.Backend is BorealisVulkanRenderBackend && UnitsPerTexel > 0
				&& _material is { anonymousShader: null } material
				&& (material.ShaderNameFromCode ?? material.ShaderName) is "shaders/terrain.shader" or "shaders/terrain_surface.shader";

			DrawShadow( known ? ((BorealisVulkanRenderBackend)Graphics.Backend).Device : null );
			return;
		}

		for ( int i = 0; i < _tiers.Length; i++ )
		{
			if ( counts[i] <= 0 ) continue;
			lock ( _cullLock ) DrawTier( _tiers[i].Mesh, _tiers[i].VisibleBuffer, counts[i] );
		}
	}

	// A shadow view's nodes: the main camera's, culled by the view's side planes when the device and shader allow
	private void DrawShadow( GpuDevice device )
	{
		// Shadow depth may be clamped. Only the clip-space side planes can rule out a caster.
		Span<Plane> planes = stackalloc Plane[4];
		TerrainLodSelection.ToLocalPlanes( Graphics.Frustum, Transform, planes );

		Span<int> counts = stackalloc int[2];
		GpuBuffer<Meshlet>[] buffers = null;
		lock ( _cullLock )
		{
			if ( CullShadow( device is null ? default : planes, counts ) == 0 ) return;

			for ( int i = 0; i < _tiers.Length; ++i )
			{
				if ( counts[i] == 0 ) continue;
				ref var tier = ref _tiers[i];
				var data = tier.ShadowVisible.AsSpan( 0, counts[i] );

				GpuBuffer<Meshlet> buffer;
				if ( device is null )
				{
					// Every shadow pass draws the same nodes, so they can share one buffer
					Upload( ref tier.AllBuffer, data, "TerrainShadowMeshlets" );
					buffer = tier.AllBuffer;
				}
				else
				{
					// A draw has exclusive buffers until the GPU completes its frame slot. Even identical frusta can't
					// share a fresh upload: their command lists may execute in a different order than they were recorded.
					buffers ??= AcquireShadowBuffers( device );
					Upload( ref buffers[i], data, "TerrainShadowMeshlets" );
					buffer = buffers[i];
				}

				DrawTier( tier.Mesh, buffer, counts[i] );
			}
		}
	}

	/// <summary>
	/// A shadow view's cull, of the main camera's nodes by <paramref name="planes"/> (none keeps them all), into each tier's
	/// shadow scratch list (reused once the upload has copied it). Never into the camera's list: a view's later passes upload
	/// that again without culling, and a shadow pass recorded between its prepass and its opaque pass would leave them the
	/// shadow view's nodes. The caller holds the cull lock. Returns how many nodes in all.
	/// </summary>
	internal int CullShadow( ReadOnlySpan<Plane> planes, Span<int> counts )
	{
		counts.Clear();
		if ( HeightBounds is not { } bounds || _tiers.Length == 0 ) return 0;

		Reselect( _shadowSelection, ref _shadowSelectedFor, ViewFor( _clipCameraLocal, ProjectionScale, false ), bounds, LodTree );
		int nodes = _shadowSelection.Nodes.Count;
		Grow( ref _tiers[0].ShadowVisible, nodes );
		Grow( ref _tiers[1].ShadowVisible, nodes );
		var (fine, coarse) = TerrainLodSelection.Cull( _shadowSelection.Nodes, planes, _tierLevel, _density, _tiers[0].ShadowVisible, _tiers[1].ShadowVisible );
		counts[0] = fine;
		counts[1] = coarse;
		return fine + coarse;
	}

	/// <summary>The camera cull's nodes of a tier (0 fine, 1 coarse), as a view's passes upload them.</summary>
	internal ReadOnlySpan<Meshlet> CameraMeshlets( int tier ) => _tiers[tier].Visible.AsSpan( 0, _tiers[tier].VisibleCount );

	/// <summary>A tier's shadow scratch list after <see cref="CullShadow"/>.</summary>
	internal ReadOnlySpan<Meshlet> ShadowMeshlets( int tier, int count ) => _tiers[tier].ShadowVisible.AsSpan( 0, count );

	private GpuBuffer<Meshlet>[] AcquireShadowBuffers( GpuDevice device )
	{
		_shadowFrames ??= new ShadowFrame[device.FramesInFlight];
		ulong number = device.FrameNumber;
		ref var frame = ref _shadowFrames[(int)(number % (ulong)_shadowFrames.Length)];
		if ( frame.Number != number )
		{
			frame.Number = number;
			frame.Used = 0;
		}

		frame.Views ??= new();
		if ( frame.Used == frame.Views.Count )
			frame.Views.Add( new GpuBuffer<Meshlet>[_tiers.Length] );

		return frame.Views[frame.Used++];
	}

	private static void DrawTier( Model mesh, GpuBuffer<Meshlet> buffer, int count )
	{
		Graphics.Attributes.Set( "TerrainMeshlets", buffer );
		Graphics.DrawModelInstanced( mesh, count );
	}

	private void DisposeBuffers()
	{
		ReleaseRetired();

		foreach ( var tier in _tiers )
		{
			tier.VisibleBuffer?.Dispose();
			tier.AllBuffer?.Dispose();
		}

		if ( _shadowFrames is not null )
		{
			foreach ( var frame in _shadowFrames )
			{
				if ( frame.Views is null ) continue;
				foreach ( var buffers in frame.Views )
				{
					foreach ( var buffer in buffers )
						buffer?.Dispose();
				}
			}

			_shadowFrames = null;
		}

		_tiers = [];
	}
}
