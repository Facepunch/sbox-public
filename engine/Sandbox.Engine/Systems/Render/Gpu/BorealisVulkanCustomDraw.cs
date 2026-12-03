using Borealis;
using Borealis.Backend;
using System.Runtime.InteropServices;
using GpuContext = Borealis.Gpu.GpuContext;
using OverlayStencil = Borealis.Gpu.OverlayStencil;

namespace Sandbox;

/// <summary>
/// Records custom objects in their layer using the frame command list and view constants. Their runs have dedicated segments
/// so mesh-recording workers never share the engine graphics context.
/// </summary>
internal static class BorealisVulkanCustomDraw
{
	static readonly StringToken ViewConstantsName = new( "PerViewConstantBuffer_t" );
	static readonly StringToken ForwardMode = new( "Forward" );
	static BorealisVulkanFrame frame;
	static BorealisVulkanView view;

	/// <summary>Draw custom objects at all; off skips them, for measuring what they cost.</summary>
	internal static bool Enabled { get; set; } = true;

	/// <summary>
	/// Do a run's objects' work before their draws first (<see cref="SceneCustomObject.PrepareRunDraw"/>); <c>-no-run-prepare</c>
	/// turns it off (diagnostics).
	/// </summary>
	internal static bool PreparesRuns = !Environment.GetCommandLineArgs().Contains( "-no-run-prepare", StringComparer.OrdinalIgnoreCase );

	/// <summary>Let go of the frame custom objects draw in and its stage textures, at shutdown (before the engine's leak check).</summary>
	internal static void Shutdown()
	{
		frame?.Dispose();
		frame = null;
		view?.Dispose();
		view = null;
		overlays.Clear();
		customAttributes = null;
		Rendering.GameDrawExtract.Shutdown();
	}

	/// <summary>
	/// Borrows the current frame targets and view constants for a custom draw. Depth-only draws use the layer shader mode
	/// and bias,
	/// and camera attributes supply lighting to both colour and depth draws.
	/// </summary>
	public static bool Draw( GpuContext context, SceneLayerType layerType, RenderView camera, Action draw, StringToken shaderMode = default, int depthBias = 0, float slopeScaledDepthBias = 0, RenderAttributes cameraAttributes = null, RenderWorld lightingWorld = null, ulong subWorlds = 0, bool objectBound = true )
	{
		ThreadSafe.AssertIsMainThread();
		if ( !Enabled || Graphics.IsActive ) return false;
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend backend || context is not BackendContext backendContext ) return false;

		var target = context.Bound;
		var depthAlone = target.Color is null;
		if ( depthAlone && target.Depth is null ) return false;
		if ( (target.Attributes as BackendParameters)?.Get( ViewConstantsName ) is not byte[] constants ) return false;

		frame ??= new BorealisVulkanFrame( backend );
		view ??= new BorealisVulkanView( backend );
		view.LayerType = layerType;
		view.LightingWorld = lightingWorld;
		view.LightingSubWorlds = subWorlds;
		var viewport = target.Viewport;
		var aspect = viewport.Height > 0 ? viewport.Width / viewport.Height : 1;
		view.SetCamera( camera.Position, camera.Rotation, camera.FieldOfView, camera.ZNear, camera.ZFar, aspect, camera.Orthographic, camera.OrthoSize );
		// The object's transform, as its run bound it (MeshRenderFeature binds instance ids before a custom object renders)
		// An object's own instance where it's bound for it (not a draw callback's, whose owner's isn't)
		var (transforms, ids, offset) = backendContext.LentInstances;
		backend.LendInstances( transforms, ids, offset, objectBound ? backendContext.Transforms : null );
		backend.CensusContext = context.Census ? backendContext : null;
		// Limit instance culling to depth passes because culling interrupts the active render pass.
		backend.CullView = depthAlone ? camera : null;
		backend.DrawMode = shaderMode.Value == 0 ? null : StringToken.GetValue( shaderMode.Value );
		backend.DepthBias = depthAlone ? (depthBias, slopeScaledDepthBias) : default;

		var mode = depthAlone ? shaderMode : ForwardMode;
		backend.GameDraws = mode.Value == 0 ? null : new BorealisVulkanRenderBackend.GameDrawSink( backendContext, target, mode, depthAlone, backend.DepthBias.Constant, backend.DepthBias.Slope );
		var drawer = backend.Context.Drawer;
		drawer.ToolsPass = depthAlone ? ToolsPass.None : context.ToolsPass;
		drawer.OverlayStencil = depthAlone ? context.OverlayStencil : OverlayStencil.None;
		// Shadow views replay the extract for their camera. Other views use their own extracted draw.
		using var drawing = layerType == SceneLayerType.Shadow
			? Rendering.GameDrawExtract.DrawingFor( cameraAttributes, 0, overlay: false )
			: Rendering.GameDrawExtract.DrawingFor( cameraAttributes, camera.HostViewHash, overlay: false, camera.HostViewInstance, camera.HostCubeFace );
		try
		{
			frame.RunInFrame( target, constants, view, first: false, draw, depthAlone, cameraAttributes );
		}
		finally
		{
			drawer.ToolsPass = ToolsPass.None;
			drawer.OverlayStencil = OverlayStencil.None;
			view.LightingWorld = null;
			backend.LendInstances( default, default, 0 );
			backend.CensusContext = null;
			backend.CullView = null;
			backend.GameDraws = null;
			backend.DrawMode = null;
			backend.DepthBias = default;
		}

		// The mesh layer restores its depth target at the end of the custom run. Colour callbacks also use Draw
		// without a custom run, so still restore for them here.
		if ( !depthAlone ) context.RestoreBound();
		return true;
	}

	// The run DrawRun is drawing, which the one delegate handed to the frame reads, so a run allocates no closure
	static readonly List<CustomDraw> run = new();
	static GpuContext runContext;
	static Action drawRun;

	/// <summary>
	/// Draws consecutive custom objects in one borrowed block. Each draw rebinds the view's viewport and uses the object's
	/// transform slot and attributes.
	/// </summary>
	public static void DrawRun( GpuContext context, ReadOnlySpan<CustomDraw> draws, SceneLayerType layerType, RenderView camera, StringToken shaderMode = default, int depthBias = 0, float slopeScaledDepthBias = 0, RenderAttributes cameraAttributes = null, RenderWorld lightingWorld = null, ulong subWorlds = 0 )
	{
		run.Clear();
		foreach ( var draw in draws ) run.Add( draw );
		runContext = context;
		try
		{
			// The first object's slot: the frame takes its instances when the block starts, as for an object alone
			context.BindInstances( 1, draws[0].FirstInstance );
			Draw( context, layerType, camera, drawRun ??= DrawEachInRun, shaderMode, depthBias, slopeScaledDepthBias, cameraAttributes, lightingWorld, subWorlds );
		}
		finally
		{
			run.Clear();
			runContext = null;
		}
	}

	static void DrawEachInRun()
	{
		var backend = (BorealisVulkanRenderBackend)RenderBackend.Default;
		var context = (BackendContext)runContext;

		// Prepare all object uploads before drawing. Each copy or dispatch would otherwise interrupt the pass.
		for ( int i = 0; i < run.Count && PreparesRuns; i++ )
		{
			if ( run[i].Object is not Sandbox.Rendering.BridgeCustomObject { Source: { } source } || !source.IsValid() || !source.PreparesRunDraw ) continue;
			var attributes = source.PrepareAttributes ??= RunAttributes();
			attributes.Managed.BeginRefill();
			try
			{
				using var scope = new Graphics.AttributeScope( attributes );
				view.Bind();
				source.PrepareRunDraw();
			}
			catch ( System.Exception e )
			{
				if ( BorealisVulkanErrors.ShouldLog( e ) ) Log.Error( e );
			}
			finally
			{
				attributes.Managed.EndRefill();
			}
		}

		for ( int i = 0; i < run.Count; i++ )
		{
			var (custom, firstInstance) = run[i];
			if ( custom is not Sandbox.Rendering.BridgeCustomObject { Source: { } source } || !source.IsValid() ) continue;
			// Draw already lent the first object's instance slot when it began the block.
			if ( i > 0 )
			{
				context.BindInstances( 1, firstInstance );
				var (transforms, ids, offset) = context.LentInstances;
				backend.LendInstances( transforms, ids, offset, context.Transforms );
			}

			// Each object's own set, filled again as it draws: drawing the same as last time leaves it as it was, so what was lowered
			// from it is used again
			var attributes = source.RunAttributes ??= RunAttributes();
			attributes.Managed.BeginRefill();
			try
			{
				using var scope = new Graphics.AttributeScope( attributes );
				view.Bind();
				source.RenderInternal();
			}
			finally
			{
				attributes.Managed.EndRefill();
			}
		}
	}

	// Written and read only by the run drawing it, never by a frame handed over
	static RenderAttributes RunAttributes()
	{
		var attributes = RenderAttributes.CreateManaged();
		attributes.Managed.BetweenFrames = true;
		return attributes;
	}

	/// <summary>
	/// A dynamic object's vertices (<see cref="SceneDynamicObject.ManagedVertices"/>) with its material and attributes, in the
	/// block being recorded, as native's <c>CDynamicSceneObjectDesc</c> draws them with its transform slot bound.
	/// </summary>
	internal static void DrawDynamic( SceneDynamicObject sceneObject )
	{
		var vertices = sceneObject.ManagedVertices;
		var material = sceneObject.ManagedMaterial;
		if ( vertices is not { Count: > 0 } || material is null ) return;

		var attributes = sceneObject.CreatedAttributes?.ManagedSet ?? Graphics.Attributes;
		Graphics.Draw( CollectionsMarshal.AsSpan( vertices ), vertices.Count, material, attributes, sceneObject.ManagedPrimitiveType );
	}

	/// <summary>A dynamic or custom object in an overlay layer, waiting for its camera's output (<see cref="DrawOverlays"/>).</summary>
	record struct Overlay( RenderView Camera, bool WithDepth, SceneObject Object, Borealis.Vulkan.BufferHandle Transforms, Borealis.Vulkan.BufferHandle Ids, long Offset, float MinZ, float MaxZ );

	static readonly List<Overlay> overlays = new();
	static RenderAttributes customAttributes;

	/// <summary>Defers an overlay and its transform until the camera output, after post processing.</summary>
	public static bool DeferOverlay( GpuContext context, RenderView camera, bool withDepth, SceneObject sceneObject )
	{
		ThreadSafe.AssertIsMainThread();
		// A view rendered inside another frame has no output of its own to draw them on
		if ( !Enabled || Graphics.IsActive ) return false;
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend || context is not BackendContext backendContext ) return false;

		// With the depth range the frame drew into (the main view keeps the near end for the 3D skybox), so depth tests compare
		var (transforms, ids, offset) = backendContext.LentInstances;
		var bound = context.Bound;
		overlays.Add( new Overlay( camera, withDepth, sceneObject, transforms, ids, offset, bound.MinZ, bound.MaxZ ) );
		return true;
	}

	/// <summary>Drop what's kept for <paramref name="camera"/>, before its frame records.</summary>
	public static void ForgetOverlays( RenderView camera )
	{
		var kept = 0;
		for ( int i = 0; i < overlays.Count; i++ )
		{
			if ( overlays[i].Camera != camera ) overlays[kept++] = overlays[i];
		}

		overlays.RemoveRange( kept, overlays.Count - kept );
	}

	/// <summary>Whether anything is kept for <paramref name="camera"/>, and whether any of it is depth tested.</summary>
	public static bool HasOverlays( RenderView camera, out bool withDepth )
	{
		var any = false;
		withDepth = false;
		foreach ( var overlay in overlays )
		{
			if ( overlay.Camera != camera ) continue;
			any = true;
			withDepth |= overlay.WithDepth;
		}

		return any;
	}

	/// <summary>
	/// Draws and clears the camera's queued overlays, depth-tested objects first. Depth must be single-sampled and match the
	/// target size.
	/// </summary>
	public static void DrawOverlays( RenderView camera, BorealisVulkanView view, Texture depth )
	{
		ThreadSafe.AssertIsMainThread();
		if ( overlays.Count == 0 || RenderBackend.Default is not BorealisVulkanRenderBackend backend ) return;

		var withDepth = false;
		using var drawing = Rendering.GameDrawExtract.DrawingFor( camera.HostView as RenderAttributes, camera.HostViewHash, overlay: true, camera.HostViewInstance, camera.HostCubeFace );
		try
		{
			foreach ( var overlay in overlays )
			{
				if ( overlay.Camera != camera || !overlay.Object.IsValid() ) continue;

				var useDepth = overlay.WithDepth && depth is not null;
				if ( useDepth != withDepth )
				{
					withDepth = useDepth;
					view.BindDepth( withDepth ? depth : null );
				}

				backend.LendInstances( overlay.Transforms, overlay.Ids, overlay.Offset );
				backend.DepthRange = overlay.MaxZ > overlay.MinZ ? (overlay.MinZ, overlay.MaxZ) : (0, 1);
				if ( overlay.Object is SceneDynamicObject dynamic ) DrawDynamic( dynamic );
				else if ( overlay.Object is SceneCustomObject custom )
				{
					// What it sets stays its own, over the block's, as a native layer's context would keep it
					customAttributes ??= RenderAttributes.CreateManaged();
					customAttributes.Clear();
					using var scope = new Graphics.AttributeScope( customAttributes );
					custom.RenderInternal();
				}
			}
		}
		finally
		{
			backend.LendInstances( default, default, 0 );
			backend.DepthRange = (0, 1);
			if ( withDepth ) view.BindDepth( null );
			ForgetOverlays( camera );
		}
	}
}
