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

	[TestMethod]
	public void MipChainsStopAtOneTexel()
	{
		Assert.AreEqual( 7, Device.InfoOf( Texture( 64, 1000 ) ).Mips );
		Assert.AreEqual( 3, Device.InfoOf( Texture( 64, 3 ) ).Mips );
	}

	[TestMethod]
	public void CopiesOutsideEitherImageAreRefused()
	{
		var large = Texture( 64, 1 );
		var small = Texture( 16, 1 );
		var mipped = Texture( 64, 7, layers: 2 );

		var list = Device.BeginCommandList();
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => list.CopyTexture( large, small ) );
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => list.CopyTexture( mipped, large, mip: 3 ) );
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => list.CopyTexture( mipped, mipped, mip: 0, layers: 3 ) );
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => list.CopyTextureSubresource( large, 0, 0, mipped, 7, 0 ) );
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => list.CopyTextureSubresource( mipped, 0, 2, large, 0, 0 ) );
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => list.CopyTextureSubresource( large, 0, 0, mipped, 1, 0 ) );
		Device.Wait( Device.Submit( list ) );
	}
}
