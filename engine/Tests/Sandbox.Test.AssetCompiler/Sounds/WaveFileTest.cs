using Borealis.Source2.Sounds;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Sounds;

namespace TestAssetCompiler;

[TestClass]
public class WaveFileTest
{
	const int Rate = 22050;

	static readonly float[] sound = SoundFiles.Tone( 440, Rate, 1000, 2 );

	static byte[] Extensible( int bits, int format ) => [.. SoundFiles.Bytes( (short)bits ), .. SoundFiles.Bytes( 3 ), .. SoundFiles.Bytes( (short)format ), .. new byte[14]];

	[TestMethod]
	[DataRow( 8, 1, false )]
	[DataRow( 16, 1, false )]
	[DataRow( 24, 1, false )]
	[DataRow( 32, 1, false )]
	[DataRow( 24, 1, true )]
	[DataRow( 32, 3, false )]
	[DataRow( 32, 3, true )]
	[DataRow( 64, 3, false )]
	public void ReadsEveryKindOfSample( int bits, int format, bool extensible )
	{
		var data = bits switch
		{
			_ when format != 3 => SoundFiles.Whole( sound, bits / 8 ),
			32 => [.. sound.SelectMany( SoundFiles.Bytes )],
			_ => [.. sound.SelectMany( x => SoundFiles.Bytes( (double)x ) )],
		};
		var file = extensible ? SoundFiles.Wav( data, Rate, 2, bits, 0xfffe, Extensible( bits, format ) ) : SoundFiles.Wav( data, Rate, 2, bits, format );

		var read = SoundSource.Read( file, ".wav" );
		Assert.AreEqual( (Rate, 2, 1000), (read.Rate, read.Channels, read.Frames) );
		var step = format == 3 ? 0 : Math.ScaleB( 1, 1 - bits );
		foreach ( var (expected, actual) in sound.Zip( read.Decode() ) ) Assert.AreEqual( expected, actual, step / 2 + 1e-7 );
	}

	[TestMethod]
	public void SkipsWhatIsNotSamples()
	{
		byte[] chunks = [.. SoundFiles.Chunk( "LIST", new byte[13] ), .. SoundFiles.Chunk( "cue ", new byte[28] ), .. SoundFiles.Chunk( "smpl", new byte[60] )];
		byte[] file = [.. SoundFiles.Wav( SoundFiles.Whole( sound, 2 ), Rate, 2, 16, chunks: chunks ), .. SoundFiles.Chunk( "id3 ", new byte[50] )];
		Assert.IsTrue( SoundSource.Read( file, "wav" ).Decode().AsSpan().SequenceEqual( SoundSource.Read( SoundFiles.Wav( sound, Rate, 2 ), "wav" ).Decode() ) );
	}

	[TestMethod]
	public void SamplesCanBeInManyParts()
	{
		const int Parts = 50_000;
		var data = SoundFiles.Whole( SoundFiles.Noise( Parts ), 2 );
		byte[] whole = SoundFiles.Wav( [], Rate, 1, 16 ), body = [.. data.Chunk( 2 ).SelectMany( x => SoundFiles.Chunk( "data", x ) )];
		byte[] file = [.. whole, .. body];
		var before = GC.GetAllocatedBytesForCurrentThread();
		var read = SoundSource.Read( file, "wav" );
		SoundFiles.Below( file.Length * 10, GC.GetAllocatedBytesForCurrentThread() - before, "They're copied over and over" );
		Assert.IsTrue( SoundSource.Read( SoundFiles.Wav( data, Rate, 1, 16 ), "wav" ).Decode().AsSpan().SequenceEqual( read.Decode() ) );
	}

	[TestMethod]
	public void ReadsAsFarAsAShortFileGoes()
	{
		var file = SoundFiles.Wav( sound, Rate, 2 );
		Assert.AreEqual( 989, SoundSource.Read( file[..^42], "wav" ).Frames, "Half a sample isn't one" );
	}

	/// <summary>Blocks of ADPCM that each start at a level and go up by the least they can.</summary>
	static byte[] Adpcm( int channels, int blocks, byte codes )
	{
		var block = new List<byte>();
		for ( var i = 0; i < channels; i++ ) block.Add( 0 );
		for ( var i = 0; i < channels; i++ ) block.AddRange( SoundFiles.Bytes( (short)16 ) );
		for ( var i = 0; i < channels; i++ ) block.AddRange( SoundFiles.Bytes( (short)(1000 * (i + 1)) ) );
		for ( var i = 0; i < channels; i++ ) block.AddRange( SoundFiles.Bytes( (short)(900 * (i + 1)) ) );
		for ( var i = 0; i < 10 * channels; i++ ) block.Add( codes );

		// The first predictor repeats the last sample, and the second goes on in a line
		byte[] more = [.. SoundFiles.Bytes( (short)22 ), .. SoundFiles.Bytes( (short)2 ), .. new short[] { 256, 0, 512, -256 }.SelectMany( SoundFiles.Bytes )];
		return SoundFiles.Wav( [.. Enumerable.Repeat( block, blocks ).SelectMany( x => x )], Rate, channels, 4, 2, more, block.Count );
	}

	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 2 )]
	public void ReadsAdpcm( int channels )
	{
		var read = SoundSource.Read( Adpcm( channels, 3, 0x11 ), "wav" );
		Assert.AreEqual( 66, read.Frames );
		Assert.AreEqual( SoundEncoding.Adpcm, read.Original.Encoding );
		Assert.AreEqual( 17 * channels, read.Original.Data.Length / 3 );

		var samples = read.Decode();
		for ( var channel = 0; channel < channels; channel++ )
		{
			// A block has its second sample first, and a step stays 16 when changes are small
			int[] expected = [900 * (channel + 1), 1000 * (channel + 1), 1000 * (channel + 1) + 16, 1000 * (channel + 1) + 32];
			for ( var i = 0; i < expected.Length; i++ ) Assert.AreEqual( expected[i] / 32768f, samples[(22 + i) * channels + channel] );
		}
	}

	static IEnumerable<object[]> Damaged =>
	[
		["nothing", Array.Empty<byte>()],
		["text", "This isn't a sound at all"u8.ToArray()],
		["no format", (byte[])[.. "RIFF"u8, .. new byte[4], .. "WAVE"u8, .. SoundFiles.Chunk( "data", new byte[100] )]],
		["no samples", SoundFiles.Wav( [], Rate, 1, 16 )],
		["no channels", SoundFiles.Wav( new byte[100], Rate, 0, 16, align: 2 )],
		["no rate", SoundFiles.Wav( new byte[100], 0, 1, 16 )],
		["9 channels", SoundFiles.Wav( new byte[180], Rate, 9, 16 )],
		["mu-law", SoundFiles.Wav( new byte[100], Rate, 1, 8, 7 )],
		["ADPCM without predictors", SoundFiles.Wav( new byte[100], Rate, 1, 4, 2, align: 100 )],
		["ADPCM with a predictor it hasn't got", Broken( Adpcm( 2, 1, 0 ), 34, 5 )],
	];

	static byte[] Broken( byte[] file, int fromEnd, byte value )
	{
		file[^fromEnd] = value;
		return file;
	}

	[TestMethod]
	[DynamicData( nameof( Damaged ) )]
	public void SaysWhatIsWrong( string name, byte[] file )
	{
		var exception = Assert.ThrowsException<CompileException>( () => SoundSource.Read( file, "wav" ), name );
		Assert.AreNotEqual( "", exception.Message );
	}
}
