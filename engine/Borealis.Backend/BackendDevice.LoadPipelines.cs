using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Shaders;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Borealis.Backend;

/// <summary>Prewarms compute and graphics pipelines used by the first frames after a load.</summary>
public sealed partial class BackendDevice
{
	/// <summary>Queue common pipelines during loading. Disabled by <c>BOREALIS_LOAD_PIPELINES=0</c>.</summary>
	public static bool QueuesLoadPipelines { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_LOAD_PIPELINES" ) != "0";

	internal const string CubeFilterShader = "shaders/passes/lighting/envmap_filtering_cs.shader";

	// Prewarm downsampling, both GGX qualities, and stale-face reprojection so captures never stall compiling them.
	static readonly (string Name, int Value)[][] cubeFilterCombos =
	[
		[("D_PASS", 0), ("D_QUALITY", 0)],
		[("D_PASS", 1), ("D_QUALITY", 0)],
		[("D_PASS", 1), ("D_QUALITY", 1)],
		[("D_PASS", 2), ("D_QUALITY", 0)],
	];

	// Compute variants dispatched through a material object.
	static readonly (string Shader, (string Name, int Value)[] Combos)[] objectDispatches =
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
		("shaders/passes/frame/msaa_resolve_cs.shader", []),
		("shaders/passes/frame/downsample_cs.shader", [("D_DOWNSAMPLE_METHOD", 1)]),
		// Depth chains can fuse the resolve for either sample count.
		("shaders/passes/frame/downsample_spd.shader", [("D_DOWNSAMPLE_METHOD", 5), ("D_FUSED_DEPTH", 1), ("D_MSAA", 0)]),
		("shaders/passes/frame/downsample_spd.shader", [("D_DOWNSAMPLE_METHOD", 5), ("D_FUSED_DEPTH", 0), ("D_MSAA", 0)]),
		("shaders/passes/frame/downsample_spd.shader", [("D_DOWNSAMPLE_METHOD", 5), ("D_FUSED_DEPTH", 1), ("D_MSAA", 1)]),
		("shaders/passes/frame/downsample_spd.shader", [("D_DOWNSAMPLE_METHOD", 5), ("D_FUSED_DEPTH", 0), ("D_MSAA", 1)]),
		("shaders/passes/frame/depthresolve_cs.shader", [("D_MSAA", 0), ("D_CONSERVATIVE_QUARTER", 0)]),
		("shaders/passes/frame/depthresolve_cs.shader", [("D_MSAA", 1), ("D_CONSERVATIVE_QUARTER", 0)]),
		("shaders/passes/frame/skinning_cs.shader", [("D_MORPH", 0), ("D_DEFORMATION_VOLUME", 0)]),
		("shaders/passes/frame/skinning_cs.shader", [("D_MORPH", 1), ("D_DEFORMATION_VOLUME", 0)]),
		("shaders/passes/frame/skinning_cs.shader", [("D_MORPH", 0), ("D_DEFORMATION_VOLUME", 1)]),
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
		("shaders/passes/lighting/screen_space_reflections_classify_cs.shader", [("D_MSAA_NORMALS", 0)]),
		("shaders/passes/lighting/screen_space_reflections_cs.shader", [("D_PASS", 1), ("D_MSAA_NORMALS", 1)]),
		("shaders/passes/lighting/screen_space_reflections_cs.shader", [("D_PASS", 2), ("D_MSAA_NORMALS", 1)]),
		("shaders/passes/lighting/screen_space_reflections_cs.shader", [("D_PASS", 1), ("D_MSAA_NORMALS", 0)]),
		("shaders/passes/lighting/screen_space_reflections_cs.shader", [("D_PASS", 2), ("D_MSAA_NORMALS", 0)]),
		// Ambient occlusion's passes at the default r_ao_quality.
		("shaders/passes/lighting/gtao_cs.shader", [("D_PASS", 0), ("D_QUALITY", 2)]),
		("shaders/passes/lighting/gtao_cs.shader", [("D_PASS", 1), ("D_QUALITY", 2)]),
		("shaders/passes/lighting/gtao_cs.shader", [("D_PASS", 2), ("D_QUALITY", 2)]),
		("shaders/passes/lighting/gtao_cs.shader", [("D_PASS", 3), ("D_QUALITY", 2)]),
		("shaders/passes/lighting/gtao_cs.shader", [("D_PASS", 4), ("D_QUALITY", 2)]),
	];

	static readonly (string Shader, (string Name, int Value)[] Combos)[] gpuDrivenDispatches =
	[
		("shaders/passes/gpu_driven/borealis_gpu_driven_cull_cs.shader", []),
		("shaders/passes/gpu_driven/borealis_gpu_driven_mark_cs.shader", [("D_MSAA", 0)]),
		("shaders/passes/gpu_driven/borealis_gpu_driven_mark_cs.shader", [("D_MSAA", 1)]),
		("shaders/passes/gpu_driven/borealis_gpu_driven_mark_cs.shader", [("D_MASK_CLEAR", 1)]),
		("shaders/passes/gpu_driven/borealis_gpu_driven_compact_cs.shader", [("D_PARTS", 0)]),
		("shaders/passes/gpu_driven/borealis_gpu_driven_compact_cs.shader", [("D_PARTS", 1)]),
		("shaders/passes/gpu_driven/borealis_gpu_driven_compact_cs.shader", [("D_PARTS", 2)]),
		("shaders/passes/gpu_driven/borealis_gpu_driven_compact_cs.shader", [("D_PARTS", 3)]),
		("shaders/passes/gpu_driven/borealis_gpu_driven_compact_cs.shader", [("D_PARTS", 4)]),
		("shaders/passes/gpu_driven/borealis_meshlet_cull_cs.shader", []),
		("shaders/passes/gpu_driven/borealis_meshlet_cull_cs.shader", [("D_SORT", 1)]),
	];

	static readonly (string Shader, (string Name, int Value)[] Combos, Format Color, VertexStreamLayout Layout)[] objectDraws =
	[
		(MorphAtlas.Shader, [("D_COMPOSITETYPE", 0)], Format.RGBA16Float, MorphAtlas.Layout),
		(MorphAtlas.Shader, [("D_COMPOSITETYPE", 1)], Format.RGBA16Float, MorphAtlas.Layout),
	];

	Task loadPipelines;
	volatile bool stopLoadPipelines;

	/// <summary>Shadow quality used by the view's compute dispatches during the next load.</summary>
	public int LoadShadowFilterQuality { get; set; }

	/// <summary>
	/// Queue common pipelines at load start. The loading screen polls <see cref="CompilingShaders"/> while workers prepare
	/// variants and pipelines.
	/// </summary>
	internal void QueueLoadPipelines()
	{
		if ( !QueuesLoadPipelines || loadPipelines is { IsCompleted: false } ) return;
		var cull = GpuDrivenResidentCull ? ResidentCullShader : null;
		var library = Shaders;
		var gpu = Gpu;
		var objects = MaterialCache;
		var gpuDriven = GpuDriven;
		var shadowQuality = LoadShadowFilterQuality;
		int? Attribute( string name ) => name == "ShadowFilterQuality" ? shadowQuality : null;
		loadPipelines = Task.Run( () =>
		{
			if ( cull is not null ) Queue( gpu, library, cull, [], null, objectsWithConstants: objects );
			if ( library.Load( CubeFilterShader ) is { } filter )
			{
				foreach ( var combos in cubeFilterCombos ) Queue( gpu, library, filter, combos, null );
			}

			foreach ( var (path, combos) in gpuDriven ? objectDispatches.Concat( gpuDrivenDispatches ) : objectDispatches )
			{
				if ( !stopLoadPipelines && library.Load( path ) is { } shader ) Queue( gpu, library, shader, combos, objects, attributes: Attribute );
			}

			foreach ( var (path, combos, color, layout) in objectDraws )
			{
				if ( !stopLoadPipelines && library.Load( path ) is { } shader ) QueueParts( gpu, library, shader, combos, color, layout, objects );
			}
		} );
	}

	static readonly (string Shader, (string Name, int Value)[] Combos, Format Color, VertexStreamLayout Layout)[] startupDraws =
	[
		// PainterBatcher disables depth for screen UI. The default combo is neither this nor a world panel.
		("shaders/ui/ui_cssbox_batched.shader", [("D_NO_ZTEST", 1)], Format.RGBA8Unorm, null),
	];

	// The engine's own .shader draws redrawn every frame whatever the game: the UI's, post processing's, sprites' and lines'.
	// Their stand-ins (ShaderDrawer.StandIns) are made as the device starts, so their first draws draw with them while their
	// own variants and pipelines are made
	static readonly string[] standInShaders =
	[
		"shaders/ui/ui_cssbox_batched.shader",
		"shaders/ui/ui_cssbox.shader",
		"shaders/ui/ui_text.shader",
		"shaders/ui/ui_basic.shader",
		"shaders/ui/ui_filter.shader",
		"shaders/ui/ui_backdropfilter.shader",
		"shaders/ui/ui_borderwrap.shader",
		"shaders/ui/ui_dropshadow.shader",
		"shaders/postprocess/pp_uber.shader",
		"shaders/postprocess/pp_vignette.shader",
		"shaders/sprite/sprite_ps.shader",
		"shaders/line.shader",
	];

	Task startupPipelines;

	/// <summary>Warm first-frame pipelines and prepare engine shader stand-ins once per device. Panel apps only need UI shaders.</summary>
	public void QueueStartupPipelines( bool uiOnly = false, int shadowFilterQuality = 3 )
	{
		if ( !QueuesLoadPipelines || startupPipelines is not null ) return;
		var library = Shaders;
		var gpu = Gpu;
		var objects = MaterialCache;
		var passes = Passes;
		var useMaterialObjects = MaterialObjects;
		startupPipelines = Task.Run( () =>
		{
			foreach ( var (path, combos, color, layout) in startupDraws )
			{
				if ( !stopLoadPipelines && library.Load( path ) is { } shader ) QueueParts( gpu, library, shader, combos, color, layout, objects );
			}
			// World panels include the lighting library. A probe face can disable DDGI even in a lit scene,
			// so warm both fragment specializations with the view's shadow quality.
			if ( !uiOnly && !stopLoadPipelines && library.Load( "shaders/ui/ui_cssbox_batched.shader" ) is { } panel )
			{
				foreach ( var ddgi in new[] { 0, 1 } )
					QueueParts( gpu, library, panel, [("D_WORLDPANEL", 1)], Format.RGBA16Float, null, objects,
						name => name switch { "ShadowFilterQuality" => shadowFilterQuality, "DDGI_Enabled" => ddgi, _ => null } );
			}

			foreach ( var path in standInShaders )
			{
				if ( uiOnly && !path.StartsWith( "shaders/ui/", StringComparison.Ordinal ) ) continue;
				if ( stopLoadPipelines || library.Load( path ) is not { } shader ) continue;
				try
				{
					var keyed = passes.UseOffline ? KeyedCombos( shader, passes.GenericRuntimeCombos( shader ) ) : KeyedCombos( passes.ModuleOf( shader ) );
					foreach ( var mode in shader.Modes )
					{
						// Every value of the combos the stand-in keys by, when there are few (a sprite's opaque and text); else their first
						var standIns = 0;
						if ( ShaderDrawer.StandIns )
						{
							foreach ( var combos in keyed )
							{
								if ( library.MakeStandIn( shader, mode.Name, name => Combo( combos, name ) ) is not { } standIn ) break;
								ShaderDrawer.QueueStandInParts( gpu, standIn );
								standIns++;
							}
						}

						// Its own variant(s), made here so draws find them immediately and warmed with MaterialObjectCache's
						// layout so draws reuse the warmed parts instead of recompiling on the render thread
						var ownCombos = standIns == 0 ? keyed : (IReadOnlyList<(string Name, int Value)[]>)[[]];
						foreach ( var combos in ownCombos )
						{
							if ( stopLoadPipelines ) break;
							ShaderVariant own;
							using ( PassModules.WaitHere() ) own = library.Variant( shader, mode.Name, [], name => Combo( combos, name ), static _ => null, false, out _ );
							if ( own?.Vertex?.Bytecode is null || own.Mesh is not null ) continue;
							var sets = useMaterialObjects ? objects.LayoutOf( own, immediate: true ).Sets : null;
							var info = ShaderDrawer.GraphicsInfo( own, Format.RGBA8Unorm, Format.Unknown, 1, null, PrimitiveTopology.TriangleList, sets, false, 0 );
							gpu.WarmGraphicsPipeline( info );
						}
					}

					library.MadeAhead( shader );
				}
				catch ( Exception e ) when ( e is not OutOfMemoryException )
				{
					// Its draws make theirs where they're drawn, which reports what's wrong
				}
			}
		} );
	}

	// The load's own pipelines, and the parts of the fallbacks its materials draw with while theirs are made
	internal bool LoadPipelinesPending => loadPipelines is { IsCompleted: false } || Gpu.ComputePipelinesQueued > 0 || Gpu.FallbackPartsPending > 0;

	void StopLoadPipelines()
	{
		stopLoadPipelines = true;
		Shaders.ModuleVariantCreated = null;
		try
		{
			loadPipelines?.Wait();
			startupPipelines?.Wait();
		}
		catch ( AggregateException )
		{
			// The draw or dispatch reports pipeline failures.
		}
	}

	/// <summary>Wait for the load worker to finish queuing pipeline variants.</summary>
	internal void WaitForLoadPipelinesQueued() => loadPipelines?.Wait();

	/// <summary>Wait for the startup worker to finish queuing startup shaders and stand-ins.</summary>
	internal void WaitForStartupPipelinesQueued() => startupPipelines?.Wait();

	// Match the dispatch layout. The resident cull uses a material object only for variants with material constants.
	void Queue( Device gpu, ShaderLibrary library, ShaderFile shader, (string Name, int Value)[] combos, MaterialObjectCache objects, MaterialObjectCache objectsWithConstants = null, Func<string, int?> attributes = null )
	{
		try
		{
			for ( var tries = 0; tries < 2400 && !stopLoadPipelines; tries++ )
			{
				var variant = library.Variant( shader, shader.Modes[0].Name, [], name => Combo( combos, name ), attributes ?? (static _ => null), false, out var pending );
				// A compiling module may return a temporary program variant.
				if ( !pending && variant?.Compute?.Bytecode is null )
				{
					return;
				}
				if ( !pending )
				{
					if ( objectsWithConstants is not null && System.Linq.Enumerable.Any( variant.Resources, r => r.Kind == ShaderResourceKind.MaterialConstants ) ) objects = objectsWithConstants;
					gpu.QueueComputePipeline( ShaderDrawer.ComputeInfo( variant, objects?.LayoutOf( variant, immediate: true ).Sets ) );
					return;
				}

				Thread.Sleep( 50 );
			}
		}
		catch ( Exception e ) when ( e is not OutOfMemoryException )
		{
			// The dispatch reports what's wrong
		}
	}

	// Match the draw's material-object layout so its pipeline can reuse the warmed parts.
	void QueueParts( Device gpu, ShaderLibrary library, ShaderFile shader, (string Name, int Value)[] combos, Format color, VertexStreamLayout layout, MaterialObjectCache objects, Func<string, int?> attributes = null )
	{
		try
		{
			for ( var tries = 0; tries < 2400 && !stopLoadPipelines; tries++ )
			{
				var variant = library.Variant( shader, shader.Modes[0].Name, [], name => Combo( combos, name ), attributes ?? (static _ => null), false, out var pending );
				if ( !pending && variant?.Vertex?.Bytecode is null )
				{
					return;
				}
				if ( !pending )
				{
					var info = ShaderDrawer.GraphicsInfo( variant, color, Format.Unknown, 1, layout, PrimitiveTopology.TriangleList, objects.LayoutOf( variant, immediate: true ).Sets, false, 0 );
					gpu.WarmGraphicsPipeline( info );
					return;
				}

				Thread.Sleep( 50 );
			}
		}
		catch ( Exception e ) when ( e is not OutOfMemoryException )
		{
			// The draw reports what's wrong
		}
	}

	/// <summary>
	/// Cooked pipeline warmup excludes the combos read by generic uniforms, matching authoring stand-ins without source.
	/// </summary>
	static List<(string Name, int Value)[]> KeyedCombos( ShaderFile shader, IReadOnlyCollection<string> runtime )
	{
		var keyed = shader.Programs.Where( p => p?.Type is ShaderProgramType.Vertex or ShaderProgramType.Pixel )
			.SelectMany( p => p.DynamicCombos ).Where( c => !runtime.Contains( c.Name ) ).DistinctBy( c => c.Name ).ToList();
		if ( keyed.Count == 0 || keyed.Aggregate( 1L, ( n, c ) => n * (c.Max - c.Min + 1) ) > 4 ) return [[]];
		List<(string Name, int Value)[]> all = [[]];
		foreach ( var combo in keyed ) all = all.SelectMany( set => Enumerable.Range( combo.Min, combo.Max - combo.Min + 1 ).Select( v => set.Append( (combo.Name, v) ).ToArray() ) ).ToList();
		return all;
	}

	/// <summary>Authoring stand-ins key only by dynamic combos that the generic form cannot read at runtime.</summary>
	static List<(string Name, int Value)[]> KeyedCombos( Borealis.Slang.PassModule module )
	{
		List<(string Name, int Value)[]> first = [[]];
		if ( module is null ) return first;
		var kinds = new[] { Borealis.Slang.StageKind.Vertex, Borealis.Slang.StageKind.Pixel };
		var runtime = kinds.SelectMany( k => module.Generic( k )?.Runtime ?? [] ).ToHashSet( StringComparer.Ordinal );
		var keyed = kinds.SelectMany( module.Combos ).Where( c => !c.Static && c.Name != Borealis.Slang.PassModule.GpuDrivenCombo && !runtime.Contains( c.Name ) )
			.DistinctBy( c => c.Name ).ToList();
		if ( keyed.Count == 0 || keyed.Aggregate( 1L, ( n, c ) => n * (c.Max - c.Min + 1) ) > 4 ) return first;

		var all = new List<(string Name, int Value)[]> { Array.Empty<(string Name, int Value)>() };
		foreach ( var combo in keyed ) all = all.SelectMany( set => Enumerable.Range( combo.Min, combo.Max - combo.Min + 1 ).Select( v => set.Append( (combo.Name, v) ).ToArray() ) ).ToList();
		return all;
	}

	static int? Combo( (string Name, int Value)[] combos, string name )
	{
		foreach ( var (combo, value) in combos )
		{
			if ( combo == name ) return value;
		}

		return null;
	}
}
