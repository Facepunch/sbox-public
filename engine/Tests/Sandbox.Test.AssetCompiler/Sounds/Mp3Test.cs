using Borealis.Source2.Sounds;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Sounds;

namespace TestAssetCompiler;

[TestClass]
public class Mp3Test
{
	const int Rate = 48000;
	const int FrameSamples = 1152;

	/// <summary>Lines in a granule's spectrum.</summary>
	const int Lines = 576;

	/// <summary>The scale of values that are as large as they're stored.</summary>
	const int EvenGain = 210;

	/// <summary>A frame of 128 kbps with one line of the spectrum of each channel set, or none.</summary>
	/// <param name="extension">2 for the middle and side of joint stereo in place of left and right.</param>
	static byte[] Frame( int number, int gain, int[] lines, int extension = 0 )
	{
		var channels = lines.Length;
		var bits = new BitWriter().Put( 0xfffb94, 24 ).Put( channels == 1 ? 3 : 1, 2 ).Put( extension, 2 ).Put( 0, 4 );
		bits.Put( 0, 9 ).Put( 0, channels == 1 ? 5 : 3 ).Put( 0, 4 * channels );
		var sound = new BitWriter();
		for ( var i = 0; i < 2 * channels; i++ )
		{
			// Turns a quarter each time, as a steady tone does
			var line = lines[i % channels];
			var negative = (number * 2 + i / channels & 2) != 0;
			var start = sound.Length;
			for ( var four = 0; four <= line / 4 && line >= 0; four++ )
			{
				var set = four == line / 4 ? 8 >> line % 4 : 0;
				sound.Put( 15 ^ set, 4 );
				if ( set != 0 ) sound.Put( negative ? 1 : 0, 1 );
			}
			bits.Put( sound.Length - start, 12 ).Put( 0, 9 ).Put( gain, 8 ).Put( 0, 4 ).Put( 0, 1 ).Put( 0, 22 ).Put( 0, 2 ).Put( 1, 1 );
		}
		var frame = new byte[384];
		byte[] made = [.. bits.ToArray(), .. sound.ToArray()];
		made.CopyTo( frame, 0 );
		return frame;
	}

	static byte[] File( int count, int gain, int[] lines, int extension = 0 ) => [.. Enumerable.Range( 0, count ).SelectMany( x => Frame( x, gain, lines, extension ) )];

	static double Frequency( int line ) => (line + .5) * Rate / 2 / Lines;

	/// <summary>Lines in the middle of even and odd bands, which are the other way up.</summary>
	[TestMethod]
	[DataRow( 8 )]
	[DataRow( 27 )]
	[DataRow( 81 )]
	[DataRow( 297 )]
	public void PlaysTones( int line )
	{
		var read = SoundSource.Read( File( 20, EvenGain - 8, [line] ), "mp3" );
		Assert.AreEqual( (Rate, 1, 20 * FrameSamples), (read.Rate, read.Channels, read.Frames) );

		// The gain is in quarters of a power of 2, and blocks a quarter turn apart fade into each other as half of a sine
		var settled = read.Decode()[4000..];
		var level = SoundFiles.Level( settled, Frequency( line ), Rate );
		Assert.AreEqual( .25 * 2 / Math.PI * Math.Sqrt( 2 ), level, .002 );
		for ( var other = 4; other < Lines; other += 19 )
		{
			if ( Math.Abs( other - line ) > 4 ) SoundFiles.Below( level / 20, SoundFiles.Level( settled, Frequency( other ), Rate ), $"Line {other}" );
		}
	}

	[TestMethod]
	public void PlaysStereo()
	{
		static float[] Decode( int[] lines, int extension ) => SoundSource.Read( File( 10, EvenGain - 8, lines, extension ), "mp3" ).Decode();

		var apart = Decode( [27, -1], 0 );
		var middle = Decode( [27, -1], 2 );
		var side = Decode( [-1, 27], 2 );
		for ( var i = 0; i < apart.Length; i += 2 )
		{
			Assert.AreEqual( 0, apart[i + 1] );
			Assert.AreEqual( apart[i] * MathF.Sqrt( .5f ), middle[i], 1e-5 );
			Assert.AreEqual( middle[i], middle[i + 1], 1e-5 );
			Assert.AreEqual( side[i], -side[i + 1], 1e-5 );
		}
	}

	/// <summary>A frame that says how many there are, and how much was added at both ends.</summary>
	static byte[] Info( int count, int before, int after )
	{
		var frame = Frame( 0, 0, [-1] );
		byte[] info = [.. "Info"u8, 0, 0, 0, 1, 0, 0, (byte)(count >> 8), (byte)count, .. "LAME3.100"u8, .. new byte[12], (byte)(before >> 4), (byte)(before << 4 | after >> 8), (byte)after];
		info.CopyTo( frame, 21 );
		return frame;
	}

	[TestMethod]
	public void LeavesOutWhatTheEncoderAdded()
	{
		var sound = File( 10, EvenGain - 8, [27] );
		var whole = SoundSource.Read( sound, "mp3" ).Decode();
		var read = SoundSource.Read( [.. Info( 10, 576, 1000 ), .. sound], "mp3" );

		// Decoders take 529 samples to start too
		Assert.AreEqual( 10 * FrameSamples - 576 - 1000, read.Frames );
		Assert.IsTrue( read.Decode().AsSpan().SequenceEqual( whole.AsSpan( 576 + 529, read.Frames ) ) );
	}

	[TestMethod]
	public void KeepsTheFileButItsTag()
	{
		var sound = File( 5, EvenGain, [27, 40] );
		byte[] file = [.. "ID3"u8, 4, 0, 0, 0, 0, 1, 2, .. new byte[130], .. sound];
		var read = SoundSource.Read( file, "mp3" );
		Assert.AreEqual( SoundEncoding.Mp3, read.Original.Encoding );
		Assert.IsTrue( read.Original.Data.Span.SequenceEqual( sound ) );
		Assert.AreEqual( 5 * FrameSamples, read.Frames );
	}

	[TestMethod]
	public void SaysWhatIsWrong()
	{
		foreach ( var file in new[] { new byte[1000], File( 1, 0, [5] )[..100], [.. "ID3"u8, 4, 0, 0, 0, 0, 127, 127] } )
		{
			Assert.ThrowsException<CompileException>( () => SoundSource.Read( file, "mp3" ) );
		}
	}

	[TestMethod]
	public void DamageDoesNotBreakIt()
	{
		var random = new Random( 1 );
		for ( var i = 0; i < 200; i++ )
		{
			var file = File( 6, EvenGain, [random.Next( 400 ), random.Next( 200 )], random.Next( 4 ) );
			for ( var j = 0; j < 20; j++ ) file[random.Next( 6 ) * 384 + random.Next( 4, 100 )] = (byte)random.Next( 256 );
			var decoded = SoundSource.Read( file, "mp3" ).Decode();
			Assert.IsTrue( decoded.AsSpan().IndexOfAnyExceptInRange( -1e6f, 1e6f ) < 0 );
		}
	}
}
