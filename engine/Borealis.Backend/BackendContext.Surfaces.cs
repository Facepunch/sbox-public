using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Source2.Shaders;
using Sandbox.ShaderCompiler;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Borealis.Backend;

/// <summary>
/// CPU-driven surface draws push the material record offset. GPU-driven draws read it from the draw record in the vertex
/// stage and pass it to the pixel stage.
/// </summary>
internal sealed partial class BackendContext
{
	const string ForwardAlphaTestPass = ShaderPasses.Forward + "AlphaTest";
	const string ForwardTranslucentPass = ShaderPasses.Forward + "Translucent";

	/// <summary>The depth and shadow pass of a surface with a shadow of its own (a <c>ShadowOpacity</c> hook): depth dithered by its opacity.</summary>
	internal const string DepthTranslucentPass = ShaderPasses.Depth + "Translucent";

	static readonly StringToken LightmapCombo = new( "D_BAKED_LIGHTING_FROM_LIGHTMAP" );

	/// <summary><c>kMaterialOffsetPerPixel</c> in sbox/material.slang.</summary>
	internal const uint MaterialOffsetPerPixelId = 2;

	/// <summary><c>kSurfaceOpaqueFade</c> in sbox/surface_passes.slangh: the draw is of a fading object (<c>D_OPAQUE_FADE</c>).</summary>
	internal const uint OpaqueFadeId = 3;

	static readonly StringToken OpaqueFadeCombo = new( "D_OPAQUE_FADE" );

	/// <summary><c>kSurfaceSkybox</c> in sbox/surface_passes.slangh: the draw is in the 3D skybox's view (<c>D_SKYBOX</c>).</summary>
	internal const uint SkyboxId = 4;

	static readonly StringToken SkyboxCombo = new( "D_SKYBOX" );

	// A pass's skinned or lightmapped variant's name, without joining the strings every draw
	static string Named( string pass, string suffix ) => (pass, suffix) switch
	{
		(ShaderPasses.Depth, ShaderPasses.Skinned ) => ShaderPasses.Depth + ShaderPasses.Skinned,
		(ShaderPasses.Depth, ShaderPasses.Lightmapped ) => ShaderPasses.Depth + ShaderPasses.Lightmapped,
		(ShaderPasses.DepthAlphaTest, ShaderPasses.Skinned ) => ShaderPasses.DepthAlphaTest + ShaderPasses.Skinned,
		(ShaderPasses.DepthAlphaTest, ShaderPasses.Lightmapped ) => ShaderPasses.DepthAlphaTest + ShaderPasses.Lightmapped,
		(DepthTranslucentPass, ShaderPasses.Skinned ) => DepthTranslucentPass + ShaderPasses.Skinned,
		(DepthTranslucentPass, ShaderPasses.Lightmapped ) => DepthTranslucentPass + ShaderPasses.Lightmapped,
		(ShaderPasses.Forward, ShaderPasses.Skinned ) => ShaderPasses.Forward + ShaderPasses.Skinned,
		(ShaderPasses.Forward, ShaderPasses.Lightmapped ) => ShaderPasses.Forward + ShaderPasses.Lightmapped,
		(ForwardAlphaTestPass, ShaderPasses.Skinned ) => ForwardAlphaTestPass + ShaderPasses.Skinned,
		(ForwardAlphaTestPass, ShaderPasses.Lightmapped ) => ForwardAlphaTestPass + ShaderPasses.Lightmapped,
		(ForwardTranslucentPass, ShaderPasses.Skinned ) => ForwardTranslucentPass + ShaderPasses.Skinned,
		(ForwardTranslucentPass, ShaderPasses.Lightmapped ) => ForwardTranslucentPass + ShaderPasses.Lightmapped,
		_ => pass + suffix,
	};

	bool DrawSurface( SurfaceMaterial material, StringToken shaderMode, RenderMesh mesh, in RenderMesh.Draw draw, int firstInstance, int instances, int depthBias, float slopeScaledDepthBias, bool stripPixelShader, in IndirectDraws indirect )
	{
		if ( mesh.Geometry is not IBackendGeometry source || !source.Use() ) return false;
		if ( (indirect.InstanceIds ?? InstanceIds?.Resource as BackendBuffer) is not { } instanceIds ) return false;
		if ( device.Surfaces.For( material ) is not { } program ) return false;
		if ( !EnsureScope() ) return false;

		// The targets are this scope's only once it's open
		var r = recording;
		var noColor = stripPixelShader || r.Color is null;
		var state = DrawState( material, noColor );
		string name;
		if ( noColor )
		{
			// Translucent surfaces need their own shadow implementation to supply a depth or shadow pass.
			if ( !state.DepthWrite || state.Translucent )
			{
				if ( program.Pass( DepthTranslucentPass ) is null ) return false;
				name = DepthTranslucentPass;
			}
			else
			{
				name = state.AlphaTest ? ShaderPasses.DepthAlphaTest : ShaderPasses.Depth;
			}
		}
		else if ( shaderMode.Value != ForwardMode.Value )
		{
			return false;
		}
		else if ( state.DrawsTranslucent )
		{
			// Blended over the colour behind, or in the translucent layer: compiled translucent (opacity kept in alpha), as a
			// .shader's S_TRANSLUCENT is
			name = ForwardTranslucentPass;
		}
		else
		{
			name = state.AlphaTest && program.Pass( ForwardAlphaTestPass ) is not null ? ForwardAlphaTestPass : ShaderPasses.Forward;
		}

		// One-weight meshes skin in the vertex shader using bones from the transform buffer.
		var vertexCache = cacheDraw is not null;
		var pass = vertexCache ? program.Pass( Named( name, ShaderPasses.Skinned ) )
			: (LookupCombo( LightmapCombo ) is > 0 ? program.Pass( Named( name, ShaderPasses.Lightmapped ) ) : null) ?? program.Pass( name );

		if ( pass is null ) return false;

		var color = noColor ? Format.Unknown : FormatOfTarget( r.Color, r.Srgb );
		var depth = r.Depth is null ? Format.Unknown : BackendDevice.FormatOf( r.Depth );
		var geometry = GeometryFor( source, draw );

		var vertexConstants = SurfaceConstants( pass.Pass.Vertex, out var vertexKey );
		ulong pixelKey = 0;
		var pixelConstants = pass.Pass.Pixel is { } pixel ? SurfaceConstants( pixel, out pixelKey ) : null;
		// Use prepass coverage for cutouts so the colour pass keeps early depth testing.
		var depthEqual = (DepthDrawnFirst || CutoutsDepthDrawnFirst && state.AlphaTest && !SurfaceProgram.HasDepthBias( state )) && BackendDevice.ColourAfterDepthDrawn && !noColor && state.DepthWrite && !state.DrawsTranslucent;
		var samples = (r.Color ?? r.Depth).Samples;
		var pipeline = program.Pipeline( pass, geometry.Layout, color, depth, samples, vertexConstants, pixelConstants, vertexKey * 31 + pixelKey, state, opaqueFade: LookupCombo( OpaqueFadeCombo ) is > 0, depthEqual: depthEqual, specialized: program.Features( material ), normals: r.Normals is not null, tools: noColor ? ToolsPass.None : ToolsPass, stencil: OverlayStencil );
		var generic = GenericSurfacePipeline( program, pass, geometry.Layout, color, depth, samples, state, false, depthEqual, r.Normals is not null, noColor ? ToolsPass.None : ToolsPass, OverlayStencil, false, ref pipeline );
		if ( r.Pipeline != pipeline )
		{
			r.List.SetPipeline( pipeline );
			r.Pipeline = pipeline;
		}

		uncompressedTangentFrame = geometry.UncompressedTangentFrame;
		var record = device.Surfaces.Records.Offset( material, out drawRecords );

		// Both stages share the same view and attribute epoch.
		NextPassState( device.MaterialCache );
		boundRecords = default;
		BindSurface( pass, pass.Pass.Vertex, ShaderAbi.VertexSet, generic );
		if ( pass.Pass.Pixel is not null ) BindSurface( pass, pass.Pass.Pixel, ShaderAbi.FragmentSet, generic );
		if ( boundRecords.IsValid && boundRecords != drawRecords ) System.Threading.Interlocked.Increment( ref device.StaleRecordBindings );
		drawRecords = default;
		r.List.PushConstants( record );
		r.Binder = null;

		if ( noColor ) r.List.SetDepthBias( depthBias, slopeScaledDepthBias );
		else SurfaceProgram.ColorDepthBias( r.List, state );
		BackendDevice.SetStencilReference( r.List, depth, OverlayStencil );
		RecordDraw( r.List, geometry, instanceIds, draw, firstInstance, instances, indirect, material );
		return true;
	}

	/// <summary>Depth-only draws respect the shadow view's two-sided caster setting.</summary>
	SurfaceRenderState DrawState( SurfaceMaterial material, bool noColor )
	{
		var state = material.RenderState;
		return noColor && TwoSided && !state.TwoSided ? state with { TwoSided = true } : state;
	}

	/// <summary>
	/// Reuse buckets with matching pass, pipeline state and object attributes. Return null if the surface needs a
	/// CPU-driven draw.
	/// </summary>
	GpuDrivenBucket SurfaceBucket( SurfaceMaterial material, StringToken shaderMode, bool noColor, ShaderParameters attributes, long key, OverlayStencil stencil, bool skinned = false, bool vertexCache = false, ShaderParameters own = null, bool drawIds = false )
	{
		var state = DrawState( material, noColor );
		if ( noColor && (!state.DepthWrite || state.Translucent) ) return null;
		if ( !noColor && shaderMode.Value != ForwardMode.Value ) return null;
		if ( device.Surfaces.For( material ) is not { } program ) return null;
		if ( program.GpuDrivenPass( noColor, state.AlphaTest, LookupCombo( LightmapCombo ) is > 0, state.DrawsTranslucent, vertexCache ) is not { } pass ) return null;
		// A stage reading its draw's ids reads the draw's only in a batch drawn as one command from its first instance
		if ( pass.ReadsDrawIds && !drawIds ) return null;

		// Buckets split by the materials' features where a pixel stage reads them, each drawn with a pipeline specialised for them
		var depthOnly = pass.Pass.Pixel is null;
		var features = depthOnly ? null : program.Features( material );
		var head = BucketsOf( own );
		for ( int i = head; i >= openBucket; i = gpuDrivenBuckets[i].NextOfOwn )
		{
			var bucket = gpuDrivenBuckets[i];
			if ( ReferenceEquals( bucket.Surface, pass ) && bucket.AttributesKey == key && bucket.NoColor == noColor && bucket.SurfaceState == state && ReferenceEquals( bucket.SurfaceFeatures, features )
				&& bucket.Stencil == stencil && bucket.Skinned == skinned ) return bucket;
		}

		var made = NewBucket( own, head );
		made.Variant = null;
		made.Material = null;
		made.CpuDriven = null;
		made.Surface = pass;
		made.SurfaceProgram = program;
		made.SurfacePositionsOnly = !program.Displaces;
		made.Attributes = attributes;
		made.AttributesKey = key;
		made.DepthOnly = depthOnly;
		made.NoColor = noColor;
		made.Stencil = stencil;
		made.SurfaceState = state;
		made.SurfaceFeatures = features;
		made.PixelMaterial = 0;
		made.Batches.Clear();
		made.Commands = 0;
		made.Ids = false;
		made.Skinned = skinned;
		made.Own = own;
		made.Fragments = 0;
		made.MeshletChunks32 = made.MeshletChunks16 = 0;
		made.LargestIndices = 0;
		return made;
	}

	/// <summary>
	/// A draw's vertex and pixel material records: a surface's one record (its surface struct) for both stages,
	/// or a variant's per stage.
	/// </summary>
	(uint Vertex, uint Pixel) Records( GpuDrivenTables tables, GpuDrivenBucket bucket, GpuMaterial material, bool uncompressedTangentFrame ) =>
		bucket.Surface is not null ? Records( tables, bucket, material, uncompressedTangentFrame, 0, 0 )
		: Records( tables, bucket, material, uncompressedTangentFrame, bucket.Variant.Vertex is { } vertex ? AttributeHash( vertex ) : 0, (!bucket.DepthOnly || bucket.Ids && !bucket.IdsShader) && bucket.Variant.Pixel is { } pixel ? AttributeHash( pixel ) : 0 );

	/// <summary>The same with the bucket's stages' attribute hashes (<see cref="AttributeHash"/>) already worked out.</summary>
	(uint Vertex, uint Pixel) Records( GpuDrivenTables tables, GpuDrivenBucket bucket, GpuMaterial material, bool uncompressedTangentFrame, int vertexAttributes, int pixelAttributes )
	{
		if ( bucket.Surface is not null )
		{
			var surface = (SurfaceMaterial)material;
			var key = new GpuDrivenTables.MaterialRecordKey( surface, surface.Version, null, false, 0 );
			var size = (Math.Max( surface.RecordSize, 4 ) + 15) & ~15;
			var record = tables.Material( key, size, surface, static ( s, bytes ) =>
			{
				bytes.Clear();
				s.WriteRecord( bytes, static ( texture, srgb ) => texture.ViewIndex( srgb, TextureViewDimension.Default ) );
			} );
			return (record, record);
		}

		var cpuDriven = (BackendMaterial)material;
		return (MaterialRecord( tables, cpuDriven, bucket.Variant.Vertex, uncompressedTangentFrame, vertexAttributes ), bucket.DepthOnly && !(bucket.Ids && !bucket.IdsShader) ? 0 : MaterialRecord( tables, cpuDriven, bucket.Variant.Pixel, uncompressedTangentFrame, pixelAttributes ));
	}

	/// <summary>
	/// The GPU-driven run being drawn is the visibility-driven forward pass's lists: only triangles the view's ids prepass
	/// drew, each with its depth already written.
	/// </summary>
	bool surfaceDepthFromIds;

	/// <summary>Bind the surface pipeline for pulled vertices, including the ID targets for a visibility prepass.</summary>
	void BindSurfaceGpuDriven( GpuDrivenBucket bucket, Format color, Format depth, int samples, bool ids )
	{
		var r = recording;
		var pass = bucket.Surface;

		// Reuse prepass coverage for cutouts so MSAA edge samples agree. A surface with a colour depth bias must
		// write its own depth because the prepass draws it unbiased.
		var biasedCutout = bucket.SurfaceState.AlphaTest && SurfaceProgram.HasDepthBias( bucket.SurfaceState );
		var depthEqual = (surfaceDepthFromIds && !biasedCutout || ((DepthDrawnFirst || CutoutsDepthDrawnFirst && bucket.SurfaceState.AlphaTest && !SurfaceProgram.HasDepthBias( bucket.SurfaceState )) && BackendDevice.ColourAfterDepthDrawn)) && !ids && color != Format.Unknown && !bucket.NoColor && !bucket.IdsShader
			&& bucket.SurfaceState.DepthWrite && !bucket.SurfaceState.DrawsTranslucent;
		var vertexConstants = SurfaceConstants( pass.Pass.Vertex, out var vertexKey, gpuDriven: true );
		ulong pixelKey = 0;
		var pixelConstants = pass.Pass.Pixel is { } pixel ? SurfaceConstants( pixel, out pixelKey, gpuDriven: true ) : null;
		var tools = bucket.NoColor || color == Format.Unknown ? ToolsPass.None : ToolsPass;
		var pipeline = bucket.SurfaceProgram.Pipeline( pass, device.PulledLayout, color, depth, samples, vertexConstants, pixelConstants, vertexKey * 31 + pixelKey, bucket.SurfaceState, ids, LookupCombo( OpaqueFadeCombo ) is > 0, depthEqual, bucket.SurfaceFeatures, r.Normals is not null, tools, bucket.Stencil );
		var generic = GenericSurfacePipeline( bucket.SurfaceProgram, pass, device.PulledLayout, color, depth, samples, bucket.SurfaceState, ids, depthEqual, r.Normals is not null, tools, bucket.Stencil, true, ref pipeline );
		if ( r.Pipeline != pipeline )
		{
			r.List.SetPipeline( pipeline );
			r.Pipeline = pipeline;
		}

		NextPassState( device.MaterialCache );
		BindSurface( pass, pass.Pass.Vertex, ShaderAbi.VertexSet, generic );
		if ( pass.Pass.Pixel is not null ) BindSurface( pass, pass.Pass.Pixel, ShaderAbi.FragmentSet, generic );
		r.Binder = null;

		// Colour with the surface's own depth bias (a static overlay's); depth and ids passes set the pass's after binding
		if ( !ids && color != Format.Unknown && !bucket.NoColor ) SurfaceProgram.ColorDepthBias( r.List, bucket.SurfaceState );
		BackendDevice.SetStencilReference( r.List, depth, bucket.Stencil );
	}

	/// <summary>
	/// While a specialised pipeline compiles, a ready generic pipeline can read the same slot values from
	/// <c>$Globals</c>. Both pipelines use the same targets and render state.
	/// </summary>
	bool GenericSurfacePipeline( SurfaceProgram program, SurfaceProgram.PassObjects pass, VertexLayout layout, Format color, Format depth, int samples, SurfaceRenderState state, bool ids, bool depthEqual, bool normals, ToolsPass tools, OverlayStencil stencil, bool gpuDriven, ref PipelineHandle pipeline )
	{
		var surfaces = device.Surfaces;
		if ( !surfaces.GenericDraws || (!surfaces.ForceGeneric && Gpu.IsReady( pipeline )) ) return false;

		// Behind a loading screen nobody sees what's skipped, and every first draw would ask; a tools pass draws with the
		// engine's pixel stage
		if ( device.Loading && !surfaces.ForceGeneric || tools != ToolsPass.None )
		{
			System.Threading.Interlocked.Increment( ref surfaces.genericNotTried );
			return false;
		}

		var perPixel = gpuDriven || surfaces.MaterialOffsetPerPixel;
		var fade = LookupCombo( OpaqueFadeCombo ) is > 0;
		var skybox = LookupCombo( SkyboxCombo ) is > 0 && ReadsSkybox( pass.Pass );
		var vertex = GenericConstants( pass.Pass.Vertex, perPixel, fade, skybox );
		var pixel = pass.Pass.Pixel is { } stage ? GenericConstants( stage, perPixel, fade, skybox ) : null;
		if ( vertex is null || pass.Pass.Pixel is not null && pixel is null || pass.Pass.Vertex.Specializations.Count == 0 && (pass.Pass.Pixel is null || pass.Pass.Pixel.Specializations.Count == 0) )
		{
			System.Threading.Interlocked.Increment( ref surfaces.genericNone );
			return false;
		}

		var made = program.Pipeline( pass, layout, color, depth, samples, vertex, pixel, GenericKey( perPixel, fade, skybox ), state, ids, fade, depthEqual, null, normals, tools, stencil, generic: true );
		if ( !made.IsValid || !Gpu.IsReady( made ) )
		{
			System.Threading.Interlocked.Increment( ref surfaces.genericNotReady );
			return false;
		}

		pipeline = made;
		surfaces.CountGeneric( (long)Gpu.FrameNumber );
		return true;
	}

	/// <summary>A generic pipeline's constants key: only the backend's own constants tell them apart.</summary>
	internal static ulong GenericKey( bool perPixel, bool fade, bool skybox ) => (perPixel ? 1u : 2u) + (fade ? 4u : 0u) + (skybox ? 8u : 0u);

	static readonly ConditionalWeakTable<CompiledStage, StrongBox<bool>> readsSkybox = new();

	/// <summary>
	/// Stages that omit the skybox constant can share a pipeline between skybox and ordinary draws. Assume the stage
	/// reads it when SPIR-V is unavailable.
	/// </summary>
	internal static bool ReadsSkybox( CompiledStage stage ) => stage is not null && readsSkybox.GetValue( stage,
		static s => new StrongBox<bool>( s.Spirv is not { Length: > 0 } spirv || global::Sandbox.ShaderCompiler.Spirv.SpecializationIds( spirv ).Contains( (int)SkyboxId ) ) ).Value;

	/// <summary>Whether either of a pass's stages declares <see cref="SkyboxId"/> (<see cref="ReadsSkybox(CompiledStage)"/>).</summary>
	internal static bool ReadsSkybox( CompiledPass pass ) => pass is not null && (ReadsSkybox( pass.Vertex ) || ReadsSkybox( pass.Pixel ));

	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CompiledStage, SpecializationConstant[][]> genericConstants = new();
	static readonly SpecializationConstant[] noGenericForm = [];

	/// <summary><see cref="GenericSurfaceConstants"/>, made once per stage and flags.</summary>
	internal static SpecializationConstant[] GenericConstants( CompiledStage stage, bool perPixel, bool fade, bool skybox )
	{
		skybox &= ReadsSkybox( stage );
		var made = genericConstants.GetValue( stage, static _ => new SpecializationConstant[8][] );
		var index = (perPixel ? 1 : 0) | (fade ? 2 : 0) | (skybox ? 4 : 0);
		var constants = made[index] ??= GenericSurfaceConstants( stage, perPixel, fade, skybox ) ?? noGenericForm;
		return constants.Length == 0 ? null : constants;
	}

	/// <summary>
	/// Generic stages read specialization slots from <c>$Globals</c>. Return null for stages that require slots but
	/// lack a generic form.
	/// </summary>
	internal static SpecializationConstant[] GenericSurfaceConstants( CompiledStage stage, bool perPixel, bool fade, bool skybox )
	{
		var slots = stage.Specializations.Count;
		if ( slots > 0 && !stage.HasGenericForm ) return null;
		var constants = new SpecializationConstant[slots + 3];
		for ( int i = 0; i < slots; i++ ) constants[i] = new SpecializationConstant( (uint)(stage.Specializations[i].Id + CompiledStage.BakedSwitchOffset), 0 );
		constants[^3] = new SpecializationConstant( SkyboxId, skybox ? 1u : 0u );
		constants[^2] = new SpecializationConstant( MaterialOffsetPerPixelId, perPixel ? 1u : 0u );
		constants[^1] = new SpecializationConstant( OpaqueFadeId, fade ? 1u : 0u );
		return constants;
	}

	/// <summary>Use recent slot values or their defaults to prepare pipelines ahead of a draw.</summary>
	internal static SpecializationConstant[] LikelySurfaceConstants( CompiledStage stage, bool perPixel, IReadOnlyDictionary<string, int> seen )
	{
		var constants = new SpecializationConstant[stage.Specializations.Count + 3];
		for ( int i = 0; i < stage.Specializations.Count; i++ )
		{
			var slot = stage.Specializations[i];
			var value = seen.TryGetValue( slot.Attribute, out var looked ) ? looked : (int)(slot.Annotations?.Default is { Length: > 0 } d ? d[0] : 0);
			constants[i] = new SpecializationConstant( (uint)slot.Id, (uint)value );
		}

		constants[^3] = new SpecializationConstant( SkyboxId, 0 );
		constants[^2] = new SpecializationConstant( MaterialOffsetPerPixelId, perPixel ? 1u : 0u );
		constants[^1] = new SpecializationConstant( OpaqueFadeId, 0 );
		return constants;
	}

	/// <summary>
	/// Resolve each specialization from its attribute, then its dynamic combo, then its default. The pipeline key
	/// includes the resolved values.
	/// </summary>
	SpecializationConstant[] SurfaceConstants( CompiledStage stage, out ulong key, bool gpuDriven = false )
	{
		// GPU-driven draws have no per-draw push constant, so their pixel stage receives the material record offset
		// from the vertex stage.
		var perPixel = gpuDriven || device.Surfaces.MaterialOffsetPerPixel;
		var info = StageBindings( stage );

		var version = attributes.Version;
		var parent = attributes.Parent;
		var layer = info.SpecializationsLayered( stage, device ) ? layerEpoch : 0;
		var memo = info.Memo;
		for ( int m = 0; m < memo.Length; m++ )
		{
			ref var seen = ref memo[m];
			if ( seen.Constants is not null && seen.Version == version && ReferenceEquals( seen.Parent, parent ) && ReferenceEquals( seen.Combos, layerCombos ) && seen.Layer == layer && seen.PerPixel == perPixel )
			{
				key = seen.Key;
				return seen.Constants;
			}
		}

		var made = SurfaceConstantsLookedUp( stage, info, perPixel, out key );
		memo[info.NextMemo] = new SurfaceStageBindings.Remembered( version, parent, layerCombos, layer, perPixel, made, key );
		info.NextMemo = (info.NextMemo + 1) % memo.Length;
		return made;
	}

	/// <summary>A specialization slot's value for this draw: its attribute's, else the dynamic combo of that name, else its default.</summary>
	int SpecializationValue( CompiledStage stage, SurfaceStageBindings info, int slot ) =>
		Integer( Lookup( info.SpecializationTokens[slot] ) ) ?? LookupCombo( info.SpecializationTokens[slot] ) ?? (int)(stage.Specializations[slot].Annotations?.Default is { Length: > 0 } d ? d[0] : 0);

	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CompiledStage, int[]> slotMembers = new();

	/// <summary>By specialization slot, its <c>$Globals</c> member's index (vfx keeps one under the global's name), -1 for none.</summary>
	internal static int[] SlotMembers( CompiledStage stage ) => slotMembers.GetValue( stage, static s =>
	{
		var members = new int[s.Specializations.Count];
		for ( int i = 0; i < members.Length; i++ )
		{
			members[i] = -1;
			for ( int m = 0; s.Globals is not null && m < s.Globals.Members.Count; m++ )
			{
				if ( s.Globals.Members[m].Name == s.Specializations[i].Name ) members[i] = m;
			}
		}

		return members;
	} );

	SpecializationConstant[] SurfaceConstantsLookedUp( CompiledStage stage, SurfaceStageBindings info, bool perPixel, out ulong key )
	{
		var fade = LookupCombo( OpaqueFadeCombo ) is > 0;
		var skybox = LookupCombo( SkyboxCombo ) is > 0 && ReadsSkybox( stage );
		key = (perPixel ? 1u : 2u) + (fade ? 4u : 0u) + (skybox ? 8u : 0u);
		Span<int> values = stackalloc int[stage.Specializations.Count];
		for ( int i = 0; i < values.Length; i++ )
		{
			// An attribute's value, else a dynamic combo of that name (a converted shader's D_GRID), else the default
			values[i] = SpecializationValue( stage, info, i );
			key = key * 1000003 + (uint)values[i] + 1;
		}

		// Reuse the constants array for specialization values already seen by this stage.
		if ( info.LastConstants is not null && info.LastConstantsKey == key ) return info.LastConstants;
		if ( info.Made.TryGetValue( key, out var made ) )
		{
			(info.LastConstants, info.LastConstantsKey) = (made, key);
			return made;
		}

		var constants = new SpecializationConstant[values.Length + 3];
		constants[^3] = new SpecializationConstant( SkyboxId, skybox ? 1u : 0u );
		constants[^2] = new SpecializationConstant( MaterialOffsetPerPixelId, perPixel ? 1u : 0u );
		constants[^1] = new SpecializationConstant( OpaqueFadeId, fade ? 1u : 0u );
		for ( int i = 0; i < values.Length; i++ ) constants[i] = new SpecializationConstant( (uint)stage.Specializations[i].Id, (uint)values[i] );
		(info.LastConstants, info.LastConstantsKey) = (constants, key);
		if ( info.Made.Count < 16 ) info.Made[key] = constants;

		// What programs compiled later make their parts ahead with
		for ( int i = 0; i < values.Length; i++ ) device.Surfaces.SpecializationLookedUp( stage.Specializations[i].Attribute, values[i] );
		return constants;
	}

	/// <summary>Per-context binding tokens, samplers and specialization values cached for a stage.</summary>
	sealed class SurfaceStageBindings
	{
		public readonly StringToken[] Tokens;
		public readonly SamplerHandle[] Samplers;
		public readonly StringToken[] SpecializationTokens;
		public SpecializationConstant[] LastConstants;
		public ulong LastConstantsKey;

		/// <summary>The constants made for each set of values, a few of them.</summary>
		public readonly Dictionary<ulong, SpecializationConstant[]> Made = new();

		/// <summary>What the specialization slots were looked up as, by what they were looked up from: the last few.</summary>
		public readonly Remembered[] Memo = new Remembered[4];
		public int NextMemo;

		public readonly record struct Remembered( int Version, BackendParameters Parent, string Combos, long Layer, bool PerPixel, SpecializationConstant[] Constants, ulong Key );

		bool specializationsLayered;
		int specializationsLayeredVersion = int.MinValue;

		/// <summary>
		/// Whether an object's attributes can set a specialization slot's attribute (without material objects, which keep the
		/// names and combos objects set, assumed so).
		/// </summary>
		public bool SpecializationsLayered( CompiledStage stage, BackendDevice device )
		{
			if ( !device.MaterialObjects ) return true;
			if ( SpecializationTokens.Length == 0 ) return false;
			var cache = device.MaterialCache;
			var version = cache.LayerNames;
			if ( specializationsLayeredVersion == version ) return specializationsLayered;

			var layered = false;
			foreach ( var token in SpecializationTokens ) layered |= cache.IsLayerName( token.Value );
			(specializationsLayered, specializationsLayeredVersion) = (layered, version);
			return layered;
		}

		/// <summary>The pass state (the context's pass epoch) and list <see cref="Bound"/> was resolved in.</summary>
		public long Epoch = -1;
		public CommandList List;

		/// <summary>By binding, what it bound in that pass state, where <see cref="Resolved"/>.</summary>
		public readonly Binding[] Bound;
		public readonly bool[] Resolved;

		/// <summary>The <c>UncompressedTangentFrame</c> the bound <c>$Globals</c> were written with.</summary>
		public bool Tangent;

		/// <summary>The stage's bindings, their kinds and binding numbers, read once rather than through the stage's list per bind.</summary>
		public readonly ShaderBinding[] Bindings;
		public readonly BindingKind[] Kinds;
		public readonly int[] Numbers;

		/// <summary>By set (0 to 3), the indices of the stage's bindings in it, in order.</summary>
		public readonly int[][] InSet = new int[4][];

		/// <summary>By binding, whether an object's attributes can set what it reads, as of the cache's layer names version.</summary>
		bool[] objectNames;
		int objectNamesVersion = -1;

		public SurfaceStageBindings( CompiledStage stage, ShaderDefaults defaults )
		{
			Tokens = new StringToken[stage.Bindings.Count];
			Samplers = new SamplerHandle[stage.Bindings.Count];
			for ( int i = 0; i < Tokens.Length; i++ )
			{
				var b = stage.Bindings[i];
				Tokens[i] = Token( b.Name );
				if ( b.Kind == BindingKind.Sampler ) Samplers[i] = defaults.Sampler( SurfaceSampler( b.Annotations ) );
			}

			SpecializationTokens = new StringToken[stage.Specializations.Count];
			for ( int i = 0; i < SpecializationTokens.Length; i++ ) SpecializationTokens[i] = Token( stage.Specializations[i].Attribute );

			Bound = new Binding[stage.Bindings.Count];
			Resolved = new bool[stage.Bindings.Count];

			Bindings = new ShaderBinding[stage.Bindings.Count];
			Kinds = new BindingKind[Bindings.Length];
			Numbers = new int[Bindings.Length];
			var inSet = new List<int>[InSet.Length];
			for ( int i = 0; i < Bindings.Length; i++ )
			{
				var b = Bindings[i] = stage.Bindings[i];
				(Kinds[i], Numbers[i]) = (b.Kind, b.Binding);
				if ( (uint)b.Set < (uint)InSet.Length ) (inSet[b.Set] ??= []).Add( i );
			}

			for ( int set = 0; set < InSet.Length; set++ ) InSet[set] = inSet[set]?.ToArray() ?? [];
		}

		/// <summary>By binding, whether an object's attributes (<see cref="MaterialObjectCache.IsLayerName"/>) can set what it reads.</summary>
		public bool[] ObjectNames( CompiledStage stage, MaterialObjectCache cache )
		{
			var version = cache.LayerNames;
			if ( objectNames is not null && objectNamesVersion == version ) return objectNames;

			var names = new bool[Tokens.Length];
			for ( int i = 0; i < names.Length; i++ )
			{
				names[i] = stage.Bindings[i].Kind switch
				{
					BindingKind.Sampler or BindingKind.MaterialRecords or BindingKind.StorageTexture => false,
					BindingKind.Globals => stage.Globals is { } globals && AnyLayerName( GlobalLayouts.GetValue( globals, static g => new SurfaceGlobalsLayout( g ) ).Tokens, cache ),
					_ => cache.IsLayerName( Tokens[i].Value ),
				};
			}

			(objectNames, objectNamesVersion) = (names, version);
			return names;
		}

		static bool AnyLayerName( StringToken[] tokens, MaterialObjectCache cache )
		{
			foreach ( var token in tokens )
			{
				if ( cache.IsLayerName( token.Value ) ) return true;
			}

			return false;
		}
	}

	readonly System.Runtime.CompilerServices.ConditionalWeakTable<CompiledStage, SurfaceStageBindings> surfaceStageBindings = new();

	SurfaceStageBindings StageBindings( CompiledStage stage )
	{
		if ( surfaceStageBindings.TryGetValue( stage, out var info ) ) return info;
		info = new SurfaceStageBindings( stage, device.Defaults );
		surfaceStageBindings.AddOrUpdate( stage, info );
		return info;
	}

	// The bound records buffer must match the buffer containing this draw's record.
	BufferHandle drawRecords, boundRecords;

	// Up to 64 bindings on the stack, each written before it's read: not cleared first, a bind at a time
	[System.Runtime.CompilerServices.SkipLocalsInit]
	void BindSurface( SurfaceProgram.PassObjects pass, CompiledStage stage, int set, bool generic = false )
	{
		if ( !pass.Sets[set].IsValid ) return;
		var info = StageBindings( stage );
		var list = recording.List;
		if ( !device.SurfacePassBindings ) info.Epoch = -1;
		if ( info.Epoch != passEpoch || !ReferenceEquals( info.List, list ) )
		{
			(info.Epoch, info.List) = (passEpoch, list);
			info.Resolved.AsSpan().Clear();
		}

		var perObject = layerEpoch != 0 ? info.ObjectNames( stage, device.MaterialCache ) : null;
		var inSet = info.InSet[set];
		if ( inSet.Length > 64 ) throw new InvalidOperationException( $"{stage.Entry} binds more than 64 resources in set {set}" );
		Span<Binding> bindings = stackalloc Binding[64];
		var count = 0;
		foreach ( var i in inSet )
		{
			var kind = info.Kinds[i];

			// Writing a record can grow the buffer. Its offset may fall outside the buffer cached with the pass
			// state.
			if ( kind == BindingKind.MaterialRecords )
			{
				boundRecords = drawRecords.IsValid ? drawRecords : device.Surfaces.Records.Buffer;
				bindings[count++] = Binding.Storage( info.Numbers[i], boundRecords );
				continue;
			}

			var globals = kind == BindingKind.Globals;

			// A generic pipeline reads the stage's specialization values from its $Globals: this draw's, never the pass state's
			if ( globals && generic && stage.Specializations.Count > 0 )
			{
				bindings[count++] = SurfaceGlobals( stage.Globals, info.Numbers[i], stage );
				continue;
			}

			if ( perObject is not null && perObject[i] )
			{
				bindings[count++] = SurfaceBinding( stage, info.Bindings[i], info.Tokens[i], info.Samplers[i] );
				continue;
			}

			if ( !info.Resolved[i] || (globals && info.Tangent != uncompressedTangentFrame) )
			{
				info.Bound[i] = SurfaceBinding( stage, info.Bindings[i], info.Tokens[i], info.Samplers[i] );
				info.Resolved[i] = true;
				if ( globals ) info.Tangent = uncompressedTangentFrame;
			}

			bindings[count++] = info.Bound[i];
		}

		list.SetBindings( set, pass.Sets[set], bindings[..count] );
	}

	Binding SurfaceBinding( CompiledStage stage, ShaderBinding b, StringToken token, SamplerHandle sampler )
	{
		var defaults = device.Defaults;
		switch ( b.Kind )
		{
			case BindingKind.Globals:
				return SurfaceGlobals( stage.Globals, b.Binding );

			case BindingKind.MaterialRecords:
				return Binding.Storage( b.Binding, device.Surfaces.Records.Buffer );

			case BindingKind.ConstantBuffer:
				{
					var data = Lookup( token ) as byte[];
					var size = (Math.Max( data?.Length ?? 0, b.Size ) + 15) & ~15;
					if ( size == 0 ) return Binding.Uniform( b.Binding, defaults.Uniform, 0, ShaderDefaults.UniformSize );
					return SurfaceConstantBuffer( token, data, size, b.Binding );
				}

			case BindingKind.Buffer:
				return Lookup( token ) is GpuBuffer { Resource: BackendBuffer { Live: true } buffer } ? Binding.Storage( b.Binding, buffer.Handle ) : Binding.Storage( b.Binding, defaults.Storage );

			case BindingKind.Sampler:
				return Binding.SamplerState( b.Binding, sampler );

			case BindingKind.StorageTexture:
				return Binding.StorageTexture( b.Binding, defaults.StorageTexture( Dimension( b.Shape ) ) );

			default:
				{
					var expected = b.Shape switch
					{
						TextureShape.Cube => TextureDimension.TextureCube,
						TextureShape.CubeArray => TextureDimension.TextureCubeArray,
						TextureShape.Texture3D => TextureDimension.Texture3D,
						TextureShape.Texture2DArray => TextureDimension.Texture2DArray,
						_ => TextureDimension.Texture2D,
					};

					if ( Lookup( token ) is not BackendTexture { IsValid: true } texture || texture.Dimension != expected || texture.Samples > 1 || SampledLayoutOf( texture ) != ImageLayout.ShaderRead )
					{
						if ( Lookup( token ) is BackendTexture { IsValid: true } wrong && (wrong.Dimension != expected || wrong.Samples > 1) ) BindingChecks.WrongShape( b.Name, expected, false, wrong );
						return Binding.Sampled( b.Binding, defaults.Texture( Dimension( b.Shape ) ) );
					}

					var srgb = (b.Annotations?.SrgbRead ?? false) && Gpu.InfoOf( texture.Handle ).Format.HasSrgb();
					return Binding.Sampled( b.Binding, texture.Handle, srgb );
				}
		}
	}

	/// <summary>
	/// A constant buffer an attribute holds, in upload memory: the same bytes as its last upload in this list bind that
	/// again, so stages reading it in one list bind the same set.
	/// </summary>
	Binding SurfaceConstantBuffer( StringToken token, byte[] data, int size, int binding )
	{
		var session = recording.Started;
		var length = data?.Length ?? 0;
		if ( !constantBuffersWritten.TryGetValue( (token.Value, size), out var written ) ) constantBuffersWritten[(token.Value, size)] = written = new ConstantBufferWritten( size );
		if ( written.Session == session && written.Length == length && (data is null || data.AsSpan().SequenceEqual( written.Bytes.AsSpan( 0, length ) )) ) return Binding.Uniform( binding, written.Buffer, written.Offset, size );

		var allocation = List.AllocateUpload( size, Gpu.Capabilities.UniformAlignment );
		allocation.Data[..size].Clear();
		data?.CopyTo( allocation.Data );
		data?.CopyTo( written.Bytes, 0 );
		(written.Session, written.Length, written.Buffer, written.Offset) = (session, length, allocation.Buffer, allocation.Offset);
		return Binding.Uniform( binding, allocation.Buffer, allocation.Offset, size );
	}

	/// <summary>What <see cref="SurfaceConstantBuffer"/> last uploaded for an attribute at a size: in which list, where, and its bytes.</summary>
	sealed class ConstantBufferWritten( int size )
	{
		public readonly byte[] Bytes = new byte[size];
		public long Session = -1;
		public int Length;
		public BufferHandle Buffer;
		public long Offset;
	}

	readonly Dictionary<(uint Token, int Size), ConstantBufferWritten> constantBuffersWritten = new();

	internal static SpirvImageDimension Dimension( TextureShape shape ) => shape switch
	{
		TextureShape.Cube => SpirvImageDimension.Cube,
		TextureShape.CubeArray => SpirvImageDimension.CubeArray,
		TextureShape.Texture3D => SpirvImageDimension.Texture3D,
		TextureShape.Texture2DArray => SpirvImageDimension.Texture2DArray,
		_ => SpirvImageDimension.Texture2D,
	};

	/// <summary>
	/// Cache pass values for <c>$Globals</c> and apply object overrides at bind time. Identical blocks in the same list
	/// can reuse the previous upload.
	/// </summary>
	Binding SurfaceGlobals( GlobalConstants globals, int binding, CompiledStage generic = null )
	{
		var size = Math.Max( globals?.Size ?? 16, 16 );
		if ( globals is null )
		{
			var zeros = List.AllocateUpload( size, Gpu.Capabilities.UniformAlignment );
			zeros.Data[..size].Clear();
			return Binding.Uniform( binding, zeros.Buffer, zeros.Offset, size );
		}

		var layout = GlobalLayouts.GetValue( globals, static g => new SurfaceGlobalsLayout( g ) );
		if ( !globalsWritten.TryGetValue( layout, out var written ) ) globalsWritten[layout] = written = new GlobalsWritten( size );
		var session = recording.Started;
		var cache = device.MaterialCache;
		var layerNames = device.MaterialObjects ? cache.LayerNames : -2;
		if ( written.Layered is null || written.LayerNames != layerNames )
		{
			// Which members an object's attributes can set, as of the cache's layer names (without material objects, which
			// keep them, any)
			written.Layered ??= new bool[layout.Bound.Length];
			written.AnyLayered = false;
			for ( int a = 0; a < layout.Bound.Length; a++ )
			{
				written.Layered[a] = globals.Members[layout.Bound[a]].Attribute != "UncompressedTangentFrame" && (layerNames == -2 || cache.IsLayerName( layout.Tokens[a].Value ));
				written.AnyLayered |= written.Layered[a];
			}

			(written.LayerNames, written.PassEpoch) = (layerNames, -1);
		}

		Span<float> value = stackalloc float[16];
		if ( written.PassEpoch != passEpoch || written.PassSession != session || written.Tangent != uncompressedTangentFrame )
		{
			// Start with the stage's precomputed defaults and resolve the pass attributes once.
			var block = written.PassBlock.AsSpan( 0, size );
			layout.Defaults.AsSpan( 0, Math.Min( layout.Defaults.Length, size ) ).CopyTo( block );
			if ( layout.Defaults.Length < size ) block[layout.Defaults.Length..].Clear();
			for ( int a = 0; a < layout.Bound.Length; a++ )
			{
				if ( written.Layered[a] ) continue;
				var member = globals.Members[layout.Bound[a]];
				int count;
				if ( member.Attribute == "UncompressedTangentFrame" )
				{
					value[0] = uncompressedTangentFrame ? 1 : 0;
					count = 1;
				}
				else
				{
					count = Components( attributes.Get( layout.Tokens[a] ), value );
				}

				if ( count > 0 ) SurfaceGlobalsLayout.Write( block, member, value[..count] );
			}

			(written.PassEpoch, written.PassSession, written.Tangent) = (passEpoch, session, uncompressedTangentFrame);
		}

		// The members an object's attributes can set, over the pass state's block
		var data = written.PassBlock.AsSpan( 0, size );
		if ( written.AnyLayered )
		{
			data = written.Scratch.AsSpan( 0, size );
			written.PassBlock.AsSpan( 0, size ).CopyTo( data );
			for ( int a = 0; a < layout.Bound.Length; a++ )
			{
				if ( !written.Layered[a] ) continue;
				var count = Components( Lookup( layout.Tokens[a] ), value );
				if ( count > 0 ) SurfaceGlobalsLayout.Write( data, globals.Members[layout.Bound[a]], value[..count] );
			}
		}

		// For a generic pipeline, each specialization slot's member holds the value the specialised one has as a constant
		if ( generic is not null )
		{
			if ( !written.AnyLayered )
			{
				data = written.Scratch.AsSpan( 0, size );
				written.PassBlock.AsSpan( 0, size ).CopyTo( data );
			}

			var info = StageBindings( generic );
			var members = SlotMembers( generic );
			for ( int i = 0; i < members.Length; i++ )
			{
				if ( members[i] < 0 ) continue;
				value[0] = SpecializationValue( generic, info, i );
				SurfaceGlobalsLayout.Write( data, globals.Members[members[i]], value[..1] );
			}
		}

		// The same block as one of this layout's last few uploads in this list (objects lit by lightmap and by probe take
		// turns): bound again
		for ( int k = 0; k < GlobalsWritten.Kept; k++ )
		{
			if ( written.Sessions[k] == session && data.SequenceEqual( written.Uploaded[k].AsSpan( 0, size ) ) ) return Binding.Uniform( binding, written.Buffers[k], written.Offsets[k], size );
		}

		var allocation = List.AllocateUpload( size, Gpu.Capabilities.UniformAlignment );
		data.CopyTo( allocation.Data );
		var next = written.Next;
		written.Next = (next + 1) % GlobalsWritten.Kept;
		data.CopyTo( written.Uploaded[next] );
		(written.Sessions[next], written.Buffers[next], written.Offsets[next]) = (session, allocation.Buffer, allocation.Offset);
		return Binding.Uniform( binding, allocation.Buffer, allocation.Offset, size );
	}

	/// <summary>
	/// What <see cref="SurfaceGlobals"/> last wrote for a <c>$Globals</c> layout: the block as the pass state sets it, and
	/// its last few uploads in this context's lists and what they hold.
	/// </summary>
	sealed class GlobalsWritten( int size )
	{
		public const int Kept = 4;
		public readonly byte[] PassBlock = new byte[size], Scratch = new byte[size];
		public bool[] Layered;
		public int LayerNames = -1;
		public bool AnyLayered;
		public long PassEpoch = -1, PassSession = -1;
		public bool Tangent;

		/// <summary>By upload kept: the list's session it's in, where, and what it holds; the next to replace.</summary>
		public readonly long[] Sessions = [-1, -1, -1, -1];
		public readonly BufferHandle[] Buffers = new BufferHandle[Kept];
		public readonly long[] Offsets = new long[Kept];
		public readonly byte[][] Uploaded = [new byte[size], new byte[size], new byte[size], new byte[size]];
		public int Next;
	}

	readonly Dictionary<SurfaceGlobalsLayout, GlobalsWritten> globalsWritten = new( ReferenceEqualityComparer.Instance );

	internal static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GlobalConstants, SurfaceGlobalsLayout> GlobalLayouts = new();

	/// <summary>
	/// Precomputed defaults and attribute bindings for a stage's <c>$Globals</c>. The material record holds
	/// material-specific values.
	/// </summary>
	internal sealed class SurfaceGlobalsLayout
	{
		public readonly byte[] Defaults;
		public readonly int[] Bound;
		public readonly StringToken[] Tokens;

		/// <summary>Per bound member, the <see cref="AttributeIds"/> id of its attribute.</summary>
		public readonly int[] Ids;

		public SurfaceGlobalsLayout( GlobalConstants globals )
		{
			Defaults = new byte[Math.Max( globals.Size, 16 )];
			var bound = new List<int>();
			for ( int m = 0; m < globals.Members.Count; m++ )
			{
				var member = globals.Members[m];
				if ( member.Annotations?.Default is { } defaults ) Write( Defaults, member, defaults.AsSpan( 0, Math.Min( defaults.Length, 4 ) ) );
				if ( member.Annotations?.Attribute is not null || member.Attribute == "UncompressedTangentFrame" ) bound.Add( m );
			}

			Bound = [.. bound];
			Tokens = new StringToken[Bound.Length];
			Ids = new int[Bound.Length];
			for ( int i = 0; i < Bound.Length; i++ )
			{
				Tokens[i] = Token( globals.Members[Bound[i]].Attribute );
				Ids[i] = AttributeIds.Of( globals.Members[Bound[i]].Attribute );
			}
		}

		public static void Write( Span<byte> data, GlobalMember member, ReadOnlySpan<float> value )
		{
			for ( int i = 0; i < member.Components && i < value.Length && member.Offset + i * 4 + 4 <= data.Length; i++ )
			{
				var target = data[(member.Offset + i * 4)..];
				switch ( member.Kind )
				{
					case ScalarKind.Float:
						BinaryPrimitives.WriteSingleLittleEndian( target, value[i] );
						break;
					case ScalarKind.Bool:
						BinaryPrimitives.WriteInt32LittleEndian( target, value[i] != 0 ? 1 : 0 );
						break;
					default:
						BinaryPrimitives.WriteInt32LittleEndian( target, (int)MathF.Round( value[i] ) );
						break;
				}
			}
		}
	}

	/// <summary>An attribute's value as up to sixteen floats (a matrix), as <see cref="ScratchFloats"/> reads it, without allocating; 0 for none.</summary>
	static int Components( object attribute, Span<float> into )
	{
		switch ( attribute )
		{
			case int i: into[0] = i; return 1;
			case uint u: into[0] = u; return 1;
			case float f: into[0] = f; return 1;
			case bool b: into[0] = b ? 1 : 0; return 1;
			case Vector2 v: into[0] = v.x; into[1] = v.y; return 2;
			case Vector3 v: into[0] = v.x; into[1] = v.y; into[2] = v.z; return 3;
			case Vector4 v: into[0] = v.x; into[1] = v.y; into[2] = v.z; into[3] = v.w; return 4;
			case Color c: into[0] = c.r; into[1] = c.g; into[2] = c.b; into[3] = c.a; return 4;
			case Vector2Int v: into[0] = v.x; into[1] = v.y; return 2;
			case Matrix m:
				if ( into.Length < 16 ) return 0;
				into[0] = m.M11; into[1] = m.M12; into[2] = m.M13; into[3] = m.M14;
				into[4] = m.M21; into[5] = m.M22; into[6] = m.M23; into[7] = m.M24;
				into[8] = m.M31; into[9] = m.M32; into[10] = m.M33; into[11] = m.M34;
				into[12] = m.M41; into[13] = m.M42; into[14] = m.M43; into[15] = m.M44;
				return 16;
			default: return 0;
		}
	}

	/// <summary>
	/// Build sampler state from VFX annotations evaluated with the material's feature values. Without a Filter
	/// annotation the native default is anisotropic with wrapped addressing.
	/// </summary>
	internal static SamplerInfo SurfaceSampler( Annotations annotations, Func<string, int?> values = null )
	{
		var sampler = SamplerInfo.Linear( AddressMode.Wrap, DefaultAnisotropy );
		if ( annotations is null ) return sampler;
		if ( annotations.MaxAniso > 0 ) sampler.MaxAnisotropy = annotations.MaxAniso;

		if ( annotations.Filter is { } filter )
		{
			var name = AnnotationExpression.Choose( filter, values ).ToUpperInvariant();
			var comparison = name.StartsWith( "COMPARISON_", StringComparison.Ordinal );
			if ( comparison ) name = name["COMPARISON_".Length..];

			// MaxAniso only counts with an anisotropic filter
			if ( name is not ("ANISOTROPIC" or "ANISO") ) sampler.MaxAnisotropy = 1;

			switch ( name )
			{
				case "ANISOTROPIC" or "ANISO":
					break;
				case "BILINEAR":
					sampler.MipFilter = Filter.Nearest;
					break;
				case "TRILINEAR":
					break;
				case "POINT" or "NEAREST":
					sampler.MinFilter = sampler.MagFilter = sampler.MipFilter = Filter.Nearest;
					break;
				default:
					// MIN_<f>_MAG_<f>_MIP_<f>, MIN_MAG_<f>_MIP_<f>, MIN_MAG_MIP_<f>
					var min = Part( name, "MIN_" );
					var mag = Part( name, "MAG_" );
					var mip = Part( name, "MIP_" );
					if ( name.StartsWith( "MIN_MAG_MIP_", StringComparison.Ordinal ) ) min = mag = mip;
					else if ( name.StartsWith( "MIN_MAG_", StringComparison.Ordinal ) ) min = mag;
					sampler.MinFilter = min;
					sampler.MagFilter = mag;
					sampler.MipFilter = mip;
					break;
			}

			if ( comparison ) sampler.Compare = CompareFunction.LessEqual;
		}

		if ( annotations.AddressU is { } u ) sampler.AddressU = Address( AnnotationExpression.Choose( u, values ) );
		if ( annotations.AddressV is { } v ) sampler.AddressV = Address( AnnotationExpression.Choose( v, values ) );
		if ( annotations.AddressW is { } w ) sampler.AddressW = Address( AnnotationExpression.Choose( w, values ) );
		if ( annotations.Comparison is { } compare ) sampler.Compare = Compare( compare );
		return sampler;
	}

	/// <summary>An anisotropic sampler's anisotropy when it doesn't give one (<c>MaxAniso</c>).</summary>
	internal const float DefaultAnisotropy = 16;

	static Filter Part( string name, string prefix )
	{
		var at = name.IndexOf( prefix, StringComparison.Ordinal );
		if ( at < 0 ) return Filter.Linear;
		var rest = name[(at + prefix.Length)..];
		while ( rest.StartsWith( "MAG_", StringComparison.Ordinal ) || rest.StartsWith( "MIP_", StringComparison.Ordinal ) ) rest = rest[4..];
		return rest.StartsWith( "POINT", StringComparison.Ordinal ) ? Filter.Nearest : Filter.Linear;
	}

	static AddressMode Address( string mode ) => mode.Trim().ToUpperInvariant() switch
	{
		"CLAMP" => AddressMode.Clamp,
		"BORDER" => AddressMode.Border,
		"MIRROR" or "MIRROR_ONCE" => AddressMode.Mirror,
		_ => AddressMode.Wrap,
	};

	static CompareFunction Compare( string function ) => function.Trim().ToUpperInvariant() switch
	{
		"NEVER" => CompareFunction.Never,
		"LESS" => CompareFunction.Less,
		"EQUAL" => CompareFunction.Equal,
		"LESS_EQUAL" => CompareFunction.LessEqual,
		"GREATER" => CompareFunction.Greater,
		"NOT_EQUAL" => CompareFunction.NotEqual,
		"GREATER_EQUAL" => CompareFunction.GreaterEqual,
		_ => CompareFunction.Always,
	};
}
