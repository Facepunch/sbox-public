using Borealis.Gpu;
using Borealis.Vulkan;

namespace BorealisTests;

/// <summary>A texture's readback on Borealis.Vulkan is the bytes its copy to a buffer writes.</summary>
[TestClass]
public class TextureReadbackSizeTests
{
	[TestMethod]
	public void ReadbackSizeChecksStrideSliceAndVolume()
	{
		Assert.AreEqual( (24, 240), Sandbox.Texture.GetReadbackSize( 3, 5, 2, 8 ) );
		Assert.AreEqual( (1, int.MaxValue), Sandbox.Texture.GetReadbackSize( 1, int.MaxValue, 1, 1 ) );
		Assert.ThrowsException<System.ArgumentException>( () => Sandbox.Texture.GetReadbackSize( int.MaxValue, 1, 1, 8 ) );
		Assert.ThrowsException<System.ArgumentException>( () => Sandbox.Texture.GetReadbackSize( 32769, 16384, 1, 8 ) );
		Assert.ThrowsException<System.ArgumentException>( () => Sandbox.Texture.GetReadbackSize( 16384, 8192, 2, 8 ) );
	}

	[TestMethod]
	public void CompressedReadbackCountsPartialBlocksBeforeCheckingVolume()
	{
		Assert.AreEqual( (8, 8), Sandbox.Texture.GetReadbackSize( 1, 1, 1, 8, compressed: true ) );
		Assert.AreEqual( (32, 192), Sandbox.Texture.GetReadbackSize( 5, 6, 3, 16, compressed: true ) );
		Assert.ThrowsException<System.ArgumentException>( () => Sandbox.Texture.GetReadbackSize( 32768, 32768, 2, 16, compressed: true ) );
	}

	/// <summary>
	/// A readback is what the copy writes: rows of blocks when compressed, a part block rounding up, every slice of a volume.
	/// It was sized texels times block bytes, sixteen times what a 4x4 BC2 block copies.
	/// </summary>
	[TestMethod]
	public void ReadbacksAreTheBytesTheCopyWrites()
	{
		Assert.AreEqual( 16, BorealisVulkanRenderBackend.ReadbackBytes( TextureInfo.Texture2D( 4, 4, Format.BC2Unorm ) ), "one BC2 block" );
		Assert.AreEqual( 64, BorealisVulkanRenderBackend.ReadbackBytes( TextureInfo.Texture2D( 5, 6, Format.BC2Unorm ) ), "5x6: 2x2 blocks" );
		Assert.AreEqual( 8, BorealisVulkanRenderBackend.ReadbackBytes( TextureInfo.Texture2D( 3, 1, Format.BC1Unorm ) ), "3x1: one BC1 block" );
		Assert.AreEqual( 5 * 3 * 4, BorealisVulkanRenderBackend.ReadbackBytes( TextureInfo.Texture2D( 5, 3, Format.RGBA8Unorm ) ), "uncompressed: texels" );

		var volume = TextureInfo.Texture2D( 8, 4, Format.RGBA8Unorm );
		volume.Dimension = TextureDimension.Texture3D;
		volume.Depth = 3;
		Assert.AreEqual( 8 * 4 * 4 * 3, BorealisVulkanRenderBackend.ReadbackBytes( volume ), "every slice of a volume" );
		Assert.AreEqual( 4 * 2 * 4 * 1, BorealisVulkanRenderBackend.ReadbackBytes( volume, 1 ), "a volume's mip: its own size and slices" );
	}

	/// <summary>A depth and stencil backing copies its depth alone: four bytes a texel for D32S8, not the eight of both.</summary>
	[TestMethod]
	public void DepthStencilReadsBackItsDepthAlone()
	{
		Assert.AreEqual( 5 * 3 * 4, BorealisVulkanRenderBackend.ReadbackBytes( TextureInfo.Texture2D( 5, 3, Format.D32FloatS8Uint ) ) );
		Assert.AreEqual( 5 * 3 * 4, BorealisVulkanRenderBackend.ReadbackBytes( TextureInfo.Texture2D( 5, 3, Format.D32Float ) ) );
		Assert.AreEqual( 5 * 3 * 2, BorealisVulkanRenderBackend.ReadbackBytes( TextureInfo.Texture2D( 5, 3, Format.D16Unorm ) ) );
	}

	/// <summary>
	/// A volume whose copy is past int (1024x1024x512 RGBA8 is 2^31 bytes) has no readback, rather than one sized by a wrapped
	/// int; one slice less has. Worked out from the description alone: nothing is allocated.
	/// </summary>
	[TestMethod]
	public void AReadbackPastIntIsRefused()
	{
		static TextureInfo Volume( int depth )
		{
			var info = TextureInfo.Texture2D( 1024, 1024, Format.RGBA8Unorm );
			info.Dimension = TextureDimension.Texture3D;
			info.Depth = depth;
			return info;
		}

		Assert.AreEqual( 4L * 1024 * 1024 * 1025, BorealisVulkanRenderBackend.CopyBytes( Volume( 1025 ) ), "in long" );
		Assert.IsNull( BorealisVulkanRenderBackend.ReadbackBytes( Volume( 1025 ) ), "1024x1024x1025" );
		Assert.IsNull( BorealisVulkanRenderBackend.ReadbackBytes( Volume( 512 ) ), "exactly 2^31" );
		Assert.AreEqual( 4 * 1024 * 1024 * 511, BorealisVulkanRenderBackend.ReadbackBytes( Volume( 511 ) ), "one slice less" );
	}
}
