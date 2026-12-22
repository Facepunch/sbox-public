namespace BorealisTests;

/// <summary>
/// Reading a texture's pixels back: a streamed texture's image holds fewer mips than the texture, so a mip is the image's
/// that many down; BC4 and BC5 mips decode to red, and red and green.
/// </summary>
[TestClass]
public class TextureReadTests
{
	[TestMethod]
	[DataRow( 2048, 2048, 0 )]
	[DataRow( 2048, 256, 3 )]
	[DataRow( 2048, 128, 4 )]
	[DataRow( 1000, 125, 3 )]
	[DataRow( 1003, 125, 3 )]
	[DataRow( 64, 128, 0 )]
	public void AStreamedImageIsMipsShort( int texture, int image, int shortBy )
	{
		Assert.AreEqual( shortBy, Sandbox.BorealisVulkanRenderBackend.MipsShort( texture, image ) );
	}

	[TestMethod]
	public void BlocksOfOneChannelDecodeToRed()
	{
		// Endpoints 200 and 100 (eight-value palette); texel 0 index 0 (200), texel 1 index 1 (100), texel 2 index 2
		// (6/7 of 200 and 1/7 of 100: 186), the rest index 0
		var block = new byte[] { 200, 100, 0b10_001_000, 0, 0, 0, 0, 0 };
		var rgba = new byte[4 * 4 * 4];
		Sandbox.RenderBackend.DecodeRedGreenBlocks( block, false, 4, 4, rgba );

		Assert.AreEqual( 200, rgba[0] );
		Assert.AreEqual( 100, rgba[4] );
		Assert.AreEqual( 186, rgba[8] );
		Assert.AreEqual( 200, rgba[12] );
		for ( int t = 0; t < 16; t++ )
		{
			Assert.AreEqual( 0, rgba[t * 4 + 1] );
			Assert.AreEqual( 0, rgba[t * 4 + 2] );
			Assert.AreEqual( 255, rgba[t * 4 + 3] );
		}
	}

	[TestMethod]
	public void BlocksOfTwoChannelsDecodeToRedAndGreen()
	{
		// Red: endpoints 10 and 250 (six-value palette, then 0 and 255), texel 0 index 6 (0), texel 1 index 7 (255).
		// Green: endpoints 128 and 0, every texel index 0 (128)
		var block = new byte[] { 10, 250, 0b00_111_110, 0, 0, 0, 0, 0, 128, 0, 0, 0, 0, 0, 0, 0 };
		var rgba = new byte[4 * 4 * 4];
		Sandbox.RenderBackend.DecodeRedGreenBlocks( block, true, 4, 4, rgba );

		Assert.AreEqual( 0, rgba[0] );
		Assert.AreEqual( 255, rgba[4] );
		Assert.AreEqual( 10, rgba[8] );
		for ( int t = 0; t < 16; t++ )
		{
			Assert.AreEqual( 128, rgba[t * 4 + 1] );
			Assert.AreEqual( 0, rgba[t * 4 + 2] );
		}
	}

	[TestMethod]
	public void BlocksDecodeInPlaceAcrossAnImage()
	{
		// Two blocks side by side, each one value: the second's texels land in columns 4-7
		var blocks = new byte[] { 40, 40, 0, 0, 0, 0, 0, 0, 90, 90, 0, 0, 0, 0, 0, 0 };
		var rgba = new byte[8 * 4 * 4];
		Sandbox.RenderBackend.DecodeRedGreenBlocks( blocks, false, 8, 4, rgba );

		for ( int y = 0; y < 4; y++ )
		{
			Assert.AreEqual( 40, rgba[(y * 8 + 3) * 4] );
			Assert.AreEqual( 90, rgba[(y * 8 + 4) * 4] );
		}
	}
}
