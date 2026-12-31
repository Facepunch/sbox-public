using System;
using System.Text;

namespace ResourceTests;

[TestClass]
public class ImageDecoderBoundsTests
{
	[TestMethod]
	public void MalformedJpegIsRejected()
	{
		// The invalid Huffman table in this 1x1 JPEG triggered a native fail-fast on Windows x64 (#13043).
		var bytes = Convert.FromBase64String( "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAYEBQYFBAYGBQYHBwYIChAKCgkJChQODwwQFxQYGBcUFhYaHSUfGhsjHBYWICwg"
			+ "IyYnKSopGR8tMC0oMCVIKSj/2wBDAQcHBwoIChMKChMoGhYaKCgoSygoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgoKCgo"
			+ "KCgoKCgoKCgoKCgoKCj/wAARCAABAAEDASIAAhEBAxEB/8QAFQABAQAAAAAAAAAAAAAAAAAAAAf/xAAUEAEAAAAAAAAAAAAA"
			+ "AA0AAAAA/8QAFQEBAQAAAAAAAAAAAAAAAAAAAwj/xAAUEQEAAADvAAAAAAAAAAAAAAAA/9oADAMBAAIxAxEAPwCdABykX//Z" );

		using var bitmap = Bitmap.CreateFromBytes( bytes );
		Assert.IsNull( bitmap );
	}

	[TestMethod]
	public void OnePixelJpegDecodes()
	{
		using var source = new Bitmap( 1, 1 );
		using var bitmap = Bitmap.CreateFromBytes( source.ToJpg() );

		Assert.IsNotNull( bitmap );
		Assert.AreEqual( source.Size, bitmap.Size );
	}

	/// <summary>
	/// Checks that a valid Photoshop image is rejected by both bitmap and texture loading.
	/// </summary>
	[TestMethod]
	public void PhotoshopImageIsUnsupported()
	{
		// A 1x1 RGB PSD with no layers and one uncompressed red pixel.
		var bytes = Convert.FromHexString( "3842505300010000000000000003000000010000000100080003"
			+ "0000000000000000000000000000FF0000" );

		using var bitmap = Bitmap.CreateFromBytes( bytes );

		Assert.IsNull( bitmap );
		Assert.IsFalse( Sandbox.TextureLoader.Image.IsAppropriate( "pixel.psd" ) );

#pragma warning disable CS0618 // Existing addons can still call the obsolete PSD methods.
		using var legacyBitmap = Bitmap.CreateFromPsdBytes( bytes );
		Assert.IsNull( legacyBitmap );
		Assert.IsTrue( Bitmap.IsPsd( bytes ) );
		Assert.IsFalse( Bitmap.IsPsd( bytes[..25] ) );
		Assert.IsFalse( Bitmap.IsPsd( new byte[26] ) );
		Assert.IsFalse( Bitmap.IsPsd( null ) );
#pragma warning restore CS0618
	}

	/// <summary>
	/// Checks that TIFF images are rejected and existing addons can still identify TIFF headers.
	/// </summary>
	[TestMethod]
	public void TiffImageIsUnsupported()
	{
		// A 1x1 grayscale TIFF with one uncompressed pixel.
		var bytes = Convert.FromHexString( "49492A0008000000090000010300010000000100000001010300010000000100"
			+ "0000020103000100000008000000030103000100000001000000060103000100"
			+ "00000100000011010400010000007A0000001501030001000000010000001601"
			+ "040001000000010000001701040001000000010000000000000080" );

		using var bitmap = Bitmap.CreateFromBytes( bytes );
		Assert.IsNull( bitmap );
		Assert.IsFalse( Sandbox.TextureLoader.Image.IsAppropriate( "pixel.tif" ) );
		Assert.IsFalse( Sandbox.TextureLoader.Image.IsAppropriate( "pixel.tiff" ) );

#pragma warning disable CS0618 // Existing addons can still call the obsolete TIFF methods.
		using var legacyBitmap = Bitmap.CreateFromTifBytes( bytes );
		Assert.IsNull( legacyBitmap );
		Assert.IsTrue( Bitmap.IsTif( bytes ) );
		Assert.IsTrue( Bitmap.IsTif( Convert.FromHexString( "4D4D002A00000008" ) ) );
		Assert.IsFalse( Bitmap.IsTif( bytes.AsSpan( 0, 7 ) ) );
		Assert.IsFalse( Bitmap.IsTif( new byte[8] ) );
#pragma warning restore CS0618
	}

	[TestMethod]
	public void IesPixelsOutliveGarbageCollection()
	{
		var ies = Encoding.ASCII.GetBytes( "IESNA:LM-63-2002\nTILT=NONE\n1 1000 1 2 1 1 1 0 0 0 1 1 100\n0 90\n0\n100 50\n" );

		using var bitmap = Bitmap.CreateFromIesBytes( ies );
		Assert.IsNotNull( bitmap );

		for ( int i = 0; i < 4; i++ )
		{
			_ = new byte[512 * 512 * 8];
			GC.Collect( GC.MaxGeneration, GCCollectionMode.Forced, true, true );
		}

		Assert.IsTrue( bitmap.GetPixel( 256, 256 ).r > 0.9f );
		Assert.IsTrue( bitmap.GetPixel( 0, 0 ).r < 0.01f );
	}
}
