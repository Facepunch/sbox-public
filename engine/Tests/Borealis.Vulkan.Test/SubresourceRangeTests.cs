using Borealis.Gpu;
using Borealis.Vulkan;

namespace BorealisVulkanTests;

/// <summary>
/// Mips and layers outside an image never reach Vulkan, which doesn't check them without validation layers.
/// </summary>
[TestClass]
public class SubresourceRangeTests : GpuTest
{
	TextureHandle Texture( int size, int mips, int layers = 1 )
	{
		var info = TextureInfo.Texture2D( size, size, Format.RGBA8Unorm, mips );
		info.Layers = layers;
		if ( layers > 1 ) info.Dimension = TextureDimension.Texture2DArray;
		return Device.CreateTexture( info );
	}

	[TestMethod]
	public void ViewsOutsideTheImageAreRefused()
	{
		var texture = Texture( 16, 2 );

		Assert.ThrowsException<ArgumentOutOfRangeException>( () => Device.CreateView( texture, new TextureViewInfo { BaseMip = 1000, MipCount = 1 } ) );
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => Device.CreateView( texture, new TextureViewInfo { BaseMip = -32, MipCount = 1 } ) );
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => Device.CreateView( texture, new TextureViewInfo { BaseMip = 1, MipCount = 2 } ) );
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => Device.CreateView( texture, new TextureViewInfo { BaseLayer = 1, LayerCount = 1 } ) );

		Device.CreateView( texture, new TextureViewInfo { BaseMip = 1, MipCount = 1 } );
	}
}
