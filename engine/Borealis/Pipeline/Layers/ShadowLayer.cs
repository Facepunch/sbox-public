namespace Borealis;

/// <summary>
/// Draws opaque, faded, then translucent casters with per-view depth bias (<c>CSceneSystem::AddShadowView</c>).
/// Transitions maps to writable before recording; <see cref="ShadowsReadyLayer"/> makes them readable afterward.
/// </summary>
internal sealed class ShadowLayer : MeshLayer
{
	public override bool DrawsIntoFrame( RenderFrame frame ) => false;

	static readonly StringToken DepthMode = new( "Depth" );

	public ShadowLayer() : base( "Shadow" )
	{
		ShaderMode = DepthMode;
		Depth = true;
		Runs = MeshRuns.Opaque | MeshRuns.OpaqueNoPrepass | MeshRuns.Faded | MeshRuns.Translucent;
		LayerType = MeshLayerType.Shadow;
	}

	public override bool IsNeeded( RenderFrame frame ) => frame.System.ShadowMaps.Drawn.Length > 0;

	// Custom shadow casters may run arbitrary command lists, so keep those behind the compute join.
	public override FrameResources Reads( RenderFrame frame )
	{
		// Its casters culled by the main view's receiver masks, whose layer also dispatches the resident culls it draws from:
		// kept with a custom caster too
		var reads = frame.System.ShadowMaps.ReceiverMasks is { Count: > 0 } ? FrameResources.ShadowReceivers : FrameResources.None;
		foreach ( var pass in frame.System.ShadowMaps.Drawn )
			if ( !frame.System.CanRecordOffMainThread( pass, this ) ) return reads | FrameResources.Untracked;

		return reads;
	}

	public override FrameResources Writes => FrameResources.ShadowMaps;

	public override void AddWork( FrameRecorder recorder, RenderFrame frame )
	{
		foreach ( var pass in frame.System.ShadowMaps.Drawn )
			recorder.AddWork( frame, pass, this );
	}

	public override void BeforeSegments( RenderFrame frame, GpuContext frameContext ) => frame.System.ShadowMaps.BarrierToWrite( frameContext );

	/// <summary>
	/// Clear the shadow map or initialize it from its static cache.
	/// </summary>
	public override void Begin( RenderFrame frame, GpuContext rc, ViewPass view, bool start ) => frame.System.ShadowMaps.BeginPass( rc, view, start );
}

/// <summary>
/// Makes shadow maps readable after all shadow draws.
/// </summary>
internal sealed class ShadowsReadyLayer : RenderLayer
{
	public override bool DrawsIntoFrame( RenderFrame frame ) => false;

	public ShadowsReadyLayer() : base( "Shadows Ready" ) { }

	public override bool IsNeeded( RenderFrame frame ) => frame.System.ShadowMaps.Drawn.Length > 0;
	public override FrameResources Reads( RenderFrame frame ) => FrameResources.ShadowMaps;

	// Barriers and dispatches over the maps and tiles the frame's setup made
	public override bool RecordsOffMainThread => true;

	public override void Record( RenderFrame frame, GpuContext rc, ref RenderStats stats )
		=> frame.System.ShadowMaps.ReadyForSampling( rc );
}
