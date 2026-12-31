using System.Numerics;

namespace Sandbox.AssetCompiler.Sounds.Flac;

/// <summary>What a frame starts with.</summary>
/// <param name="Size">Bytes of it.</param>
/// <param name="Samples">Samples in each channel.</param>
/// <param name="Bits">Bits in a sample, or 0 if it's what the file says.</param>
readonly record struct FlacHeader( int Size, int Samples, int Bits, int Channels, FlacStereo Stereo )
{
	static readonly byte[] Checks = MakeChecks();

	static byte[] MakeChecks()
	{
		var checks = new byte[256];
		for ( var i = 0; i < 256; i++ )
		{
			var check = i;
			for ( var bit = 0; bit < 8; bit++ ) check = check << 1 ^ ((check & 0x80) != 0 ? 0x107 : 0);
			checks[i] = (byte)check;
		}
		return checks;
	}

	public static bool TryRead( ReadOnlySpan<byte> data, out FlacHeader header )
	{
		header = default;
		if ( data.Length < 6 || data[0] != 0xff || (data[1] & 0xfe) != 0xf8 ) return false;
		var (samples, rate) = (data[2] >> 4, data[2] & 15);
		var (channels, bits) = (data[3] >> 4, data[3] >> 1 & 7);
		if ( samples == 0 || rate == 15 || channels > 10 || bits == 3 || (data[3] & 1) != 0 ) return false;

		// Which frame it is has more bytes the higher it is
		var more = BitOperations.LeadingZeroCount( ~((uint)data[4] << 24) );
		if ( more is 1 or 8 ) return false;
		var at = 4 + Math.Max( 1, more );

		// Then what's too rare to have a code
		var samplesAt = at;
		if ( samples is 6 or 7 ) at += samples - 5;
		if ( rate >= 12 ) at += rate == 12 ? 1 : 2;
		if ( at >= data.Length ) return false;
		byte check = 0;
		foreach ( var value in data[..at] ) check = Checks[check ^ value];
		if ( check != data[at] ) return false;

		var count = samples switch
		{
			1 => 192,
			< 6 => 576 << (samples - 2),
			6 => data[samplesAt] + 1,
			7 => (data[samplesAt] << 8 | data[samplesAt + 1]) + 1,
			_ => 256 << (samples - 8),
		};
		var size = bits switch { 0 => 0, 1 => 8, 2 => 12, 4 => 16, 5 => 20, 6 => 24, _ => 32 };
		header = new FlacHeader( at + 1, count, size, channels < 8 ? channels + 1 : 2, channels < 8 ? FlacStereo.Separate : (FlacStereo)(channels - 7) );
		return true;
	}
}

/// <summary>What two channels are stored as.</summary>
enum FlacStereo { Separate, LeftSide, SideRight, MidSide }

/// <summary>Decodes a frame, which doesn't depend on any other.</summary>
static class FlacFrame
{
	const int MostOrder = 32;

	/// <summary>Decodes a frame with samples of <paramref name="bits"/> bits. Returns false if it's damaged.</summary>
	/// <param name="size">The bytes it takes, up to its check.</param>
	public static bool TryDecode( ReadOnlySpan<byte> frame, FlacHeader header, int bits, long[][] samples, out int size )
	{
		size = 0;
		var reader = new BitReader( frame ) { Position = header.Size * 8 };
		for ( var i = 0; i < header.Channels; i++ )
		{
			// The difference of two channels takes a bit more
			var isSide = header.Stereo == FlacStereo.SideRight ? i == 0 : header.Stereo != FlacStereo.Separate && i == 1;
			if ( !TryReadChannel( ref reader, bits + (isSide ? 1 : 0), samples[i].AsSpan( 0, header.Samples ) ) ) return false;
		}
		Join( header.Stereo, samples[0].AsSpan( 0, header.Samples ), samples[Math.Min( 1, header.Channels - 1 )] );
		size = (reader.Position + 7) / 8;
		return true;
	}

	static void Join( FlacStereo stereo, Span<long> one, Span<long> other )
	{
		switch ( stereo )
		{
			case FlacStereo.LeftSide:
				for ( var i = 0; i < one.Length; i++ ) other[i] = one[i] - other[i];
				break;
			case FlacStereo.SideRight:
				for ( var i = 0; i < one.Length; i++ ) one[i] += other[i];
				break;
			case FlacStereo.MidSide:
				for ( var i = 0; i < one.Length; i++ )
				{
					// The sum's lowest bit isn't stored, but is the same as the difference's
					var sum = one[i] << 1 | other[i] & 1;
					(one[i], other[i]) = (sum + other[i] >> 1, sum - other[i] >> 1);
				}
				break;
		}
	}

	static bool TryReadChannel( ref BitReader reader, int bits, Span<long> samples )
	{
		if ( reader.Read( 1 ) != 0 ) return false;
		var kind = reader.Read( 6 );
		var shift = reader.Read( 1 ) != 0 ? ReadZeros( ref reader ) + 1 : 0;
		bits -= shift;
		if ( bits <= 0 ) return false;
		switch ( kind )
		{
			case 0:
				samples.Fill( reader.ReadSigned( bits ) );
				break;
			case 1:
				foreach ( ref var sample in samples ) sample = reader.ReadSigned( bits );
				break;
			case >= 8 and <= 12:
				if ( !TryReadPredicted( ref reader, bits, kind - 8, false, samples ) ) return false;
				break;
			case >= 32:
				if ( !TryReadPredicted( ref reader, bits, kind - 31, true, samples ) ) return false;
				break;
			default:
				return false;
		}
		if ( shift > 0 ) foreach ( ref var sample in samples ) sample <<= shift;
		return reader.Position <= reader.Length;
	}

	/// <summary>Reads samples stored as how they differ from what the ones before predict.</summary>
	static bool TryReadPredicted( ref BitReader reader, int bits, int order, bool isStored, Span<long> samples )
	{
		if ( order > samples.Length ) return false;
		foreach ( ref var sample in samples[..order] ) sample = reader.ReadSigned( bits );

		// How much each of the last samples counts, from the oldest
		Span<long> weights = stackalloc long[MostOrder];
		weights = weights[..order];
		var shift = 0;
		if ( isStored )
		{
			var size = reader.Read( 4 ) + 1;
			shift = (int)reader.ReadSigned( 5 );
			if ( size == 16 || shift < 0 ) return false;
			for ( var i = order - 1; i >= 0; i-- ) weights[i] = reader.ReadSigned( size );
		}
		else
		{
			ReadOnlySpan<long> all = [1, -1, 2, 1, -3, 3, -1, 4, -6, 4];
			if ( order > 0 ) all.Slice( order * (order - 1) / 2, order ).CopyTo( weights );
		}
		if ( !TryReadDifferences( ref reader, order, samples ) ) return false;
		for ( var i = order; i < samples.Length; i++ )
		{
			var sum = 0L;
			var before = samples.Slice( i - order, order );
			for ( var j = 0; j < weights.Length; j++ ) sum += weights[j] * before[j];
			samples[i] += sum >> shift;
		}
		return true;
	}

	static bool TryReadDifferences( ref BitReader reader, int order, Span<long> samples )
	{
		var method = reader.Read( 2 );
		if ( method > 1 ) return false;
		var sizeBits = 4 + method;
		var parts = reader.Read( 4 );
		var count = samples.Length >> parts;
		if ( count << parts != samples.Length || count < order ) return false;
		for ( var part = 0; part < 1 << parts; part++ )
		{
			var values = samples.Slice( part * count, count );
			if ( part == 0 ) values = values[order..];
			var size = reader.Read( sizeBits );
			if ( size == (1 << sizeBits) - 1 )
			{
				size = reader.Read( 5 );
				foreach ( ref var value in values ) value = reader.ReadSigned( size );
			}
			else
			{
				foreach ( ref var value in values )
				{
					// Zeros say how many times 2 to the size it is, and even and odd are positive and negative
					var next = reader.Peek();
					var zeros = BitOperations.LeadingZeroCount( next );
					ulong code;
					if ( zeros + 1 + size <= 56 )
					{
						code = (ulong)zeros << size | (size == 0 ? 0 : next << (zeros + 1) >> (64 - size));
						reader.Position += zeros + 1 + size;
					}
					else
					{
						code = (ulong)ReadZeros( ref reader ) << size;
						code |= (uint)reader.Read( size );
					}
					value = (long)(code >> 1) ^ -(long)(code & 1);
				}
			}
			if ( reader.Position > reader.Length ) return false;
		}
		return true;
	}

	/// <summary>How many zeros there are up to a one, which is skipped too.</summary>
	static int ReadZeros( ref BitReader reader )
	{
		var count = 0;
		while ( reader.Position < reader.Length )
		{
			var zeros = Math.Min( 56, BitOperations.LeadingZeroCount( reader.Peek() ) );
			count += zeros;
			reader.Position += zeros;
			if ( zeros == 56 ) continue;
			reader.Position++;
			break;
		}
		return count;
	}
}
