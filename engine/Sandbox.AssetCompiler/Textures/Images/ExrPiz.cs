using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Sandbox.AssetCompiler.Textures;

/// <summary>
/// OpenEXR's PIZ compression: the values that occur are numbered, turned into wavelets and Huffman coded.
/// </summary>
static class ExrPiz
{
	const int Symbols = 65537, LongestCode = 58, FastBits = 12;

	/// <param name="words">How many 16-bit words a sample of each channel has.</param>
	public static byte[] Unpack( byte[] packed, List<int> words, int width, int height, int length )
	{
		var first = BinaryPrimitives.ReadUInt16LittleEndian( packed );
		var last = BinaryPrimitives.ReadUInt16LittleEndian( packed.AsSpan( 2 ) );
		var used = new byte[8192];
		var at = 4;
		if ( first <= last )
		{
			packed.AsSpan( at, last - first + 1 ).CopyTo( used.AsSpan( first ) );
			at += last - first + 1;
		}

		var values = new ushort[65536];
		var count = 0;
		for ( var i = 0; i < 65536; i++ )
		{
			if ( i == 0 || (used[i >> 3] & (1 << (i & 7))) != 0 ) values[count++] = (ushort)i;
		}

		var size = BinaryPrimitives.ReadInt32LittleEndian( packed.AsSpan( at ) );
		var data = new ushort[length / 2];
		Huffman( packed.AsSpan( at + 4, size ), data );

		var start = 0;
		foreach ( var step in words )
		{
			for ( var j = 0; j < step; j++ ) Wavelet( data.AsSpan( start + j ), width, step, height, width * step, count - 1 );
			start += width * height * step;
		}

		// From one channel after another to one row after another
		var result = new byte[length];
		var to = MemoryMarshal.Cast<byte, ushort>( result.AsSpan() );
		var target = 0;
		for ( var y = 0; y < height; y++ )
		{
			var channel = 0;
			foreach ( var step in words )
			{
				var row = data.AsSpan( channel + y * width * step, width * step );
				foreach ( var index in row ) to[target++] = values[index];
				channel += width * height * step;
			}
		}
		return result;
	}

	static void Huffman( ReadOnlySpan<byte> packed, Span<ushort> output )
	{
		if ( packed.Length == 0 && output.Length == 0 ) return;
		var first = BinaryPrimitives.ReadInt32LittleEndian( packed );
		var last = BinaryPrimitives.ReadInt32LittleEndian( packed[4..] );
		var bitCount = BinaryPrimitives.ReadInt32LittleEndian( packed[12..] );
		if ( first < 0 || first >= Symbols || last < 0 || last >= Symbols ) throw new InvalidDataException( "its codes are damaged" );

		var bits = new BitReader( packed[20..] );
		var lengths = new byte[Symbols];
		for ( var symbol = first; symbol <= last; symbol++ )
		{
			var length = bits.Read( 6 );
			if ( length < 59 )
			{
				lengths[symbol] = (byte)length;
				continue;
			}

			// A run of symbols that don't occur
			var run = length == 63 ? bits.Read( 8 ) + 6 : length - 59 + 2;
			if ( symbol + run > last + 1 ) throw new InvalidDataException( "its codes are damaged" );
			symbol += run - 1;
		}
		bits.AlignToByte();

		// Codes of one length follow each other, the longest ones lowest
		Span<ulong> counts = stackalloc ulong[LongestCode + 2];
		foreach ( var length in lengths ) counts[length]++;
		counts[0] = 0;
		Span<ulong> firstCode = stackalloc ulong[LongestCode + 2];
		Span<int> firstSymbol = stackalloc int[LongestCode + 2];
		var code = 0ul;
		for ( var length = LongestCode; length > 0; length-- )
		{
			firstCode[length] = code;
			code = (code + counts[length]) >> 1;
		}
		var total = 0;
		for ( var length = 1; length <= LongestCode; length++ )
		{
			firstSymbol[length] = total;
			total += (int)counts[length];
		}
		var sorted = new int[total];
		Span<int> next = stackalloc int[LongestCode + 2];
		firstSymbol.CopyTo( next );
		for ( var symbol = 0; symbol < Symbols; symbol++ )
		{
			if ( lengths[symbol] > 0 ) sorted[next[lengths[symbol]]++] = symbol;
		}

		var fast = new (int Symbol, byte Length)[1 << FastBits];
		for ( var length = 1; length <= FastBits; length++ )
		{
			for ( var i = 0; i < (int)counts[length]; i++ )
			{
				var from = (firstCode[length] + (ulong)i) << (FastBits - length);
				if ( from + (1ul << (FastBits - length)) > (ulong)fast.Length ) throw new InvalidDataException( "its codes are damaged" );
				fast.AsSpan( (int)from, 1 << (FastBits - length) ).Fill( (sorted[firstSymbol[length] + i], (byte)length) );
			}
		}

		var end = bits.Position + bitCount;
		var written = 0;
		while ( bits.Position < end && written < output.Length )
		{
			var (symbol, length) = fast[bits.Peek( FastBits )];
			if ( length > 0 )
			{
				bits.Skip( length );
			}
			else
			{
				var value = (ulong)bits.Read( FastBits );
				var longer = FastBits;
				do
				{
					if ( ++longer > LongestCode ) throw new InvalidDataException( "its codes are damaged" );
					value = value << 1 | (uint)bits.Read( 1 );
				}
				while ( value < firstCode[longer] || value - firstCode[longer] >= counts[longer] );
				symbol = sorted[firstSymbol[longer] + (int)(value - firstCode[longer])];
			}

			if ( symbol == last )
			{
				var repeats = bits.Read( 8 );
				if ( written == 0 || written + repeats > output.Length ) throw new InvalidDataException( "its data is damaged" );
				output.Slice( written, repeats ).Fill( output[written - 1] );
				written += repeats;
			}
			else
			{
				output[written++] = (ushort)symbol;
			}
		}
		if ( written < output.Length ) throw new InvalidDataException( "it's cut short" );
	}

	/// <summary>Reads bits highest first. Past the end they're zero.</summary>
	ref struct BitReader( ReadOnlySpan<byte> data )
	{
		readonly ReadOnlySpan<byte> data = data;

		public long Position { get; private set; }

		public int Peek( int count )
		{
			var at = (int)(Position >> 3);
			var value = 0u;
			for ( var i = 0; i < 4; i++ ) value = value << 8 | (at + i < data.Length ? data[at + i] : 0u);
			return (int)(value << (int)(Position & 7) >> (32 - count));
		}

		public int Read( int count )
		{
			var value = Peek( count );
			Position += count;
			return value;
		}

		public void Skip( int count ) => Position += count;

		public void AlignToByte() => Position = (Position + 7) & ~7;
	}

	static void Wavelet( Span<ushort> data, int width, int stepX, int height, int stepY, int largest )
	{
		var narrow = largest < 1 << 14;
		var smallest = Math.Min( width, height );
		var p = 1;
		while ( p <= smallest ) p <<= 1;
		p >>= 1;
		for ( var p2 = p; (p >>= 1) >= 1; p2 = p )
		{
			var right = stepX * p;
			var below = stepY * p;
			var y = 0;
			for ( ; y + p2 <= height; y += p2 )
			{
				var at = y * stepY;
				var x = 0;
				for ( ; x + p2 <= width; x += p2, at += stepX * p2 )
				{
					var (a, c) = Decode( data[at], data[at + below], narrow );
					var (b, d) = Decode( data[at + right], data[at + below + right], narrow );
					(data[at], data[at + right]) = Decode( a, b, narrow );
					(data[at + below], data[at + below + right]) = Decode( c, d, narrow );
				}
				if ( (width & p) != 0 ) (data[at], data[at + below]) = Decode( data[at], data[at + below], narrow );
			}
			if ( (height & p) != 0 )
			{
				var at = y * stepY;
				for ( var x = 0; x + p2 <= width; x += p2, at += stepX * p2 ) (data[at], data[at + right]) = Decode( data[at], data[at + right], narrow );
			}
		}
	}

	static (ushort, ushort) Decode( ushort low, ushort high, bool narrow )
	{
		if ( narrow )
		{
			var difference = (int)(short)high;
			var a = (short)low + (difference & 1) + (difference >> 1);
			return ((ushort)a, (ushort)(a - difference));
		}
		var b = (low - (high >> 1)) & 0xffff;
		return ((ushort)(high + b - 0x8000), (ushort)b);
	}
}
