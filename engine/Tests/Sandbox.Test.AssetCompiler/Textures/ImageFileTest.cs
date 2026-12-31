using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Textures;

namespace TestAssetCompiler.Textures;

[TestClass]
public class ImageFileTest
{
	static readonly FloatImage picture = Pictures.Make( 5, 3, ( x, y ) => (x * 40 / 255.0, y * 90 / 255.0, (x + y * 5) * 17 / 255.0, x == 4 ? 0 : (100 + x) / 255.0) );

	static byte[] Read( string name, byte[] data ) => Pictures.Bytes( ImageFile.Read( name, data ).ToLinear( ColorSpace.Linear ) );

	static byte[] Ascii( string text ) => Encoding.ASCII.GetBytes( text );

	[TestMethod]
	public void ReadsTarga() => CollectionAssert.AreEqual( Pictures.Bytes( picture ), Read( "a.tga", Pictures.Tga( picture ) ) );

	[TestMethod]
	public void ReadsTargaFromTheTopRight()
	{
		var file = Pictures.Tga( picture );
		file[17] = 0x38;
		CollectionAssert.AreEqual( Pictures.Bytes( picture.MirrorVertical().MirrorHorizontal() ), Read( "a.tga", file ) );
	}

	[TestMethod]
	public void ReadsRunLengthTarga()
	{
		byte[] file = [0, 0, 11, 0, 0, 0, 0, 0, 0, 0, 0, 0, 4, 0, 2, 0, 8, 0x20, 0x82, 200, 0, 7, 0x83, 9];
		CollectionAssert.AreEqual( (byte[])[200, 200, 200, 7, 9, 9, 9, 9], Read( "a.tga", file ).Where( ( _, i ) => i % 4 == 0 ).ToArray() );
	}

	[TestMethod]
	public void ReadsTargaWithAPalette()
	{
		byte[] file = [0, 1, 1, 0, 0, 2, 0, 24, 0, 0, 0, 0, 2, 0, 1, 0, 8, 0x20, 1, 2, 3, 40, 50, 60, 1, 0];
		CollectionAssert.AreEqual( (byte[])[60, 50, 40, 255, 3, 2, 1, 255], Read( "a.tga", file ) );
	}

	[TestMethod]
	public void ReadsPngWithEveryFilter()
	{
		// Each row is stored as what its filter leaves of it
		var rgba = Pictures.Bytes( Pictures.Photo( 9, 10, true ) );
		var rows = new List<byte>();
		for ( var y = 0; y < 10; y++ )
		{
			var filter = y % 5;
			rows.Add( (byte)filter );
			for ( var i = 0; i < 36; i++ )
			{
				int left = i < 4 ? 0 : rgba[y * 36 + i - 4], up = y == 0 ? 0 : rgba[(y - 1) * 36 + i], corner = i < 4 || y == 0 ? 0 : rgba[(y - 1) * 36 + i - 4];
				var (a, b, c) = (Math.Abs( up - corner ), Math.Abs( left - corner ), Math.Abs( left + up - 2 * corner ));
				var paeth = a <= b && a <= c ? left : b <= c ? up : corner;
				rows.Add( (byte)(rgba[y * 36 + i] - filter switch { 0 => 0, 1 => left, 2 => up, 3 => (left + up) / 2, _ => paeth }) );
			}
		}
		CollectionAssert.AreEqual( rgba, Read( "a.png", Pictures.Png( 9, 10, 8, 6, [.. rows] ) ) );
	}

	[TestMethod]
	public void KeepsAllBitsOfAPng()
	{
		var image = ImageFile.Read( "a.png", Pictures.Png( 2, 1, 16, 0, [0, 0x12, 0x34, 0xFF, 0xFE] ) );
		Assert.AreEqual( 16, image.Bits );
		var linear = image.ToLinear( ColorSpace.Linear );
		Assert.AreEqual( 0x1234 / 65535f, linear[0][0], 1e-7f );
		Assert.AreEqual( 0xFFFE / 65535f, linear[2][1], 1e-7f );
	}

	[TestMethod]
	public void ReadsPngWithAPalette()
	{
		var file = Pictures.Png( 5, 1, 2, 3, [0, 0b00011011, 0b01000000], false, ("PLTE", [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12]), ("tRNS", [255, 0]) );
		CollectionAssert.AreEqual( (byte[])[1, 2, 3, 255, 4, 5, 6, 0, 7, 8, 9, 255, 10, 11, 12, 255, 4, 5, 6, 0], Read( "a.png", file ) );
	}

	[TestMethod]
	public void ReadsInterlacedPng()
	{
		// Grey texels numbered in the order they're stored
		var file = Pictures.Png( 3, 3, 8, 0, [0, 0, 0, 1, 0, 2, 3, 0, 4, 0, 5, 0, 6, 7, 8], true );
		CollectionAssert.AreEqual( (byte[])[0, 4, 1, 6, 7, 8, 2, 5, 3], Read( "a.png", file ).Where( ( _, i ) => i % 4 == 0 ).ToArray() );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void ReadsExr( bool zip )
	{
		var bright = Pictures.Make( 20, 18, ( x, y ) => (x * 3.5, y / 7.0, -x, y == 2 ? 0.5 : 1) );
		var read = ImageFile.Read( "a.exr", Pictures.Exr( bright, "RGBA", zip ) ).ToLinear( ColorSpace.Srgb );
		for ( var c = 0; c < 4; c++ ) for ( var i = 0; i < bright.Texels; i++ ) Assert.AreEqual( (float)(Half)bright[c, i], read[c, i] );
	}

	[TestMethod]
	public void ReadsExrWithoutAlpha()
	{
		var read = ImageFile.Read( "a.exr", Pictures.Exr( picture, "BGR", false ) ).ToLinear( ColorSpace.Srgb );
		Assert.AreEqual( 1, read[3, 3] );
		Assert.AreEqual( picture[1, 7], read[1, 7], 1e-3f );
	}

	[TestMethod]
	public void ReadsRadiance()
	{
		var flat = ImageFile.Read( "a.hdr", [.. Ascii( "#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y 1 +X 2\n" ), 128, 64, 0, 129, 10, 20, 30, 136] ).ToLinear( ColorSpace.Srgb );
		Assert.AreEqual( 1, flat[0, 0] );
		Assert.AreEqual( 0.5f, flat[1, 0] );
		Assert.AreEqual( 30, flat[2, 1] );

		var coded = ImageFile.Read( "a.hdr", [.. Ascii( "#?RADIANCE\n\n-Y 1 +X 8\n" ), 2, 2, 0, 8, 136, 5, 8, 1, 2, 3, 4, 5, 6, 7, 8, 136, 0, 136, 136] ).ToLinear( ColorSpace.Srgb );
		Assert.AreEqual( 5, coded[0, 7] );
		Assert.AreEqual( 8, coded[1, 7] );
	}

	[TestMethod]
	public void ReadsFloatMaps()
	{
		byte[] file = [.. Ascii( "PF\n1 2\n-1.0\n" ), .. new[] { 1.5f, -2, 3, 4, 5, 6 }.SelectMany( BitConverter.GetBytes )];
		var read = ImageFile.Read( "a.pfm", file ).ToLinear( ColorSpace.Srgb );
		Assert.AreEqual( 1.5f, read[0, 0] );
		Assert.AreEqual( 6, read[2, 1] );
	}

	[TestMethod]
	public void ReadsPhotoshopDocuments()
	{
		var file = new byte[26 + 12 + 2 + 4 * 2];
		Ascii( "8BPS" ).CopyTo( file, 0 );
		(file[5], file[13], file[17], file[21], file[23], file[25]) = (1, 4, 1, 2, 8, 3);
		new byte[] { 10, 20, 30, 40, 50, 60, 70, 80 }.CopyTo( file, 40 );
		CollectionAssert.AreEqual( (byte[])[10, 30, 50, 70, 20, 40, 60, 80], Read( "a.psd", file ) );
	}

	/// <summary>Files that end anywhere, or have a byte that's wrong, are read or refused. Anything else would take the compiler down.</summary>
	[TestMethod]
	[DataRow( "a.jpg", SkiaSharp.SKEncodedImageFormat.Jpeg, 30 )]
	[DataRow( "a.webp", SkiaSharp.SKEncodedImageFormat.Webp, 30 )]
	public void ReadsLossyPictures( string name, SkiaSharp.SKEncodedImageFormat format, double quality )
	{
		var photo = Pictures.Photo( 40, 24, noise: 0 );
		using var bitmap = new SkiaSharp.SKBitmap( new SkiaSharp.SKImageInfo( 40, 24, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Unpremul ) );
		Pictures.Bytes( photo ).CopyTo( bitmap.GetPixelSpan() );
		using var data = bitmap.Encode( format, 95 );
		Assert.IsTrue( Pictures.Quality( photo, ImageFile.Read( name, data.ToArray() ).ToLinear( ColorSpace.Linear ) ) > quality );
	}

	[TestMethod]
	public void DrawsSvg()
	{
		var image = ImageFile.Read( "a.svg", """<svg xmlns="http://www.w3.org/2000/svg" width="20" height="10"><rect width="10" height="10" fill="#ff0000" fill-opacity="0.5"/></svg>"""u8.ToArray() );
		Assert.AreEqual( (20, 10), (image.Width, image.Height) );
		var texels = image.ToLinear( ColorSpace.Linear );
		Assert.AreEqual( 1, texels[0, 0], 0.01f );
		Assert.AreEqual( 0.5f, texels[3, 0], 0.01f );
		Assert.AreEqual( 0, texels[3, 15] );
	}

	static string Svg( string body, string before = "" ) => $"{before}<svg xmlns=\"http://www.w3.org/2000/svg\" xmlns:xlink=\"http://www.w3.org/1999/xlink\" width=\"10\" height=\"10\">{body}</svg>";

	static string Embed( string kind, byte[] data ) => $"data:image/{kind};base64,{Convert.ToBase64String( data )}";

	static byte[] Packed( byte[] data )
	{
		using var packed = new MemoryStream();
		using ( var stream = new GZipStream( packed, CompressionLevel.Fastest ) ) stream.Write( data );
		return packed.ToArray();
	}

	/// <summary>Whether an SVG draws something red in its middle.</summary>
	static bool DrawsRed( string svg, bool warns )
	{
		var image = ImageFile.Read( "a.svg", Ascii( svg ) );
		Assert.AreEqual( warns, image.Warning is not null, svg );
		return image.ToLinear( ColorSpace.Linear )[0, 55] > 0.9f;
	}

	[TestMethod]
	public void SvgsShowOnlyWhatIsInThem()
	{
		using var content = new TestContent();
		var red = Convert.FromBase64String( "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC" );
		var redSvg = Svg( "<rect width='10' height='10' fill='#ff0000'/>" );
		foreach ( var link in new[] { content.Write( "red.png", red ), content.Write( "red.svg", redSvg ) }.SelectMany( x => new[] { new Uri( x ).AbsoluteUri, Path.GetFileName( x ) } ) )
		{
			string[] linked =
			[
				Svg( $"<image width='10' height='10' href='{link}'/>" ),
				Svg( $"<image width='10' height='10' xlink:href='{link}'/>" ),
				Svg( $"<image width='10' height='10' style='href:{link}'/>" ),
				Svg( $"<style>image{{href:{link}}}</style><image width='10' height='10'/>" ),
				Svg( $"<filter id='f' x='0' y='0' width='1' height='1'><feImage href='{link}' width='10' height='10'/></filter><rect width='10' height='10' fill='blue' filter='url(#f)'/>" ),
			];
			foreach ( var svg in linked )
			{
				Assert.IsFalse( DrawsRed( svg, true ), svg );
				Assert.IsFalse( DrawsRed( Svg( $"<image width='10' height='10' href='{Embed( "svg+xml", Ascii( svg ) )}'/>" ), true ), svg );
				Assert.IsFalse( DrawsRed( Svg( $"<image width='10' height='10' href='{Embed( "png", Packed( Ascii( svg ) ) )}'/>" ), true ), svg );
			}
			Assert.IsFalse( DrawsRed( Svg( $"<style>@import url('{link}');</style><use href='{link}#r'/><rect width='1' height='1'/>" ), false ) );
			Assert.IsFalse( DrawsRed( Svg( "&x;<rect width='1' height='1'/>", $"<!DOCTYPE svg [<!ENTITY x SYSTEM '{link}'>]>" ), false ) );
		}

		Assert.IsTrue( DrawsRed( redSvg, false ) );
		DrawsRed( Svg( "<filter id='f'><feImage/></filter><image/><rect width='10' height='10' filter='url(#f)'/>" ), false );
		Assert.IsTrue( DrawsRed( Svg( "<rect width='10' height='10' fill='&c;'/>", "<!DOCTYPE svg PUBLIC '-//W3C//DTD SVG 1.1//EN' 'http://www.w3.org/Graphics/SVG/1.1/DTD/svg11.dtd' [<!ENTITY c '#ff0000'>]>" ), false ) );
		foreach ( var data in new[] { Embed( "png", red ), Embed( "svg+xml", Ascii( redSvg ) ), Embed( "svg+xml", Packed( Ascii( redSvg ) ) ), Embed( "svg+xml", Ascii( Svg( $"<image width='10' height='10' href='{Embed( "png", red )}'/>" ) ) ) } )
		{
			Assert.IsTrue( DrawsRed( Svg( $"<image width='10' height='10' href='{data}'/>" ), false ), data );
			Assert.IsTrue( DrawsRed( Svg( $"<filter id='f' x='0' y='0' width='1' height='1'><feImage href='{data}' width='10' height='10'/></filter><rect width='10' height='10' fill='blue' filter='url(#f)'/>" ), false ), data );
		}
	}

	[TestMethod]
	public void SvgsCanOnlyNestSoDeep()
	{
		static string Nested( int count ) => Svg( string.Concat( Enumerable.Repeat( "<g>", count ) ) + "<rect width='10' height='10' fill='red'/>" + string.Concat( Enumerable.Repeat( "</g>", count ) ) );
		Assert.IsTrue( DrawsRed( Nested( 200 ), false ) );
		Assert.ThrowsException<CompileException>( () => ImageFile.Read( "a.svg", Ascii( Nested( 100_000 ) ) ) );
	}

	/// <summary>Which one was read last would decide what's there.</summary>
	[TestMethod]
	[DataRow( false, 2 )]
	[DataRow( true, 5 )]
	public void ExrBlocksCannotOverlap( bool zip, int line )
	{
		var file = Pictures.Exr( Pictures.Photo( 8, 32 ), "RGB", zip );
		ImageFile.Read( "a.exr", file );

		// Where the table says the second block is, it says which line it starts at
		var table = file.AsSpan().LastIndexOf( "lineOrder\0"u8 ) + 10 + 4 + 1 + 1;
		var at = (int)BitConverter.ToInt64( file, table + 8 );
		Assert.AreEqual( zip ? 16 : 1, BitConverter.ToInt32( file, at ) );
		BitConverter.TryWriteBytes( file.AsSpan( at ), line );
		StringAssert.Contains( Assert.ThrowsException<CompileException>( () => ImageFile.Read( "a.exr", file ) ).Message, "overlap" );
	}

	/// <summary>A lamp that's brightest ahead and has gone dark a quarter turn away.</summary>
	[TestMethod]
	public void ReadsLampProfiles()
	{
		var image = ImageFile.Read( "a.ies", "IESNA:LM-63-2002\r\nTILT=NONE\r\n1 1000 1 3 1 1 1 0 0 0 1 1 100\r\n0 45 90\r\n0\r\n800 400 0\r\n"u8.ToArray() ).ToLinear( ColorSpace.Linear );
		var middle = image.Width / 2;
		Assert.AreEqual( 1, image[0, image.Index( middle, middle )], 1e-3f );
		Assert.AreEqual( MathF.Pow( 0.5f, 2.2f ), image[0, image.Index( middle + middle / 2, middle )], 1e-3f );
		Assert.AreEqual( 0, image[0, 0] );
	}

	[TestMethod]
	public void RefusesDamagedFiles()
	{
		var files = new (string Name, byte[] Data)[]
		{
			("a.tga", Pictures.Tga( picture )),
			("b.tga", [0, 0, 11, 0, 0, 0, 0, 0, 0, 0, 0, 0, 4, 0, 2, 0, 8, 0x20, 0x82, 200, 0, 7, 0x83, 9]),
			("a.png", Pictures.Png( 5, 1, 2, 3, [0, 0b00011011, 0b01000000], false, ("PLTE", [1, 2, 3, 4, 5, 6]) )),
			("b.png", Pictures.Png( 3, 3, 8, 0, [0, 0, 0, 1, 0, 2, 3, 0, 4, 0, 5, 0, 6, 7, 8], true )),
			("a.exr", Pictures.Exr( picture, "RGBA", false )),
			("b.exr", Pictures.Exr( Pictures.Make( 20, 18, ( x, y ) => (x, y, 0, 1) ), "RGBA", true )),
			("a.hdr", [.. Ascii( "#?RADIANCE\n\n-Y 1 +X 8\n" ), 2, 2, 0, 8, 136, 5, 8, 1, 2, 3, 4, 5, 6, 7, 8, 136, 0, 136, 136]),
			("a.pfm", [.. Ascii( "PF\n1 1\n-1.0\n" ), .. new byte[12]]),
		};
		var random = new Random( 3 );
		foreach ( var (name, data) in files )
		{
			for ( var length = 0; length < data.Length; length++ ) Try( name, data[..length] );
			for ( var i = 0; i < 400; i++ )
			{
				var damaged = data.ToArray();
				damaged[random.Next( damaged.Length )] = (byte)random.Next( 256 );
				Try( name, damaged );
			}
		}

		static void Try( string name, byte[] data )
		{
			// One that says it's huge is only slow to refuse by making it
			if ( name.EndsWith( "tga" ) && data.Length > 16 && BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( 12 ) ) * BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( 14 ) ) > 1 << 20 ) return;
			try
			{
				ImageFile.Read( name, data );
			}
			catch ( CompileException )
			{
			}
		}
	}

	[TestMethod]
	public void ColorsComeOutAsTheyWentIn()
	{
		var ramp = Pictures.Make( 256, 1, ( x, _ ) => (x / 255.0, x / 255.0, x / 255.0, 1) );
		var rows = new byte[257];
		for ( var i = 0; i < 256; i++ ) rows[i + 1] = (byte)i;
		foreach ( var space in new[] { ColorSpace.Srgb, ColorSpace.Gamma18, ColorSpace.Gamma20, ColorSpace.Gamma22, ColorSpace.Gamma25, ColorSpace.Linear } )
		{
			var image = ImageFile.Read( "a.png", Pictures.Png( 256, 1, 8, 0, rows ) ).ToLinear( space );
			ColorSpaces.FromLinear( image, space );
			CollectionAssert.AreEqual( Pictures.Bytes( ramp ), Pictures.Bytes( image ), $"{space}" );

			// Targa files' sRGB is read with a curve that isn't quite the one it's stored with
			image = ImageFile.Read( "a.tga", Pictures.Tga( ramp ) ).ToLinear( space );
			ColorSpaces.FromLinear( image, space );
			foreach ( var (expected, actual) in Pictures.Bytes( ramp ).Zip( Pictures.Bytes( image ) ) ) Assert.IsTrue( actual - expected is 0 or 1, $"{space}: {expected} became {actual}" );
		}
	}
}
