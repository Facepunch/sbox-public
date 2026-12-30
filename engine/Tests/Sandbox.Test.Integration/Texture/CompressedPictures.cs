using System;
using Borealis.Source2.Compression;
using Sandbox.Engine;

namespace TestTexture;

/// <summary>Pictures compressed while loading (<see cref="Bc7Encoder"/>), as the engine's own decoder reads them back.</summary>
[TestClass]
public class CompressedPictures
{
	/// <summary>Every level of a compressed picture decodes to close to the picture: smooth colours within a step or two of 255.</summary>
	[TestMethod]
	[DataRow( 64, 64, "gradient", 3 )]
	[DataRow( 64, 64, "flat", 1 )]
	[DataRow( 64, 64, "edges", 1 )]
	[DataRow( 480, 270, "gradient", 3 )]
	public void DecodesToThePicture( int width, int height, string picture, int worst )
	{
		if ( !OperatingSystem.IsWindows() ) Assert.Inconclusive( "The engine only decodes BC7 on Windows." );

		var pixels = new byte[width * height * 4];
		for ( int y = 0; y < height; y++ )
		{
			for ( int x = 0; x < width; x++ )
			{
				var (r, g, b) = picture switch
				{
					"flat" => (40, 130, 220),
					"edges" => x % 4 < 2 ? (0, 0, 0) : (255, 255, 255),
					_ => (40 + x * 200 / width, 60 + x * 100 / width, 90 + y * 100 / height),
				};
				(pixels[(y * width + x) * 4], pixels[(y * width + x) * 4 + 1], pixels[(y * width + x) * 4 + 2], pixels[(y * width + x) * 4 + 3]) = ((byte)r, (byte)g, (byte)b, 255);
			}
		}

		const int Mips = 4;
		var blocks = Bc7Encoder.EncodeChain( pixels, width, height, Mips );
		var end = blocks.Length;
		for ( int mip = 0; mip < Mips; mip++ )
		{
			int w = width >> mip, h = height >> mip;
			int across = (w + 3) / 4 * 4, down = (h + 3) / 4 * 4;
			end -= across * down;
			var decoded = new byte[across * down * 4];
			Texture.ConvertImageDataTo( blocks.AsSpan( end, across * down ), ImageFormat.BC7, decoded, ImageFormat.RGBA8888, across, down );
			if ( mip > 0 && picture == "edges" ) continue;

			var most = 0;
			for ( int y = 0; y < h; y++ )
			{
				for ( int x = 0; x < w; x++ )
				{
					var at = (y * across + x) * 4;
					var from = ((y << mip) * width + (x << mip)) * 4;
					Assert.AreEqual( 255, decoded[at + 3], $"alpha of {x}, {y}" );
					for ( int c = 0; c < 3; c++ ) most = Math.Max( most, Math.Abs( decoded[at + c] - pixels[from + c] ) );
				}
			}

			// A smaller level averages texels up to a level's own step apart
			Assert.IsTrue( most <= worst + (picture == "gradient" ? 4 * ((1 << mip) - 1) * 64 / Math.Min( width, height ) : 0), $"level {mip}: a texel is {most} off" );
		}

		Assert.AreEqual( 0, end, "the levels fill the data" );
	}

	/// <summary>Sizes that aren't whole blocks, down to a single texel, compress to whole blocks.</summary>
	[TestMethod]
	public void OddSizesCompress()
	{
		Assert.AreEqual( 16, Bc7Encoder.EncodeChain( new byte[4], 1, 1, 1 ).Length );
		Assert.AreEqual( 2 * 2 * 16 + 16 + 16, Bc7Encoder.EncodeChain( new byte[7 * 5 * 4], 7, 5, 3 ).Length );
		Assert.AreEqual( 16 + 16 + 16, Bc7Encoder.EncodeChain( new byte[4 * 4], 1, 4, 3 ).Length );
	}

	/// <summary>The menu's opaque pictures are compressed. A game's own stay readable and writable, and transparent pictures and icons keep every texel.</summary>
	[TestMethod]
	[DataRow( true, 64, 255, ImageFormat.BC7 )]
	[DataRow( false, 64, 255, ImageFormat.RGBA8888 )]
	[DataRow( true, 64, 128, ImageFormat.RGBA8888 )]
	[DataRow( true, 32, 255, ImageFormat.RGBA8888 )]
	public void OnlyTheMenusOpaquePictures( bool menu, int size, int alpha, ImageFormat expected )
	{
		TestGraphics.Require();

		using var bitmap = new Bitmap( size, size );
		bitmap.Clear( Color.Red.WithAlpha( alpha / 255f ) );

		var files = new MemoryFileSystem();
		files.WriteAllBytes( "picture.png", bitmap.ToPng() );

		using var scope = new GlobalContext.GlobalContextScope( menu ? GlobalContext.Menu : GlobalContext.Game );
		using var texture = Texture.LoadFromFileSystem( "picture.png", files );
		Assert.AreEqual( expected, texture.ImageFormat );
	}

	/// <summary>The menu's pictures keep no more than a 1080p screen's worth of pixels and their shape, whatever they're saved as. A game's own stay as they are.</summary>
	[TestMethod]
	[DataRow( true, "png", 3840, 2160, 1920, 1080 )]
	[DataRow( true, "jpg", 3840, 2160, 1920, 1080 )]
	[DataRow( true, "webp", 3840, 2160, 1920, 1080 )]
	[DataRow( true, "jpg", 2560, 1440, 1920, 1080 )]
	[DataRow( true, "jpg", 5000, 1000, 3220, 644 )]
	[DataRow( true, "png", 1920, 1080, 1920, 1080 )]
	[DataRow( false, "png", 3840, 2160, 3840, 2160 )]
	public void TheMenusPicturesAreAtMost1080p( bool menu, string type, int width, int height, int expectedWidth, int expectedHeight )
	{
		TestGraphics.Require();

		using var bitmap = new Bitmap( width, height );
		bitmap.Clear( Color.Red );
		var files = new MemoryFileSystem();
		files.WriteAllBytes( $"picture.{type}", type switch { "jpg" => bitmap.ToJpg(), "webp" => bitmap.ToWebP(), _ => bitmap.ToPng() } );

		using var scope = new GlobalContext.GlobalContextScope( menu ? GlobalContext.Menu : GlobalContext.Game );
		using var texture = Texture.LoadFromFileSystem( $"picture.{type}", files );
		Assert.AreEqual( new Vector2( expectedWidth, expectedHeight ), texture.Size );
	}
}
