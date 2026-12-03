using Sandbox;
using System;

namespace RenderTests;

[TestClass]
public class TextureReadbackConvertTest
{
	[TestMethod]
	public void ConvertedReadbackIsWritten()
	{
		byte[] bgra = [10, 20, 30, 255, 40, 50, 60, 128];
		var dst = new byte[8];
		Array.Fill( dst, (byte)0xAA );

		Texture.ConvertImageDataTo( bgra, ImageFormat.BGRA8888, dst, ImageFormat.RGBA8888, 2, 1 );

		CollectionAssert.AreEqual( new byte[] { 30, 20, 10, 255, 60, 50, 40, 128 }, dst );
	}

	[TestMethod]
	public void UnconvertibleReadbackIsBlank()
	{
		byte[] rgba = [10, 20, 30, 255, 40, 50, 60, 128];
		var dst = new byte[8];
		Array.Fill( dst, (byte)0xAA );

		Texture.ConvertImageDataTo( rgba, ImageFormat.RGBA8888, dst, ImageFormat.R32_UINT, 2, 1 );

		CollectionAssert.AreEqual( new byte[8], dst, "A failed conversion left the destination buffer unwritten" );
	}
}
