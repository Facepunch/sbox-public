namespace ResourceTests;

[TestClass]
public class TgaValidationTests
{
	static byte[] Tga( int imageType, int width, int height, int pixelSize, byte[] payload, int colormapLength = 0 ) =>
	[
		0, 0, (byte)imageType,
		0, 0, (byte)(colormapLength & 0xff), (byte)(colormapLength >> 8), 0,
		0, 0, 0, 0,
		(byte)(width & 0xff), (byte)(width >> 8),
		(byte)(height & 0xff), (byte)(height >> 8),
		(byte)pixelSize, 0x20,
		.. payload
	];

	[TestMethod]
	public void ValidPayloadsAreAccepted()
	{
		Assert.IsTrue( Bitmap.IsTgaPayloadValid( Tga( 2, 2, 2, 32, new byte[16] ) ) );
		Assert.IsTrue( Bitmap.IsTgaPayloadValid( Tga( 10, 4, 1, 24, [0x83, 1, 2, 3] ) ) );
	}

	[TestMethod]
	public void TruncatedPayloadsAreRejected()
	{
		Assert.IsFalse( Bitmap.IsTgaPayloadValid( Tga( 2, 2, 2, 32, new byte[15] ) ) );
		Assert.IsFalse( Bitmap.IsTgaPayloadValid( Tga( 10, 128, 1, 32, [0x7f, 1, 2, 3, 4] ) ) );
		Assert.IsFalse( Bitmap.IsTgaPayloadValid( Tga( 10, 4, 1, 32, [0x83, 1, 2] ) ) );
	}

	[TestMethod]
	public void UnsupportedHeadersAreRejected()
	{
		Assert.IsFalse( Bitmap.IsTgaPayloadValid( Tga( 2, 65535, 65535, 32, new byte[16] ) ) );
		Assert.IsFalse( Bitmap.IsTgaPayloadValid( Tga( 10, 1, 1, 16, new byte[4] ) ) );
		Assert.IsFalse( Bitmap.IsTgaPayloadValid( Tga( 3, 1, 1, 8, new byte[2048], colormapLength: 256 ) ) );
	}

	[TestMethod]
	public void CreateFromMalformedRleReturnsNull()
	{
		using var bitmap = Bitmap.CreateFromTgaBytes( Tga( 10, 128, 128, 32, [0x7f, 1, 2, 3, 4] ) );
		Assert.IsNull( bitmap );
	}

	[TestMethod]
	[DataRow( 0 )]
	[DataRow( 0x10 )]
	[DataRow( 0x20 )]
	[DataRow( 0x30 )]
	public void TrueColorPixelsRespectBothOriginBits( int origin )
	{
		var bytes = Tga( 2, 2, 2, 32, [0, 0, 255, 255, 0, 255, 0, 255, 255, 0, 0, 255, 255, 255, 255, 255] );
		bytes[17] = (byte)(origin | 8);
		using var bitmap = Bitmap.CreateFromTgaBytes( bytes );
		var pixels = bitmap.GetPixels();
		Color[] stored = [Color.Red, Color.Green, Color.Blue, Color.White];
		for ( int i = 0; i < 4; i++ )
		{
			int x = (origin & 0x10) != 0 ? 1 - i % 2 : i % 2;
			int y = (origin & 0x20) != 0 ? i / 2 : 1 - i / 2;
			Assert.AreEqual( stored[i], pixels[y * 2 + x] );
		}
	}

	[TestMethod]
	public void RleCombinesRepeatedAndRawPackets()
	{
		using var bitmap = Bitmap.CreateFromTgaBytes( Tga( 10, 4, 1, 24, [0x81, 0, 0, 255, 0x01, 0, 255, 0, 255, 0, 0] ) );
		CollectionAssert.AreEqual( new[] { Color.Red, Color.Red, Color.Green, Color.Blue }, bitmap.GetPixels() );
	}

	[TestMethod]
	public void GrayscaleAndImageIdentifierAreDecoded()
	{
		var bytes = Tga( 3, 2, 1, 8, [42, 0, 255] );
		bytes[0] = 1;
		using var bitmap = Bitmap.CreateFromTgaBytes( bytes );
		CollectionAssert.AreEqual( new[] { Color.Black, Color.White }, bitmap.GetPixels() );
	}

	[TestMethod]
	public void PacketPastImageEndIsRejected()
	{
		using var bitmap = Bitmap.CreateFromTgaBytes( Tga( 10, 1, 1, 24, [0x81, 0, 0, 255] ) );
		Assert.IsNull( bitmap );
	}
}
