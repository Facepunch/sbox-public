using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// The compute pipelines a load's first frames make whatever the map (<see cref="BackendDevice.QueueLoadPipelines"/>): made
/// on the builders as the load starts, and taken where they're dispatched rather than made there.
/// </summary>
[TestClass]
[DoNotParallelize]
public class LoadPipelinesTests : GpuTest
{
	/// <summary>
	/// A load starting queues the cube filter's four variants, the resident cull's, the line renderer's, the frame copy's
	/// and GPU-driven visibility's; the pipelines their own dispatch paths then make (by reflection, or through a material object) are those,
	/// taken from the builders (none made again), on a first run's empty cache. With it off, the same dispatch paths make
	/// them where they're asked for.
	/// </summary>
	[TestMethod]
	public void ALoadMakesTheCullAndCubeFilterPipelinesAhead()
	{
		Assert.AreEqual( 0, MadeWhereDispatched( queue: true ), "the dispatch paths took the pipelines the load queued" );
		Assert.IsTrue( MadeWhereDispatched( queue: false ) >= 3, "without it they're made where they're dispatched" );
	}

	/// <summary>
	/// A load starting queues the parts of the composite morph atlas's two graphics pipelines (<see cref="MorphAtlas"/>), so
	/// its draws, as <see cref="MorphAtlas.Generate"/> makes them, only link them: no part made where drawn. With it off, the
	/// draws make their parts.
	/// </summary>
	[TestMethod]
	public void ALoadMakesTheMorphCompositePartsAhead()
	{
		Assert.AreEqual( 0, PartsMadeWhereDrawn( queue: true ), "the composite's draws linked the parts the load made" );
		Assert.IsTrue( PartsMadeWhereDrawn( queue: false ) >= 2, "without it they're made where they're drawn" );
	}

	/// <summary>
	/// Startup warming for engine shaders (such as <c>pp_uber.shader</c>) warms their own default variant with
	/// <see cref="MaterialObjectCache"/>'s layout (and their generic stand-in where one exists) so draws through
	/// <see cref="ShaderDrawer"/> reuse them without compiling shader parts on the render thread.
	/// </summary>
	[TestMethod]
	[DataRow( false, "shaders/postprocess/pp_uber.shader", null, 0 )]
	[DataRow( true, "shaders/ui/ui_cssbox_batched.shader", null, 0 )]
	[DataRow( true, "shaders/ui/ui_cssbox_batched.shader", "D_NO_ZTEST", 0 )]
	[DataRow( false, "shaders/ui/ui_cssbox_batched.shader", "D_WORLDPANEL", 0 )]
	[DataRow( false, "shaders/ui/ui_cssbox_batched.shader", "D_WORLDPANEL", 1 )]
	public void StartupPipelinesWarmEngineShadersForMaterialObjects( bool uiOnly, string shaderPath, string combo, int ddgi )
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-startup-uber-{Environment.ProcessId}-{Guid.NewGuid():n}" );
		var was = BackendDevice.QueuesLoadPipelines;
		BackendDevice.QueuesLoadPipelines = true;
		try
		{
			using var device = Device.Create( new DeviceOptions { Presentation = false, Validation = true, PipelineCacheFolder = folder, PipelinePartManifest = true } );
			if ( !device.Capabilities.PipelineLibraries ) Assert.Inconclusive( "The device has no fast-linking graphics pipeline libraries" );
			using var backend = new BackendDevice( device );
			var shader = backend.Shaders.Load( shaderPath );
			if ( shader is null ) Missing.Content( $"{shaderPath} isn't built" );

			const int shadowQuality = 2;
			backend.QueueStartupPipelines( uiOnly, shadowQuality );
			backend.WaitForStartupPipelinesQueued();
			Assert.IsTrue( device.WaitForPendingPipelines( TimeSpan.FromSeconds( 120 ) ) );

			int? Attribute( string name ) => name switch { "ShadowFilterQuality" => shadowQuality, "DDGI_Enabled" => ddgi, _ => null };
			var variant = backend.Shaders.Variant( shader, "Default", [], name => name == combo ? 1 : null, Attribute, false, out var pending );
			Assert.IsFalse( pending, "default variant should already be made" );
			Assert.IsNotNull( variant?.Vertex?.Bytecode );
			var sets = backend.MaterialCache.LayoutOf( variant, immediate: true ).Sets;
			var info = ShaderDrawer.GraphicsInfo( variant, Format.RGBA8Unorm, Format.Unknown, 1, null, PrimitiveTopology.TriangleList, sets, false, 0 );
			// Shaders that discard can require an optimised link on this driver. Their parts are still warmed.
			var parts = device.PipelineLibraryCreation.Parts;
			device.PreparePipelineParts( info );
			Assert.AreEqual( parts, device.PipelineLibraryCreation.Parts, $"{shaderPath} Default should reuse startup-warmed MaterialObjectCache parts" );
			if ( device.FastLinks( info ) ) Assert.IsTrue( device.LinksAtOnce( info ) );

			if ( backend.Shaders.MakeStandIn( shader, "Default", static _ => null ) is { Vertex.Bytecode: not null } standIn )
			{
				var standInInfo = ShaderDrawer.GraphicsInfo( standIn, Format.RGBA8Unorm, Format.Unknown, 1, null, PrimitiveTopology.TriangleList, null, false, 0 );
				if ( device.FastLinks( standInInfo ) ) Assert.IsTrue( device.LinksAtOnce( standInInfo ), $"{shaderPath} stand-in should fast-link immediately for other combos" );
			}
		}
		finally
		{
			BackendDevice.QueuesLoadPipelines = was;
			if ( Directory.Exists( folder ) ) Directory.Delete( folder, recursive: true );
		}
	}

	static int PartsMadeWhereDrawn( bool queue )
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-load-parts-{Environment.ProcessId}-{Guid.NewGuid():n}" );
		var was = BackendDevice.QueuesLoadPipelines;
		BackendDevice.QueuesLoadPipelines = queue;
		try
		{
			using var device = Device.Create( new DeviceOptions { Presentation = false, Validation = true, PipelineCacheFolder = folder, PipelinePartManifest = true } );
			if ( !device.Capabilities.PipelineLibraries ) Assert.Inconclusive( "The device has no fast-linking graphics pipeline libraries" );
			using var backend = new BackendDevice( device );
			var shader = (backend.MaterialFromShader( MorphAtlas.Shader ) as BackendMaterial)?.Shader;
			if ( shader is null ) Missing.Content( "morph_composite isn't built" );

			backend.Loading = true;
			backend.WaitForLoadPipelinesQueued();
			Assert.IsTrue( device.WaitForPendingPipelines( TimeSpan.FromSeconds( 120 ) ) );
			var before = device.PipelineLibraryCreation.Parts;

			// As MorphAtlas.Generate draws: both passes into the RGBA16F atlas, through a drawer of its own; the vertices have
			// no area, so nothing is drawn
			using var drawer = new ShaderDrawer( backend );
			var target = device.CreateTexture( TextureInfo.RenderTarget( 64, 64, Format.RGBA16Float, name: "Atlas" ) );
			backend.BeginFrame();
			var list = device.BeginCommandList( QueueType.Graphics, "Morph composite" );
			list.Barrier( TextureBarrier.Transition( target, ImageLayout.Undefined, ImageLayout.ColorTarget, PipelineStage.TopOfPipe, MemoryAccess.None, PipelineStage.ColorTargetOutput, MemoryAccess.ColorTargetWrite ) );
			list.BeginRendering( [ColorTarget.Of( target, default )] );
			var upload = list.AllocateUpload( MorphAtlas.Layout.Stride * 6, 16 );
			upload.Data.Clear();
			var attributes = new ShaderAttributes();
			foreach ( var pass in new[] { 0, 1 } )
			{
				attributes.SetCombo( "D_COMPOSITETYPE", pass );
				Assert.IsTrue( drawer.Draw( list, shader, attributes, Format.RGBA16Float, 1, upload.Buffer, upload.Offset, MorphAtlas.Layout, 6, PrimitiveTopology.TriangleList, new System.Numerics.Vector4( 0, 0, 64, 64 ) ) );
			}

			list.EndRendering();
			device.Submit( list );
			device.WaitIdle();
			device.Destroy( target );
			return device.PipelineLibraryCreation.Parts - before;
		}
		finally
		{
			BackendDevice.QueuesLoadPipelines = was;
			if ( Directory.Exists( folder ) ) Directory.Delete( folder, recursive: true );
		}
	}

	static int MadeWhereDispatched( bool queue )
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-load-pipelines-{Environment.ProcessId}-{Guid.NewGuid():n}" );
		var was = BackendDevice.QueuesLoadPipelines;
		BackendDevice.QueuesLoadPipelines = queue;
		try
		{
			using var device = Device.Create( new DeviceOptions { Presentation = false, Validation = true, PipelineCacheFolder = folder, PipelinePartManifest = true } );
			if ( !device.Capabilities.PipelineLibraries ) Assert.Inconclusive( "The device has no fast-linking graphics pipeline libraries" );
			using var backend = new BackendDevice( device ) { GpuDriven = true, LoadShadowFilterQuality = 2 };
			var filter = backend.Shaders.Load( BackendDevice.CubeFilterShader );
			if ( filter is null ) Missing.Content( "envmap_filtering_cs isn't built" );

			device.HoldBuilders = queue;
			try
			{
				backend.Loading = true;
				backend.WaitForLoadPipelinesQueued();
				if ( queue )
				{
					Assert.IsTrue( backend.CompilingShaders );
					Assert.IsFalse( backend.CompilingSceneStages, "optional dispatches alone must not hold a scene" );
				}
			}
			finally
			{
				device.HoldBuilders = false;
			}
			Assert.IsTrue( device.WaitForPendingPipelines( TimeSpan.FromSeconds( 120 ) ) );
			Assert.IsFalse( backend.LoadPipelinesPending );
			var before = device.ComputePipelineCreation.Made;
			if ( queue ) Assert.IsTrue( before >= 9, $"the filter's four variants and the line's and masks' five were made ahead ({before})" );

			// As CubeCapture.Filter and the resident cull ask for them: by reflection, through drawers of their own
			using var drawer = new ShaderDrawer( backend ) { MaterialObjects = false };
			var attributes = new ShaderAttributes();
			foreach ( var (pass, quality) in new[] { (0, 0), (1, 0), (1, 1), (2, 0) } )
			{
				attributes.Clear();
				attributes.SetCombo( "D_PASS", pass );
				attributes.SetCombo( "D_QUALITY", quality );
				drawer.ReflectedComputePipeline( drawer.Variant( filter, attributes ) );
			}

			using var cullDrawer = new ShaderDrawer( backend );
			if ( backend.ResidentCullShader is { } cull && cullDrawer.Variant( cull, new ShaderAttributes() ) is { Compute.Bytecode: not null } variant )
			{
				cullDrawer.ReflectedComputePipeline( variant );
			}

			// As BackendContext.Dispatch does, through a material object: dispatches of no groups, so nothing runs
			using var objectDrawer = new ShaderDrawer( backend );
			backend.BeginFrame();
			var list = device.BeginCommandList( QueueType.Graphics, "Load pipelines" );
			(string Path, (string Name, int Value)[] Combos)[] dispatches =
			[
				("shaders/passes/frame/line_cs.shader", []),
				("shaders/passes/frame/depthaware_mask_cs.shader", []),
				("shaders/passes/frame/fsr1_easu.shader", []),
				("shaders/passes/frame/fsr1_rcas.shader", []),
				("shaders/passes/frame/framecopy_mask_cs.shader", [("D_COPY", 1)]),
				("shaders/passes/frame/framecopy_mask_cs.shader", [("D_COPY", 2)]),
				("shaders/passes/frame/framecopy_mask_cs.shader", [("D_COPY", 3)]),
				("shaders/passes/frame/framecopy_mips_cs.shader", []),
				("shaders/passes/frame/framecopy_tail_cs.shader", []),
				("shaders/passes/frame/downsample_cs.shader", [("D_DOWNSAMPLE_METHOD", 1)]),
				("shaders/passes/frame/downsample_spd.shader", [("D_DOWNSAMPLE_METHOD", 5), ("D_FUSED_DEPTH", 1), ("D_MSAA", 0)]),
				("shaders/passes/frame/downsample_spd.shader", [("D_DOWNSAMPLE_METHOD", 5), ("D_FUSED_DEPTH", 0), ("D_MSAA", 0)]),
				("shaders/passes/frame/downsample_spd.shader", [("D_DOWNSAMPLE_METHOD", 5), ("D_FUSED_DEPTH", 1), ("D_MSAA", 1)]),
				("shaders/passes/frame/depthresolve_cs.shader", [("D_MSAA", 0)]),
				("shaders/passes/frame/skinning_cs.shader", []),
				("shaders/passes/frame/skinning_cs.shader", [("D_MORPH", 1)]),
				("shaders/passes/frame/skinning_cs.shader", [("D_DEFORMATION_VOLUME", 1)]),
				("shaders/passes/lighting/particle_lighting_cs.shader", [("D_PASS", 0)]),
				("shaders/passes/lighting/particle_lighting_cs.shader", [("D_PASS", 1)]),
				("shaders/postprocess/postprocess_bloom_cs.shader", [("D_STAGE", 0)]),
				("shaders/postprocess/postprocess_bloom_cs.shader", [("D_STAGE", 1)]),
				("shaders/postprocess/postprocess_bloom_cs.shader", [("D_STAGE", 2)]),
				("shaders/sprite/sprite_cs.shader", []),
				("shaders/passes/frame/sort_cs.shader", [("D_CLEAR", 1)]),
				("shaders/passes/frame/sort_cs.shader", [("D_LOCAL", 1)]),
				("shaders/passes/frame/sort_cs.shader", []),
				("shaders/passes/lighting/screen_space_reflections_classify_cs.shader", [("D_MSAA_NORMALS", 1)]),
				("shaders/passes/lighting/screen_space_reflections_cs.shader", [("D_PASS", 1), ("D_MSAA_NORMALS", 1)]),
				("shaders/passes/lighting/screen_space_reflections_cs.shader", [("D_PASS", 2), ("D_MSAA_NORMALS", 0)]),
				("shaders/passes/gpu_driven/borealis_gpu_driven_cull_cs.shader", []),
				("shaders/passes/gpu_driven/borealis_gpu_driven_mark_cs.shader", [("D_MSAA", 0)]),
				("shaders/passes/gpu_driven/borealis_gpu_driven_mark_cs.shader", [("D_MSAA", 1)]),
				("shaders/passes/gpu_driven/borealis_gpu_driven_compact_cs.shader", [("D_PARTS", 0)]),
				("shaders/passes/gpu_driven/borealis_gpu_driven_compact_cs.shader", [("D_PARTS", 1)]),
				("shaders/passes/gpu_driven/borealis_gpu_driven_compact_cs.shader", [("D_PARTS", 2)]),
				("shaders/passes/gpu_driven/borealis_gpu_driven_compact_cs.shader", [("D_PARTS", 3)]),
				("shaders/passes/gpu_driven/borealis_gpu_driven_compact_cs.shader", [("D_PARTS", 4)]),
				("shaders/passes/gpu_driven/borealis_meshlet_cull_cs.shader", []),
			];
			foreach ( var (path, combos) in dispatches )
			{
				if ( backend.Shaders.Load( path ) is not { } shader ) continue;
				attributes.Clear();
				attributes.Set( "ShadowFilterQuality", backend.LoadShadowFilterQuality );
				foreach ( var (name, value) in combos ) attributes.SetCombo( name, value );
				objectDrawer.Dispatch( list, shader, attributes, 0, 0, 0 );
			}

			device.Submit( list );
			device.WaitIdle();
			return device.ComputePipelineCreation.Made - before;
		}
		finally
		{
			BackendDevice.QueuesLoadPipelines = was;
			if ( Directory.Exists( folder ) ) Directory.Delete( folder, recursive: true );
		}
	}
}
