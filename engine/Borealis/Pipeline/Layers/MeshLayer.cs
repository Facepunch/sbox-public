namespace Borealis;

/// <summary>
/// Run lists in draw order. Membership, sorting and draw rules are defined in <c>MeshRenderFeature.Lists.cs</c>.
/// </summary>
[Flags]
internal enum MeshRuns : ushort
{
	Opaque = 1,

	/// <summary>
	/// Opaque objects kept out of the prepass (<see cref="MeshObject.DepthPrepass"/> off).
	/// </summary>
	OpaqueNoPrepass = 2,

	/// <summary>
	/// Opaque objects whose tint alpha is under 1, drawn with <c>D_OPAQUE_FADE</c>.
	/// </summary>
	Faded = 4,

	Translucent = 8,

	/// <summary>
	/// A map's static overlays (<see cref="LayerMatch.StaticOverlay"/>), in render order.
	/// </summary>
	StaticOverlay = 16,

	/// <summary>
	/// Unfaded opaque overlays, redrawn in front of the world.
	/// </summary>
	OverlayOpaque = 32,

	/// <summary>
	/// Unfaded translucent overlays, redrawn back to front.
	/// </summary>
	OverlayTranslucent = 64,

	/// <summary>
	/// Unfaded bloom objects, redrawn into the bloom target.
	/// </summary>
	Bloom = 128,

	/// <summary>
	/// Objects drawn only after post processing, depth tested (<see cref="LayerMatch.OverlayWithDepth"/>), in native's full sort.
	/// </summary>
	OverlayWithDepth = 256,

	/// <summary>
	/// Objects drawn only after post processing, over everything (<see cref="LayerMatch.OverlayWithoutDepth"/>).
	/// </summary>
	OverlayWithoutDepth = 512,

	/// <summary>
	/// After-UI objects, including faded ones, in native's full sort order.
	/// </summary>
	AfterUI = 1024,

	/// <summary>
	/// Unfaded translucent frame-buffer readers for the refraction stencil.
	/// </summary>
	Refraction = 2048,

	/// <summary>
	/// Unfaded opaque overlays in the prepass. Drawn before the world, and again in the world's forward pass; excluded from <see cref="Opaque"/>.
	/// </summary>
	OverlayPrepass = 4096,

	/// <summary>
	/// The main view's decal geometry (<see cref="MeshObject.Decal"/>), faded too, in native's full sort.
	/// </summary>
	Decal = 8192,

	ToolOverlay = 16384,
	ToolScreenOverlay = 32768,
}


/// <summary>
/// Draws a view's sorted runs. Shared layers split runs into segments, each bound by <see cref="Begin"/>.
/// Worker recording requires <see cref="RenderFeature.CanRecordOffMainThread"/>.
/// </summary>
internal abstract class MeshLayer : RenderLayer
{
	protected MeshLayer( string name ) : base( name ) { }

	/// <summary>
	/// Required shader mode. Materials without it are skipped.
	/// </summary>
	public StringToken ShaderMode { get; protected init; }

	/// <summary>
	/// Depth-only rendering: use the fast-path material or strip opaque pixel shaders; disable lightmaps.
	/// </summary>
	public bool Depth { get; protected init; }

	/// <summary>
	/// Force the depth-only material, including overrides (<c>CSceneSystem::ShouldOverrideDepthMaterial</c>).
	/// </summary>
	public bool ForceDepthFastPath { get; protected init; }

	/// <summary>
	/// Whether its draws take the view's tools pass (<see cref="ToolsViews"/>): the colour layers of the world and its overlays.
	/// </summary>
	public bool TakesToolsPass { get; protected init; }

	/// <summary>
	/// The layer's opaque draws had their depth drawn by the layer just before it, with the same runs (<see cref="GpuContext.DepthDrawnFirst"/>).
	/// </summary>
	public bool DepthDrawnFirst { get; protected init; }

	/// <summary>
	/// The layer's opaque list and aggregates had their depth drawn by the frame's depth prepass, when it ran: alpha-tested
	/// surfaces' colour tests it equal (<see cref="GpuContext.CutoutsDepthDrawnFirst"/>), so their cut-out is the prepass's.
	/// </summary>
	public bool CutoutsDepthDrawnFirst { get; protected init; }

	/// <summary>
	/// Which occlusion cull result this layer draws with.
	/// </summary>
	public OcclusionPhase OcclusionPhase { get; protected init; }

	/// <summary>
	/// The runs it draws.
	/// </summary>
	public MeshRuns Runs { get; protected init; }

	/// <summary>
	/// Whether to draw custom objects using <see cref="LayerType"/>.
	/// </summary>
	public bool DrawsCustomObjects { get; protected init; } = true;

	/// <summary>
	/// For a layer that isn't shared (<see cref="RenderLayer.IsShared"/>): whether its <see cref="Begin"/> only binds targets,
	/// so it records on a worker in a frame where every feature can record its runs there (no custom object or draw callback).
	/// </summary>
	protected bool RecordsOffMainThreadWithoutCustom { get; init; }

	public override bool RecordsOffMainThreadIn( RenderFrame frame ) => RecordsOffMainThread
		|| (RecordsOffMainThreadWithoutCustom && !IsShared && frame.System.CanRecordOffMainThread( frame.MainPass, this ));

	/// <summary>
	/// Frame-buffer readers in the translucent pass need glass depth and the depth chain for the copy's depth-aware mask.
	/// </summary>
	public override FrameResources Reads( RenderFrame frame ) => LayerType == MeshLayerType.Translucent && !Depth && frame.System.ReadsFrameBuffer( Runs & MeshRenderFeature.FrameBufferCopyingLists )
		? FrameResources.DepthChain | FrameResources.RefractionStencil | FrameResources.Untracked
		: FrameResources.Untracked;

	/// <summary>
	/// Native layer type used by custom objects.
	/// </summary>
	public MeshLayerType LayerType { get; protected init; } = MeshLayerType.Opaque;

	public override bool IsShared => true;

	/// <summary>It draws into the frame when the main view has runs of it (its clear alone leaves the frame as cleared).</summary>
	public override bool DrawsIntoFrame( RenderFrame frame ) => frame.RunCount( this ) > 0;

	/// <summary>
	/// Add the main view's work when this layer is shared.
	/// </summary>
	public override void AddWork( FrameRecorder recorder, RenderFrame frame )
	{
		if ( IsShared ) recorder.AddWork( frame, frame.MainPass, this );
	}

	/// <summary>
	/// Bind the view's target. Clear or initialize it when <paramref name="start"/> is true.
	/// </summary>
	public abstract void Begin( RenderFrame frame, GpuContext rc, ViewPass view, bool start );

	/// <summary>
	/// Record the main view's unshared layer.
	/// </summary>
	public override void Record( RenderFrame frame, GpuContext rc, ref RenderStats stats )
	{
		Begin( frame, rc, frame.MainPass, start: true );
		frame.DrawLayer( rc, this, ref stats );
	}
}
