namespace Borealis;

/// <summary>
/// Draws opaque then faded geometry (<c>AddOpaqueLayers</c>).
/// The first segment clears colour, plus depth if no prepass ran. While the frame traces screen-space reflections, its
/// surfaces also write their normal and roughness into <see cref="RenderFrame.Normals"/>, cleared with colour.
/// </summary>
internal sealed class OpaqueLayer : MeshLayer
{
	static readonly StringToken ForwardMode = new( "Forward" );

	public OpaqueLayer() : base( "Opaque Forward" )
	{
		ShaderMode = ForwardMode;
		// Viewmodels the overlay prepass drew shade here too, as native's forward pass does: their prepass depth hides the
		// world behind them, so anything reading colour before GameOverlay (SSR history, AfterOpaque/AfterSkybox camera
		// commands, translucent frame copies) would otherwise see the clear colour.
		Runs = MeshRuns.Opaque | MeshRuns.OpaqueNoPrepass | MeshRuns.Faded | MeshRuns.OverlayPrepass;
		OcclusionPhase = OcclusionPhase.Final;
		TakesToolsPass = true;
		CutoutsDepthDrawnFirst = true;
	}

	public override void Begin( RenderFrame frame, GpuContext rc, ViewPass view, bool start )
	{
		frame.BindFrame( rc, normals: true );

		// The main frame already cleared the skybox target, and the stage after the prepass cleared it when it draws colour. A
		// multisampled frame that draws nothing leaves its colour: its output clears the resolved colour instead (OutputLayer).
		// Not while it keeps reflections' normals, cleared with colour, which a later frame's trace reads
		if ( start && !frame.IsSkybox && !frame.ColorBeforeOpaque )
		{
			var color = !frame.DrawsNothing || frame.Output.Target.Samples <= 1 || frame.Normals is not null;
			var depth = !frame.System.DepthPrepass;
			if ( color || depth ) rc.Clear( frame.Clear, clearColor: color, clearDepth: depth );
		}
	}
}
