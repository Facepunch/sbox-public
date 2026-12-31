using System.Numerics;

namespace Sandbox.AssetCompiler.Sounds.Opus;

/// <summary>
/// Reads or writes an Opus frame: symbols by their probability from its front, and plain bits from its end. Reading and
/// writing keep the same count of bits used, which both sides decide the rest of the frame from.
/// </summary>
sealed class RangeCoder
{
	const uint Top = 1u << 31;
	const uint Bottom = 1u << 23;

	/// <summary>Everything that changes, so an encoder can try something and go back.</summary>
	public struct State
	{
		public byte[] Buffer;
		public int Start;
		public int Offset;
		public int EndOffset;
		public int Storage;
		public uint Window;
		public int WindowBits;
		public int Total;
		public uint Range;
		public uint Value;
		public uint Extra;
		public int Held;
		public bool Failed;
	}

	State state;

	public bool Encoding { get; private set; }

	public byte[] Buffer => state.Buffer;

	public uint Range => state.Range;

	/// <summary>More was written than fits, or what was read isn't valid.</summary>
	public bool Failed => state.Failed;

	/// <summary>The frame's size. A decoder's shrinks when its end turns out to be another frame.</summary>
	public int Storage { get => state.Storage; set => state.Storage = value; }

	public State Save() => state;

	public void Restore( in State saved ) => state = saved;

	public void StartDecoding( byte[] data, int offset, int length )
	{
		Encoding = false;
		state = new State { Buffer = data, Start = offset, Storage = length, Total = 33 - 24, Range = 1u << 7 };
		state.Held = NextByte();
		state.Value = state.Range - 1 - (uint)(state.Held >> 1);
		RefillRange();
	}

	public void StartEncoding( byte[] data, int length )
	{
		Encoding = true;
		state = new State { Buffer = data, Storage = length, Total = 33, Range = Top, Held = -1 };
	}

	/// <summary>Bits used so far, rounded up.</summary>
	public int Tell => state.Total - Log( state.Range );

	/// <summary>Bits used so far, in eighths.</summary>
	public int TellFraction
	{
		get
		{
			ReadOnlySpan<ushort> correction = [35733, 38967, 42495, 46340, 50535, 55109, 60097, 65535];
			var length = Log( state.Range );
			var high = state.Range >> (length - 16);
			var fraction = (int)(high >> 12) - 8;
			if ( high > correction[fraction] ) fraction++;
			return (state.Total << 3) - (length << 3) - fraction;
		}
	}

	/// <summary>Counts the rest of the frame as used.</summary>
	public void SkipToEnd() => state.Total += state.Storage * 8 - Tell;

	/// <summary>How many bits a number takes.</summary>
	public static int Log( uint value ) => 32 - BitOperations.LeadingZeroCount( value );

	// Reading

	int NextByte() => state.Offset < state.Storage ? state.Buffer[state.Start + state.Offset++] : 0;

	void RefillRange()
	{
		while ( state.Range <= Bottom )
		{
			state.Total += 8;
			state.Range <<= 8;
			var symbol = state.Held;
			state.Held = NextByte();
			symbol = (symbol << 8 | state.Held) >> 1;
			state.Value = ((state.Value << 8) + (uint)(255 & ~symbol)) & (Top - 1);
		}
	}

	/// <summary>Where the next symbol is among <paramref name="total"/>. <see cref="Accept"/> has to follow.</summary>
	public uint Decode( uint total )
	{
		state.Extra = state.Range / total;
		var at = state.Value / state.Extra;
		return total - Math.Min( at + 1, total );
	}

	public void Accept( uint low, uint high, uint total )
	{
		var taken = state.Extra * (total - high);
		state.Value -= taken;
		state.Range = low > 0 ? state.Extra * (high - low) : state.Range - taken;
		RefillRange();
	}

	/// <summary>Reads a symbol by falling probabilities out of 1 &lt;&lt; <paramref name="bits"/>.</summary>
	public int DecodeSymbol( ReadOnlySpan<byte> table, int bits )
	{
		var size = state.Range;
		var step = size >> bits;
		var symbol = -1;
		uint before;
		do
		{
			before = size;
			size = step * table[++symbol];
		}
		while ( state.Value < size );
		state.Value -= size;
		state.Range = before - size;
		RefillRange();
		return symbol;
	}

	// Writing

	void PutByte( int value )
	{
		if ( state.Offset + state.EndOffset >= state.Storage ) state.Failed = true;
		else state.Buffer[state.Offset++] = (byte)value;
	}

	void PutByteAtEnd( uint value )
	{
		if ( state.Offset + state.EndOffset >= state.Storage ) state.Failed = true;
		else state.Buffer[state.Storage - ++state.EndOffset] = (byte)value;
	}

	/// <summary>Bytes that a carry could still change wait: the last one, and any 255s after it.</summary>
	void Carry( int symbol )
	{
		if ( symbol == 255 )
		{
			state.Extra++;
			return;
		}
		var carry = symbol >> 8;
		if ( state.Held >= 0 ) PutByte( state.Held + carry );
		for ( ; state.Extra > 0; state.Extra-- ) PutByte( 255 + carry );
		state.Held = symbol & 255;
	}

	void FlushRange()
	{
		while ( state.Range <= Bottom )
		{
			Carry( (int)(state.Value >> 23) );
			state.Value = (state.Value << 8) & (Top - 1);
			state.Range <<= 8;
			state.Total += 8;
		}
	}

	public void Encode( uint low, uint high, uint total )
	{
		var step = state.Range / total;
		if ( low > 0 )
		{
			state.Value += state.Range - step * (total - low);
			state.Range = step * (high - low);
		}
		else state.Range -= step * (total - high);
		FlushRange();
	}

	public void EncodeSymbol( int symbol, ReadOnlySpan<byte> table, int bits )
	{
		var step = state.Range >> bits;
		if ( symbol > 0 )
		{
			state.Value += state.Range - step * table[symbol - 1];
			state.Range = step * (uint)(table[symbol - 1] - table[symbol]);
		}
		else state.Range -= step * table[symbol];
		FlushRange();
	}

	/// <summary>Makes the frame smaller, once it's known how much of it is needed.</summary>
	public void Shrink( int size )
	{
		state.Buffer.AsSpan( state.Storage - state.EndOffset, state.EndOffset ).CopyTo( state.Buffer.AsSpan( size - state.EndOffset ) );
		state.Storage = size;
	}

	/// <summary>Writes what's still held back, with as few bits as say what's meant whatever follows them.</summary>
	public void Finish()
	{
		var bits = 32 - Log( state.Range );
		var mask = (Top - 1) >> bits;
		var end = (state.Value + mask) & ~mask;
		if ( (end | mask) >= state.Value + state.Range )
		{
			bits++;
			mask >>= 1;
			end = (state.Value + mask) & ~mask;
		}
		for ( ; bits > 0; bits -= 8 )
		{
			Carry( (int)(end >> 23) );
			end = (end << 8) & (Top - 1);
		}
		if ( state.Held >= 0 || state.Extra > 0 ) Carry( 0 );

		var used = state.WindowBits;
		var window = state.Window;
		for ( ; used >= 8; used -= 8 )
		{
			PutByteAtEnd( window );
			window >>= 8;
		}
		if ( state.Failed ) return;

		state.Buffer.AsSpan( state.Offset, state.Storage - state.Offset - state.EndOffset ).Clear();
		if ( used == 0 ) return;
		if ( state.EndOffset >= state.Storage )
		{
			state.Failed = true;
			return;
		}
		// The front's last byte and the end's can be the same one
		var shared = -bits;
		if ( state.Offset + state.EndOffset >= state.Storage && shared < used )
		{
			window &= (1u << shared) - 1;
			state.Failed = true;
		}
		state.Buffer[state.Storage - state.EndOffset - 1] |= (byte)window;
	}

	// Either way: what's passed in is written, and what was read comes back

	/// <summary>A flag that's set once in 1 &lt;&lt; <paramref name="bits"/> times.</summary>
	public bool Flag( bool value, int bits )
	{
		var size = state.Range >> bits;
		if ( Encoding )
		{
			if ( value ) state.Value += state.Range - size;
			state.Range = value ? size : state.Range - size;
			FlushRange();
			return value;
		}
		value = state.Value < size;
		if ( !value ) state.Value -= size;
		state.Range = value ? size : state.Range - size;
		RefillRange();
		return value;
	}

	public int Symbol( int value, ReadOnlySpan<byte> table, int bits )
	{
		if ( !Encoding ) return DecodeSymbol( table, bits );
		EncodeSymbol( value, table, bits );
		return value;
	}

	/// <summary>A number below <paramref name="total"/>, all as likely.</summary>
	public uint Uniform( uint value, uint total )
	{
		var last = total - 1;
		var low = Log( last ) - 8;
		if ( low <= 0 )
		{
			if ( Encoding ) Encode( value, value + 1, total );
			else
			{
				value = Decode( total );
				Accept( value, value + 1, total );
			}
			return value;
		}

		var high = (last >> low) + 1;
		if ( Encoding )
		{
			var top = value >> low;
			Encode( top, top + 1, high );
			Bits( value & ((1u << low) - 1), low );
			return value;
		}
		var symbol = Decode( high );
		Accept( symbol, symbol + 1, high );
		value = symbol << low | Bits( 0, low );
		if ( value <= last ) return value;
		state.Failed = true;
		return last;
	}

	/// <summary>Plain bits, 25 at most.</summary>
	public uint Bits( uint value, int bits )
	{
		state.Total += bits;
		if ( Encoding )
		{
			if ( state.WindowBits + bits > 32 )
			{
				for ( ; state.WindowBits >= 8; state.WindowBits -= 8 )
				{
					PutByteAtEnd( state.Window );
					state.Window >>= 8;
				}
			}
			state.Window |= value << state.WindowBits;
			state.WindowBits += bits;
			return value;
		}
		while ( state.WindowBits < bits )
		{
			var next = state.EndOffset < state.Storage ? state.Buffer[state.Start + state.Storage - ++state.EndOffset] : 0u;
			state.Window |= next << state.WindowBits;
			state.WindowBits += 8;
		}
		value = state.Window & ((1u << bits) - 1);
		state.Window >>= bits;
		state.WindowBits -= bits;
		return value;
	}
}
