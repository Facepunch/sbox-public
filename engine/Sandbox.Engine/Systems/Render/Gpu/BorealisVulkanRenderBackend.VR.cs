using Borealis.Vulkan;

namespace Sandbox;

internal sealed partial class BorealisVulkanRenderBackend
{
	/// <summary>
	/// Copy <paramref name="source"/> into an OpenXR swap chain image, bit for bit: the eye's 8-bit target already holds
	/// gamma-encoded pixels, which an sRGB swap chain image stores as they are (a blit would encode them again), and its
	/// depth is the format the depth swap chain has. The image is left in the layout the runtime takes it back in
	/// (<c>COLOR_ATTACHMENT_OPTIMAL</c>, or <c>DEPTH_STENCIL_ATTACHMENT_OPTIMAL</c> for <paramref name="depth"/>), and isn't
	/// tracked after.
	/// </summary>
	internal void CopyToXrImage( Texture source, TextureHandle image, bool depth = false )
	{
		_ = Recording;
		context.Track( image, ImageLayout.Undefined );
		context.CopyTexture( SampledTextureOf( source ), image );
		context.PrepareNative( image, depth ? ImageLayout.DepthTarget : ImageLayout.ColorTarget, false );
		context.Forget( image );
	}
}
