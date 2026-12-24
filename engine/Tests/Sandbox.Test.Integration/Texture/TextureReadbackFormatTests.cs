using System;

namespace TextureTests;

// Block-compressed sizes count blocks, but the copy writes texels, so the size check alone lets it overrun
[TestClass]
public class TextureReadbackFormatTests
{
	[TestMethod]
	public void GetPixelsRefusesBlockCompressedDestination()
	{
		using var texture = Texture.Create( 64, 64, ImageFormat.DXT1 ).Finish();
		var backing = new byte[64 * 64 * 8];

		Assert.ThrowsException<ArgumentException>( () => texture.GetPixels<byte>( (0, 0, 64, 64), 0, 0, backing.AsSpan( 0, 2048 ), ImageFormat.DXT1 ) );
		Assert.IsTrue( backing.AsSpan( 2048 ).IndexOfAnyExcept( (byte)0 ) < 0, "Bytes were written past the destination" );
	}

	[TestMethod]
	public void GetPixels3DRefusesBlockCompressedDestination()
	{
		using var texture = Texture.Create( 64, 64, ImageFormat.DXT1 ).Finish();
		var backing = new byte[64 * 64 * 8];

		Assert.ThrowsException<ArgumentException>( () => texture.GetPixels3D<byte>( (0, 0, 0, 64, 64, 1), 0, backing.AsSpan( 0, 2048 ), ImageFormat.DXT1 ) );
		Assert.IsTrue( backing.AsSpan( 2048 ).IndexOfAnyExcept( (byte)0 ) < 0, "Bytes were written past the destination" );
	}

	[TestMethod]
	public void GetPixelsAsyncRefusesBlockCompressedDestination()
	{
		using var texture = Texture.Create( 64, 64, ImageFormat.RGBA8888 ).Finish();

		Assert.ThrowsException<ArgumentException>( () => texture.GetPixelsAsync<byte>( _ => { }, ImageFormat.DXT1, (0, 0, 64, 64) ) );
		Assert.ThrowsException<ArgumentException>( () => texture.GetPixelsAsync3D<byte>( _ => { }, ImageFormat.DXT1, (0, 0, 0, 64, 64, 1) ) );
	}

	// The readback callback converts into a buffer sized by blocks, so a block-compressed destination comes back blank
	[TestMethod]
	public void ConvertingIntoBlockCompressedWritesNothing()
	{
		var source = new byte[64 * 64 * 4];
		source.AsSpan().Fill( 0xff );
		var backing = new byte[64 * 64 * 8];

		Texture.ConvertImageDataTo( source, ImageFormat.RGBA8888, backing.AsSpan( 0, 2048 ), ImageFormat.DXT1, 64, 64 );

		Assert.IsTrue( backing.AsSpan().IndexOfAnyExcept( (byte)0 ) < 0, "The conversion wrote into a block-compressed destination" );
	}
}
