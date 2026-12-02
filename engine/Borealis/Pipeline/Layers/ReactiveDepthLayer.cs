namespace Borealis;

/// <summary>
/// Render opaque and translucent overlays into separate depth for the temporal upscaler's reactive mask (<c>StandardPipeline</c>).
/// Translucent overlays leave no depth in the main frame.
/// </summary>
internal sealed class ReactiveDepthLayer : MeshLayer
{
	public override bool DrawsIntoFrame( RenderFrame frame ) => false;

	static readonly StringToken DepthMode = new( "Depth" );

	GpuTexture depth;

	public ReactiveDepthLayer() : base( "Reactive Depth" )
	{
		ShaderMode = DepthMode;
		Depth = true;
		Runs = MeshRuns.OverlayOpaque | MeshRuns.OverlayTranslucent;

		// Native's are depth prepass layers: custom objects in the overlays draw there too
		LayerType = MeshLayerType.DepthPrepass;
	}

	public override bool IsShared => false;

	public override bool IsNeeded( RenderFrame frame ) => frame.View.ReactiveDepth && !frame.IsSkybox && frame.RunCount( this ) > 0;

	/// <summary>
	/// The depth, the size of the frame's (depth alone: nothing tests stencil there), before recording.
	/// </summary>
	public override void BeforeSegments( RenderFrame frame, GpuContext frameContext )
	{
		var size = frame.Output.Size;
		depth = frame.System.Transients.Get( TransientTextureRole.ReactiveDepth, TextureDesc.Target( (int)size.x, (int)size.y, TextureFormat.D32 ) );
		frame.System.ReactiveDepth = depth;
	}

	/// <summary>
	/// Cleared to the far plane: anything nearer is an overlay.
	/// </summary>
	public override void Begin( RenderFrame frame, GpuContext rc, ViewPass view, bool start )
	{
		frame.BeginPass( rc, new StageTarget
		{
			Context = rc,
			Attributes = rc.Attributes,
			Depth = depth,
			Size = new Vector2( depth.Width, depth.Height ),
			Viewport = frame.View.Viewport,
			MinZ = frame.DepthMin,
			MaxZ = frame.DepthMax,
			ColorFormat = TextureFormat.None,
			Samples = 1,
		} );
		if ( start ) rc.Clear( Color.Transparent, clearColor: false, clearDepth: true );
	}

	public override void Record( RenderFrame frame, GpuContext rc, ref RenderStats stats )
	{
		base.Record( frame, rc, ref stats );
		depth = null;
	}
}
