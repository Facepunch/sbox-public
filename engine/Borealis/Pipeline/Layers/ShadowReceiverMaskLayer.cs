namespace Borealis;

/// <summary>
/// The main view's sun shadow views' receiver masks (<see cref="ShadowReceiverMasks"/>), from its finished depth prepass, before
/// the shadow layer culls its casters by them. On graphics, after the depth chain, before the depth goes to async compute.
/// </summary>
internal sealed class ShadowReceiverMaskLayer : RenderLayer
{
	public override bool DrawsIntoFrame( RenderFrame frame ) => false;

	static readonly StringToken DepthName = new( "ReceiverDepth" );
	static readonly StringToken MasksName = new( "ReceiverMasks" );
	static readonly StringToken[] RowNames = [new( "ReceiverRow0" ), new( "ReceiverRow1" ), new( "ReceiverRow2" ), new( "ReceiverRow3" )];
	static readonly StringToken ViewportName = new( "ReceiverViewport" );
	static readonly StringToken CameraName = new( "ReceiverCamera" );
	static readonly StringToken OriginName = new( "ReceiverOrigin" );
	static readonly StringToken MsaaCombo = new( "D_MSAA" );

	bool dispatch;
	object deferredCulls;
	System.Numerics.Matrix4x4 clipToWorld;
	Vector4 camera;

	public ShadowReceiverMaskLayer() : base( "Shadow Receivers" ) { }

	public override bool IsNeeded( RenderFrame frame ) => frame.System.ShadowMaps.ReceiverMasks is { Count: > 0 };

	public override FrameResources Writes => FrameResources.ShadowReceivers;
	public override FrameResources Reads( RenderFrame frame ) => FrameResources.Depth;

	// An upload and a dispatch through its own context
	public override bool RecordsOffMainThread => true;

	public override void BeforeSegments( RenderFrame frame, GpuContext frameContext )
	{
		var masks = frame.System.ShadowMaps.ReceiverMasks;
		dispatch = false;

		// The sun shadow views' resident culls the setup left for after the masks (GpuContext.TakeDeferredResidentCulls)
		deferredCulls = frameContext.TakeDeferredResidentCulls();

		// Receivers the depth doesn't hold, and readers of the maps that aren't surfaces: volumetric fog reads the sun's
		// shadows along every view ray, which no mask here covers, and so may an effect the camera draws that declares it
		if ( frame.System.ReadsSunShadowsOffSurfaces || frame.Stages is { ReadsSunShadowsOffSurfaces: true } || !ShadowReceiverMasks.Culls ) masks.DisableAll();
		else frame.System.MarkNonDepthReceivers( masks );
		if ( !masks.AnyCulls ) return;

		var view = frame.View;
		var minZ = frame.System.DepthMin;
		var maxZ = frame.System.DepthMax;
		if ( view.Orthographic || !System.Numerics.Matrix4x4.Invert( view.WorldToProjection._numerics, out var inverse ) || !(maxZ > minZ) )
		{
			masks.DisableAll();
			return;
		}

		// Clip x and y with the depth as the target holds it (minZ to maxZ) to world: the depth's remap folded into the inverse
		var range = maxZ - minZ;
		var depthRow = new System.Numerics.Matrix4x4( 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 / range, 0, 0, 0, -minZ / range, 1 );
		clipToWorld = depthRow * inverse;

		// A pixel's world size per unit of distance, twice the centre's to cover the corners'
		var centre = World( clipToWorld, 0, 0, maxZ );
		var across = World( clipToWorld, 2.0f / MathF.Max( view.Viewport.Width, 1 ), 0, maxZ );
		var up = World( clipToWorld, 0, 2.0f / MathF.Max( view.Viewport.Height, 1 ), maxZ );
		var distance = MathF.Max( (centre - view.Position).Length, 1e-3f );
		var slope = 2.0f * MathF.Max( (across - centre).Length, (up - centre).Length ) / distance;
		if ( !float.IsFinite( slope ) )
		{
			masks.DisableAll();
			return;
		}

		camera = new Vector4( view.Position, slope );
		dispatch = true;
	}

	static Vector3 World( in System.Numerics.Matrix4x4 clipToWorld, float x, float y, float depth )
	{
		var p = System.Numerics.Vector4.Transform( new System.Numerics.Vector4( x, y, depth, 1 ), clipToWorld );
		return new Vector3( p.X / p.W, p.Y / p.W, p.Z / p.W );
	}

	public override void Record( RenderFrame frame, GpuContext rc, ref RenderStats stats )
	{
		var masks = frame.System.ShadowMaps.ReceiverMasks;
		masks.Upload( rc );
		if ( dispatch ) Dispatch( frame, rc, masks );

		// Then the resident culls that read them, which the shadow views draw from
		if ( deferredCulls is not null ) rc.DispatchDeferredResidentCulls( deferredCulls );
		deferredCulls = null;
	}

	void Dispatch( RenderFrame frame, GpuContext rc, ShadowReceiverMasks masks )
	{
		var target = frame.Output.Target;
		var viewport = frame.View.Viewport;
		var material = RenderHost.Current.Device.MaterialFromShader( "shaders/passes/gpu_driven/borealis_shadow_receivers_cs.shader" );
		if ( material is null || target.Depth is null )
		{
			masks.DisableAll();
			masks.Upload( rc );
			return;
		}

		rc.Invalidate();
		using var lease = ParameterPool.Borrow( out var parameters );
		parameters.Set( DepthName, target.Depth );
		parameters.Set( MasksName, masks.Buffer );
		parameters.SetCombo( MsaaCombo, target.Samples > 1 ? 1 : 0 );
		// Row i of the shader's transform is column i of this row-vector one
		var m = clipToWorld;
		parameters.Set( RowNames[0], new Vector4( m.M11, m.M21, m.M31, m.M41 ) );
		parameters.Set( RowNames[1], new Vector4( m.M12, m.M22, m.M32, m.M42 ) );
		parameters.Set( RowNames[2], new Vector4( m.M13, m.M23, m.M33, m.M43 ) );
		parameters.Set( RowNames[3], new Vector4( m.M14, m.M24, m.M34, m.M44 ) );
		parameters.Set( ViewportName, new Vector4( viewport.Width, viewport.Height, frame.System.DepthMin, masks.Count ) );
		parameters.Set( CameraName, camera );
		// The depth target's pixels from the viewport's corner; its clip coordinates stay the viewport's own
		parameters.Set( OriginName, new Vector4( viewport.Left, viewport.Top, 0, 0 ) );

		// A shader or variant that isn't there marks nothing: the culls must then not read the masks as made
		if ( !rc.TryDispatch( material, parameters, (int)viewport.Width, (int)viewport.Height, 1 ) )
		{
			masks.DisableAll();
			masks.Upload( rc );
			return;
		}

		rc.BufferBarrier( masks.Buffer, GpuStage.ComputeShader, GpuAccess.ShaderWrite, GpuStage.ComputeShader, GpuAccess.ShaderRead );
	}
}
