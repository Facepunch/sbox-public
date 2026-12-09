namespace Borealis;

/// <summary>
/// Runs <see cref="IRenderStages"/> at a native hook point, then restores frame targets.
/// </summary>
internal sealed class StageLayer : RenderLayer
{
	public RenderStage Stage { get; }

	/// <summary>
	/// Include colour; the post-prepass stage receives depth only.
	/// </summary>
	public bool Color { get; }

	/// <summary>
	/// Draw into the final output instead of HDR.
	/// </summary>
	public bool Final { get; }

	public StageLayer( RenderStage stage, bool color = true, bool final = false ) : base( ScopeName( stage ) )
	{
		Stage = stage;
		Color = color;
		Final = final;
	}

	internal static string ScopeName( RenderStage stage ) => stage switch
	{
		RenderStage.AfterViewmodel => "Managed: AfterViewModel",
		RenderStage.BeforePostProcess => "Managed: BeforePostProcessing",
		RenderStage.AfterPostProcess => "Managed: AfterPostProcessing",
		_ => $"Managed: {stage}"
	};

	// AfterDepthPrepass stays: as the frame's first stage it may start its pipeline textures
	public override bool IsNeeded( RenderFrame frame ) => frame.Stages is { } stages
		&& (Stage == RenderStage.AfterDepthPrepass || !stages.RendersInsideFrame( Stage ) || stages.MayDrawAt( Stage ));

	/// <summary>
	/// Only stages that draw inside the frame can affect its colour or depth. After the prepass, only camera command lists draw into those targets.
	/// </summary>
	public override bool DrawsIntoFrame( RenderFrame frame ) => frame.Stages is { } stages && stages.RendersInsideFrame( Stage )
		&& (Stage == RenderStage.AfterDepthPrepass ? stages.DrawsAt( Stage ) : stages.MayDrawAt( Stage ));

	// A camera's command lists and effects read what native's hook layers could: the depth chain (Depth::Get), and bloom's
	// objects (the bloom effect). A stage nothing may draw at reads none of it: a frame whose stages draw nothing (an editor's
	// empty scene) doesn't build the depth chain for them. What draws after the frame builds its own if it reads one
	// (BorealisVulkanFrame.Begin)
	public override FrameResources Reads( RenderFrame frame ) => frame.Stages is { } stages && stages.MayDrawAt( Stage )
		? FrameResources.DepthChain | FrameResources.BloomObjects | FrameResources.AmbientOcclusion | FrameResources.Reflections
			| FrameResources.ContactShadows | FrameResources.Untracked
		: FrameResources.None;

	public override void Record( RenderFrame frame, GpuContext rc, ref RenderStats stats )
	{
		using var zone = Zones.Stage.Start();

		// Command lists after the prepass draw into colour too (GAMMA's mirror glass): colour, with the opaque pass's normals,
		// is cleared here instead of in the opaque pass, and depth too when no prepass cleared it
		var color = Color;
		if ( !color && Stage == RenderStage.AfterDepthPrepass && frame.ColorBeforeOpaque )
		{
			frame.BindFrame( rc, normals: true );
			rc.Clear( frame.Clear, clearDepth: !frame.System.DepthPrepass );
			color = true;
		}

		frame.RunStage( rc, Stage, color, Final );
	}
}

/// <summary>
/// Independent prepass effects, recorded ahead of ordinary camera hooks. Async effects run on compute; graphics effects
/// wait only for the depth chain, so SSR can overlap AO. Serial frames leave both at their original stage.
/// </summary>
internal sealed class EarlyStageLayer : RenderLayer
{
	public override bool DrawsIntoFrame( RenderFrame frame ) => false;

	public RenderStage Stage { get; }
	public StageQueue Queue { get; }

	public EarlyStageLayer( RenderStage stage, StageQueue queue )
		: base( $"{StageLayer.ScopeName( stage )} ({(queue == StageQueue.AsyncCompute ? "async compute" : "early graphics")})" )
	{
		Stage = stage;
		Queue = queue;
	}

	public override bool IsNeeded( RenderFrame frame ) => frame.Settings.AsyncCompute && frame.Stages is not null && frame.Stages.HasEarlyPostProcess( Stage, Queue );

	public override FrameResources Reads( RenderFrame frame ) => FrameResources.DepthChain | FrameResources.IdsNormals;
	public override FrameResources Writes => Queue == StageQueue.AsyncCompute ? FrameResources.AmbientOcclusion : FrameResources.Reflections;
	public override bool SupportsAsyncCompute => Queue == StageQueue.AsyncCompute;

	/// <summary>
	/// The prepass's depth readable by compute, on graphics, for the effects that read it beside the depth chain: an
	/// attachment's transition on the compute queue may need a decompression only graphics can do.
	/// </summary>
	public override void HandOff( RenderFrame frame, GpuContext rc )
	{
		if ( Queue == StageQueue.AsyncCompute ) rc.BarrierToComputeRead( frame.Output.Target.Depth );
	}

	public override void Record( RenderFrame frame, GpuContext rc, ref RenderStats stats )
	{
		if ( Queue == StageQueue.AsyncCompute ? rc.AsyncCompute : frame.AsyncCompute )
			frame.RunEarlyPostProcess( rc, Stage, Queue );
	}
}

/// <summary>
/// Resolves MSAA and copies to the output before <c>AfterPostProcess</c> and UI stages. An 8-bit output is written encoded,
/// as the stages after write it (<see cref="GpuContext.OutputColor"/>).
/// </summary>
internal sealed class OutputLayer : RenderLayer
{
	public OutputLayer() : base( "Output" ) { }

	/// <summary>
	/// For an empty frame, clear the resolved MSAA colour here or use the single-sample colour cleared by the opaque pass.
	/// Seed multisampled scratch with a viewport draw because transfer blits require single-sampled images. A blit doesn't
	/// encode, so an 8-bit texture is drawn into too.
	/// </summary>
	public override void Record( RenderFrame frame, GpuContext rc, ref RenderStats stats )
	{
		var output = frame.Output;
		if ( output.Target.Samples > 1 )
		{
			if ( frame.DrawsNothing ) rc.ClearTexture( output.Target.Resolved, frame.Clear );
			else rc.Resolve( output );
		}

		var into = output.Scratch ?? output.Texture;
		if ( into is null ) return;

		var encode = !into.Format.IsFloat();
		if ( output.Scratch is null && !encode )
		{
			rc.CopyToOutput( output, frame.View.Viewport );
			return;
		}

		var viewport = OutputFlipLayer.Within( frame.View.Viewport, into );
		OutputFlipLayer.Copy( rc, output.Target.Resolved, viewport, into, viewport, encode: encode );
	}
}

/// <summary>
/// Resolves the output's MSAA scratch after all drawing.
/// </summary>
internal sealed class OutputResolveLayer : RenderLayer
{
	public OutputResolveLayer() : base( "Output Resolve" ) { }

	public override bool IsNeeded( RenderFrame frame ) => frame.Output.Scratch is not null;

	public override void Record( RenderFrame frame, GpuContext rc, ref RenderStats stats )
	{
		rc.ResolveScratch( frame.Output, OutputFlipLayer.Within( frame.View.Viewport, frame.Output.Scratch ) );
	}
}

/// <summary>
/// Mirror the finished viewport into its position in the destination, matching <c>CCameraRenderer::RenderToTexture</c>.
/// Only colour inside the mirrored rectangle is updated.
/// </summary>
internal sealed class OutputFlipLayer : RenderLayer
{
	static readonly StringToken ForwardMode = new( "Forward" );
	static readonly StringToken SourceName = new( "CustomTexture1" );
	static readonly StringToken FlipXName = new( "FlipX" );
	static readonly StringToken FlipYName = new( "FlipY" );
	static readonly StringToken MsaaCombo = new( "D_MSAA" );
	static readonly StringToken MsaaColorCombo = new( "D_MSAA_COLOR" );
	static readonly StringToken VolumeCombo = new( "D_VOLUME_TEXTURE" );
	static readonly StringToken SrgbTransferCombo = new( "D_SRGB_TRANSFER" );
	static readonly StringToken OverCombo = new( "D_OVER" );
	static readonly StringToken SourceUvScaleBiasName = new( "SourceUvScaleBias" );
	static readonly StringToken ColorTintName = new( "ColorTint" );

	public OutputFlipLayer() : base( "Output Flip" ) { }

	/// <summary>
	/// Make the copy's material on the device rendering, on the main thread before any frame records
	/// (<see cref="RenderSystem.WarmUp"/>): the engine makes no materials while a frame draws, and a flipped child view (a
	/// reflection) records inside its parent's frame.
	/// </summary>
	internal static void WarmUp() => _ = RenderHost.Current.Device.PassMaterial( GpuPassMaterial.OutputFlip );

	public override bool IsNeeded( RenderFrame frame ) => frame.Output.FlipInto is not null;

	public override void Record( RenderFrame frame, GpuContext rc, ref RenderStats stats )
	{
		var output = frame.Output;
		var into = output.FlipInto;
		var source = output.Texture ?? output.Target.Resolved;
		var viewport = Within( frame.View.Viewport, source );
		var mirrored = new Rect(
			output.FlipX ? into.Width - viewport.Left - viewport.Width : viewport.Left,
			output.FlipY ? into.Height - viewport.Top - viewport.Height : viewport.Top,
			viewport.Width, viewport.Height );
		Copy( rc, source, viewport, into, Within( mirrored, into ), output.FlipX, output.FlipY );
	}

	/// <summary>A viewport in whole pixels, inside <paramref name="texture"/> (all of it for an empty one).</summary>
	internal static RectInt Within( Rect viewport, GpuTexture texture )
	{
		if ( viewport.Width <= 0 || viewport.Height <= 0 ) return new RectInt( 0, 0, texture.Width, texture.Height );
		var left = Math.Clamp( (int)viewport.Left, 0, texture.Width );
		var top = Math.Clamp( (int)viewport.Top, 0, texture.Height );
		var right = Math.Clamp( (int)viewport.Left + (int)viewport.Width, left, texture.Width );
		var bottom = Math.Clamp( (int)viewport.Top + (int)viewport.Height, top, texture.Height );
		return new RectInt( left, top, right - left, bottom - top );
	}

	/// <summary>
	/// Draw a source rectangle into the destination viewport, optionally mirroring either axis.
	/// Scissor to the same rectangle to preserve surrounding pixels. <paramref name="encode"/> writes linear HDR into an 8-bit
	/// destination through its sRGB view.
	/// </summary>
	internal static void Copy( GpuContext rc, GpuTexture source, RectInt from, GpuTexture into, RectInt to, bool flipX = false, bool flipY = false, bool encode = false )
	{
		if ( to.Width <= 0 || to.Height <= 0 || from.Width <= 0 || from.Height <= 0 ) return;

		// Without encode the bytes as they are: the shader reads without sRGB, so it writes without it too
		rc.Bind( new StageTarget
		{
			Context = rc,
			Attributes = rc.Attributes,
			Color = into,
			SrgbWrite = encode,
			Size = new Vector2( into.Width, into.Height ),
			Viewport = new Rect( to.Left, to.Top, to.Width, to.Height ),
			MaxZ = 1,
			ColorFormat = into.Format,
			Samples = into.Samples,
		} );

		// Across the viewport the draw's UV goes 0 to 1: scaled and offset onto the source's rectangle, from its far edge
		// backwards where mirrored
		var (width, height) = ((float)source.Width, (float)source.Height);
		var scaleBias = new Vector4(
			(flipX ? -from.Width : from.Width) / width, (flipY ? -from.Height : from.Height) / height,
			(flipX ? from.Left + from.Width : from.Left) / width, (flipY ? from.Top + from.Height : from.Top) / height );

		using var lease = ParameterPool.Borrow( out var parameters );
		parameters.Set( SourceName, source );
		parameters.Set( FlipXName, false );
		parameters.Set( FlipYName, false );
		parameters.Set( SourceUvScaleBiasName, scaleBias );

		// Untinted whatever the camera's attributes say: the shader multiplies what it reads by ColorTint
		parameters.Set( ColorTintName, Vector4.One );
		parameters.SetCombo( MsaaCombo, 0 );
		parameters.SetCombo( MsaaColorCombo, 0 );
		parameters.SetCombo( OverCombo, 0 );
		parameters.SetCombo( VolumeCombo, 0 );
		parameters.SetCombo( SrgbTransferCombo, 0 );

		// Wait for the copy pipeline so the destination cannot present stale pixels.
		rc.DrawFullscreenWaiting( RenderHost.Current.Device.PassMaterial( GpuPassMaterial.OutputFlip ), parameters, ForwardMode );
	}
}
