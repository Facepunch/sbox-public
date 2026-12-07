using Sandbox.Rendering;

namespace Sandbox;

/// <summary>
/// Applies a depth of field effect to the camera
/// </summary>
[Title( "Depth Of Field" )]
[Category( "Post Processing" )]
[Icon( "center_focus_strong" )]
public sealed partial class DepthOfField : BasePostProcess<DepthOfField>
{
	/// <summary>
	/// Quality scale factors: [Off, Low, Medium, High]
	/// </summary>
	private static readonly float[] StepScales = { 0f, 3f, 2f, 1f };

	[ConVar( "r_dof_quality", ConVarFlags.Saved, Min = 0, Max = 3, Help = "Depth of field quality (0: off, 1: low, 2: med, 3: high)" )]
	internal static int Quality { get; set; } = 3;

	/// <summary>
	/// How blurry to make stuff that isn't in focus, relative to screen height with 1080p as the reference.
	/// </summary>
	[Range( 0, 100 )]
	[Property, Group( "Focus" ), Icon( "blur_circular" )]
	public float BlurSize { get; set; } = 30.0f;

	/// <summary>
	/// How far away from the camera to focus in world units.
	/// </summary>
	[Range( 1.0f, 16000 )]
	[Property, Group( "Focus" ), Icon( "horizontal_distribute" )]
	public float FocalDistance { get; set; } = 200.0f;

	/// <summary>
	/// How far from the <see cref="FocalDistance"/> something has to be, in world units, before it's fully out of focus.
	/// Larger values give a more gradual falloff.
	/// </summary>
	[Range( 1.0f, 15000.0f )]
	[Editor( "depth-of-field-focus-range" )]
	[Property, Group( "Focus" ), Icon( "blur_linear" )]
	public float FocusRange { get; set; } = 15000f;

	/// <summary>
	/// Should we blur what's ahead of the focal point towards us?
	/// </summary>
	[Property, Group( "Properties" )]
	public bool FrontBlur { get; set; } = false;

	/// <summary>
	/// Should we blur what's behind the focal point?
	/// </summary>
	[Property, Group( "Properties" )]
	public bool BackBlur { get; set; } = true;

	/// <summary>
	/// Visualize the circle of confusion in black and white instead of the composite.
	/// </summary>
	[Property, Group( "Properties" )]
	public bool DebugView { get; set; } = false;

	readonly CommandList command = new( "Depth Of Field" ) { DeclaredInputs = StageInputs.Color | StageInputs.Depth };

	private static readonly ComputeShader GatherShader = new( "postprocess/postprocess_standard_dof_cs" );

	private static readonly Material CompositeMaterial = Material.FromShader( "shaders/postprocess/postprocess_standard_dof.shader" );

	private const int PyramidLevels = 4;
	private const int HighlightCapacity = 32768;
	private static readonly Material HighlightMaterial = Material.FromShader( "shaders/postprocess/postprocess_dof_highlights.shader" );

	// Two aligned vectors matching LensHighlight in the aperture shader.
	private readonly record struct LensHighlight( Vector4 PositionRadius, Vector4 Energy );

	private GpuBuffer<LensHighlight> highlightBuffer;
	private GpuBuffer<uint> highlightArgs;
	private GpuBuffer<GpuBuffer.IndirectDispatchArguments> dispatchArgs;
	// Four indirect draw arguments followed by the sprite reservation count and fill budget used.
	private static readonly uint[] ResetHighlightArgs = [6, 0, 0, 0, 0, 0];

	protected override void OnDisabled()
	{
		base.OnDisabled();

		// The camera keeps this frame's layers until its next build: empty the list they hold, so it doesn't run with the
		// buffers disposed below
		command.Reset();

		highlightBuffer?.Dispose();
		highlightBuffer = null;
		highlightArgs?.Dispose();
		highlightArgs = null;

		dispatchArgs?.Dispose();
		dispatchArgs = null;
	}

	/// <summary>
	/// Builds the enabled blur layers and composites them over the camera's HDR colour.
	/// </summary>
	public override void Render()
	{
		if ( Quality == 0 )
			return;

		var settings = GetDiscreteSettings();
		if ( !settings.BackBlur && !settings.FrontBlur )
			return;

		float blurSize = GetWeighted( x => x.BlurSize, 0.0f ).Clamp( 0.0f, 100.0f );
		if ( blurSize <= 0.0f )
			return;

		float focalDistance = GetWeighted( x => x.ManualFocusDistance(), 200.0f );
		float focusRange = GetWeighted( x => x.FocusRange, 10000.0f );
		float stepScale = StepScales[Quality.Clamp( 0, 3 )];

		command.Reset();
		command.Attributes.SetValue( "Color", RenderValue.ColorTarget );
		command.Attributes.SetValue( "Depth", RenderValue.DepthTarget );
		command.Attributes.SetValue( "D_MSAA", RenderValue.MsaaCombo );
		command.Attributes.Set( "BlurSize", blurSize );
		command.Attributes.Set( "StepScale", stepScale );
		command.Attributes.Set( "FocusPlane", focalDistance.Clamp( 0, 16000 ) );
		command.Attributes.Set( "FocusRange", focusRange );
		command.Attributes.SetCombo( "D_DEBUG_COC", settings.DebugView );
		if ( settings.DebugView )
		{
			if ( settings.BackBlur )
			{
				command.Attributes.SetCombo( "D_DOF_TYPE", DoFTypes.BackBlur );
				command.Blit( CompositeMaterial );
			}
			if ( settings.FrontBlur )
			{
				command.Attributes.SetCombo( "D_DOF_TYPE", DoFTypes.FrontBlur );
				command.Blit( CompositeMaterial );
			}
			InsertCommandList( command, Stage.AfterTransparent, 100, "Dof" );
			return;
		}

		BindLens( settings.BladeCount );

		const int downsample = 2;
		const int tileSize = 16;
		dispatchArgs ??= new( ResetDispatchArgs.Length, GpuBuffer.UsageFlags.Structured | GpuBuffer.UsageFlags.IndirectDrawArguments, "DoF_TilesArgs" );
		highlightBuffer ??= new( HighlightCapacity, GpuBuffer.UsageFlags.Structured, "DoF_Highlights" );
		highlightArgs ??= new( ResetHighlightArgs.Length, GpuBuffer.UsageFlags.Structured | GpuBuffer.UsageFlags.IndirectDrawArguments, "DoF_HighlightArgs" );

		command.SetBufferData( dispatchArgs, ResetDispatchArgs );

		var farLayer = settings.BackBlur ? command.GetRenderTarget( "DofBack", downsample, ImageFormat.RGBA16161616F, ImageFormat.None ) : default;
		var nearLayer = settings.FrontBlur ? command.GetRenderTarget( "DofFront", downsample, ImageFormat.RGBA16161616F, ImageFormat.None ) : default;
		var covered = command.GetRenderTarget( "DofCovered", downsample, ImageFormat.RGBA16161616F, ImageFormat.None, numMips: PyramidLevels );
		var guide = command.GetRenderTarget( "DofGuide", downsample, ImageFormat.RGBA16161616F, ImageFormat.None, numMips: PyramidLevels );
		command.AddAction( BindSmallDiscTarget );

		if ( settings.BackBlur ) command.Clear( farLayer, Color.Transparent );
		if ( settings.FrontBlur ) command.Clear( nearLayer, Color.Transparent );

		// The compact list has exactly one slot per tile of the actual playback target.
		var tileMax = command.GetTileTarget( "DofTileMax", covered, tileSize, ImageFormat.RG1616F );
		var tileDilated = command.GetTileTarget( "DofTileDilated", covered, tileSize, ImageFormat.RG1616F );
		var tileList = command.GetTileTarget( "DofTiles", covered, tileSize, ImageFormat.R32_UINT );

		command.Attributes.Set( "InvDimensions", covered.Size, true );
		command.Attributes.Set( "Dimensions", covered.Size );
		command.Attributes.Set( "EnableBack", settings.BackBlur );
		command.Attributes.Set( "EnableFront", settings.FrontBlur );
		command.Attributes.Set( "HighlightCapacity", HighlightCapacity );

		command.ResourceBarrierTransition( tileMax, ResourceState.UnorderedAccess );
		command.Attributes.Set( "OutTile", tileMax.ColorTexture );
		command.Attributes.SetCombo( "D_PASS", BlurPasses.CircleOfConfusion );
		command.DispatchCompute( GatherShader, covered.Size );
		command.ResourceBarrierTransition( tileMax, ResourceState.NonPixelShaderResource );
		if ( settings.BackBlur ) command.ResourceBarrierTransition( farLayer, ResourceState.NonPixelShaderResource );
		if ( settings.FrontBlur ) command.ResourceBarrierTransition( nearLayer, ResourceState.NonPixelShaderResource );

		// Dispatch only tiles within reach of a source disc.
		command.ResourceBarrierTransition( tileList, ResourceState.UnorderedAccess );

		// From CopyDestination so the SetBufferData reset above is flushed before the classify pass atomics
		command.ResourceBarrierTransition( dispatchArgs, ResourceState.CopyDestination, ResourceState.UnorderedAccess );
		command.ResourceBarrierTransition( tileDilated, ResourceState.UnorderedAccess );
		command.Attributes.Set( "TileMaxSRV", tileMax.ColorTexture );
		command.Attributes.Set( "OutTile", tileDilated.ColorTexture );
		command.Attributes.Set( "TileListRW", tileList.ColorTexture );
		command.Attributes.Set( "DispatchArgsRW", dispatchArgs );
		command.Attributes.SetCombo( "D_PASS", BlurPasses.Classify );
		command.DispatchCompute( GatherShader, tileMax.Size );

		command.ResourceBarrierTransition( tileList, ResourceState.NonPixelShaderResource );
		command.ResourceBarrierTransition( dispatchArgs, ResourceState.UnorderedAccess, ResourceState.IndirectArgument | ResourceState.NonPixelShaderResource );
		command.ResourceBarrierTransition( tileDilated, ResourceState.NonPixelShaderResource );

		command.Attributes.Set( "TileList", tileList.ColorTexture );
		command.Attributes.Set( "DispatchArgs", dispatchArgs );
		command.Attributes.Set( "TileDilatedSRV", tileDilated.ColorTexture );

		// Composite the far layer first so foreground fill sees the blurred background.
		foreach ( var type in DoFLayers )
		{
			if ( !settings.BackBlur && type == DoFTypes.BackBlur )
				continue;

			if ( !settings.FrontBlur && type == DoFTypes.FrontBlur )
				continue;

			var target = type == DoFTypes.BackBlur ? farLayer : nearLayer;

			command.Clear( covered, Color.Transparent );
			command.Clear( guide, Color.Transparent );

			command.ResourceBarrierTransition( covered, ResourceState.UnorderedAccess );
			command.ResourceBarrierTransition( guide, ResourceState.UnorderedAccess );

			command.Attributes.Set( "HasFarLayer", settings.BackBlur && type == DoFTypes.FrontBlur );
			command.Attributes.Set( "FarLayer", (settings.BackBlur ? farLayer : nearLayer).ColorTexture );
			command.Attributes.Set( "IsFront", type == DoFTypes.FrontBlur );
			command.AddAction( static () => TransitionSmallDiscTarget( ResourceState.UnorderedAccess ) );
			command.SetBufferData( highlightArgs, ResetHighlightArgs );
			command.ResourceBarrierTransition( highlightArgs, ResourceState.CopyDestination, ResourceState.UnorderedAccess );
			command.ResourceBarrierTransition( highlightBuffer, ResourceState.UnorderedAccess );
			command.Attributes.Set( "HighlightsRW", highlightBuffer );
			command.Attributes.Set( "HighlightArgsRW", highlightArgs );
			command.Attributes.Set( "OutColor0", covered.ColorTexture, 0 );
			command.Attributes.Set( "OutColor1", guide.ColorTexture, 0 );

			command.Attributes.SetCombo( "D_PASS", BlurPasses.Prepare );
			command.DispatchComputeIndirect( GatherShader, dispatchArgs, 0 );

			for ( int mip = 1; mip < PyramidLevels; ++mip )
			{
				command.ResourceBarrierTransition( covered.ColorTexture, ResourceState.NonPixelShaderResource, mip - 1 );
				command.ResourceBarrierTransition( guide.ColorTexture, ResourceState.NonPixelShaderResource, mip - 1 );
				command.Attributes.Set( "CoveredLayer", covered.ColorTexture, mip - 1 );
				command.Attributes.Set( "LayerGuide", guide.ColorTexture, mip - 1 );
				command.Attributes.Set( "OutColor0", covered.ColorTexture, mip );
				command.Attributes.Set( "OutColor1", guide.ColorTexture, mip );
				command.Attributes.SetCombo( "D_PASS", BlurPasses.Downsample );
				command.DispatchComputeMip( GatherShader, covered, mip );
			}
			command.ResourceBarrierTransition( covered, ResourceState.NonPixelShaderResource );
			command.ResourceBarrierTransition( guide, ResourceState.NonPixelShaderResource );
			command.ResourceBarrierTransition( target, ResourceState.UnorderedAccess );

			command.Attributes.Set( "CoveredLayer", covered.ColorTexture );
			command.Attributes.Set( "LayerGuide", guide.ColorTexture );
			command.Attributes.Set( "OutColor0", target.ColorTexture );

			command.Attributes.SetCombo( "D_PASS", BlurPasses.Gather );
			command.DispatchComputeIndirect( GatherShader, dispatchArgs, 0 );

			command.ResourceBarrierTransition( highlightArgs, ResourceState.UnorderedAccess, ResourceState.IndirectArgument );
			command.ResourceBarrierTransition( highlightBuffer, ResourceState.UnorderedAccess, ResourceState.NonPixelShaderResource );
			command.Attributes.Set( "Highlights", highlightBuffer );
			command.PushRenderTarget();
			command.SetRenderTarget( target );
			command.DrawInstancedIndirect( HighlightMaterial, highlightArgs );
			command.PopRenderTarget();

			command.AddAction( static () => TransitionSmallDiscTarget( ResourceState.PixelShaderResource ) );
			command.ResourceBarrierTransition( target, ResourceState.PixelShaderResource );

			command.Attributes.Set( "Final", target.ColorTexture );
			command.Attributes.SetCombo( "D_DOF_TYPE", type );
			command.Blit( CompositeMaterial );
		}

		InsertCommandList( command, Stage.AfterTransparent, 100, "Dof" );
	}

	private enum BlurPasses
	{
		CircleOfConfusion,
		Classify,
		Prepare,
		Gather,
		Downsample,
	}

	private enum DoFTypes
	{
		BackBlur,
		FrontBlur,
	}

	private static readonly DoFTypes[] DoFLayers = [DoFTypes.BackBlur, DoFTypes.FrontBlur];

	// The single-sample composite gathers directly from the frame. Only the MSAA shader needs this target.
	private static void BindSmallDiscTarget()
	{
		if ( Graphics.IdealMsaaLevel == MultisampleAmount.MultisampleNone )
			return;

		var small = RenderTarget.GetTemporary( 1, ImageFormat.RGBA16161616F, ImageFormat.None, targetName: "DofSmall" );
		Graphics.Attributes.Set( "OutSmall", small.ColorTarget );
		Graphics.Attributes.Set( "SmallLayer", small.ColorTarget );
	}

	private static void TransitionSmallDiscTarget( ResourceState state )
	{
		if ( Graphics.IdealMsaaLevel != MultisampleAmount.MultisampleNone )
			Graphics.ResourceBarrierTransition( Graphics.Attributes.GetTexture( "SmallLayer" ), state );
	}

	// The first entry dispatches rows of tiles. The second counts active tiles before row padding.
	private static readonly GpuBuffer.IndirectDispatchArguments[] ResetDispatchArgs =
	[
		new() { ThreadGroupCountZ = 1 },
		default,
	];
}
