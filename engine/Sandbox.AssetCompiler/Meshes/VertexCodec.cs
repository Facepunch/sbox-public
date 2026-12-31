using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Sandbox.AssetCompiler.Meshes;

/// <summary>
/// Encodes vertex buffers as meshoptimizer's version 1 streams, which the engine decodes while it loads a mesh. Each byte
/// of a vertex is stored apart as differences from the vertex before, in groups of 16 that take as few bits as they can.
/// </summary>
static class VertexCodec
{
	const byte Header = 0xA1;
	const int BlockBytes = 8192;
	const int MaxBlock = 256;
	const int Group = 16;
	const int MinTail = 24;

	/// <summary>How the bytes of one part of a vertex are stored in a block, two bits for each.</summary>
	const int UpToFourBits = 0;
	const int UpToEightBits = 1;
	const int AllZero = 2;
	const int Literal = 3;

	/// <param name="vertices">Whole vertices of <paramref name="stride"/> bytes, a multiple of 4 and at most 256.</param>
	public static byte[] Encode( ReadOnlySpan<byte> vertices, int stride )
	{
		if ( stride is <= 0 or > 256 || stride % 4 != 0 || vertices.Length % stride != 0 ) throw new ArgumentException( $"Can't encode vertices of {stride} bytes" );

		var count = vertices.Length / stride;
		var blockSize = Math.Min( BlockBytes / stride & ~(Group - 1), MaxBlock );
		var blocks = (count + blockSize - 1) / blockSize;
		var output = new byte[1 + blocks * (stride / 4 + stride * ((blockSize / Group + 3) / 4 + blockSize)) + Math.Max( stride + stride / 4, MinTail ) + Group];
		output[0] = Header;
		var at = 1;

		Span<byte> channels = stackalloc byte[stride / 4];
		channels.Clear();
		if ( count > 1 )
		{
			for ( var k = 0; k < channels.Length; k++ ) channels[k] = (byte)(PrefersShorts( vertices, stride, k * 4, blockSize ) ? 1 : 0);
		}

		Span<byte> deltas = stackalloc byte[MaxBlock];
		var last = vertices[..Math.Min( stride, vertices.Length )];
		for ( var first = 0; first < count; first += blockSize )
		{
			var size = Math.Min( blockSize, count - first );
			var block = vertices.Slice( first * stride, size * stride );
			var control = output.AsSpan( at, channels.Length );
			at += channels.Length;
			deltas.Clear();
			for ( var k = 0; k < stride; k++ )
			{
				Deltas( deltas, block, stride, last, k, channels[k / 4] != 0 );
				var used = deltas[..((size + Group - 1) & ~(Group - 1))];
				var mode = ModeFor( used, size );
				control[k / 4] |= (byte)(mode << (k % 4 * 2));
				if ( mode == Literal )
				{
					deltas[..size].CopyTo( output.AsSpan( at ) );
					at += size;
				}
				else if ( mode != AllZero ) at += EncodeGroups( output.AsSpan( at ), used, mode == UpToFourBits ? [0, 1, 2, 4] : [1, 2, 4, 8] );
			}
			last = block[^stride..];
		}

		// The decoder reads the first vertex and the channels from the end
		at += Math.Max( MinTail - stride - channels.Length, 0 );
		if ( count > 0 ) vertices[..stride].CopyTo( output.AsSpan( at ) );
		at += stride;
		channels.CopyTo( output.AsSpan( at ) );
		return output[..(at + channels.Length)];
	}

	/// <summary>Differences of one byte in each vertex from the last, zigzagged so that small ones in both directions are small.</summary>
	static void Deltas( Span<byte> deltas, ReadOnlySpan<byte> vertices, int stride, ReadOnlySpan<byte> last, int k, bool shorts )
	{
		if ( !shorts )
		{
			var previous = last[k];
			for ( int i = 0, at = k; at < vertices.Length; i++, at += stride )
			{
				var value = vertices[at];
				var delta = (sbyte)(value - previous);
				deltas[i] = (byte)((delta >> 7) ^ (delta << 1));
				previous = value;
			}
			return;
		}

		var whole = k & ~1;
		var shift = (k & 1) * 8;
		var before = BinaryPrimitives.ReadUInt16LittleEndian( last[whole..] );
		for ( int i = 0, at = whole; at < vertices.Length; i++, at += stride )
		{
			var value = BinaryPrimitives.ReadUInt16LittleEndian( vertices[at..] );
			var delta = (short)(value - before);
			deltas[i] = (byte)(((delta >> 15) ^ (delta << 1)) >> shift);
			before = value;
		}
	}

	/// <summary>Whether four bytes of a vertex are smaller as two shorts than as bytes, going by every third block.</summary>
	static bool PrefersShorts( ReadOnlySpan<byte> vertices, int stride, int k, int blockSize )
	{
		Span<byte> deltas = stackalloc byte[MaxBlock];
		var count = vertices.Length / stride;
		var (bytes, shorts) = (0L, 0L);
		for ( var first = 0; first < count; first += blockSize * 3 )
		{
			var size = Math.Min( blockSize, count - first );
			var block = vertices.Slice( first * stride, size * stride );
			var last = vertices.Slice( Math.Max( first - 1, 0 ) * stride, stride );
			deltas.Clear();
			for ( var j = 0; j < 4; j++ )
			{
				Deltas( deltas, block, stride, last, k + j, false );
				bytes += Smallest( deltas[..size] );
				Deltas( deltas, block, stride, last, k + j, true );
				shorts += Smallest( deltas[..size] );
			}
		}
		return shorts < bytes;

		static long Smallest( Span<byte> deltas )
		{
			var total = 0L;
			for ( var i = 0; i < deltas.Length; i += Group )
			{
				ref var group = ref deltas[i];
				total += Math.Min( Math.Min( Measure( ref group, 1 ), Measure( ref group, 2 ) ), Math.Min( Measure( ref group, 4 ), Group ) );
			}
			return total;
		}
	}

	static int ModeFor( Span<byte> deltas, int count )
	{
		if ( !deltas.ContainsAnyExcept( (byte)0 ) ) return AllZero;

		var header = (deltas.Length / Group + 3) / 4;
		var (four, eight) = (header, header);
		for ( var i = 0; i < deltas.Length; i += Group )
		{
			ref var group = ref deltas[i];
			var packed = Math.Min( Math.Min( Measure( ref group, 1 ), Measure( ref group, 2 ) ), Measure( ref group, 4 ) );
			four += Math.Min( packed, Measure( ref group, 0 ) );
			eight += Math.Min( packed, Group );
		}
		return four >= count && eight >= count ? Literal : four < eight ? UpToFourBits : UpToEightBits;
	}

	/// <summary>Bytes a group takes at so many bits a value: those too big for it follow whole.</summary>
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	static int Measure( ref byte group, int bits )
	{
		var values = Vector128.LoadUnsafe( ref group );
		if ( bits == 0 ) return values == Vector128<byte>.Zero ? 0 : int.MaxValue / 256;
		if ( bits == 8 ) return Group;

		var big = Vector128.GreaterThanOrEqual( values, Vector128.Create( (byte)((1 << bits) - 1) ) );
		return Group * bits / 8 + System.Numerics.BitOperations.PopCount( big.ExtractMostSignificantBits() );
	}

	static int EncodeGroups( Span<byte> output, Span<byte> deltas, ReadOnlySpan<int> widths )
	{
		var at = (deltas.Length / Group + 3) / 4;
		var lastBits = -1;
		for ( var i = 0; i < deltas.Length; i += Group )
		{
			ref var group = ref deltas[i];
			var best = 3;
			var size = Measure( ref group, widths[best] );
			for ( var k = 0; k < 3; k++ )
			{
				// Groups the same as the one before decode faster, though not if that would replace whole bytes
				var other = Measure( ref group, widths[k] );
				if ( other < size || (other == size && widths[k] == lastBits && widths[best] != 8) ) (best, size) = (k, other);
			}

			output[i / Group / 4] |= (byte)(best << (i / Group % 4 * 2));
			lastBits = widths[best];
			EncodeGroup( output.Slice( at, size ), deltas.Slice( i, Group ), lastBits );
			at += size;
		}
		return at;
	}

	static void EncodeGroup( Span<byte> output, ReadOnlySpan<byte> values, int bits )
	{
		if ( bits == 0 ) return;
		if ( bits == 8 )
		{
			values.CopyTo( output );
			return;
		}

		var sentinel = (1 << bits) - 1;
		var perByte = 8 / bits;
		var at = 0;
		for ( var i = 0; i < Group; i += perByte )
		{
			var packed = 0;
			for ( var k = 0; k < perByte; k++ )
			{
				// Single bits go the other way around
				var value = Math.Min( (int)values[i + k], sentinel );
				packed |= bits == 1 ? value << k : value << (8 - bits * (k + 1));
			}
			output[at++] = (byte)packed;
		}
		foreach ( var value in values )
		{
			if ( value >= sentinel ) output[at++] = value;
		}
	}
}
