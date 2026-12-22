using NativeEngine;

namespace Sandbox;

/// <summary>
/// Supplies frame targets, viewport and camera state to engine draws. Resetting the render target returns to the frame, and
/// per-object lighting uses the view world's probe volumes.
/// </summary>
internal sealed class BorealisVulkanView : Graphics.IFrameView, IDisposable
{
	readonly RenderBackend backend;

	public BorealisVulkanView( RenderBackend backend ) => this.backend = backend;

	/// <summary>The frame's own targets, which a block starts on.</summary>
	public RenderTarget Target;

	/// <summary>The camera's part of <see cref="Target"/>, in pixels.</summary>
	public Rect Viewport;

	/// <summary>
	/// Display-size viewport for Painter screen coordinates when the scene renders at a lower resolution. Null uses the
	/// regular viewport.
	/// </summary>
	public Rect? DisplayViewport;

	static readonly StringToken PainterScreenViewportName = new( "PainterScreenViewport" );

	/// <summary>What <c>ISceneView.GetPostProcessEnabled</c> says for a native view.</summary>
	public bool PostProcessEnabled = true;

	/// <summary>The camera's debug view (<c>ISceneView.GetToolsVisMode</c>): post processing skips its effects in one.</summary>
	public int ToolsVisMode;

	/// <summary>
	/// Whether <see cref="Target"/>'s colour is written through its sRGB view, so what's drawn is encoded by the hardware, as
	/// Source 2 writes an 8-bit texture a camera renders into.
	/// </summary>
	public bool SrgbWrite;

	/// <summary>The kind of layer the stage is, which drawing code may check.</summary>
	public SceneLayerType LayerType = SceneLayerType.Translucent;

	/// <summary>The layer of <see cref="Target"/>'s depth drawn to, when it has no colour: a shadow map's slice.</summary>
	public int DepthSlice;

	/// <summary>
	/// MSAA level seen by the stage shaders, including stages that read multisampled attachments before resolve.
	/// </summary>
	public MultisampleAmount Msaa = MultisampleAmount.MultisampleNone;

	/// <summary>The camera, as the view's frustum: set it up with <see cref="SetCamera(SceneCamera, Vector2)"/>.</summary>
	public CFrustum Frustum { get; } = CFrustum.Create();

	/// <summary>Point the frustum where a camera is, as <c>CCameraRenderer</c> sets up its view's.</summary>
	public void SetCamera( SceneCamera camera, Vector2 size )
	{
		var aspect = size.y > 0 ? size.x / size.y : 1;
		if ( camera.Ortho ) Frustum.InitOrthoCamera( camera.Position, camera.Rotation.Angles(), camera.ZNear, camera.ZFar, camera.OrthoHeight * aspect, camera.OrthoHeight );
		else Frustum.InitCamera( camera.Position, camera.Rotation.Angles(), camera.ZNear, camera.ZFar, camera.FieldOfView, aspect );
	}

	/// <summary>Set the camera from a position, rotation and projection, for a view that isn't a scene camera's.</summary>
	public void SetCamera( Vector3 position, Rotation rotation, float fieldOfView, float zNear, float zFar, float aspect, bool orthographic, Vector2 orthoSize )
	{
		if ( orthographic ) Frustum.InitOrthoCamera( position, rotation.Angles(), zNear, zFar, orthoSize.x, orthoSize.y );
		else Frustum.InitCamera( position, rotation.Angles(), zNear, zFar, fieldOfView, aspect );
	}

	/// <summary>Bind the frame's targets and its viewport, as a stage starts.</summary>
	public void Bind()
	{
		BindOwn();
		Graphics.Viewport = Viewport;
		var screen = DisplayViewport ?? Viewport;
		if ( Graphics.IsActive ) Graphics.Attributes.Set( PainterScreenViewportName, new Vector4( screen.Left, screen.Top, screen.Width, screen.Height ) );
	}

	/// <summary>
	/// Bind the view's colour with <paramref name="depth"/> (null for the view's own targets), keeping its sRGB writes and
	/// viewport: what draws depth tested over the output (overlays) draw with.
	/// </summary>
	public void BindDepth( Texture depth )
	{
		if ( depth is null || Target?.ColorTarget is null )
		{
			Bind();
			return;
		}

		using var withDepth = RenderTarget.From( Target.ColorTarget, depth );
		if ( backend is BorealisVulkanRenderBackend gpu ) gpu.BindRenderTarget( withDepth, SrgbWrite );
		else backend.BindRenderTarget( withDepth );
		Graphics.Viewport = Viewport;
	}

	// A stage with no targets (after the depth prepass) binds none: what it draws are dispatches. One of depth alone (a
	// custom object in a shadow map or the prepass) draws into that depth
	void BindOwn()
	{
		if ( Target is null || (Target.ColorTarget is null && Target.DepthTarget is null) ) return;
		if ( backend is BorealisVulkanRenderBackend gpu ) gpu.BindRenderTarget( Target, SrgbWrite, Target.ColorTarget is null ? DepthSlice : 0 );
		else backend.BindRenderTarget( Target );
	}

	bool Graphics.IFrameView.PostProcessEnabled => PostProcessEnabled;
	int Graphics.IFrameView.ToolsVisMode => ToolsVisMode;
	int Graphics.IFrameView.CubeFace => CubeFace;
	bool Graphics.IFrameView.IsCapture => CubeFace >= 0;

	/// <summary>Which face of a cube capture the frame is (a capture camera's stages run on each face), or -1.</summary>
	public int CubeFace = -1;

	Texture Graphics.IFrameView.ColorTexture => Target?.ColorTarget;
	Texture Graphics.IFrameView.DepthTexture => Target?.DepthTarget;

	/// <summary>
	/// World and visible sub-worlds used for light probes. A null world uses the object's world and all its volumes.
	/// </summary>
	public Borealis.RenderWorld LightingWorld;

	/// <inheritdoc cref="LightingWorld"/>
	public ulong LightingSubWorlds;

	static readonly StringToken ProbeConstantsName = new( "PerBatchLightProbeVolumeConstantBuffer_t" );
	static readonly StringToken UsesProbeName = new( "UsesBakedLightingFromProbe" );
	static readonly StringToken ProbeComboName = new( "D_BAKED_LIGHTING_FROM_PROBE" );

	/// <summary>
	/// Uses the native light-probe selection for the object and writes its managed constants and combo. Outside all volumes,
	/// shaders fall back to environment maps.
	/// </summary>
	void Graphics.IFrameView.SetupLighting( SceneObject obj, RenderAttributes attributes ) => SetupLighting( obj, attributes, LightingWorld, LightingSubWorlds );

	/// <summary>
	/// <see cref="Graphics.SetupLighting"/> for a view lighting from <paramref name="lightingWorld"/>'s volumes that a view
	/// showing <paramref name="subWorlds"/> shows (null: the object's own world, all of its volumes).
	/// </summary>
	internal static void SetupLighting( SceneObject obj, RenderAttributes attributes, Borealis.RenderWorld lightingWorld, ulong subWorlds )
	{
		if ( attributes.ManagedValues is not { } values ) return;
		var world = lightingWorld ?? obj.RenderObject?.World;
		if ( world is null ) return;

		if ( LightProbeConstants( world, lightingWorld is null ? ~0UL : subWorlds, obj ) is { } constants )
		{
			// The same volume as last time (a set filled each frame) changes nothing
			if ( values.Get( ProbeConstantsName ) is byte[] held && held.AsSpan().SequenceEqual( constants ) && values.GetCombo( ProbeComboName ) == 1 && values.GetFloats( UsesProbeName ) is [1f] ) return;
			values.SetBytes( ProbeConstantsName, constants );
			values.Set( UsesProbeName, 1f );
			values.SetCombo( ProbeComboName, 1 );
		}
		else if ( values.GetCombo( ProbeComboName ) is > 0 || values.GetFloats( UsesProbeName ) is [> 0, ..] )
		{
			values.Set( UsesProbeName, 0f );
			values.SetCombo( ProbeComboName, 0 );
		}
	}

	/// <summary>
	/// The constants of the volume of <paramref name="world"/> that lights <paramref name="obj"/> in a view showing
	/// <paramref name="subWorlds"/>, or null for none.
	/// </summary>
	internal static byte[] LightProbeConstants( Borealis.RenderWorld world, ulong subWorlds, SceneObject obj )
	{
		var volumes = world.DrawnLightProbeVolumes;
		if ( volumes.Count == 0 ) return null;

		var bounds = obj.Bounds;
		var center = bounds.Center;
		var chosen = Borealis.LightProbeVolume.Choose( volumes, center, center, bounds.Extents, (uint)obj.LightGroup, 0, subWorlds );
		if ( chosen < 0 ) return null;
		var volume = volumes[chosen];
		var attributes = volume.RequestAttributes();
		volume.UploadRequested();
		return attributes is Borealis.Backend.BackendParameters parameters ? parameters.Get( ProbeConstantsName ) as byte[] : null;
	}

	/// <summary>
	/// Draws a scene object of the camera's world again where <c>Graphics.Render</c> asks (the camera's mirror knows it):
	/// its transform, tint, override material (null for its own) and the caller's attributes. Null draws nothing.
	/// </summary>
	public Action<SceneObject, Transform, Color, Material, RenderAttributes> RenderSceneObject;

	void Graphics.IFrameView.RenderSceneObject( SceneObject obj, Transform transform, Color color, Material material, RenderAttributes attributes )
		=> RenderSceneObject?.Invoke( obj, transform, color, material, attributes );

	// Depth-only targets use the frame colour attachment. An explicit render target gets the full 0 to 1 depth range.
	void Graphics.IFrameView.BindTarget( RenderTarget target )
	{
		if ( backend is BorealisVulkanRenderBackend gpu ) gpu.DepthRange = (0, 1);
		if ( target.ColorTarget is null && Target?.ColorTarget is null ) return;
		if ( target.ColorTarget is not null )
		{
			BindTarget( target );
			return;
		}

		// A depth target bound alone over the frame's colour (a post process's stencil target, each frame): the pair is kept
		// while it's the same, so binding it allocates nothing
		if ( withColor is null || withColor.ColorTarget != Target.ColorTarget || withColor.DepthTarget != target.DepthTarget )
			withColor = RenderTarget.From( Target.ColorTarget, target.DepthTarget );
		BindTarget( withColor );
	}

	RenderTarget withColor;

	void BindTarget( RenderTarget target )
	{
		if ( backend is BorealisVulkanRenderBackend gpu ) gpu.BindRenderTarget( target, SrgbWrite && target.ColorTarget == Target?.ColorTarget );
		else backend.BindRenderTarget( target );
	}

	// Back on the frame's targets, with the depth range they had before (the frame's, where depth of field places its quad)
	void Graphics.IFrameView.RestoreTargets( float minZ, float maxZ )
	{
		BindOwn();
		backend.SetViewport( new RenderViewport( Viewport, minZ, maxZ ) );
	}

	public void Dispose() => Frustum.Delete();
}
