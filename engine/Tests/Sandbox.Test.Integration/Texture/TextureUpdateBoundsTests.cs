using System;

namespace TextureTests;

// Each span is the front of a larger array so an unchecked native read stays inside managed memory.
[TestClass]
public class TextureUpdateBoundsTests
{
	const int Size = 8;
	const int FaceBytes = Size * Size * 3;

	[TestInitialize]
	public void RequireGraphics()
	{
		if ( Environment.GetEnvironmentVariable( "SBOX_TEST_GRAPHICS" ) != "1" )
			Assert.Inconclusive( "Set SBOX_TEST_GRAPHICS=1 to read back GPU pixels." );
	}

	static Color32[] ReadFace( Texture cube, int face )
	{
		var pixels = new Color32[Size * Size];
		cube.GetPixels( (0, 0, Size, Size), face, 0, pixels.AsSpan(), ImageFormat.RGBA8888 );
		return pixels;
	}

	[TestMethod]
	public void CubeUpdateWritesEveryFace()
	{
		using var cube = Texture.CreateCube( Size, Size, ImageFormat.RGB888 ).Finish();

		var data = new byte[FaceBytes * 6];
		for ( var face = 0; face < 6; face++ ) data.AsSpan( face * FaceBytes, FaceBytes ).Fill( (byte)(face + 1) );
		cube.Update( data.AsSpan() );

		Assert.IsTrue( ReadFace( cube, 0 ).All( p => p.r == 1 ) );
		Assert.IsTrue( ReadFace( cube, 5 ).All( p => p.r == 6 ) );
	}

	[TestMethod]
	public void CubeUpdateNeedsEveryFace()
	{
		using var cube = Texture.CreateCube( Size, Size, ImageFormat.RGB888 ).Finish();

		var backing = new byte[FaceBytes * 6];
		backing.AsSpan( 0, FaceBytes ).Fill( 0x11 );
		backing.AsSpan( FaceBytes ).Fill( 0xEE );
		cube.Update( backing.AsSpan( 0, FaceBytes ) );

		Assert.IsFalse( ReadFace( cube, 1 ).Any( p => p.r == 0xEE ), "Face 1 was filled from past the end of the data." );
	}
}
