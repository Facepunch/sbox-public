using System;

namespace EngineTests;

[TestClass]
public class TextureDataSizeTests
{
	[TestMethod]
	public void ManagedSizesMatchTheNativeImageFormatTable()
	{
		foreach ( var format in Enum.GetValues<ImageFormat>().Where( f => f >= 0 ) )
			foreach ( var (width, height, depth) in new[] { (1, 1, 1), (5, 7, 1), (32, 16, 4) } )
				foreach ( var mips in new[] { 1, 3, 0 } )
				{
					Assert.AreEqual( NativeEngine.ImageLoader.GetMemRequired( width, height, depth, mips, format ),
						TextureDataSize.GetBytes( width, height, depth, mips, format ), $"{format}: {width}x{height}x{depth}, {mips} mips" );
				}
	}
}
