using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace TestAssetCompiler;

/// <summary>Makes small sound files, and says what's in decoded ones.</summary>
static class SoundFiles
{
	/// <summary>A tone, a quarter turn further on in each channel.</summary>
	public static float[] Tone( double frequency, int rate, int frames, int channels = 1, double level = .5 )
	{
		var samples = new float[frames * channels];
		for ( var i = 0; i < samples.Length; i++ ) samples[i] = (float)(level * Math.Sin( Math.Tau * (frequency * (i / channels) / rate + .25 * (i % channels)) ));
		return samples;
	}

	public static float[] Noise( int count, float level = .5f )
	{
		var random = new Random( 1 );
		return [.. Enumerable.Range( 0, count ).Select( _ => (random.NextSingle() * 2 - 1) * level )];
	}

	/// <summary>Whole samples of 1 to 4 bytes. Those of 1 byte have 128 as silence.</summary>
	public static byte[] Whole( float[] samples, int size )
	{
		var data = new byte[samples.Length * size];
		var scale = Math.ScaleB( 1, size * 8 - 1 );
		for ( var i = 0; i < samples.Length; i++ )
		{
			var value = (long)Math.Clamp( Math.Round( samples[i] * scale ), -scale, scale - 1 ) + (size == 1 ? 128 : 0);
			for ( var j = 0; j < size; j++ ) data[i * size + j] = (byte)(value >> j * 8);
		}
		return data;
	}

	public static byte[] Wav( float[] samples, int rate, int channels = 1 ) => Wav( Whole( samples, 2 ), rate, channels, 16 );

	/// <param name="more">The rest of the format chunk, after its size.</param>
	/// <param name="chunks">What comes before the samples.</param>
	public static byte[] Wav( byte[] data, int rate, int channels, int bits, int format = 1, byte[] more = null, int align = 0, byte[] chunks = null )
	{
		if ( align == 0 ) align = channels * bits / 8;
		byte[] fields = [.. Bytes( (short)format ), .. Bytes( (short)channels ), .. Bytes( rate ), .. Bytes( rate * align ), .. Bytes( (short)align ), .. Bytes( (short)bits )];
		if ( more is not null ) fields = [.. fields, .. Bytes( (short)more.Length ), .. more];
		byte[] body = [.. "WAVE"u8, .. Chunk( "fmt ", fields ), .. chunks ?? [], .. Chunk( "data", data )];
		return [.. "RIFF"u8, .. Bytes( body.Length ), .. body];
	}

	public static byte[] Chunk( string name, byte[] data ) =>
		[.. name.Select( x => (byte)x ), .. Bytes( data.Length ), .. data, .. new byte[data.Length & 1]];

	public static byte[] Bytes<T>( T value ) where T : unmanaged => MemoryMarshal.AsBytes( new ReadOnlySpan<T>( ref value ) ).ToArray();

	/// <summary>An Ogg file with a packet on each page.</summary>
	/// <param name="position">How many samples there are up to the end of a packet.</param>
	public static byte[] Ogg( IReadOnlyList<byte[]> packets, Func<int, long> position, int serial = 1 )
	{
		var file = new List<byte>();
		for ( var i = 0; i < packets.Count; i++ )
		{
			var packet = packets[i];
			var kind = i == 0 ? 2 : i == packets.Count - 1 ? 4 : 0;
			byte[] sizes = [.. Enumerable.Repeat( (byte)255, packet.Length / 255 ), (byte)(packet.Length % 255)];
			byte[] page = [.. "OggS"u8, 0, (byte)kind, .. Bytes( position( i ) ), .. Bytes( serial ), .. Bytes( i ), .. new byte[4], (byte)sizes.Length, .. sizes, .. packet];
			BinaryPrimitives.WriteUInt32LittleEndian( page.AsSpan( 22 ), Check( page ) );
			file.AddRange( page );
		}
		return [.. file];
	}

	static uint Check( byte[] page )
	{
		var check = 0u;
		foreach ( var value in page )
		{
			check ^= (uint)value << 24;
			for ( var bit = 0; bit < 8; bit++ ) check = check << 1 ^ ((check & 0x80000000) != 0 ? 0x04c11db7u : 0);
		}
		return check;
	}

	/// <summary>How loud a tone in a channel is.</summary>
	public static double Level( ReadOnlySpan<float> samples, double frequency, int rate, int channels = 1, int channel = 0 )
	{
		var frames = samples.Length / channels;
		var (real, imaginary, total) = (0.0, 0.0, 0.0);
		for ( var i = 0; i < frames; i++ )
		{
			var weight = 1 - Math.Cos( Math.Tau * (i + .5) / frames );
			var (sin, cos) = Math.SinCos( Math.Tau * frequency * i / rate );
			real += weight * cos * samples[i * channels + channel];
			imaginary += weight * sin * samples[i * channels + channel];
			total += weight;
		}
		return 2 * Math.Sqrt( real * real + imaginary * imaginary ) / total;
	}

	public static void Above( double least, double value, string message = null ) => Assert.IsTrue( value > least, $"{value} isn't above {least}. {message}" );

	public static void Below( double most, double value, string message = null ) => Assert.IsTrue( value < most, $"{value} isn't below {most}. {message}" );

	/// <summary>How far below a sound the difference from another is, in dB.</summary>
	public static double Closeness( ReadOnlySpan<float> expected, ReadOnlySpan<float> actual )
	{
		Assert.AreEqual( expected.Length, actual.Length );
		var (sound, difference) = (0.0, 0.0);
		for ( var i = 0; i < expected.Length; i++ )
		{
			sound += (double)expected[i] * expected[i];
			difference += ((double)expected[i] - actual[i]) * ((double)expected[i] - actual[i]);
		}
		return 10 * Math.Log10( sound / Math.Max( difference, 1e-30 ) );
	}
}

/// <summary>Writes numbers of any number of bits.</summary>
/// <param name="lowFirst">Bytes are filled from their lowest bit, with the lowest bits of numbers first.</param>
sealed class BitWriter( bool lowFirst = false )
{
	readonly List<byte> data = [];

	public int Length { get; private set; }

	public BitWriter Put( long value, int bits )
	{
		for ( var i = 0; i < bits; i++, Length++ )
		{
			if ( Length % 8 == 0 ) data.Add( 0 );
			var bit = value >> (lowFirst ? i : bits - 1 - i) & 1;
			data[^1] |= (byte)(bit << (lowFirst ? Length % 8 : 7 - Length % 8));
		}
		return this;
	}

	public BitWriter Put( ReadOnlySpan<byte> bytes )
	{
		foreach ( var value in bytes ) Put( value, 8 );
		return this;
	}

	public byte[] ToArray() => [.. data];
}
