using System.IO.Compression;
using Sandbox.AssetCompiler.Textures;

namespace TestAssetCompiler.Textures;

/// <summary>What comes back out of encoded blocks.</summary>
[TestClass]
public class EncoderTest
{
	static FloatImage Encode( FloatImage image, TextureFormat format, bool srgb = false, bool fast = false ) =>
		ImageDecoder.Decode( TextureEncoder.Encode( image, format, srgb, fast ), image.Width, image.Height, image.Depth, format );

	static string Channels( TextureFormat format ) => format switch
	{
		TextureFormat.Ati1 => "r",
		TextureFormat.Ati2 => "rg",
		TextureFormat.Dxt1 or TextureFormat.Bc6h => "rgb",
		_ => "rgba",
	};

	[TestMethod]
	[DataRow( "DXT1", 36, 34 )]
	[DataRow( "DXT5", 37, 35 )]
	[DataRow( "ATI1N", 45, 44 )]
	[DataRow( "ATI2N", 45, 44 )]
	[DataRow( "BC7", 40, 37 )]
	[DataRow( "BC6H", 41, 38 )]
	public void StaysClose( string name, int quality, int fastQuality )
	{
		// Sides that don't end with a whole block as well
		var format = TextureFormats.Parse( name );
		foreach ( var (width, height) in new[] { (128, 128), (65, 6), (7, 33) } )
		{
			var image = Pictures.Photo( 128, 128, format is TextureFormat.Bc7 or TextureFormat.Dxt5 ).Crop( 0, 0, width, height );
			var best = Pictures.Quality( image, Encode( image, format ), Channels( format ) );
			var fast = Pictures.Quality( image, Encode( image, format, fast: true ), Channels( format ) );
			Assert.IsTrue( best >= quality, $"{width}x{height} is {best:0.0} dB" );
			Assert.IsTrue( fast >= fastQuality, $"{width}x{height} is {fast:0.0} dB when it's fast" );
			Assert.IsTrue( best > fast - 0.1, $"{best:0.00} dB is worse than the fast {fast:0.00}" );
		}
	}

	[TestMethod]
	[DataRow( "BC7", 0 )]
	[DataRow( "ATI1N", 0 )]
	[DataRow( "ATI2N", 0 )]
	[DataRow( "DXT1", 2 )]
	[DataRow( "DXT5", 3 )]
	public void PlainBlocks( string name, int most )
	{
		// A block for every value, which is different in each channel
		var format = TextureFormats.Parse( name );
		var image = Pictures.Make( 64, 64, ( x, y ) =>
		{
			var value = y / 4 * 16 + x / 4;
			return (value / 255.0, (value * 7 & 255) / 255.0, (255 - value) / 255.0, name is "BC7" or "DXT5" ? (value * 3 & 255) / 255.0 : 1);
		} );
		var made = Encode( image, format );
		foreach ( var c in Channels( format ).Select( x => "rgba".IndexOf( x ) ) )
		{
			for ( var i = 0; i < image.Texels; i++ )
			{
				var off = Math.Abs( image[c, i] - made[c, i] ) * 255;
				Assert.IsTrue( off <= (c == 3 ? 0 : most) + 0.51, $"{image[c, i] * 255} became {made[c, i] * 255}" );
			}
		}
	}

	/// <summary>Flat parts of a texture compress to nothing when all their blocks have the same indices, whatever their color.</summary>
	[TestMethod]
	public void PlainBlocksShareTheirIndices()
	{
		var image = Pictures.Make( 64, 16, ( x, y ) => ((y / 4 * 16 + x / 4) * 4 / 255.0 + 3 / 255.0, 0, 0, 1) );
		var blocks = TextureEncoder.Encode( image, TextureFormat.Ati1, false, false );
		Assert.AreEqual( 1, blocks.Chunk( 8 ).Select( x => Convert.ToHexString( x, 2, 6 ) ).Distinct().Count() );
	}

	[TestMethod]
	[DataRow( "BC7" )]
	[DataRow( "DXT5" )]
	public void OpaqueStaysOpaque( string name )
	{
		var format = TextureFormats.Parse( name );
		var made = Encode( Pictures.Photo( 64, 64 ), format, srgb: true );
		Assert.IsTrue( made[3].All( x => x == 1 ) );
	}

	/// <summary>Packed masks often leave alpha at 0, which mustn't cost the other channels anything.</summary>
	[TestMethod]
	public void UnusedAlphaKeepsFlatChannelsExact()
	{
		var image = Pictures.Make( 64, 64, ( x, y ) => (0, 1, ((x + y) % 2 == 0 ? 52 : 205) / 255.0, 0) );
		var blocks = TextureEncoder.Encode( image, TextureFormat.Bc7, false, false, compact: true );
		var made = ImageDecoder.Decode( blocks, 64, 64, 1, TextureFormat.Bc7 );
		Assert.IsTrue( made[1].All( x => x == 1 ) );
		Assert.IsTrue( made[3].All( x => x == 0 ) );
	}

	[TestMethod]
	public void Bc6hKeepsBrightAndDark()
	{
		var image = Pictures.Make( 64, 64, ( x, y ) => (Math.Pow( 2, x / 4 - 10 ) * (1 + y % 4 * 0.05), Math.Pow( 2, y / 4 - 10 ), x < 32 ? 0 : 60000, 1) );
		var made = Encode( image, TextureFormat.Bc6h );
		for ( var c = 0; c < 3; c++ )
		{
			for ( var i = 0; i < image.Texels; i++ ) Assert.AreEqual( image[c, i], made[c, i], image[c, i] * 0.05f + 1e-6f );
		}

		// Nothing is below 0, and what isn't a number is black
		var odd = Encode( Pictures.Make( 4, 4, ( x, _ ) => (-5, double.NaN, x == 0 ? double.PositiveInfinity : 65504, 1) ), TextureFormat.Bc6h );
		Assert.IsTrue( odd[0].All( x => x == 0 ) && odd[1].All( x => x == 0 ) );
		Assert.IsTrue( odd[2].All( x => x > 60000 && float.IsFinite( x ) ) );
	}

	[TestMethod]
	public void VolumesAreSlicesOneAfterAnother()
	{
		var slices = new[] { Pictures.Photo( 8, 8 ), Pictures.Photo( 8, 8 ).MirrorVertical() };
		CollectionAssert.AreEqual( slices.SelectMany( x => TextureEncoder.Encode( x, TextureFormat.Dxt1, false, false ) ).ToArray(), TextureEncoder.Encode( FloatImage.Stack( slices ), TextureFormat.Dxt1, false, false ) );
	}

	[TestMethod]
	[DataRow( "DXT1", 0.93 )]
	[DataRow( "DXT5", 0.96 )]
	[DataRow( "ATI1N", 0.96 )]
	[DataRow( "BC7", 0.97 )]
	public void RateDistortionSavesSpace( string name, double most )
	{
		var format = TextureFormats.Parse( name );
		var image = Pictures.Photo( 256, 256, format == TextureFormat.Dxt5, format == TextureFormat.Ati1 ? 0.02 : 0.3 );
		var settings = new TextureSettings();
		settings.Channels.Add( new() { From = "rgba", To = "rgba" } );
		var plain = TextureEncoder.Encode( image, format, true, false );
		var changed = plain.ToArray();
		RateDistortion.Choose( settings, format, [[[image]]], 1 ).Apply( changed, image, true );

		static double Size( byte[] data )
		{
			using var packed = new MemoryStream();
			using ( var zlib = new ZLibStream( packed, CompressionLevel.SmallestSize, true ) ) zlib.Write( data );
			return packed.Length;
		}
		Assert.IsTrue( Size( changed ) < Size( plain ) * most, $"{Size( changed )} of {Size( plain )} bytes" );

		var made = ImageDecoder.Decode( changed, 256, 256, 1, format );
		var loss = Pictures.Quality( image, ImageDecoder.Decode( plain, 256, 256, 1, format ), Channels( format ) ) - Pictures.Quality( image, made, Channels( format ) );
		Assert.IsTrue( loss is > 0 and < 9, $"{loss:0.0} dB lost" );

		// Exactly clear and solid texels are where edges are cut
		if ( format == TextureFormat.Dxt5 ) for ( var i = 0; i < image.Texels; i++ ) if ( image[3, i] is 0 or 1 ) Assert.AreEqual( image[3, i], made[3, i] );
	}

	/// <summary>A flat part doesn't take over what's just before it, which would then spread through all of it.</summary>
	[TestMethod]
	[DataRow( "ATI1N" )]
	[DataRow( "DXT1" )]
	[DataRow( "BC7" )]
	public void FlatPartsKeepTheirColor( string name )
	{
		var format = TextureFormats.Parse( name );
		var image = Pictures.Make( 256, 4, ( x, y ) => (x < 16 ? (252 + (x + y) % 2) / 255.0 : 1) is var v ? (v, v, v, 1) : default );
		var blocks = TextureEncoder.Encode( image, format, false, false, compact: true );
		var settings = new TextureSettings { Channels = { new TextureOutputChannel { From = "rgba", To = "rgba" } } };
		RateDistortion.Choose( settings, format, [[[image]]], 1 ).Apply( blocks, image, false );
		var made = ImageDecoder.Decode( blocks, 256, 4, 1, format );
		Assert.IsTrue( Enumerable.Range( 16, 240 ).All( x => made[0][x] == 1 ) );
	}

	[TestMethod]
	public void SmoothNormalsAreLeftAlone()
	{
		var flat = Pictures.Make( 256, 256, ( x, _ ) => (0.5, 0.5 + x / 5000.0, 0.2, 1) );
		var settings = new TextureSettings();
		settings.Channels.Add( new() { From = "rg", To = "rg", Mips = new( "HemiOctNormal" ) } );
		Assert.IsNull( RateDistortion.Choose( settings, TextureFormat.Ati2, [[[flat]]], 1 ) );
		settings.Channels[0] = new() { From = "ga", To = "rg", Mips = new( "HemiOctNormal" ) };
		Assert.IsNull( RateDistortion.Choose( settings, TextureFormat.Ati2, [[[flat]]], 1 ) );
		Assert.IsNotNull( RateDistortion.Choose( settings, TextureFormat.Ati2, [[[Pictures.Make( 256, 256, ( x, y ) => (x % 2, y % 2, 0, 1) )]]], 1 ) );
	}
}
