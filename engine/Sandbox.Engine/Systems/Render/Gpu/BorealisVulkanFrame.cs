using Borealis;
using Borealis.Backend;
using GpuViewConstants = Borealis.Gpu.ViewConstants;

namespace Sandbox;

/// <summary>
/// Exposes the scene colour and depth as engine textures for camera stages and post processing. The textures keep their
/// identity across frames
/// while <see cref="Adopt"/> and <see cref="End"/> hand off the backing images and their layouts.
/// </summary>
internal sealed class BorealisVulkanFrame : IDisposable, IDeferredFrameDepth
{
	static readonly StringToken ViewConstantsName = new( "PerViewConstantBuffer_t" );
	static readonly StringToken DepthChainName = new( "DepthChainDownsample" );
	static readonly StringToken FogVolumeName = new( "FogVolume" );
	static readonly StringToken CubemapFogTextureName = new( "CubemapFogTexture" );
	static readonly StringToken BloomInputName = new( "QuarterResEffectsBloomInputTexture" );
	static readonly StringToken IdsNormalsName = new( "BorealisIdsNormals" );
	static readonly StringToken IdsNormalsOnName = new( "BorealisIdsNormalsOn" );
	static readonly StringToken ObjectMotionName = new( "BorealisObjectMotion" );
	static readonly StringToken ObjectMotionOnName = new( "BorealisObjectMotionOn" );
	static readonly StringToken FrameBufferCopyName = new( "FrameBufferCopyTexture" );
	static readonly StringToken RefractionTestName = new( "D_REFRACTION_TEST" );

	// What a stage or custom object draws inside the frame, apart from lending the frame to it and taking it back
	static readonly Sandbox.Diagnostics.PerformanceStats.Timings InFrameDrawTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis.Vulkan in-frame draw" );

	/// <summary>
	/// Bind the same lookup textures as the scene view so engine draws can sample blue noise and environment reflections.
	/// </summary>
	static readonly (StringToken Name, string Path)[] ViewTextureFiles =
	[
		("BlueNoise", "textures/dev/blue_noise_256.vtex"),
		("BRDFLookup", "textures/dev/ggx_integrate_brdf_lut_schlick.vtex"),
		("LtcAmplitudeLookup", "textures/dev/ltc_amp.vtex"),
		("LtcMatrixLookup", "textures/dev/ltc_mat.vtex"),
	];

	// Every block on the frame binds them: looked up once, again only if one was let go
	static readonly Texture[] viewTextures = new Texture[ViewTextureFiles.Length];

	/// <summary>Let go of the view's lookup tables, at shutdown (before the engine's leak check).</summary>
	internal static void ReleaseViewTextures() => Array.Clear( viewTextures );

	/// <summary>
	/// Load missing view textures on the main thread before handover. First use builds a resource manifest that requires the
	/// main thread.
	/// </summary>
	internal static void LoadViewTextures()
	{
		for ( int i = 0; i < ViewTextureFiles.Length; i++ )
		{
			if ( viewTextures[i] is { IsValid: true } ) continue;

			// Loaded by the device first, as Borealis's own draws load them, so the engine's texture borrows that copy rather
			// than reading another (BorealisVulkanRenderBackend.SharedFile)
			if ( RenderBackend.Default is BorealisVulkanRenderBackend borealis ) borealis.Services.LoadTexture( ViewTextureFiles[i].Path );
			viewTextures[i] = Texture.Load( ViewTextureFiles[i].Path );
		}
	}

	internal static void SetViewTextures( RenderAttributes attributes )
	{
		LoadViewTextures();
		for ( int i = 0; i < ViewTextureFiles.Length; i++ )
		{
			attributes.Set( ViewTextureFiles[i].Name, viewTextures[i] );
		}

		// The sheet cache, which sprites read their sheets' frames from (the view environment's SheetTexture lookup)
		if ( RenderBackend.Default is BorealisVulkanRenderBackend { SheetCacheTexture: { } sheets } ) attributes.Set( SheetTextureName, sheets );
	}

	static readonly StringToken SheetTextureName = new( "SheetTexture" );
	static readonly StringToken DepthChainPrevFrameName = new( "DepthChainDownsamplePrevFrame" );
	static readonly StringToken NormalsName = new( "NormalsGBuffer" );

	/// <summary>
	/// View settings shared by scene draws and custom objects, including specialization constants and view-wide shader
	/// values.
	/// </summary>
	internal static readonly StringToken[] ViewSettings =
	[
		"ShadowFilterQuality", "ToolsVisMode", "LightModulatorsDisabled", "LightModulators_Enabled", "DDGI_Enabled",
		"DisableScreenSpaceEffects", "DisableScreenSpaceShadows", "NormalsTextureIndex", "IsReflection", "ReflectionShadows", "NeedsDepthNormals",
		"CubemapFogColor", "SimpleEnvMaps",
	];

	/// <summary>Set <see cref="ViewSettings"/> the frame has (<paramref name="frame"/>, its attributes) on <paramref name="into"/>.</summary>
	internal static void CopyViewSettings( Borealis.ShaderParameters frame, RenderAttributes into )
	{
		if ( frame is not BackendParameters parameters ) return;
		foreach ( var name in ViewSettings )
		{
			switch ( parameters.Get( name ) )
			{
				case int value: into.Set( name, value ); break;
				case bool value: into.Set( name, value ); break;
				case float value: into.Set( name, value ); break;
				case Vector4 value: into.Set( name, value ); break;
			}
		}
	}

	readonly BorealisVulkanRenderBackend backend;
	ViewTarget target;
	byte[] constants = [];

	/// <summary>
	/// The frame's colour target (its resolved one when multisampled); once <see cref="Upscaled"/>, the upscaled colour the
	/// stages after the upscale draw on.
	/// </summary>
	public Texture Color => upscaled ? upscaledColor : SceneColor;

	/// <summary>The frame's depth target; once <see cref="Upscaled"/>, the upscaled depth.</summary>
	public Texture Depth => upscaled ? upscaledDepth : SceneDepth;

	/// <summary>The colour the scene rendered into (resolved when multisampled), at the render size when upscaled.</summary>
	public Texture SceneColor { get; private set; }

	/// <summary>The depth the scene rendered into, at the render size when upscaled.</summary>
	public Texture SceneDepth { get; private set; }

	/// <summary>
	/// The quarter-resolution bloom objects the scene drew (<c>QuarterResEffectsBloomInputTexture</c>, which the bloom effect
	/// adds), or null when it drew none.
	/// </summary>
	public Texture BloomObjects { get; private set; }

	BackendTexture bloomObjects;

	/// <summary>
	/// Each pixel's object motion the scene resolved from its ids (<see cref="RenderSystem.ObjectMotion"/>), which
	/// <c>Motion::Get</c> reads as <c>BorealisObjectMotion</c>, or null when it resolved none.
	/// </summary>
	public Texture ObjectMotion { get; private set; }

	BackendTexture objectMotion;

	/// <summary>
	/// Mip chain of minimum and maximum view depth, or null without depth. A matching prepass chain is reused until
	/// upscaling requires a display-size chain.
	/// </summary>
	public Texture DepthChain => upscaled ? upscaledChain : sceneChain;

	// Borealis's depth chain this frame (RenderSystem.DepthChain) and its engine texture once Begin took it, and the one Begin
	// builds without it
	BackendTexture adoptedChain;
	Texture adoptedChainTexture, builtChain;

	/// <summary>
	/// The view constants the frame draws with, as <c>PerViewConstantBuffer_t</c>'s bytes: the upscaled ones once
	/// <see cref="Upscaled"/>.
	/// </summary>
	public byte[] Constants => upscaled ? upscaledConstants : constants;

	public BorealisVulkanFrame( BorealisVulkanRenderBackend backend ) => this.backend = backend;

	/// <summary>Whether the frame was drawn multisampled: <see cref="Color"/> is its resolved colour, <see cref="Depth"/> keeps its samples.</summary>
	public bool Multisampled => !upscaled && target is { Samples: > 1 };

	// After an upscale (Upscaled): the display-size colour and depth the upscaler wrote (its own), their chain and constants
	bool upscaled;
	Texture upscaledColor, upscaledDepth, upscaledChain, sceneChain;
	byte[] upscaledConstants = [];
	RenderTarget upscaledTarget;

	// The view's depth range the scene drew in (its constants' ViewportMinZ and ViewportMaxZ), which the stages draw in
	(float Min, float Max) depthRange = (0, 1);

	/// <summary>
	/// Borrows the scene targets and per-view textures and copies the view constants into the frame.
	/// </summary>
	public void Adopt( ViewTarget target, in GpuViewConstants viewConstants, GpuTexture bloom = null, GpuTexture depthChain = null, GpuTexture motion = null )
	{
		this.target = target;
		var color = target.Resolved ?? target.Color;
		upscaled = false;
		SceneColor = FrameTexture( SceneColor, color, target.Size, ImageFormat.RGBA16161616F, depth: false );
		SceneDepth = target.Depth is null ? null : FrameTexture( SceneDepth, target.Depth, target.Size, ImageFormat.D32FS8, depth: true );

		if ( bloomObjects is not null && !ReferenceEquals( bloomObjects, bloom ) && bloomObjects.IsValid ) backend.ForgetBorrowed( bloomObjects.Handle );
		bloomObjects = bloom as BackendTexture;
		BloomObjects = bloomObjects is null ? null : FrameTexture( null, bloomObjects, new Vector2Int( bloomObjects.Width, bloomObjects.Height ), ImageFormat.RGBA16161616F, depth: false );

		if ( adoptedChainTexture is not null && adoptedChain.IsValid ) backend.ForgetBorrowed( adoptedChain.Handle );
		adoptedChainTexture = null;
		adoptedChain = depthChain as BackendTexture;
		sceneChain = null;
		if ( objectMotion is not null && !ReferenceEquals( objectMotion, motion ) && objectMotion.IsValid ) backend.ForgetBorrowed( objectMotion.Handle );
		objectMotion = motion as BackendTexture;
		ObjectMotion = objectMotion is null ? null : FrameTexture( null, objectMotion, new Vector2Int( objectMotion.Width, objectMotion.Height ), ImageFormat.RGBA16161616F, depth: false );

		if ( constants.Length != System.Runtime.CompilerServices.Unsafe.SizeOf<GpuViewConstants>() ) constants = new byte[System.Runtime.CompilerServices.Unsafe.SizeOf<GpuViewConstants>()];
		System.Runtime.InteropServices.MemoryMarshal.Write( constants, in viewConstants );
		depthRange = viewConstants.ViewportMaxZ > viewConstants.ViewportMinZ ? (viewConstants.ViewportMinZ, viewConstants.ViewportMaxZ) : (0, 1);

		// Made here, outside any block: materials can't be made while drawing
		if ( Multisampled ) depthResolve ??= Material.FromShader( "shaders/passes/frame/depthresolve.shader" );
		depthResolved = false;
		DrewNothing = false;
		Uniform = null;
	}

	/// <summary>
	/// The clear colour when the frame and all its stages leave every pixel untouched. Reset by <see cref="Adopt"/>.
	/// </summary>
	internal Color? Uniform { get; set; }

	/// <summary>An empty frame has far depth everywhere, so resolving multisampled depth needs only a clear.</summary>
	internal bool DrewNothing { get; set; }

	/// <summary>How many times brighter than standard white the frame's output goes: 1 unless it's for a window presenting in HDR.</summary>
	internal float HdrHeadroom { get; set; } = 1;

	static Material depthResolve;
	Texture resolvedDepth, resolveScratch;

	/// <summary>Make the materials frames draw with, on the main thread at startup: frames draw on the render thread.</summary>
	internal static void WarmUp()
	{
		depthResolve ??= Material.FromShader( "shaders/passes/frame/depthresolve.shader" );
	}
	RenderTarget resolveTarget;
	RenderAttributes resolveAttributes;

	// The multisampled depth was resolved for this frame already (the depth doesn't change after the scene)
	bool depthResolved;

	/// <summary>
	/// Returns single-sample depth for depth-tested drawing. Multisampled depth resolves from the first sample once per
	/// frame and changes the bound target.
	/// </summary>
	public Texture ResolvedDepth()
	{
		if ( Depth is null || !Multisampled ) return Depth;
		if ( depthResolve is null ) return null;
		if ( depthResolved && resolvedDepth is not null ) return resolvedDepth;

		if ( resolvedDepth is null || resolvedDepth.Width != Depth.Width || resolvedDepth.Height != Depth.Height )
		{
			resolvedDepth?.Dispose();
			resolveScratch?.Dispose();
			resolvedDepth = Texture.CreateRenderTarget().WithSize( Depth.Width, Depth.Height ).WithDepthFormat().Create( "Borealis.Vulkan frame resolved depth" );
			// The resolve writes depth alone; the engine's drawing always has a colour target
			resolveScratch = Texture.CreateRenderTarget().WithSize( Depth.Width, Depth.Height ).WithFormat( ImageFormat.RGBA8888 ).Create( "Borealis.Vulkan depth resolve scratch" );
			resolveTarget = RenderTarget.From( resolveScratch, resolvedDepth );
		}

		resolveAttributes ??= RenderAttributes.CreateManaged();
		resolveAttributes.Set( "SourceDepth", Depth );
		resolveAttributes.SetCombo( "D_MSAA", 1 );
		resolveAttributes.SetCombo( "D_UPSCALE", 0 );

		backend.BindRenderTarget( resolveTarget );
		Graphics.Viewport = new Rect( 0, 0, Depth.Width, Depth.Height );
		Graphics.Clear( global::Color.Transparent, false, true, true );

		// A frame nothing drew into holds far depth, which the clear wrote
		if ( !DrewNothing ) Graphics.Blit( depthResolve, resolveAttributes );
		depthResolved = true;
		return resolvedDepth;
	}

	byte[] outputConstants = [];

	/// <summary>
	/// Set the frame's view constants on the block being recorded for drawing over its output: the viewport and target sizes
	/// become <paramref name="viewport"/> in a target of <paramref name="targetSize"/>. The stages after post processing and the
	/// UI draw there, as native's draw with the view's constants.
	/// </summary>
	public void SetOutputConstants( Rect viewport, Vector2 targetSize )
	{
		if ( constants.Length == 0 || targetSize.x < 1 || targetSize.y < 1 ) return;

		var c = System.Runtime.InteropServices.MemoryMarshal.Read<GpuViewConstants>( Constants );
		c.ViewportOffset = new( viewport.Left, viewport.Top );
		c.ViewportSize = new( viewport.Width, viewport.Height );
		c.InvViewportSize = new( 1.0f / viewport.Width, 1.0f / viewport.Height );
		c.RenderTargetSize = new( targetSize.x, targetSize.y );
		c.ViewportToGBufferRatio = new( viewport.Width / targetSize.x, viewport.Height / targetSize.y );
		c.InvGBufferSize = new( 1.0f / targetSize.x, 1.0f / targetSize.y, 1.0f, 1.0f );

		if ( outputConstants.Length != constants.Length ) outputConstants = new byte[constants.Length];
		System.Runtime.InteropServices.MemoryMarshal.Write( outputConstants, in c );
		Graphics.Attributes.SetDataShared( ViewConstantsName, outputConstants );
	}

	// Keep an engine texture for each alternating frame target so its backing can be reused.
	readonly Dictionary<(bool Depth, BackendTexture Texture), Texture> frameTextures = new();

	Texture FrameTexture( Texture current, GpuTexture gpu, Vector2Int size, ImageFormat format, bool depth )
	{
		if ( gpu is not BackendTexture texture ) return Engine( current, gpu, size, format, depth );

		if ( frameTextures.Count > 8 )
		{
			foreach ( var (key, engine) in frameTextures )
			{
				if ( key.Texture.IsValid ) continue;
				frameTextures.Remove( key );
				engine.Dispose();
			}
		}

		ref var kept = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault( frameTextures, (depth, texture), out _ );
		kept = Engine( kept, gpu, size, format, depth );
		return kept;
	}

	/// <summary>An engine texture of the target's size whose backing on the device is <paramref name="gpu"/>.</summary>
	Texture Engine( Texture existing, GpuTexture gpu, Vector2Int size, ImageFormat format, bool depth )
	{
		var (handle, layout) = BackendDevice.Unwrap( gpu );
		return Engine( existing, handle, layout, size, format, depth );
	}

	Texture Engine( Texture existing, Borealis.Vulkan.TextureHandle handle, Borealis.Vulkan.ImageLayout layout, Vector2Int size, ImageFormat format, bool depth )
	{
		if ( existing is null || existing.Width != size.x || existing.Height != size.y || (!depth && existing.ImageFormat != format) )
		{
			existing?.Dispose();
			var builder = Texture.CreateRenderTarget().WithSize( size.x, size.y );
			builder = depth ? builder.WithDepthFormat() : builder.WithFormat( format );
			existing = builder.Create( depth ? "Borealis.Vulkan frame depth" : "Borealis.Vulkan frame colour" );
		}

		backend.Borrow( existing, handle, layout );
		return existing;
	}

	// Cache wrappers by texture and stage slot so borrowing one target preserves the others.
	enum StageSlot { Color, Depth, Chain, Normals, Fog, FogCube, IdsNormals, ObjectMotion, Bloom, FrameBufferCopy }

	readonly Dictionary<(StageSlot Slot, BackendTexture Texture), Texture> stageTextures = new();

	// Per slot, the Borealis texture borrowed last
	readonly BackendTexture[] stageLast = new BackendTexture[Enum.GetValues<StageSlot>().Length];

	// A target per pair of stage textures, made once
	readonly Dictionary<(Texture Color, Texture Depth), RenderTarget> stageTargets = new();

	/// <summary>Borrows a texture in its current layout. When a slot changes, stop tracking the previous image.</summary>
	Texture StageTexture( StageSlot slot, BackendTexture texture, Borealis.Vulkan.ImageLayout layout, ImageFormat format, bool depth )
	{
		if ( stageLast[(int)slot] is { } last && !ReferenceEquals( last, texture ) ) backend.ForgetBorrowed( last.Handle );
		stageLast[(int)slot] = texture;

		// Looked over for disposed textures only as a new one comes in: they're replaced, not added, every frame
		if ( stageTextures.Count > 8 && !stageTextures.ContainsKey( (slot, texture) ) ) DropDisposedStageTextures();
		ref var engine = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault( stageTextures, (slot, texture), out _ );
		var before = engine;
		engine = Engine( engine, texture.Handle, layout, new Vector2Int( texture.Width, texture.Height ), format, depth );
		if ( before is not null && !ReferenceEquals( before, engine ) ) stageTargets.Clear();
		return engine;
	}

	void DropDisposedStageTextures()
	{
		var dropped = false;
		foreach ( var (key, engine) in stageTextures )
		{
			if ( key.Texture.IsValid ) continue;
			stageTextures.Remove( key );
			engine.Dispose();
			dropped = true;
		}

		if ( dropped ) stageTargets.Clear();
	}

	RenderTarget StageTarget( Texture color, Texture depth )
	{
		if ( stageTargets.TryGetValue( (color, depth), out var known ) ) return known;
		if ( stageTargets.Count > 16 ) stageTargets.Clear();
		return stageTargets[(color, depth)] = RenderTarget.From( color, depth );
	}

	/// <summary>
	/// Records a camera stage into the frame command list using the stage attachments, view constants and camera attributes.
	/// The first stage clears pipeline texture bindings left by earlier frames.
	/// </summary>
	internal void RunStage( in StageTarget target, in GpuViewConstants viewConstants, BorealisVulkanView view, bool first, Action draw, RenderAttributes cameraAttributes = null )
	{
		if ( stageConstants.Length != System.Runtime.CompilerServices.Unsafe.SizeOf<GpuViewConstants>() ) stageConstants = new byte[System.Runtime.CompilerServices.Unsafe.SizeOf<GpuViewConstants>()];
		System.Runtime.InteropServices.MemoryMarshal.Write( stageConstants, in viewConstants );
		RunInFrame( target, stageConstants, view, first, draw, cameraAttributes: cameraAttributes );
	}

	byte[] stageConstants = [];

	/// <summary>
	/// Records a stage or custom object using packed view constants over the camera attributes. Depth-only draws bind the
	/// requested slice.
	/// </summary>
	internal void RunInFrame( in StageTarget target, byte[] viewConstants, BorealisVulkanView view, bool first, Action draw, bool depthAlone = false, RenderAttributes cameraAttributes = null )
	{
		if ( depthAlone )
		{
			RunInDepth( target, viewConstants, view, draw, cameraAttributes );
			return;
		}

		var context = (BackendContext)target.Context;
		var list = context.Lend();

		// In a segment recorded beside others, each starts where the stage uses it; the frame moves it there at the list's start
		(Texture Engine, BackendTexture Gpu) Borrow( StageSlot slot, GpuTexture gpu, ImageFormat format, bool depth, Borealis.Vulkan.ImageLayout start )
		{
			if ( gpu is not BackendTexture texture ) return default;
			var engine = StageTexture( slot, texture, context.LendLayout( texture, start ), format, depth );
			return (engine, texture);
		}

		// On the async compute queue the depth stays readable, as the frame's handoff left it: moving an attachment there may
		// need a decompression only graphics can do
		var color = Borrow( StageSlot.Color, target.Color, ImageFormat.RGBA16161616F, depth: false, Borealis.Vulkan.ImageLayout.ColorTarget );
		var depth = Borrow( StageSlot.Depth, target.Depth, ImageFormat.D32FS8, depth: true, context.AsyncCompute ? Borealis.Vulkan.ImageLayout.ShaderRead : Borealis.Vulkan.ImageLayout.DepthTarget );
		var chain = Borrow( StageSlot.Chain, ((BackendParameters)target.Attributes).Get( DepthChainName ) as GpuTexture, ImageFormat.RG3232F, depth: false, Borealis.Vulkan.ImageLayout.ShaderRead );
		var normals = Borrow( StageSlot.Normals, target.Normals, ImageFormat.RGBA1010102, depth: false, Borealis.Vulkan.ImageLayout.ShaderRead );

		var fog = Borrow( StageSlot.Fog, ((BackendParameters)target.Attributes).Get( FogVolumeName ) as GpuTexture, ImageFormat.RGBA16161616F, depth: false, Borealis.Vulkan.ImageLayout.ShaderRead );

		var fogCube = Borrow( StageSlot.FogCube, ((BackendParameters)target.Attributes).Get( CubemapFogTextureName ) as GpuTexture, ImageFormat.RGBA16161616F, depth: false, Borealis.Vulkan.ImageLayout.ShaderRead );

		var frameAttributes = (BackendParameters)target.Attributes;
		var idsNormals = frameAttributes.Get( IdsNormalsOnName ) is 1 ? Borrow( StageSlot.IdsNormals, frameAttributes.Get( IdsNormalsName ) as GpuTexture, ImageFormat.RGBA16161616F, depth: false, Borealis.Vulkan.ImageLayout.ShaderRead ) : default;
		var motion = frameAttributes.Get( ObjectMotionOnName ) is 1 ? Borrow( StageSlot.ObjectMotion, frameAttributes.Get( ObjectMotionName ) as GpuTexture, ImageFormat.RGBA16161616F, depth: false, Borealis.Vulkan.ImageLayout.ShaderRead ) : default;

		var bloom = Borrow( StageSlot.Bloom, target.BloomObjects, ImageFormat.RGBA16161616F, depth: false, Borealis.Vulkan.ImageLayout.ShaderRead );

		// The layer's frame buffer copy, once its first reader made it (BackendContext.CopyFrameBuffer); it's the viewport's size, so
		// FrameBufferCopyRectangle's default holds
		var frameBufferCopy = Borrow( StageSlot.FrameBufferCopy, frameAttributes.Get( FrameBufferCopyName ) as GpuTexture, ImageFormat.RGBA16161616F, depth: false, Borealis.Vulkan.ImageLayout.ShaderRead );

		view.Target = color.Engine is null ? null : StageTarget( color.Engine, depth.Engine );
		view.DepthSlice = 0;

		// The block's multisampling (the MSAA combos) is its targets': a stage before the resolve reads and draws into the
		// frame's multisampled colour and depth (depth of field's D_MSAA), and the trace its multisampled normals (D_MSAA_NORMALS)
		view.Msaa = (color.Gpu ?? normals.Gpu ?? depth.Gpu) is { Samples: > 1 } multisampled ? multisampled.Samples switch { 2 => MultisampleAmount.Multisample2x, 8 => MultisampleAmount.Multisample8x, _ => MultisampleAmount.Multisample4x } : MultisampleAmount.MultisampleNone;
		view.Viewport = target.Viewport;
		backend.LendNextBlock( list );
		backend.DepthRange = target.MaxZ > target.MinZ ? (target.MinZ, target.MaxZ) : (0, 1);
		backend.WeightResolves( viewConstants );
		try
		{
			using var scope = Graphics.Scope.CreateOnView( backend, view );
			view.Bind();
			if ( first ) backend.ClearPipelineTextures();

			var attributes = Graphics.Attributes;
			cameraAttributes?.MergeTo( attributes );
			attributes.SetDataShared( ViewConstantsName, viewConstants );

			// Layer the camera attributes beneath the block so custom draws inherit the view settings.
			CopyViewSettings( target.Attributes, attributes );
			if ( chain.Engine is not null )
			{
				attributes.Set( DepthChainName, chain.Engine );
				attributes.Set( DepthChainPrevFrameName, chain.Engine );
			}

			if ( normals.Engine is not null ) attributes.Set( NormalsName, normals.Engine );
			if ( fog.Engine is not null ) attributes.Set( FogVolumeName, fog.Engine );
			if ( fogCube.Engine is not null ) attributes.Set( CubemapFogTextureName, fogCube.Engine );
			if ( idsNormals.Engine is not null )
			{
				attributes.Set( IdsNormalsName, idsNormals.Engine );
				attributes.Set( IdsNormalsOnName, 1 );
			}

			SetObjectMotion( attributes, motion.Engine );

			SetViewTextures( attributes );
			attributes.Set( BloomInputName, bloom.Engine ?? Texture.Black );
			if ( frameBufferCopy.Engine is not null ) attributes.Set( FrameBufferCopyName, frameBufferCopy.Engine );
			backend.MarkBlockSetup();
			using ( InFrameDrawTiming.Scope() )
				draw();
		}
		finally
		{
			// A block that threw before taking the list leaves it lent: later frames would take themselves as inside it
			backend.LendNextBlock( null );

			// Return layout tracking to the frame. The engine wrappers keep their backings for the next borrow.
			foreach ( var (engine, gpu) in (ReadOnlySpan<(Texture, BackendTexture)>)[color, depth, chain, normals, fog, fogCube, idsNormals, motion, bloom, frameBufferCopy] )
			{
				if ( engine is null ) continue;
				context.SetLayout( gpu, backend.LayoutOf( engine ) );
				backend.ForgetBorrowed( gpu.Handle );
			}

			backend.DepthRange = (0, 1);
			backend.WeightResolves( null );
			view.Msaa = MultisampleAmount.MultisampleNone;
			context.Reclaim();
		}
	}

	// Cache depth-only targets by image for reuse across shadow and prepass draws. Evict destroyed images when adding a
	// target.
	readonly Dictionary<BackendTexture, (Texture Texture, RenderTarget Target)> depthAlone = new();

	/// <summary>
	/// <see cref="RunInFrame"/> into <paramref name="target"/>'s depth alone, at its slice: what a custom object in a shadow map
	/// or the depth prepass draws into. The frame's view constants for that view, no depth chain (depth passes don't read it).
	/// </summary>
	void RunInDepth( in StageTarget target, byte[] viewConstants, BorealisVulkanView view, Action draw, RenderAttributes cameraAttributes )
	{
		if ( target.Depth is not BackendTexture gpu ) return;

		var context = (BackendContext)target.Context;
		var list = context.Lend();
		if ( !depthAlone.TryGetValue( gpu, out var kept ) )
		{
			DropDisposedDepthTextures();
			var texture = Texture.CreateRenderTarget().WithSize( gpu.Width, gpu.Height ).WithDepthFormat().Create( "Borealis.Vulkan depth drawn alone" );
			depthAlone[gpu] = kept = (texture, RenderTarget.FromDepth( texture ));
		}

		backend.Borrow( kept.Texture, gpu.Handle, context.LendLayout( gpu, Borealis.Vulkan.ImageLayout.DepthTarget ) );
		view.Target = kept.Target;
		view.DepthSlice = target.DepthSlice;
		view.Viewport = target.Viewport;
		backend.LendNextBlock( list );
		backend.DepthRange = target.MaxZ > target.MinZ ? (target.MinZ, target.MaxZ) : (0, 1);
		var keptWritable = false;
		try
		{
			using var scope = Graphics.Scope.CreateOnView( backend, view );
			try
			{
				view.Bind();
				var attributes = Graphics.Attributes;
				cameraAttributes?.MergeTo( attributes );
				attributes.SetDataShared( ViewConstantsName, viewConstants );

				// The refraction stencil's pass combo, which glass gets from the backend: refractive sprites draw only their
				// refracting pixels into the frame copy's mask
				attributes.SetCombo( RefractionTestName, ((BackendParameters)target.Attributes).GetCombo( RefractionTestName ) ?? 0 );
				backend.MarkBlockSetup();
				draw();
			}
			finally
			{
				// Game draws queued for this depth go now, while it's still borrowed: drawn at the block's end, they'd move it
				// after it's decided below whether it's handed back writable
				backend.FlushGameDraws();

				// The frame owns this attachment and transitions it before reading. Return writable depth directly unless
				// the custom draw changed its layout.
				if ( backend.Context.LayoutOf( gpu.Handle ) == Borealis.Vulkan.ImageLayout.DepthTarget )
				{
					backend.Context.Finish();
					backend.ForgetBorrowed( gpu.Handle );
					keptWritable = true;
				}
			}
		}
		finally
		{
			backend.LendNextBlock( null );
			if ( keptWritable )
			{
				context.SetLayout( gpu, Borealis.Vulkan.ImageLayout.DepthTarget );
				// The engine's rendering scope ended. A subsequent attachment load/write still depends on its writes.
				context.BarrierToDepthWrite( gpu );
			}
			else
			{
				context.SetLayout( gpu, backend.LayoutOf( kept.Texture ) );
				backend.ForgetBorrowed( gpu.Handle );
			}
			backend.DepthRange = (0, 1);
			view.Target = null;
			view.DepthSlice = 0;
			context.Reclaim();
		}
	}

	void DropDisposedDepthTextures()
	{
		foreach ( var (gpu, kept) in depthAlone )
		{
			if ( gpu.IsValid ) continue;
			depthAlone.Remove( gpu );
			kept.Texture.Dispose();
		}
	}

	/// <summary>
	/// A render block on the frame: its targets bound, its depth chain built, and what the camera's view gives its drawing
	/// set on the block. Dispose it to submit; then call <see cref="End"/>.
	/// </summary>
	public Graphics.Scope Begin() => Begin( null );

	// The frame's targets as the block binds them; the textures are the frame's, so nothing to dispose
	RenderTarget frameTarget;

	/// <summary>The plan of the view this frame is of: what its block and its output draw, in order (<see cref="Sandbox.Rendering.StagePlan"/>).</summary>
	internal Sandbox.Rendering.StagePlan Plan { get; set; }

	/// <summary>
	/// A render block on the frame as <see cref="Begin()"/>'s, which a camera's stages draw in: <paramref name="view"/> is
	/// what they ask about the frame, and drawing into a render target of their own goes back to the frame's targets after.
	/// </summary>
	public Graphics.Scope Begin( BorealisVulkanView view ) => Begin( view, depth: true );

	/// <summary>
	/// Binds single-sample depth immediately. For multisampled depth, <paramref name="depth"/> controls whether to resolve
	/// now or on first use.
	/// </summary>
	public Graphics.Scope Begin( BorealisVulkanView view, bool depth ) => Begin( view, depth, null, null );

	/// <summary>
	/// Starts the camera stage block with camera attributes beneath block attributes and the scene view set bound for
	/// lighting.
	/// </summary>
	public Graphics.Scope Begin( BorealisVulkanView view, bool depth, RenderAttributes cameraAttributes, Borealis.Gpu.GpuContext frameContext )
	{
		frameTarget = StageTarget( Color, Multisampled ? null : Depth );
		if ( view is not null ) view.Target = frameTarget;
		var scope = Graphics.Scope.CreateOnView( backend, view );
		try
		{
			// The stages draw in the view's depth range, as native's hook layers take the view's viewport: depth of field's
			// back layer places its quad at the focus plane and depth tests it against the scene's depth in that range
			backend.DepthRange = depthRange;

			// Stages draw on resolved colour and test against single-sample depth.
			if ( Multisampled && depth )
			{
				FrameDepthBinds++;
				var timed = backend.BeginTimed( "Post depth resolve" );
				var oneSample = ResolvedDepth();
				backend.EndTimed( timed );
				if ( oneSample is { } resolved )
				{
					frameTarget = StageTarget( Color, resolved );
					if ( view is not null ) view.Target = frameTarget;
				}
			}

			// Left out: a blit or quad that turns out to use depth binds it before it draws (IDeferredFrameDepth)
			if ( Multisampled && !depth )
			{
				deferredView = view;
				backend.DeferredDepth = this;
			}

			if ( view is null ) Graphics.RenderTarget = frameTarget;
			else view.Bind();

			if ( frameContext is BackendContext context ) backend.BindViewSet( context.FrameViewSet );

			var attributes = Graphics.Attributes;
			cameraAttributes?.MergeTo( attributes );
			attributes.SetDataShared( ViewConstantsName, constants );

			// The previous-depth binding aliases the current chain. Reuse a matching frame chain or build it on first use.
			BindDepthChain( attributes );

			SetViewTextures( attributes );
			attributes.Set( BloomInputName, BloomObjects ?? Texture.Black );
			SetObjectMotion( attributes, ObjectMotion );
			return scope;
		}
		catch
		{
			scope.Dispose();
			throw;
		}
	}

	/// <summary>
	/// Binds the frame's depth chain (<c>DepthChainDownsample</c> and <c>DepthChainDownsamplePrevFrame</c>) onto
	/// <paramref name="attributes"/>. Reuses the upscaled or prepass chain when available, or defers building it
	/// from <see cref="Depth"/> on first use.
	/// </summary>
	public void BindDepthChain( RenderAttributes attributes )
	{
		Texture chain;
		if ( upscaled && upscaledChain is not null )
		{
			chain = upscaledChain;
		}
		else if ( adoptedChainTexture is not null )
		{
			chain = adoptedChainTexture;
		}
		else if ( adoptedChain is { IsValid: true } adopted && Depth is not null && adopted.Width == Depth.Width && adopted.Height == Depth.Height )
		{
			chain = sceneChain = adoptedChainTexture = FrameTexture( null, adopted, new Vector2Int( adopted.Width, adopted.Height ), ImageFormat.RG3232F, depth: false );
		}
		else if ( Depth is not null )
		{
			backend.DeferDepthChain( Depth, builtChain = Chain( builtChain, Depth.Width, Depth.Height ) );
			chain = sceneChain = builtChain;
		}
		else
		{
			return;
		}

		attributes.Set( DepthChainName, chain );
		attributes.Set( DepthChainPrevFrameName, chain );
	}

	/// <summary>Resolves and binds depth when a stage first needs it in a block that deferred the resolve.</summary>
	public void BindDepth( BorealisVulkanView view )
	{
		if ( ReferenceEquals( backend.DeferredDepth, this ) ) backend.DeferredDepth = null;
		if ( !Multisampled || upscaled ) return;
		FrameDepthBinds++;

		// The resolve binds its own target and viewport: the block's go back after
		var viewport = Graphics.Viewport;
		var timed = backend.BeginTimed( "Post depth resolve" );
		var resolved = ResolvedDepth();
		backend.EndTimed( timed );
		if ( resolved is not null ) frameTarget = StageTarget( Color, resolved );
		if ( view is null )
		{
			Graphics.RenderTarget = frameTarget;
			Graphics.Viewport = viewport;
		}
		else
		{
			view.Target = frameTarget;
			view.Bind();
		}
	}

	// The view the block was begun with, for a deferred depth bound by a draw (BindDepthNow)
	BorealisVulkanView deferredView;

	/// <summary>
	/// The samples a camera's scene rendered into a texture takes: one, as native's texture render. Tests set more to draw a
	/// multisampled frame where no window can.
	/// </summary>
	internal static int TextureRenderSamples = 1;

	/// <summary>How many times a draw found the frame's depth left out and bound it (for tests).</summary>
	internal static int LateDepthBinds;

	/// <summary>How many times a multisampled frame's block bound its resolved depth, as planned or late (for tests).</summary>
	internal static int FrameDepthBinds;

	bool IDeferredFrameDepth.DrawsIntoFrame() => !upscaled && frameTarget is not null && ReferenceEquals( Graphics.BoundColorTexture, frameTarget.ColorTarget );

	void IDeferredFrameDepth.BindDepthNow()
	{
		// Mid-stage: the stage's own viewport stays
		LateDepthBinds++;
		var viewport = Graphics.Viewport;
		BindDepth( deferredView );
		Graphics.Viewport = viewport;
	}

	/// <summary>
	/// Counts the reserved luminance bucket from scene colour before tonemapping. The result sets exposure for subsequent
	/// frames.
	/// </summary>
	public void CountExposure( AutoExposure exposure, int bucket = -1 ) => backend.CountExposure( exposure, SceneColor, new Rect( 0, 0, SceneColor.Width, SceneColor.Height ), Math.Max( target?.Samples ?? 1, 1 ), bucket );

	/// <summary>
	/// <see cref="CountExposure(AutoExposure, int)"/> for a frame still <paramref name="uniform"/> everywhere (as its texels hold
	/// it), counted without drawing where that's sure.
	/// </summary>
	public void CountExposure( AutoExposure exposure, Color uniform, int bucket ) => backend.CountExposure( exposure, uniform, SceneColor, new Rect( 0, 0, SceneColor.Width, SceneColor.Height ), Math.Max( target?.Samples ?? 1, 1 ), bucket );

	/// <summary>
	/// Switches later stages to display-size colour, depth and unjittered view constants, and rebuilds the depth chain.
	/// Exposure still reads scene colour, and <see cref="End"/> returns the original scene targets.
	/// </summary>
	public void Upscaled( Texture color, Texture depth, in GpuViewConstants viewConstants, BorealisVulkanView view )
	{
		upscaled = true;
		if ( ReferenceEquals( backend.DeferredDepth, this ) ) backend.DeferredDepth = null;
		upscaledColor = color;
		upscaledDepth = depth;
		if ( upscaledConstants.Length != System.Runtime.CompilerServices.Unsafe.SizeOf<GpuViewConstants>() ) upscaledConstants = new byte[System.Runtime.CompilerServices.Unsafe.SizeOf<GpuViewConstants>()];
		System.Runtime.InteropServices.MemoryMarshal.Write( upscaledConstants, in viewConstants );

		if ( upscaledTarget is null || upscaledTarget.ColorTarget != color || upscaledTarget.DepthTarget != depth )
		{
			upscaledTarget?.Dispose();
			upscaledTarget = RenderTarget.From( color, depth );
		}

		frameTarget = upscaledTarget;
		if ( view is null ) Graphics.RenderTarget = frameTarget;
		else
		{
			view.Target = frameTarget;
			view.Bind();
		}

		var attributes = Graphics.Attributes;
		attributes.SetDataShared( ViewConstantsName, upscaledConstants );
		backend.BuildDepthChain( depth, upscaledChain = Chain( upscaledChain, depth.Width, depth.Height ) );
		attributes.Set( DepthChainName, upscaledChain );
		attributes.Set( DepthChainPrevFrameName, upscaledChain );
	}

	/// <summary>The object motion <c>Motion::Get</c> adds to the camera's, or none (camera motion alone).</summary>
	static void SetObjectMotion( RenderAttributes attributes, Texture motion )
	{
		attributes.Set( ObjectMotionOnName, motion is null ? 0 : 1 );
		if ( motion is not null ) attributes.Set( ObjectMotionName, motion );
	}

	/// <summary>An RG32F depth chain of this size with every mip down to the smaller side's last texel.</summary>
	static Texture Chain( Texture existing, int width, int height )
	{
		if ( existing is not null && existing.Width == width && existing.Height == height ) return existing;
		existing?.Dispose();
		var mips = System.Numerics.BitOperations.Log2( (uint)Math.Min( width, height ) ) + 1;
		return Texture.CreateRenderTarget().WithSize( width, height ).WithFormat( ImageFormat.RG3232F ).WithMips( mips ).WithUAVBinding().Create( "Borealis.Vulkan frame depth chain" );
	}

	/// <summary>Give the frame's targets back to Borealis, in the layouts the drawing left them in.</summary>
	public void End()
	{
		if ( ReferenceEquals( backend.DeferredDepth, this ) ) backend.DeferredDepth = null;
		deferredView = null;
		if ( target is null ) return;
		BackendDevice.SetLayout( target.Resolved ?? target.Color, backend.LayoutOf( SceneColor ) );
		if ( target.Depth is not null ) BackendDevice.SetLayout( target.Depth, backend.LayoutOf( SceneDepth ) );
		if ( bloomObjects is not null ) BackendDevice.SetLayout( bloomObjects, backend.LayoutOf( BloomObjects ) );
		if ( adoptedChainTexture is not null ) BackendDevice.SetLayout( adoptedChain, backend.LayoutOf( adoptedChainTexture ) );
		if ( objectMotion is not null ) BackendDevice.SetLayout( objectMotion, backend.LayoutOf( ObjectMotion ) );
	}

	/// <summary>Returns layout tracking to Borealis so later engine blocks cannot transition the frame targets.</summary>
	public void Release()
	{
		End();

		// Its engine textures keep their backings for the next frame on these targets
		if ( (target?.Resolved ?? target?.Color) is BackendTexture color ) backend.ForgetBorrowed( color.Handle );
		else if ( SceneColor is not null ) backend.Release( SceneColor );
		if ( target?.Depth is BackendTexture depth ) backend.ForgetBorrowed( depth.Handle );
		else if ( SceneDepth is not null ) backend.Release( SceneDepth );
		if ( bloomObjects is not null ) backend.ForgetBorrowed( bloomObjects.Handle );
		bloomObjects = null;
		BloomObjects = null;
		if ( adoptedChainTexture is not null ) backend.ForgetBorrowed( adoptedChain.Handle );
		adoptedChainTexture = null;
		adoptedChain = null;
		if ( objectMotion is not null ) backend.ForgetBorrowed( objectMotion.Handle );
		objectMotion = null;
		ObjectMotion = null;
		target = null;
	}

	public void Dispose()
	{
		foreach ( var engine in frameTextures.Values ) engine.Dispose();
		if ( SceneColor is not null && !frameTextures.ContainsValue( SceneColor ) ) SceneColor.Dispose();
		if ( SceneDepth is not null && !frameTextures.ContainsValue( SceneDepth ) ) SceneDepth.Dispose();
		frameTextures.Clear();
		builtChain?.Dispose();
		upscaledChain?.Dispose();
		upscaledTarget?.Dispose();
		upscaledTarget = null;
		upscaled = false;
		foreach ( var engine in stageTextures.Values ) engine.Dispose();
		stageTextures.Clear();
		stageTargets.Clear();
		Array.Clear( stageLast );
		resolvedDepth?.Dispose();
		resolveScratch?.Dispose();
		foreach ( var (texture, _) in depthAlone.Values ) texture.Dispose();
		depthAlone.Clear();
		SceneColor = SceneDepth = sceneChain = builtChain = adoptedChainTexture = upscaledChain = upscaledColor = upscaledDepth = resolvedDepth = resolveScratch = null;
	}
}
