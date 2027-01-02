namespace Borealis;

/// <summary>
/// Build min/max depth mips for <c>Depth::Get</c> on the graphics queue after the prepass.
/// The first downsample dispatch can also resolve depth, and each dispatch adds up to six downsampled mips.
/// </summary>
internal sealed class DepthChainLayer( params DepthPrepassLayer[] prepasses ) : RenderLayer( "Hi-Z Depth Downsample" )
{
	public override bool DrawsIntoFrame( RenderFrame frame ) => false;

	static readonly StringToken DepthChainName = new( "DepthChainDownsample" );
	static readonly StringToken DepthChainPrevFrameName = new( "DepthChainDownsamplePrevFrame" );

	GpuTexture chain;
	internal WaterDepthLayer Water { get; init; }
	bool includeWater;

	// This frame's prepasses draw nothing: the depth holds only its clear
	bool cleared;

	public override bool IsNeeded( RenderFrame frame ) => frame.System.DepthPrepass;

	public override FrameResources Writes => FrameResources.DepthChain;
	public override FrameResources Reads( RenderFrame frame ) => Water?.IsNeeded( frame ) == true ? FrameResources.WaterDepth : FrameResources.Depth;

	// Dispatches into a chain BeforeSegments pooled, through its own context
	public override bool RecordsOffMainThread => true;

	/// <summary>
	/// Bind the chain before recording. Previous-frame depth aliases the current chain, matching native.
	/// </summary>
	public override void BeforeSegments( RenderFrame frame, GpuContext frameContext )
	{
		SharedPasses.WarmUp();
		var viewport = frame.View.Viewport;
		var width = (int)viewport.Width;
		var height = (int)viewport.Height;
		chain = frame.System.OcclusionActive ? frame.System.OcclusionHistory.Target( width, height ) : frame.System.Transients.Get( TransientTextureRole.DepthChain, SharedPasses.DepthChainDesc( width, height ) );
		frameContext.Attributes.Set( DepthChainName, chain );
		frameContext.Attributes.Set( DepthChainPrevFrameName, chain );
		includeWater = Water?.IsNeeded( frame ) == true;
		cleared = !includeWater && PrepassesEmpty( frame );
	}

	/// <summary>
	/// Whether none of the frame's prepasses has a run, so the depth they leave is the clear (reverse-Z far, 0) everywhere.
	/// False without the prepasses to ask (a pipeline of its own).
	/// </summary>
	bool PrepassesEmpty( RenderFrame frame )
	{
		if ( prepasses.Length == 0 ) return false;
		foreach ( var prepass in prepasses )
		{
			if ( prepass.IsNeeded( frame ) && frame.RunCount( prepass ) > 0 ) return false;
		}

		return true;
	}

	public override void Record( RenderFrame frame, GpuContext rc, ref RenderStats stats )
	{
		var viewport = frame.View.Viewport;
		var target = frame.Output.Target;
		// Far depth's min and max in every mip, as building the chain of a cleared depth makes
		if ( includeWater )
		{
			// The water resolve is viewport-local, even for an offset view into a larger target.
			frame.UseViewConstants( rc, Water.Surface.Constants );
			SharedPasses.BuildDepthChain( rc, Water.Surface.DepthTexture, chain, false, chain.Width, chain.Height );
			frame.UseFrameConstants( rc );
		}
		else if ( cleared ) rc.ClearTexture( chain, Color.Transparent );
		else SharedPasses.BuildDepthChain( rc, target.Depth, chain, target.Samples > 1, (int)viewport.Width, (int)viewport.Height );

		// Readable by the draws and passes after it: a device that tracks layouts by hand binds only what's readable
		rc.BarrierComputeToPixelShaderRead( chain );

		// What the camera's stages after the frame read too (RenderSystem.DepthChain), as native's post processing reads its
		// DepthDownsampleLayer's
		frame.System.DepthChain = chain;
		chain = null;
	}
}
