using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Sandbox.AssetCompiler.Textures;

/// <summary>Decodes block compressed texels as a graphics card does, to see what an encoder lost.</summary>
static class BlockDecoder
{
	/// <summary>Decodes the colors of a BC1 or BC3 block to RGBA with an alpha of 255, or 0 for BC1's see-through black.</summary>
	/// <param name="isBc1">Blocks whose first color isn't the larger have three colors and black.</param>
	public static void Bc1( ulong block, Span<uint> texels, bool isBc1 )
	{
		var a = (uint)(block & 0xFFFF);
		var b = (uint)(block >> 16 & 0xFFFF);
		var (r0, g0, b0) = Expand565( a );
		var (r1, g1, b1) = Expand565( b );
		Span<uint> colors = stackalloc uint[4];
		colors[0] = Pack( r0, g0, b0 );
		colors[1] = Pack( r1, g1, b1 );
		if ( a > b || !isBc1 )
		{
			colors[2] = Pack( (r0 * 2 + r1 + 1) / 3, (g0 * 2 + g1 + 1) / 3, (b0 * 2 + b1 + 1) / 3 );
			colors[3] = Pack( (r0 + r1 * 2 + 1) / 3, (g0 + g1 * 2 + 1) / 3, (b0 + b1 * 2 + 1) / 3 );
		}
		else
		{
			colors[2] = Pack( (r0 + r1 + 1) / 2, (g0 + g1 + 1) / 2, (b0 + b1 + 1) / 2 );
			colors[3] = 0;
		}

		var indices = (uint)(block >> 32);
		for ( var i = 0; i < 16; i++, indices >>= 2 ) texels[i] = colors[(int)(indices & 3)];
	}

	public static uint Pack( uint r, uint g, uint b ) => r | g << 8 | b << 16 | 0xFF000000;

	/// <summary>The ends of a block's line of colors, as 8 bits each.</summary>
	public static (uint R, uint G, uint B) Expand565( uint color )
	{
		var (r, g, b) = (color >> 11, color >> 5 & 63, color & 31);
		return (r << 3 | r >> 2, g << 2 | g >> 4, b << 3 | b >> 2);
	}

	/// <summary>Decodes a BC4 block, or the alpha of a BC3 one, into one channel of the texels and leaves the rest.</summary>
	public static void Bc4( ulong block, Span<uint> texels, int channel )
	{
		Span<byte> values = stackalloc byte[8];
		Bc4Values( (int)(block & 255), (int)(block >> 8 & 255), values );
		var shift = channel * 8;
		var keep = ~(255u << shift);
		var indices = block >> 16;
		for ( var i = 0; i < 16; i++, indices >>= 3 ) texels[i] = texels[i] & keep | (uint)values[(int)(indices & 7)] << shift;
	}

	/// <summary>What each index of a BC4 block stands for.</summary>
	public static void Bc4Values( int a, int b, Span<byte> values )
	{
		values[0] = (byte)a;
		values[1] = (byte)b;
		if ( a > b )
		{
			for ( var i = 1; i < 7; i++ ) values[i + 1] = (byte)((a * (7 - i) + b * i) / 7);
			return;
		}
		for ( var i = 1; i < 5; i++ ) values[i + 1] = (byte)((a * (5 - i) + b * i) / 5);
		values[6] = 0;
		values[7] = 255;
	}

	/// <summary>Weights of 64 for each index with 2, 3 and 4 bits, one after another from 4, 8 and 16.</summary>
	public static ReadOnlySpan<byte> Weights => [0, 0, 0, 0, 0, 21, 43, 64, 0, 9, 18, 27, 37, 46, 55, 64, 0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

	/// <summary>How each BC7 mode stores a block: 8 numbers for each, as <see cref="Bc7"/> reads them.</summary>
	static ReadOnlySpan<byte> Bc7Modes =>
	[
		// Subsets, partition bits, color bits, alpha bits, end bits (2: one for each end, 1: one for each subset), index bits, second index bits, rotation bits
		3, 4, 4, 0, 2, 3, 0, 0,
		2, 6, 6, 0, 1, 3, 0, 0,
		3, 6, 5, 0, 0, 2, 0, 0,
		2, 6, 7, 0, 2, 2, 0, 0,
		1, 0, 5, 6, 0, 2, 3, 3,
		1, 0, 7, 8, 0, 2, 2, 2,
		1, 0, 7, 7, 2, 4, 0, 0,
		2, 6, 5, 5, 2, 2, 0, 0,
	];

	/// <summary>Decodes a BC7 block to RGBA. One that isn't valid is all 0.</summary>
	[SkipLocalsInit]
	public static void Bc7( ulong low, ulong high, Span<uint> texels )
	{
		texels = texels[..16];
		var mode = BitOperations.TrailingZeroCount( (uint)low | 0x100 );
		if ( mode == 8 )
		{
			texels.Clear();
			return;
		}
		var info = Bc7Modes.Slice( mode * 8, 8 );
		int subsets = info[0], colorBits = info[2], alphaBits = info[3], endBits = info[4], indexBits = info[5], otherBits = info[6];
		var bits = new BitReader( low, high );
		bits.Read( mode + 1 );
		var partition = info[1] == 0 ? 0 : (int)bits.Read( info[1] );
		var rotation = 0;
		var swapped = false;
		if ( info[7] > 0 )
		{
			rotation = (int)bits.Read( 2 );
			swapped = info[7] == 3 && bits.Read( 1 ) != 0;
		}

		// Ends, each four 16-bit channels
		var count = subsets * 2;
		Span<ushort> ends = stackalloc ushort[6 * 4];
		for ( var c = 0; c < 3; c++ )
		{
			for ( var e = 0; e < count; e++ ) ends[e * 4 + c] = (ushort)bits.Read( colorBits );
		}
		for ( var e = 0; e < count; e++ ) ends[e * 4 + 3] = alphaBits == 0 ? (ushort)255 : (ushort)bits.Read( alphaBits );
		if ( endBits > 0 )
		{
			var last = (uint)bits.Read( endBits == 2 ? count : subsets );
			for ( var e = 0; e < count; e++ )
			{
				var bit = last >> (endBits == 2 ? e : e >> 1) & 1;
				for ( var c = 0; c < (alphaBits == 0 ? 3 : 4); c++ ) ends[e * 4 + c] = (ushort)((uint)ends[e * 4 + c] << 1 | bit);
			}
			colorBits++;
			if ( alphaBits > 0 ) alphaBits++;
		}
		for ( var e = 0; e < count; e++ )
		{
			for ( var c = 0; c < 3; c++ ) ends[e * 4 + c] = Widen( ends[e * 4 + c], colorBits );
			if ( alphaBits > 0 ) ends[e * 4 + 3] = Widen( ends[e * 4 + 3], alphaBits );
		}

		Span<Vector128<ushort>> starts = stackalloc Vector128<ushort>[3];
		Span<Vector128<ushort>> steps = stackalloc Vector128<ushort>[3];
		for ( var s = 0; s < subsets; s++ )
		{
			var pair = Vector128.Create<ushort>( ends.Slice( s * 8, 8 ) );
			var start = Vector128.Create( pair.GetLower(), pair.GetLower() );
			starts[s] = Vector128.ShiftLeft( start, 6 ) + Vector128.Create( (ushort)32 );
			steps[s] = Vector128.Create( pair.GetUpper(), pair.GetUpper() ) - start;
		}

		// The first texel of each subset has an index without its highest bit
		var second = subsets == 1 ? 0 : subsets == 2 ? Partitions.SecondOfTwo[partition] : Partitions.SecondOfThree[partition];
		var third = subsets == 3 ? Partitions.ThirdOfThree[partition] : 0;
		var weights = Weights[(1 << indexBits)..];
		if ( otherBits == 0 )
		{
			var where = subsets switch { 1 => 0u, 2 => Partitions.Two[partition], _ => Partitions.Three[partition] };
			var (step, mask) = subsets == 3 ? (2, 3u) : (1, 1u);
			for ( var i = 0; i < 16; i++, where >>= step )
			{
				var index = (int)bits.Read( i == 0 || i == second || i == third ? indexBits - 1 : indexBits );
				var subset = (int)(where & mask);
				var color = Vector128.ShiftRightLogical( starts[subset] + steps[subset] * Vector128.Create( (ushort)weights[index] ), 6 );
				texels[i] = Vector128.Narrow( color, color ).AsUInt32().ToScalar();
			}
			return;
		}

		Span<byte> first = stackalloc byte[16];
		for ( var i = 0; i < 16; i++ ) first[i] = weights[(int)bits.Read( i == 0 ? indexBits - 1 : indexBits )];
		var others = Weights[(1 << otherBits)..];
		var shift = (rotation - 1) * 8;
		for ( var i = 0; i < 16; i++ )
		{
			ushort other = others[(int)bits.Read( i == 0 ? otherBits - 1 : otherBits )];
			ushort one = first[i];
			if ( swapped ) (one, other) = (other, one);
			var color = Vector128.ShiftRightLogical( starts[0] + steps[0] * Vector128.Create( one, one, one, other, 0, 0, 0, 0 ), 6 );
			var texel = Vector128.Narrow( color, color ).AsUInt32().ToScalar();
			if ( rotation > 0 )
			{
				// Alpha and the channel it has better indices for change places
				var difference = (texel >> 24 ^ texel >> shift) & 255;
				texel ^= difference << 24 | difference << shift;
			}
			texels[i] = texel;
		}
	}

	static ushort Widen( uint value, int bits )
	{
		value <<= 8 - bits;
		return (ushort)(value | value >> bits);
	}

	public ref struct BitReader( ulong low, ulong high )
	{
		ulong low = low, high = high;

		/// <summary>Reads 1 to 63 bits.</summary>
		[MethodImpl( MethodImplOptions.AggressiveInlining )]
		public ulong Read( int count )
		{
			var value = low & (1ul << count) - 1;
			low = low >> count | high << (64 - count);
			high >>= count;
			return value;
		}
	}
}
