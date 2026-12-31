using Borealis.Vulkan;

namespace Sandbox;

/// <summary>
/// How a window's frame is shown on an HDR display: the brightness of standard white in nits, and how many times brighter
/// than that a highlight can go.
/// </summary>
internal readonly record struct HdrOutput( float PaperWhite, float Headroom );

/// <summary>What <c>output_transform.shader</c> does to a frame (its <c>TRANSFORM_</c> defines).</summary>
internal enum HdrTransform
{
	/// <summary>Gamma-encoded to linear.</summary>
	Decode,

	/// <summary>Linear to gamma-encoded.</summary>
	Encode,

	/// <summary>Gamma-encoded to what a <see cref="SwapChainColorSpace.ScRgb"/> swap chain shows.</summary>
	ScRgb,

	/// <summary>Gamma-encoded to what a <see cref="SwapChainColorSpace.Hdr10"/> swap chain shows.</summary>
	Hdr10,

	/// <summary>Gamma-encoded in the standard range, brighter values brought down to white with their hue.</summary>
	Sdr,
}

internal sealed partial class BorealisVulkanWindow
{
	/// <summary>
	/// The window's HDR output, or null while it presents in standard range. In HDR <see cref="Target"/> is a float texture that
	/// still holds gamma-encoded values, 1 being standard white, so the UI blends as it does in SDR and highlights go above it.
	/// The copy into the swap chain converts it to the display's encoding.
	/// </summary>
	public HdrOutput? Hdr { get; private set; }

	/// <summary>How many times brighter than standard white the frame can go: 1 in SDR.</summary>
	internal float HdrHeadroom => Hdr?.Headroom ?? 1;

	/// <summary>For the tests: draw in HDR as asked even when the surface can't present it.</summary>
	internal static bool ForceHdrForTests;

	static Material outputTransform;
	static readonly StringToken TransformSource = new( "OutputSource" );
	static readonly StringToken TransformName = new( "OutputTransform" );
	static readonly StringToken PaperWhiteName = new( "HdrPaperWhite" );
	static readonly StringToken HeadroomName = new( "HdrHeadroom" );
	RenderAttributes transformAttributes;

	// What the last update asked for, whether or not the surface has it
	HdrOutput? hdrWanted;

	// The frame as the swap chain takes it, the frame decoded for what draws linear over it, and its SDR copy for captures
	(Texture Texture, RenderTarget Target) converted, linear, standard;

	// What the last copy into the swap chain was encoded for. Null when it wasn't made from PresentSource
	SwapChainColorSpace? presentedFor = SwapChainColorSpace.Srgb;

	/// <summary>Make the material HDR output draws with, on the main thread: frames draw on the render thread.</summary>
	internal static void WarmUp() => outputTransform ??= Material.FromShader( "shaders/passes/frame/output_transform.shader" );

	/// <summary>The texture copied into the swap chain: the target, or in HDR its conversion.</summary>
	internal Texture PresentSource => Hdr is null ? target : converted.Texture;

	// Ask the swap chain for HDR or not. Only while no image is acquired
	void RequestHdr( HdrOutput? wanted )
	{
		hdrWanted = wanted;
		if ( wanted is not null ) WarmUp();
		if ( swapChain is { Current.IsValid: false } ) swapChain.SetHdr( wanted is not null && outputTransform.IsValid() );
	}

	// What's wanted, if the swap chain got an HDR format for it
	HdrOutput? AvailableHdr => ForceHdrForTests || swapChain is { ColorSpace: not SwapChainColorSpace.Srgb } ? hdrWanted : null;

	RenderTarget HdrTexture( ref (Texture Texture, RenderTarget Target) held, ImageFormat format, string name )
	{
		if ( held.Texture is { } made && made.Width == target.Width && made.Height == target.Height ) return held.Target;
		held.Texture?.Dispose();
		var texture = Texture.CreateRenderTarget().WithSize( target.Width, target.Height ).WithFormat( format ).Create( name );
		held = (texture, RenderTarget.From( texture ));
		return held.Target;
	}

	RenderTarget ConvertedTarget => HdrTexture( ref converted, ImageFormat.RGBA16161616F, "Borealis.Vulkan window HDR output" );

	void ReleaseHdrTextures()
	{
		converted.Texture?.Dispose();
		linear.Texture?.Dispose();
		standard.Texture?.Dispose();
		converted = linear = standard = default;
	}

	/// <summary>Draw <paramref name="source"/> converted over <paramref name="destination"/>, which is left bound.</summary>
	void Transform( HdrTransform transform, Texture source, RenderTarget destination )
	{
		var output = Hdr ?? hdrWanted ?? new HdrOutput( 80, 1 );
		var attributes = transformAttributes ??= RenderAttributes.CreateManaged();
		attributes.Set( TransformSource, source );
		attributes.Set( TransformName, (int)transform );
		attributes.Set( PaperWhiteName, output.PaperWhite );
		attributes.Set( HeadroomName, output.Headroom );
		Graphics.RenderTarget = destination;
		Graphics.Blit( outputTransform, attributes );
	}

	/// <summary>Copy the frame into the acquired image, encoded as the swap chain shows it. Last thing in the block.</summary>
	void CopyToImage( SwapChain chain )
	{
		// A swap chain made again as it acquired can have gone in or out of HDR since the frame began
		var space = chain.ColorSpace;
		if ( Hdr is null && space == SwapChainColorSpace.Srgb )
		{
			presentedFor = space;
			backend.CopyToSwapChain( target, chain );
			return;
		}

		var timed = backend.BeginTimed( "HDR output" );
		Transform( space switch
		{
			SwapChainColorSpace.ScRgb => HdrTransform.ScRgb,
			SwapChainColorSpace.Hdr10 => HdrTransform.Hdr10,
			_ => HdrTransform.Sdr,
		}, target, ConvertedTarget );
		backend.EndTimed( timed );

		presentedFor = Hdr is null ? null : space;
		backend.CopyToSwapChain( converted.Texture, chain );
	}

	/// <summary>
	/// In an HDR window's block: the frame decoded into a linear target, for steps that write and read linear colour, which an
	/// 8-bit target does through its sRGB view. <see cref="EndLinear"/> puts it back. The view's targets have to be bound again.
	/// </summary>
	internal Texture BeginLinear()
	{
		Transform( HdrTransform.Decode, target, HdrTexture( ref linear, ImageFormat.RGBA16161616F, "Borealis.Vulkan window linear" ) );
		Graphics.RenderTarget = null;
		return linear.Texture;
	}

	/// <summary>Put the frame <see cref="BeginLinear"/> decoded back into <see cref="Target"/>.</summary>
	internal void EndLinear()
	{
		Transform( HdrTransform.Encode, linear.Texture, TargetOfWindow() );
		Graphics.RenderTarget = null;
	}

	/// <summary>
	/// The frame as an SDR texture (RGBA8), for screenshots and recordings: <see cref="Target"/>, or in HDR a copy of it, drawn
	/// in the view's block being recorded or in one of its own.
	/// </summary>
	internal Texture StandardFrame()
	{
		if ( Hdr is null || target is null ) return target;

		var destination = HdrTexture( ref standard, ImageFormat.RGBA8888, "Borealis.Vulkan window SDR copy" );
		if ( Graphics.IsActive )
		{
			Transform( HdrTransform.Sdr, target, destination );
			Graphics.RenderTarget = null;
		}
		else
		{
			using var scope = Graphics.Scope.CreateOn( backend );
			Transform( HdrTransform.Sdr, target, destination );
		}

		return destination.ColorTarget;
	}

	/// <summary>
	/// The frame in HDR10 for a screenshot, or null when it's in standard range. The caller disposes it: it's apart from the
	/// swap chain's copy, which can be presented again.
	/// </summary>
	internal Texture Hdr10Frame()
	{
		if ( Hdr is null || target is null ) return null;

		var texture = Texture.CreateRenderTarget().WithSize( target.Width, target.Height ).WithFormat( ImageFormat.RGBA16161616F ).Create( "Borealis.Vulkan window HDR10 copy" );
		using var scope = Graphics.Scope.CreateOn( backend );
		Transform( HdrTransform.Hdr10, target, RenderTarget.From( texture ) );
		return texture;
	}

	/// <summary>For the tests: the frame converted as a swap chain of <paramref name="space"/> would take it.</summary>
	internal Texture ConvertForTests( SwapChainColorSpace space )
	{
		var destination = ConvertedTarget;
		using var scope = Graphics.Scope.CreateOn( backend );
		Transform( space == SwapChainColorSpace.ScRgb ? HdrTransform.ScRgb : HdrTransform.Hdr10, target, destination );
		return converted.Texture;
	}
}
