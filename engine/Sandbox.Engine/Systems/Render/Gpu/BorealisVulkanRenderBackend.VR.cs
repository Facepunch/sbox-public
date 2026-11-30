using Borealis.Vulkan;

namespace Sandbox;

internal sealed partial class BorealisVulkanRenderBackend
{
	/// <summary>
	/// Copy <paramref name="source"/> into an OpenXR swap chain image, bit for bit: the eye's 8-bit target already holds
	/// gamma-encoded pixels, which an sRGB swap chain image stores as they are (a blit would encode them again). The image is
	/// left in the layout the runtime takes it back in, <c>COLOR_ATTACHMENT_OPTIMAL</c>, and isn't tracked after.
	/// </summary>
	internal void CopyToXrImage( Texture source, TextureHandle image )
	{
		_ = Recording;
		context.Track( image, ImageLayout.Undefined );
		context.CopyTexture( TextureOf( source ), image );
		context.PrepareNative( image, ImageLayout.ColorTarget, false );
		context.Forget( image );
	}
}
