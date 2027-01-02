namespace Borealis;

/// <summary>
/// Layer and camera-stage order, matching <c>CRenderingPipelineStandard::AddLayersToView</c>.
/// </summary>
public sealed partial class RenderSystem
{
	RenderLayer[] layers;

	/// <summary>
	/// This system's layers, in frame order. Tests can supply their own pipeline.
	/// </summary>
	internal RenderLayer[] Layers
	{
		get => layers ??= isSkybox ? SkyboxLayers() : StandardLayers();
		set => layers = value;
	}

	ContactShadowLayer contactShadows;
	ScreenSpaceReflectionsLayer reflections;
	OverlayDepthPrepassLayer overlayPrepass;

	RenderLayer[] StandardLayers()
	{
		var bloom = new BloomLayer();
		contactShadows = new ContactShadowLayer();
		var opaque = new OpaqueLayer();
		var water = new WaterLayer();
		var waterDepth = new WaterDepthLayer( water );
		reflections = new ScreenSpaceReflectionsLayer( opaque, water );
		overlayPrepass = new OverlayDepthPrepassLayer();
		var prepass = new DepthPrepassLayer( overlayPrepass );
		return
		[
			new OcclusionCullLayer( early: true ),

			// Viewmodels claim depth and stencil before the world.
			overlayPrepass,
			prepass,

			new OcclusionCullLayer( early: false ),
			new LateDepthPrepassLayer( overlayPrepass ),

			// Pass inputs and outputs determine queue waits; this list is also the serial execution order.
			waterDepth,
			new DepthChainLayer( overlayPrepass, prepass ) { Water = waterDepth },

			// On graphics before the depth goes to async compute: the shadow maps' culls read it
			new ShadowReceiverMaskLayer(),
			new IdsNormalsLayer(),
			new EarlyStageLayer( RenderStage.AfterDepthPrepass, StageQueue.AsyncCompute ),
			contactShadows,
			new EarlyStageLayer( RenderStage.AfterDepthPrepass, StageQueue.Graphics ),
			reflections,
			new ShadowLayer(),
			new ShadowsReadyLayer(),

			// Resolve this frame's volumetric fog from depth, lights and shadows before forward shading.
			new VolumetricFogLayer(),

			// Quarter-resolution bloom with scene-depth occlusion.
			new QuarterDepthDownsampleLayer( bloom ),
			bloom,

			// Glass depth for the frame-copy mask.
			new RefractionStencilLayer(),

			// Contact shadows and shadow maps precede camera commands.
			new StageLayer( RenderStage.AfterDepthPrepass, color: false ),

			opaque,

			// Tools-only materials.
			new ToolsUtilLayer( translucent: false ),
			new StaticOverlayLayer(),
			new ScreenSpaceReflectionsHistoryLayer( reflections, water, afterWater: false ),
			new StageLayer( RenderStage.AfterOpaque ),

			new Skybox3DLayer(),
			new SkyLayer(),
			// Looking up through water needs the sky too. Keep SSR history paired with the final opaque normals.
			water,
			new ScreenSpaceReflectionsHistoryLayer( reflections, water, afterWater: true ),
			new StageLayer( RenderStage.AfterSkybox ),

			// Decals sample scene depth.
			new DecalLayer(),

			new TranslucentLayer( "Translucent Forward", fade: true ),
			new ToolsUtilLayer( translucent: true ),

			// Depth effects need opaque viewmodel depth; translucent viewmodels draw afterward.
			new GameOverlayDepthLayer(),
			new GameOverlayLayer(),
			new StageLayer( RenderStage.AfterTransparent ),
			new StageLayer( RenderStage.AfterViewmodel ),
			new GameOverlayTranslucentLayer(),

			// HDR effects, output copy, then screen overlays and UI. The game bridge runs these stages from its own plan of the
			// view (Sandbox.Rendering.StagePlan), where EarlyUI draws over the output copy, before AfterPostProcess; only a host
			// running them here (borealislab) draws EarlyUI before post processing.
			new StageLayer( RenderStage.EarlyUI ),
			new StageLayer( RenderStage.BeforePostProcess ),
			new StageLayer( RenderStage.Tonemapping ),
			new OutputLayer(),
			new StageLayer( RenderStage.AfterPostProcess, final: true ),

			// The visibility ids views, over the finished frame and under the tool overlays and UI.
			new IdsViewLayer(),
			new ToolOverlayLayer(),
			new ToolScreenOverlayLayer(),
			new ScreenOverlayLayer( withDepth: true ),
			new ScreenOverlayLayer( withDepth: false ),
			new StageLayer( RenderStage.UI, final: true ),
			new StageLayer( RenderStage.AfterUI, final: true ),

			// Overlays above screen UI.
			new AfterUILayer(),

			// Borealis's own debug views, over everything.
			new DebugViewLayer(),

			// Resolve final MSAA output, then mirror it into a flipped view's texture.
			new OutputResolveLayer(),
			new OutputFlipLayer(),

			new OcclusionHistoryLayer(),
		];
	}

	/// <summary>
	/// Skybox pipeline: prepass, forward, unfaded translucency, then 2D sky (<c>Skybox3DPipeline</c>).
	/// </summary>
	static RenderLayer[] SkyboxLayers() =>
	[
		new DepthPrepassLayer( null ),
		new OpaqueLayer(),
		new TranslucentLayer( "3DSkybox Translucent Forward", fade: false ),
		new SkyLayer(),
	];
}
