using System.Numerics;
using System.Runtime.InteropServices;

namespace Borealis.Source2.Compression;

/// <summary>
/// Compresses half float RGBA images to BC6H (unsigned) quickly enough to do while loading: an eighth of the memory. Every
/// block is one line through its colours, in the half floats' own bits, which are close to logarithmic. Its ends are kept
/// at the finest of the format's precisions they fit, so smooth gradients (a sky) don't band.
/// </summary>
internal static class Bc6hEncoder
{
	const ulong One = 0x3C00;
	const ushort Largest = 0x7BFF;

	/// <summary>
	/// Whether an image's alpha holds nothing: 1 everywhere, all BC6H has, or 0 everywhere, as images without one are
	/// often saved.
	/// </summary>
	internal static bool HasNoAlpha( ReadOnlySpan<byte> rgba16f )
	{
		var texels = MemoryMarshal.Cast<byte, ulong>( rgba16f );
		if ( texels.Length == 0 ) return true;
		var alpha = texels[0] >> 48;
		if ( alpha != 0 && alpha != One ) return false;
		var differs = 0ul;
		foreach ( var texel in texels ) differs |= (texel >> 48) ^ alpha;
		return differs == 0;
	}

	/// <summary>Compress an image of tightly packed RGBA half floats into its rows of 16-byte blocks, on every core.</summary>
	internal static unsafe void Encode( ReadOnlySpan<byte> rgba16f, int width, int height, Span<byte> blocks )
	{
		int across = (width + 3) / 4, down = (height + 3) / 4;
		if ( rgba16f.Length < (long)width * height * 8 || blocks.Length < (long)across * down * 16 ) throw new ArgumentException( "The image or its blocks are too small" );

		fixed ( byte* from = rgba16f )
		fixed ( byte* to = blocks )
		{
			var source = (nint)from;
			var target = (nint)to;
			if ( down < 16 )
			{
				for ( int y = 0; y < down; y++ ) EncodeRow( (ushort*)source, width, height, y, (ulong*)target + y * across * 2 );
				return;
			}

			System.Threading.Tasks.Parallel.For( 0, down, y => EncodeRow( (ushort*)source, width, height, y, (ulong*)target + y * across * 2 ) );
		}
	}

	static unsafe void EncodeRow( ushort* image, int width, int height, int blockY, ulong* into )
	{
		var texels = stackalloc Vector4[16];
		for ( int x = 0; x < width; x += 4, into += 2 )
		{
			for ( int i = 0; i < 16; i++ )
			{
				// Past the edge of a mip smaller than a block: the edge's own texel
				var texel = image + ((long)Math.Min( blockY * 4 + (i >> 2), height - 1 ) * width + Math.Min( x + (i & 3), width - 1 )) * 4;
				texels[i] = new Vector4( Positive( texel[0] ), Positive( texel[1] ), Positive( texel[2] ), 0 );
			}

			EncodeBlock( texels, into );
		}
	}

	// Negative is nothing to an unsigned format, and infinities and NaNs its largest
	static int Positive( ushort half ) => (half & 0x8000) != 0 ? 0 : Math.Min( half, Largest );

	static unsafe void EncodeBlock( Vector4* texels, ulong* into )
	{
		var mean = Vector4.Zero;
		var low = texels[0];
		var high = texels[0];
		for ( int i = 0; i < 16; i++ )
		{
			mean += texels[i];
			low = Vector4.Min( low, texels[i] );
			high = Vector4.Max( high, texels[i] );
		}

		mean /= 16;
		var start = mean;
		var end = mean;
		if ( low != high )
		{
			// The covariance's longest axis, from the widest channel's row
			Vector4 red = default, green = default, blue = default;
			for ( int i = 0; i < 16; i++ )
			{
				var d = texels[i] - mean;
				red += d * d.X;
				green += d * d.Y;
				blue += d * d.Z;
			}

			var range = high - low;
			var axis = range.X >= range.Y && range.X >= range.Z ? red : range.Y >= range.Z ? green : blue;
			for ( int i = 0; i < 4; i++ )
			{
				axis /= Math.Max( Math.Max( Math.Abs( axis.X ), Math.Abs( axis.Y ) ), Math.Max( Math.Abs( axis.Z ), 1e-20f ) );
				axis = red * axis.X + green * axis.Y + blue * axis.Z;
			}

			var length = axis.Length();
			if ( length > 0 )
			{
				axis /= length;
				float first = float.MaxValue, last = float.MinValue;
				for ( int i = 0; i < 16; i++ )
				{
					var along = Vector4.Dot( texels[i] - mean, axis );
					first = Math.Min( first, along );
					last = Math.Max( last, along );
				}

				var largest = new Vector4( Largest );
				start = Vector4.Clamp( mean + axis * first, Vector4.Zero, largest );
				end = Vector4.Clamp( mean + axis * last, Vector4.Zero, largest );
			}
		}

		// The finest precision both ends fit: the second is stored as a small step from the first in all but the coarsest
		Span<int> a = stackalloc int[3], b = stackalloc int[3];
		int bits = 16, step = 4;
		for (; ; )
		{
			Quantize( start, bits, a );
			Quantize( end, bits, b );
			if ( bits == 10 ) break;
			var most = (1 << (step - 1)) - 1;
			if ( Math.Abs( b[0] - a[0] ) <= most && Math.Abs( b[1] - a[1] ) <= most && Math.Abs( b[2] - a[2] ) <= most ) break;
			(bits, step) = bits switch { 16 => (12, 8), 12 => (11, 9), _ => (10, 10) };
		}

		// Each texel's place between the ends as they'll be decoded
		var from = new Vector4( Unquantize( a[0], bits ), Unquantize( a[1], bits ), Unquantize( a[2], bits ), 0 ) * (31.0f / 64.0f);
		var to = new Vector4( Unquantize( b[0], bits ), Unquantize( b[1], bits ), Unquantize( b[2], bits ), 0 ) * (31.0f / 64.0f);
		var line = to - from;
		var squared = line.LengthSquared();
		var scale = squared > 0 ? line * (15.0f / squared) : Vector4.Zero;
		ulong indices = 0;
		for ( int i = 0; i < 16; i++ )
		{
			// Sixteen steps close enough to even: 0 4 9 13 17 21 26 30 34 38 43 47 51 55 60 64 of 64
			var index = (int)Math.Clamp( Vector4.Dot( texels[i] - from, scale ) + 0.5f, 0, 15 );
			indices |= (ulong)index << (i * 4);
		}

		// The first texel's index has no top bit: it's in the line's first half, turning the line round if it isn't
		if ( (indices & 8) != 0 )
		{
			indices = ~indices;
			for ( int c = 0; c < 3; c++ ) (a[c], b[c]) = (b[c], a[c]);
		}

		Write( a, b, bits, step, indices, into );
	}

	// A half float's bits in the format's own 16-bit range (decoding multiplies by 31/64), at a number of bits
	static void Quantize( Vector4 colour, int bits, Span<int> into )
	{
		for ( int c = 0; c < 3; c++ ) into[c] = Math.Min( (int)(colour[c] * (64.0f / 31.0f) + 0.5f), 0xFFFF ) >> (16 - bits);
	}

	static int Unquantize( int value, int bits )
	{
		if ( bits >= 15 || value == 0 ) return value;
		return value == (1 << bits) - 1 ? 0xFFFF : ((value << 16) + 0x8000) >> bits;
	}

	static unsafe void Write( ReadOnlySpan<int> a, ReadOnlySpan<int> b, int bits, int step, ulong indices, ulong* into )
	{
		ulong header = bits switch { 16 => 0x0Fu, 12 => 0x0Bu, 11 => 0x07u, _ => 0x03u };
		header |= (ulong)(a[0] & 1023) << 5 | (ulong)(a[1] & 1023) << 15 | (ulong)(a[2] & 1023) << 25;

		// Ten bits a channel: the second end, or the step to it below the first's bits past ten, highest first
		UInt128 packed = header;
		for ( int c = 0; c < 3; c++ )
		{
			var second = bits == 10 ? b[c] : (b[c] - a[c]) & ((1 << step) - 1);
			for ( int bit = 10; bit < bits; bit++ ) second |= (a[c] >> bit & 1) << (step + bits - 1 - bit);
			packed |= (UInt128)(uint)second << (35 + c * 10);
		}

		// The first index is a bit short
		packed |= (UInt128)(indices & 7) << 65 | (UInt128)(indices >> 4) << 68;
		into[0] = (ulong)packed;
		into[1] = (ulong)(packed >> 64);
	}
}
