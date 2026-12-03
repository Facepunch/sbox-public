using Borealis.Backend.Upscalers;
using Borealis.Gpu;
using Borealis.Vulkan;

namespace Sandbox;

/// <summary>Records camera upscaling in the current render block.</summary>
internal sealed partial class BorealisVulkanRenderBackend
{
	/// <summary>Blits the source rectangle into the destination rectangle with bilinear filtering.</summary>
	internal void StretchBlit( Texture source, Rect from, Texture destination, Rect to )
	{
		var list = Recording;
		var src = TextureOf( source );
		var dst = TextureOf( destination );
		context.PrepareNative( src, ImageLayout.CopySource, false );
		context.PrepareNative( dst, ImageLayout.CopyDestination, true );
		list.Blit( src, ((int)from.Left, (int)from.Top, (int)from.Width, (int)from.Height), dst, ((int)to.Left, (int)to.Top, (int)to.Width, (int)to.Height), Filter.Linear );
	}

	/// <summary>Returns true if the temporal upscaler recorded its dispatch into this block.</summary>
	internal bool UpscaleTemporal( TemporalUpscaler upscaler, Texture color, Texture depth, Texture motionVectors, Texture reactive, Texture output, in TemporalUpscaler.Frame frame )
	{
		_ = Recording;
		return upscaler.Dispatch( context, TextureOf( color ), TextureOf( depth ), TextureOf( motionVectors ), reactive is null ? default : TextureOf( reactive ), TextureOf( output ), frame );
	}
}
