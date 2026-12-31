using Borealis.Source2.Sounds;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Sounds;

namespace TestAssetCompiler;

[TestClass]
public class VorbisTest
{
	const int Rate = 32000;
	const int ShortBlock = 256, LongBlock = 1024;

	/// <summary>In place of a line: a floor with nothing on it, or not even that.</summary>
	const int Nothing = -1, Silent = -2;

	/// <summary>Values in a part of a residue.</summary>
	const int PartSize = 32;

	/// <summary>Vorbis's own way to write a number with a fraction.</summary>
	static long Pack( int value ) => (value < 0 ? 1L << 31 : 0) | 788L << 21 | (long)Math.Abs( value );

	static byte[] Header( int channels, int rate = Rate ) => new BitWriter( true ).Put( "\u0001vorbis"u8 )
		.Put( 0, 32 ).Put( channels, 8 ).Put( rate, 32 ).Put( 0, 96 ).Put( 8, 4 ).Put( 10, 4 ).Put( 1, 8 ).ToArray();

	static readonly byte[] notes = [.. "\u0003vorbis"u8, .. new byte[8], 1];

	/// <summary>Two sizes of block, floors that are lines, and residues of ones.</summary>
	/// <param name="paired">The second channel is stored as how it differs from the first.</param>
	static byte[] Setup( int channels, bool paired )
	{
		var bits = new BitWriter( true ).Put( "\u0005vorbis"u8 ).Put( 1, 8 );

		// A book for which kind a part is, and one for nothing, 1 and -1
		bits.Put( 0x564342, 24 ).Put( 1, 16 ).Put( 2, 24 ).Put( 0, 2 ).Put( 0, 5 ).Put( 0, 5 ).Put( 0, 4 );
		bits.Put( 0x564342, 24 ).Put( 1, 16 ).Put( 3, 24 ).Put( 0, 2 ).Put( 0, 5 ).Put( 1, 5 ).Put( 1, 5 );
		bits.Put( 1, 4 ).Put( Pack( -1 ), 32 ).Put( Pack( 1 ), 32 ).Put( 1, 4 ).Put( 0, 1 ).Put( 1, 2 ).Put( 2, 2 ).Put( 0, 2 );
		bits.Put( 0, 6 ).Put( 0, 16 );

		foreach ( var size in new[] { ShortBlock, LongBlock } )
		{
			if ( size == ShortBlock ) bits.Put( 1, 6 );
			bits.Put( 1, 16 ).Put( 0, 5 ).Put( 0, 2 ).Put( size == ShortBlock ? 7 : 9, 4 );
		}
		bits.Put( 1, 6 );
		foreach ( var size in new[] { ShortBlock, LongBlock } )
		{
			bits.Put( 1, 16 ).Put( 0, 24 ).Put( size / 2, 24 ).Put( PartSize - 1, 24 ).Put( 1, 6 ).Put( 0, 8 ).Put( 0, 4 ).Put( 1, 4 ).Put( 1, 8 );
		}
		bits.Put( 1, 6 );
		for ( var i = 0; i < 2; i++ )
		{
			bits.Put( 0, 16 ).Put( 0, 1 ).Put( paired ? 1 : 0, 1 );
			if ( paired ) bits.Put( 0, 8 ).Put( 0, 1 ).Put( 1, 1 );
			bits.Put( 0, 2 ).Put( 0, 8 ).Put( i, 8 ).Put( i, 8 );
		}
		return bits.Put( 1, 6 ).Put( 0, 33 ).Put( 0, 8 ).Put( 1, 33 ).Put( 1, 8 ).Put( 1, 1 ).ToArray();
	}

	/// <summary>A block with one line of its spectrum set in each channel, or silence.</summary>
	/// <param name="height">How high the floor is, up to 255.</param>
	static byte[] Block( bool isLong, bool longBefore, bool longAfter, int height, bool negative, params int[] lines )
	{
		var bits = new BitWriter( true ).Put( 0, 1 ).Put( isLong ? 1 : 0, 1 );
		if ( isLong ) bits.Put( longBefore ? 1 : 0, 1 ).Put( longAfter ? 1 : 0, 1 );
		foreach ( var line in lines )
		{
			bits.Put( line == Silent ? 0 : 1, 1 );
			if ( line != Silent ) bits.Put( height, 8 ).Put( height, 8 );
		}
		for ( var part = 0; part < (isLong ? LongBlock : ShortBlock) / 2 / PartSize; part++ )
		{
			foreach ( var line in lines.Where( x => x != Silent ) ) bits.Put( line >= 0 && line / PartSize == part ? 1 : 0, 1 );
			foreach ( var line in lines.Where( x => x >= 0 && x / PartSize == part ) )
			{
				// Codes are 0, 10 and 11, with their first bit first
				for ( var i = 0; i < PartSize; i++ ) bits.Put( i == line % PartSize ? negative ? 3 : 1 : 0, i == line % PartSize ? 2 : 1 );
			}
		}
		return bits.ToArray();
	}

	static byte[] File( int channels, bool paired, IEnumerable<byte[]> blocks, Func<int, long> position, int serial = 1, int rate = Rate ) =>
		SoundFiles.Ogg( [Header( channels, rate ), notes, Setup( channels, paired ), .. blocks], i => i < 3 ? 0 : position( i - 3 ), serial );

	/// <summary>A tone in long blocks, whose samples come out half a block at a time.</summary>
	/// <param name="turning">Each block is a quarter turn on from the last, as in a steady tone.</param>
	static byte[] Tone( int count, int[] lines, bool paired = false, bool turning = true, int cut = 0, int serial = 1, int rate = Rate ) =>
		File( lines.Length, paired, Enumerable.Range( 0, count ).Select( x => Block( true, true, true, 200, turning && (x & 2) != 0, lines ) ), x => x * LongBlock / 2 - (x == count - 1 ? cut : 0), serial, rate );

	static double Frequency( int line, int block ) => (line + .5) * Rate / block;

	[TestMethod]
	[DataRow( 5 )]
	[DataRow( 100 )]
	[DataRow( 400 )]
	public void PlaysTones( int line )
	{
		var read = SoundSource.Read( Tone( 20, [line], cut: 12 ), "ogg" );
		Assert.AreEqual( (Rate, 1, 19 * LongBlock / 2 - 12), (read.Rate, read.Channels, read.Frames) );

		// A step of the floor is 140 / 256 dB. Blocks a quarter turn apart fade into each other, which leaves this much
		var decoded = read.Decode();
		var expected = .8516 * Math.Pow( 10, -140.0 * (255 - 200) / 256 / 20 );
		var level = SoundFiles.Level( decoded, Frequency( line, LongBlock ), Rate );
		Assert.AreEqual( expected, level, expected * .01 );
		for ( var other = 1; other < LongBlock / 2; other += 13 )
		{
			if ( Math.Abs( other - line ) > 4 ) SoundFiles.Below( level / 20, SoundFiles.Level( decoded, Frequency( other, LongBlock ), Rate ), $"Line {other}" );
		}
	}

	[TestMethod]
	public void PairsChannels()
	{
		// Both are 1 when they don't differ, and the second is nothing when it differs by all of it
		var same = SoundSource.Read( Tone( 6, [50, Nothing], paired: true, turning: false ), "ogg" ).Decode();
		var one = SoundSource.Read( Tone( 6, [50, 50], paired: true, turning: false ), "ogg" ).Decode();
		var apart = SoundSource.Read( Tone( 6, [50, 50], turning: false ), "ogg" ).Decode();
		for ( var i = 0; i < same.Length; i += 2 )
		{
			Assert.AreEqual( apart[i], apart[i + 1] );
			Assert.AreEqual( apart[i], same[i], 1e-6 );
			Assert.AreEqual( 0, one[i + 1], 1e-6 );
			Assert.AreEqual( apart[i], one[i], 1e-6 );
		}
	}

	[TestMethod]
	public void ChannelsCanBeSilent()
	{
		var decoded = SoundSource.Read( Tone( 6, [Silent, 50] ), "ogg" ).Decode();
		Assert.AreEqual( 0, SoundFiles.Level( decoded, Frequency( 50, LongBlock ), Rate, 2 ) );
		SoundFiles.Above( .01, SoundFiles.Level( decoded, Frequency( 50, LongBlock ), Rate, 2, 1 ) );
	}

	[TestMethod]
	public void JoinsBlocksOfBothSizes()
	{
		bool[] sizes = [true, true, false, false, false, true, false, true, true];
		var position = 0L;
		var positions = new List<long>();
		for ( var i = 0; i < sizes.Length; i++ )
		{
			if ( i > 0 ) position += ((sizes[i] ? LongBlock : ShortBlock) + (sizes[i - 1] ? LongBlock : ShortBlock)) / 4;
			positions.Add( position );
		}

		// The lowest line of both is much the same tone
		var blocks = sizes.Index().Select( x => Block( x.Item, x.Index == 0 || sizes[x.Index - 1], x.Index == sizes.Length - 1 || sizes[x.Index + 1], 200, false, x.Item ? 2 : 0 ) );
		var read = SoundSource.Read( File( 1, false, blocks, x => positions[x] ), "ogg" );
		Assert.AreEqual( position, read.Frames );
		var decoded = read.Decode();
		Assert.AreEqual( read.Frames, decoded.Length );
		var jump = decoded.Zip( decoded.Skip( 1 ), ( a, b ) => Math.Abs( a - b ) ).Max();
		SoundFiles.Below( decoded.Max( Math.Abs ) / 10, jump );
	}

	[TestMethod]
	public void KeepsAFileThatTheRuntimeCanPlay()
	{
		var file = Tone( 10, [50] );
		var read = SoundSource.Read( file, "ogg" );
		Assert.AreEqual( SoundEncoding.Vorbis, read.Original.Encoding );
		Assert.IsTrue( read.Original.Data.Span.SequenceEqual( file ) );
		Assert.AreEqual( read.Frames, read.Original.Frames );

		// One with a page that doesn't add up is played by what's left
		file[^10] ^= 1;
		Assert.IsNull( SoundSource.Read( file, "ogg" ).Original );
	}

	[TestMethod]
	public void PlaysSoundsOneAfterAnother()
	{
		var one = Tone( 10, [50] );
		var alone = SoundSource.Read( one, "ogg" ).Decode();
		var read = SoundSource.Read( [.. one, .. Tone( 10, [50], serial: 2 )], "ogg" );
		Assert.IsNotNull( read.Original );
		Assert.IsTrue( read.Decode().AsSpan().SequenceEqual( [.. alone, .. alone] ) );

		Assert.ThrowsException<CompileException>( () => SoundSource.Read( [.. one, .. Tone( 10, [50], serial: 2, rate: 44100 )], "ogg" ) );
	}

	[TestMethod]
	public void SaysWhatIsWrong()
	{
		var block = Block( true, true, true, 200, false, 5 );
		var setup = Setup( 1, false );
		byte[][] all =
		[
			new byte[500],
			SoundFiles.Ogg( ["fishead\0"u8.ToArray(), new byte[50]], _ => 0 ),
			SoundFiles.Ogg( [Header( 1 ), notes], _ => 0 ),
			SoundFiles.Ogg( [Header( 0 ), notes, setup, block, block], _ => 0 ),
			SoundFiles.Ogg( [Header( 1 ), notes, setup[..60], block, block], _ => 0 ),
			SoundFiles.Ogg( [Header( 1 ), notes, [.. setup[..8], .. new byte[200]], block, block], _ => 0 ),
			SoundFiles.Ogg( [Header( 1 ), notes, setup, block], i => 0 ),
		];
		foreach ( var (i, file) in all.Index() ) Assert.ThrowsException<CompileException>( () => SoundSource.Read( file, "ogg" ), $"File {i}" );
	}

	[TestMethod]
	public void DamageDoesNotBreakIt()
	{
		var random = new Random( 1 );
		for ( var i = 0; i < 300; i++ )
		{
			byte[][] packets = [Header( 2 ), notes, Setup( 2, true ), .. Enumerable.Range( 0, 5 ).Select( x => Block( x != 2, x != 3, x != 1, 200, false, 5, 90 ) )];
			for ( var j = random.Next( 4 ); j >= 0; j-- )
			{
				var packet = packets[random.Next( 2, packets.Length )];
				packet[random.Next( packet.Length )] = (byte)random.Next( 256 );
			}
			try
			{
				var decoded = SoundSource.Read( SoundFiles.Ogg( packets, x => Math.Max( 0, x - 3 ) * 400 ), "ogg" ).Decode();
				Assert.IsTrue( decoded.All( float.IsFinite ) );
			}
			catch ( CompileException )
			{
				// It may well not be a sound any more
			}
		}
	}
}
