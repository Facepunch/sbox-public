namespace Sandbox.AssetCompiler.Sounds.Opus;

enum OpusMode { Silk, Hybrid, Celt }

/// <summary>A packet's first byte says how its frames are coded, and the next ones where each is.</summary>
readonly ref struct OpusPacket
{
	/// <summary>The most a packet can have: 120 ms.</summary>
	public const int MostSamples = 5760;

	/// <summary>The most frames in one.</summary>
	public const int MostFrames = 48;

	const int LongestFrame = 1275;

	public OpusMode Mode { get; }

	/// <summary>The highest band CELT codes, plus one.</summary>
	public int EndBand { get; }

	/// <summary>SILK's own rate.</summary>
	public int SilkRate { get; }

	public bool Stereo { get; }

	/// <summary>Samples in each frame.</summary>
	public int FrameSamples { get; }

	public int Count { get; }

	/// <summary>Bytes in each frame, one after another from <see cref="Start"/>.</summary>
	readonly ReadOnlySpan<short> sizes;

	public int Start { get; }

	public int Size( int frame ) => sizes[frame];

	public int Samples => Count * FrameSamples;

	OpusPacket( byte first, int count, int start, ReadOnlySpan<short> sizes )
	{
		var kind = first >> 3;
		(Mode, EndBand, SilkRate, FrameSamples) = kind switch
		{
			< 12 => (OpusMode.Silk, 0, (kind >> 2) switch { 0 => 8000, 1 => 12000, _ => 16000 }, (kind & 3) == 3 ? 2880 : 480 << (kind & 3)),
			< 16 => (OpusMode.Hybrid, kind < 14 ? 19 : 21, 16000, 480 << (kind & 1)),
			_ => (OpusMode.Celt, (kind >> 2 & 3) switch { 0 => 13, 1 => 17, 2 => 19, _ => 21 }, 0, 120 << (kind & 3)),
		};
		Stereo = (first & 4) != 0;
		Count = count;
		Start = start;
		this.sizes = sizes;
	}

	/// <summary>Reads a packet's layout into <paramref name="sizes"/>, which has room for 48. False if it isn't a valid one.</summary>
	public static bool TryRead( ReadOnlySpan<byte> data, Span<short> sizes, out OpusPacket packet )
	{
		packet = default;
		if ( data.IsEmpty ) return false;
		var at = 1;
		var count = 1;
		var last = data.Length - 1;
		switch ( data[0] & 3 )
		{
			case 1:
				if ( (last & 1) != 0 ) return false;
				count = 2;
				last /= 2;
				sizes[0] = (short)Math.Min( last, short.MaxValue );
				break;
			case 2:
				count = 2;
				if ( !ReadSize( data, ref at, out sizes[0] ) || sizes[0] > data.Length - at ) return false;
				last = data.Length - at - sizes[0];
				break;
			case 3:
				if ( data.Length < 2 ) return false;
				var flags = data[at++];
				count = flags & 63;
				if ( count == 0 || count * new OpusPacket( data[0], 1, 0, default ).FrameSamples > MostSamples ) return false;
				var end = data.Length;
				if ( (flags & 64) != 0 )
				{
					byte more;
					do
					{
						if ( at >= end ) return false;
						more = data[at++];
						end -= more == 255 ? 254 : more;
					}
					while ( more == 255 );
					if ( end < at ) return false;
				}
				if ( (flags & 128) != 0 )
				{
					var total = 0;
					for ( var i = 0; i < count - 1; i++ )
					{
						if ( !ReadSize( data[..end], ref at, out sizes[i] ) || sizes[i] > end - at ) return false;
						total += sizes[i];
					}
					last = end - at - total;
				}
				else
				{
					last = (end - at) / count;
					if ( last * count != end - at || last > LongestFrame ) return false;
					sizes[..(count - 1)].Fill( (short)last );
				}
				break;
		}
		if ( last is < 0 or > LongestFrame ) return false;
		sizes[count - 1] = (short)last;
		packet = new OpusPacket( data[0], count, at, sizes[..count] );
		return true;
	}

	static bool ReadSize( ReadOnlySpan<byte> data, ref int at, out short size )
	{
		size = 0;
		if ( at >= data.Length ) return false;
		size = data[at++];
		if ( size < 252 ) return true;
		if ( at >= data.Length ) return false;
		size += (short)(data[at++] * 4);
		return true;
	}
}
