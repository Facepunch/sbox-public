namespace Borealis;

/// <summary>
/// Computes this frame's volumetric fog from depth, lights and shadows before forward shading.
/// </summary>
internal sealed class VolumetricFogLayer : RenderLayer
{
	public override bool DrawsIntoFrame( RenderFrame frame ) => false;

	public VolumetricFogLayer() : base( "VolumetricFog" ) { }

	public override bool IsNeeded( RenderFrame frame ) => frame.System.Fog.Active;

	// The froxels are culled and lit against scene depth and this frame's shadow maps.
	public override FrameResources Reads( RenderFrame frame ) => FrameResources.DepthChain
		| (frame.System.ShadowMaps.Drawn.Length > 0 ? FrameResources.ShadowMaps : FrameResources.None);

	public override void Record( RenderFrame frame, GpuContext rc, ref RenderStats stats )
	{
		frame.System.Fog.Render( rc, frame.View, frame.World.FogVolumes );
	}
}
