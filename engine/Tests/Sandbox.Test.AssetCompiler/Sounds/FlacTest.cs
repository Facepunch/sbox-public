using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Sounds;

namespace TestAssetCompiler;

[TestClass]
public class FlacTest
{
	const int BlockSize = 576;

	/// <summary>Writes one channel of a frame.</summary>
	delegate void Channel( BitWriter bits, int[] samples, int size );

	static void Constant( BitWriter bits, int[] samples, int size ) => bits.Put( 0, 8 ).Put( samples[0], size );

	static void Verbatim( BitWriter bits, int[] samples, int size )
	{
		bits.Put( 1 << 1, 8 );
		foreach ( var sample in samples ) bits.Put( sample, size );
	}

	/// <summary>Has samples that are all multiples of 8.</summary>
	static void Wasted( BitWriter bits, int[] samples, int size )
	{
		bits.Put( 1 << 1 | 1, 8 ).Put( 1, 3 );
		foreach ( var sample in samples ) bits.Put( sample >> 3, size - 3 );
	}

	/// <summary>Has how far samples are from a sum of those before them.</summary>
	/// <param name="factors">What to multiply the last ones by, latest first.</param>
	/// <param name="known">It's one of the sums that have a number.</param>
	/// <param name="plain">Every other part has its numbers as they are.</param>
	static Channel Predicted( int[] factors, bool known, bool plain = false ) => ( bits, samples, size ) =>
	{
		const int Precision = 5, Shift = 2, Parts = 8;
		bits.Put( known ? 8 + factors.Length << 1 : 31 + factors.Length << 1, 8 );
		foreach ( var sample in samples[..factors.Length] ) bits.Put( sample, size );
		if ( !known )
		{
			bits.Put( Precision - 1, 4 ).Put( Shift, 5 );
			foreach ( var factor in factors ) bits.Put( factor, Precision );
		}

		// The rest is in parts, whose numbers have a different size each. Larger ones need more room for that
		var wide = size > 16;
		bits.Put( wide ? 1 : 0, 2 ).Put( 3, 4 );
		for ( var part = 0; part < Parts; part++ )
		{
			var left = new List<long>();
			for ( var i = Math.Max( factors.Length, part * samples.Length / Parts ); i < (part + 1) * samples.Length / Parts; i++ )
			{
				var sum = 0L;
				for ( var j = 0; j < factors.Length; j++ ) sum += (long)factors[j] * samples[i - 1 - j];
				left.Add( samples[i] - (known ? sum : sum >> Shift) );
			}

			if ( plain && part % 2 == 1 )
			{
				bits.Put( wide ? 31 : 15, wide ? 5 : 4 ).Put( 28, 5 );
				foreach ( var value in left ) bits.Put( value, 28 );
				continue;
			}
			var parameter = Math.Clamp( 64 - long.LeadingZeroCount( left.Max( Math.Abs ) ) - part % 4, 0, wide ? 30 : 14 );
			bits.Put( parameter, wide ? 5 : 4 );
			foreach ( var value in left )
			{
				var folded = value << 1 ^ value >> 63;
				bits.Put( 0, (int)(folded >> (int)parameter) ).Put( 1, 1 ).Put( folded, (int)parameter );
			}
		}
	};

	static readonly Dictionary<string, Channel> ways = new()
	{
		["verbatim"] = Verbatim,
		["wasted"] = Wasted,
		["fixed 0"] = Predicted( [], true ),
		["fixed 1"] = Predicted( [1], true ),
		["fixed 2"] = Predicted( [2, -1], true ),
		["fixed 3"] = Predicted( [3, -3, 1], true ),
		["fixed 4"] = Predicted( [4, -6, 4, -1], true, plain: true ),
		["linear 1"] = Predicted( [4], false ),
		["linear 3"] = Predicted( [9, -7, 1], false, plain: true ),
	};

	static int Check( byte[] data, int bits, int polynomial )
	{
		var check = 0;
		foreach ( var value in data )
		{
			check ^= value << bits - 8;
			for ( var i = 0; i < 8; i++ ) check = check << 1 ^ ((check >> bits - 1 & 1) != 0 ? polynomial : 0);
			check &= (1 << bits) - 1;
		}
		return check;
	}

	/// <param name="stereo">0 for channels as they are, or 8 to 10 for left and side, side and right, or middle and side.</param>
	static byte[] Frame( int number, int[][] channels, int bits, Channel way, int stereo = 0 )
	{
		var head = new BitWriter().Put( 0xfff8, 16 ).Put( 7, 4 ).Put( 0, 4 ).Put( stereo > 0 ? stereo : channels.Length - 1, 4 ).Put( 0, 4 ).Put( number, 8 ).Put( channels[0].Length - 1, 16 );
		head.Put( Check( head.ToArray(), 8, 0x107 ), 8 );
		if ( stereo > 0 )
		{
			var side = channels[0].Zip( channels[1], ( a, b ) => a - b ).ToArray();
			channels = stereo switch
			{
				8 => [channels[0], side],
				9 => [side, channels[1]],
				_ => [[.. channels[0].Zip( channels[1], ( a, b ) => a + b >> 1 )], side],
			};
		}
		for ( var i = 0; i < channels.Length; i++ ) way( head, channels[i], bits + (stereo is 8 or 10 && i == 1 || stereo == 9 && i == 0 ? 1 : 0) );
		var frame = head.ToArray();
		return [.. frame, .. new BitWriter().Put( Check( frame, 16, 0x18005 ), 16 ).ToArray()];
	}

	static byte[] Info( int rate, int channels, int bits, long samples ) =>
		new BitWriter().Put( BlockSize, 16 ).Put( BlockSize, 16 ).Put( 0, 48 ).Put( rate, 20 ).Put( channels - 1, 3 ).Put( bits - 1, 5 ).Put( samples, 36 ).Put( new byte[16] ).ToArray();

	static byte[] File( byte[] info, params byte[][] frames ) => [.. "fLaC"u8, 0, 0, 0, 34, .. info, 0x81, 0, 0, 5, .. new byte[5], .. frames.SelectMany( x => x )];

	/// <summary>Samples of channels, all multiples of 8.</summary>
	static int[][] Sound( int channels, int bits, int count = BlockSize ) =>
		[.. Enumerable.Range( 0, channels ).Select( x => SoundFiles.Tone( 300 + 70 * x, 32000, count, 1, .8 ).Select( y => (int)Math.ScaleB( y, bits - 1 ) & ~7 ).ToArray() )];

	static void Same( IEnumerable<int[]> blocks, int channels, int bits, float[] actual )
	{
		var expected = blocks.Chunk( channels ).SelectMany( x => Enumerable.Range( 0, x[0].Length ).SelectMany( i => x.Select( y => (float)Math.ScaleB( y[i], 1 - bits ) ) ) ).ToArray();
		Assert.IsTrue( expected.AsSpan().SequenceEqual( actual ) );
	}

	static IEnumerable<object[]> Ways => ways.Keys.SelectMany( x => new[] { 16, 24 }.Select( y => new object[] { x, y } ) );

	[TestMethod]
	[DynamicData( nameof( Ways ) )]
	public void ReadsEveryWayOfStoringAChannel( string way, int bits )
	{
		var sound = Sound( 1, bits );
		var read = SoundSource.Read( File( Info( 32000, 1, bits, 0 ), Frame( 0, sound, bits, ways[way] ), Frame( 1, sound, bits, ways[way] ) ), "flac" );
		Assert.AreEqual( (32000, 1, 2 * BlockSize), (read.Rate, read.Channels, read.Frames) );
		Same( [.. sound, .. sound], 1, bits, read.Decode() );
	}

	[TestMethod]
	[DataRow( 0, 2 )]
	[DataRow( 8, 2 )]
	[DataRow( 9, 2 )]
	[DataRow( 10, 2 )]
	[DataRow( 0, 6 )]
	public void ReadsChannels( int stereo, int channels )
	{
		var sound = Sound( channels, 16 );

		// Where the middle has lost half a step
		sound[1][5]++;
		var read = SoundSource.Read( File( Info( 44100, channels, 16, BlockSize ), Frame( 0, sound, 16, Verbatim, stereo ) ), "flac" );
		Assert.AreEqual( channels, read.Channels );
		Same( sound, channels, 16, read.Decode() );
	}

	[TestMethod]
	public void EndsWhereTheFileSays()
	{
		int[][] flat = [Enumerable.Repeat( -5, BlockSize ).ToArray()];
		int[][] rest = [Enumerable.Repeat( 9, 30 ).ToArray()];
		var read = SoundSource.Read( File( Info( 44100, 1, 16, BlockSize + 20 ), Frame( 0, flat, 16, Constant ), Frame( 1, rest, 16, Constant ) ), "flac" );
		Same( [flat[0], rest[0][..20]], 1, 16, read.Decode() );
		Assert.IsNull( read.Original, "The runtime can't play it" );
	}

	[TestMethod]
	public void ReadsFlacInOgg()
	{
		var sound = Sound( 1, 16 );
		byte[] head = [0x7f, .. "FLAC"u8, 1, 0, 0, 1, .. "fLaC"u8, 0, 0, 0, 34, .. Info( 44100, 1, 16, 0 )];
		var file = SoundFiles.Ogg( [head, [0x84, 0, 0, 0], Frame( 0, sound, 16, Verbatim ), Frame( 1, sound, 16, Verbatim )], i => Math.Max( 0, i - 1 ) * BlockSize );
		Same( [.. sound, .. sound], 1, 16, SoundSource.Read( file, "ogg" ).Decode() );
	}

	[TestMethod]
	public void LeavesOutDamagedFrames()
	{
		var sound = Sound( 1, 16 );
		var frames = Enumerable.Range( 0, 3 ).Select( x => Frame( x, sound, 16, Verbatim ) ).ToArray();
		frames[1][100] ^= 4;
		Same( [.. sound, .. sound], 1, 16, SoundSource.Read( File( Info( 44100, 1, 16, 0 ), frames ), "flac" ).Decode() );
	}

	/// <summary>Other programs put tags after a file's last frame, though that isn't a place for them.</summary>
	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 2 )]
	public void ReadsTheLastFrameOfAFileWithATag( int count )
	{
		var sound = Sound( 2, 16 );
		var frames = Enumerable.Range( 0, count ).Select( x => Frame( x, sound, 16, ways["linear 3"], 10 ) ).ToArray();
		byte[] file = [.. File( Info( 44100, 2, 16, 0 ), frames ), .. "TAG"u8, .. new byte[125]];
		Same( Enumerable.Repeat( sound, count ).SelectMany( x => x ), 2, 16, SoundSource.Read( file, "flac" ).Decode() );
	}

	[TestMethod]
	public void SaysWhatIsWrong()
	{
		var good = File( Info( 44100, 1, 16, 0 ), Frame( 0, Sound( 1, 16 ), 16, Verbatim ) );
		byte[][] all = [new byte[100], good[..20], File( Info( 44100, 1, 16, 0 ) ), File( Info( 0, 1, 16, 0 ), Frame( 0, Sound( 1, 16 ), 16, Verbatim ) )];
		foreach ( var (i, file) in all.Index() ) Assert.ThrowsException<CompileException>( () => SoundSource.Read( file, "flac" ), $"File {i}" );
	}
}
