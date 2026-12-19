namespace Borealis;

/// <summary>Give Hi-Z the water surface without hiding submerged geometry from opaque forward shading.</summary>
internal sealed class WaterDepthLayer : MeshLayer
{
	internal WaterLayer Surface { get; }

	public WaterDepthLayer( WaterLayer surface ) : base( "Water Depth" )
	{
		Surface = surface;
		Runs = MeshRuns.Water;
		ShaderMode = new StringToken( "Depth" );
		Depth = true;
		LayerType = MeshLayerType.DepthPrepass;
		DrawsCustomObjects = false;
	}

	public override bool IsShared => false;
	public override bool IsNeeded( RenderFrame frame ) => frame.System.DepthPrepass && Surface.IsNeeded( frame );
	public override bool DrawsIntoFrame( RenderFrame frame ) => false;
	public override FrameResources Reads( RenderFrame frame ) => FrameResources.Depth;
	public override FrameResources Writes => FrameResources.WaterDepth;

	public override void Begin( RenderFrame frame, GpuContext rc, ViewPass view, bool start ) => Surface.ResolveDepth( frame, rc );
}

/// <summary>All transmitting water shares one unblurred scene resolve. Its opaque draw writes real depth and SSR normals.</summary>
internal sealed class WaterLayer : MeshLayer
{
	internal GpuTexture DepthTexture { get; private set; }
	internal ViewConstantsKey Constants { get; private set; }
	GpuTexture color;

	public WaterLayer() : base( "Water Forward" )
	{
		Runs = MeshRuns.Water;
		ShaderMode = new StringToken( "Forward" );
		DrawsCustomObjects = false;
		TakesToolsPass = true;
	}

	public override bool IsShared => false;
	public override bool IsNeeded( RenderFrame frame ) => frame.RunCount( this ) > 0;
	public override FrameResources Reads( RenderFrame frame ) => FrameResources.Untracked | FrameResources.DepthChain | FrameResources.Reflections;

	public override void BeforeSegments( RenderFrame frame, GpuContext frameContext )
	{
		SharedPasses.WarmUp();
		frameContext.WarmSharedMeshes();
		var pool = frame.System.Transients;
		int width = (int)frame.View.Viewport.Width, height = (int)frame.View.Viewport.Height;
		Constants = new ViewConstantsKey( new Rect( 0, 0, width, height ), new Vector2( width, height ), 1, frame.DepthMin, frame.DepthMax );
		DepthTexture = pool.Get( TransientTextureRole.WaterDepth, TextureDesc.Target( width, height, TextureFormat.D32 ) );
		var format = frame.Output.Target.Color.Format;
		color = pool.Get( TransientTextureRole.WaterColor, TextureDesc.Target( width, height, format ) with { Storage = format.IsHdrColor() } );
	}

	internal void ResolveDepth( RenderFrame frame, GpuContext rc )
	{
		var source = frame.Output.Target;
		rc.BarrierToPixelShaderRead( source.Depth );
		frame.BeginPass( rc, frame.Target( rc, color: false, final: false ) with
		{
			Depth = DepthTexture,
			Samples = 1,
			Size = Constants.TargetSize,
			Viewport = Constants.Viewport,
			ColorFormat = TextureFormat.None,
		} );
		rc.Clear( Color.Transparent, clearColor: false, clearDepth: true );
		// Draws at the bound target size, so this is a full-size resolve.
		SharedPasses.DownsampleQuarterDepth( rc, source.Depth, source.Samples > 1, frame.View.Viewport );
	}

	public override void Begin( RenderFrame frame, GpuContext rc, ViewPass view, bool start )
	{
		// Hi-Z owns its result now. Reuse the scratch for the scene depth without water, including late opaque draws.
		ResolveDepth( frame, rc );
		rc.BarrierToPixelShaderRead( DepthTexture );
		frame.BindFrame( rc, normals: true );
		rc.BeginFrameBufferReads( color, frame.View.Viewport );
		rc.CopyFrameBuffer();
		rc.EndFrameBufferReads();
		rc.Attributes.Set( "RefractionTexture", color );
		rc.Attributes.Set( "RefractionDepthTextureWater", DepthTexture );
		rc.SetPassAttribute( "HasRefractionTexture", 1 );
	}
}
