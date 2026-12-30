using System.Numerics;
using System.Runtime.Intrinsics;

namespace Borealis.Source2.Compression;

/// <summary>
/// Compresses opaque 8-bit RGBA images to BC7 quickly enough to do while loading: a quarter of the memory. Every block is
/// one line through its colours, sixteen steps along it (the format's mode 6).
/// </summary>
internal static class Bc7Encoder
{
	/// <summary>
	/// Compress an opaque image of tightly packed RGBA bytes and <paramref name="mips"/> levels of it, each half the last,
	/// smallest first as textures take them. Its alpha is taken as 255.
	/// </summary>
	internal static byte[] EncodeChain( ReadOnlySpan<byte> rgba, int width, int height, int mips )
	{
		var end = 0;
		for ( int mip = 0; mip < mips; mip++ ) end += BlockBytes( Math.Max( width >> mip, 1 ), Math.Max( height >> mip, 1 ) );

		var blocks = new byte[end];
		for ( int mip = 0; mip < mips; mip++ )
		{
			var size = BlockBytes( width, height );
			end -= size;
			Encode( rgba, width, height, blocks.AsSpan( end, size ) );
			if ( mip < mips - 1 ) rgba = Halve( rgba, ref width, ref height );
		}

		return blocks;
	}

	static int BlockBytes( int width, int height ) => (width + 3) / 4 * ((height + 3) / 4) * 16;

	static unsafe byte[] Halve( ReadOnlySpan<byte> from, ref int width, ref int height )
	{
		int across = Math.Max( width / 2, 1 ), down = Math.Max( height / 2, 1 ), stride = width * 4;
		var half = GC.AllocateUninitializedArray<byte>( across * down * 4 );
		fixed ( byte* source = from )
		fixed ( byte* target = half )
		{
			for ( int y = 0; y < down; y++ )
			{
				var top = source + (long)Math.Min( y * 2, height - 1 ) * stride;
				var bottom = source + (long)Math.Min( y * 2 + 1, height - 1 ) * stride;
				var row = target + (long)y * across * 4;
				var x = 0;
				var two = Vector128.Create( (ushort)2 );
				for ( ; x + 2 <= across && width > 1; x += 2 )
				{
					// Four texels of both rows, added down and then across
					var (upperLeft, upperRight) = Vector128.Widen( Vector128.Load( top + x * 8 ) );
					var (lowerLeft, lowerRight) = Vector128.Widen( Vector128.Load( bottom + x * 8 ) );
					var left = upperLeft + lowerLeft;
					var right = upperRight + lowerRight;
					var sum = Vector128.Create( left.GetLower() + left.GetUpper(), right.GetLower() + right.GetUpper() ) + two;
					Vector128.Narrow( sum >>> 2, Vector128<ushort>.Zero ).GetLower().Store( row + x * 4 );
				}

				for ( ; x < across; x++ )
				{
					int left = x * 8, right = width > 1 ? left + 4 : left;
					for ( int c = 0; c < 4; c++ ) row[x * 4 + c] = (byte)((top[left + c] + top[right + c] + bottom[left + c] + bottom[right + c] + 2) / 4);
				}
			}
		}

		(width, height) = (across, down);
		return half;
	}

	/// <summary>Compress an image into its rows of 16-byte blocks, on every core.</summary>
	internal static unsafe void Encode( ReadOnlySpan<byte> rgba, int width, int height, Span<byte> blocks )
	{
		int across = (width + 3) / 4, down = (height + 3) / 4;
		if ( rgba.Length < (long)width * height * 4 || blocks.Length < (long)across * down * 16 ) throw new ArgumentException( "The image or its blocks are too small" );

		fixed ( byte* from = rgba )
		fixed ( byte* to = blocks )
		{
			var source = (nint)from;
			var target = (nint)to;
			if ( down < 16 )
			{
				for ( int y = 0; y < down; y++ ) EncodeRow( (byte*)source, width, height, y, (ulong*)target + y * across * 2 );
				return;
			}

			System.Threading.Tasks.Parallel.For( 0, down, y => EncodeRow( (byte*)source, width, height, y, (ulong*)target + y * across * 2 ) );
		}
	}

	static unsafe void EncodeRow( byte* image, int width, int height, int blockY, ulong* into )
	{
		var edge = stackalloc byte[64];
		int stride = width * 4, top = blockY * 4;
		for ( int x = 0; x < width; x += 4, into += 2 )
		{
			if ( x + 4 <= width && top + 4 <= height )
			{
				EncodeBlock( image + (long)top * stride + x * 4, stride, into );
				continue;
			}

			// Past the edge of a mip smaller than a block: the edge's own texel
			for ( int i = 0; i < 16; i++ )
				((uint*)edge)[i] = ((uint*)(image + (long)Math.Min( top + (i >> 2), height - 1 ) * stride))[Math.Min( x + (i & 3), width - 1 )];
			EncodeBlock( edge, 16, into );
		}
	}

	// A block's texels a channel at a time, a row of four to a vector
	static unsafe void EncodeBlock( byte* texels, int stride, ulong* into )
	{
		var r = stackalloc Vector128<float>[12];
		var g = r + 4;
		var b = r + 8;
		Vector128<float> red = default, green = default, blue = default;
		for ( int y = 0; y < 4; y++ )
		{
			var row = Vector128.Load( (uint*)(texels + (long)y * stride) );
			var low = Vector128.Create( 255u );
			red += r[y] = Vector128.ConvertToSingle( (row & low).AsInt32() );
			green += g[y] = Vector128.ConvertToSingle( (row >>> 8 & low).AsInt32() );
			blue += b[y] = Vector128.ConvertToSingle( (row >>> 16 & low).AsInt32() );
		}

		var mean = new Vector3( Vector128.Sum( red ), Vector128.Sum( green ), Vector128.Sum( blue ) ) * (1 / 16.0f);
		Vector128<float> rr = default, rg = default, rb = default, gg = default, gb = default, bb = default;
		for ( int y = 0; y < 4; y++ )
		{
			var dr = r[y] - Vector128.Create( mean.X );
			var dg = g[y] - Vector128.Create( mean.Y );
			var db = b[y] - Vector128.Create( mean.Z );
			rr += dr * dr;
			rg += dr * dg;
			rb += dr * db;
			gg += dg * dg;
			gb += dg * db;
			bb += db * db;
		}

		// The covariance's longest axis, from the widest channel's row
		var acrossRed = new Vector3( Vector128.Sum( rr ), Vector128.Sum( rg ), Vector128.Sum( rb ) );
		var acrossGreen = new Vector3( acrossRed.Y, Vector128.Sum( gg ), Vector128.Sum( gb ) );
		var acrossBlue = new Vector3( acrossRed.Z, acrossGreen.Z, Vector128.Sum( bb ) );
		var axis = acrossRed.X >= acrossGreen.Y && acrossRed.X >= acrossBlue.Z ? acrossRed : acrossGreen.Y >= acrossBlue.Z ? acrossGreen : acrossBlue;
		Vector3 start = mean, end = mean;
		if ( axis != Vector3.Zero )
		{
			for ( int i = 0; i < 4; i++ )
			{
				axis /= Math.Max( Math.Max( Math.Abs( axis.X ), Math.Abs( axis.Y ) ), Math.Max( Math.Abs( axis.Z ), 1e-20f ) );
				axis = acrossRed * axis.X + acrossGreen * axis.Y + acrossBlue * axis.Z;
			}

			axis = Vector3.Normalize( axis );
			var first = Vector128.Create( float.MaxValue );
			var last = Vector128.Create( float.MinValue );
			for ( int y = 0; y < 4; y++ )
			{
				var along = r[y] * axis.X + g[y] * axis.Y + b[y] * axis.Z;
				first = Vector128.Min( first, along );
				last = Vector128.Max( last, along );
			}

			var middle = Vector3.Dot( mean, axis );
			start = mean + axis * (Math.Min( Math.Min( first[0], first[1] ), Math.Min( first[2], first[3] ) ) - middle);
			end = mean + axis * (Math.Max( Math.Max( last[0], last[1] ), Math.Max( last[2], last[3] ) ) - middle);
		}

		start = Quantize( start );
		end = Quantize( end );

		// Each texel's place between the ends as they'll be decoded: sixteen steps, close enough to even
		var from = start * 2 + Vector3.One;
		var line = (end - start) * 2;
		var squared = line.LengthSquared();
		var scale = squared > 0 ? line * (15 / squared) : Vector3.Zero;
		var origin = Vector128.Create( 0.5f - Vector3.Dot( from, scale ) );
		ulong indices = 0;
		for ( int y = 0; y < 4; y++ )
		{
			var place = r[y] * scale.X + g[y] * scale.Y + b[y] * scale.Z + origin;
			var index = Vector128.ConvertToInt32( Vector128.Min( Vector128.Max( place, Vector128<float>.Zero ), Vector128.Create( 15.0f ) ) );
			indices |= (ulong)(uint)(index[0] | index[1] << 4 | index[2] << 8 | index[3] << 12) << (y * 16);
		}

		// The first texel's index has no top bit: it's in the line's first half, turning the line round if it isn't
		if ( (indices & 8) != 0 )
		{
			indices = ~indices;
			(start, end) = (end, start);
		}

		// Seven bits an end's channel, and one bit all of an end's channels share, below them: 1, which alpha needs to be 255
		into[0] = 1ul << 6 | (ulong)start.X << 7 | (ulong)end.X << 14 | (ulong)start.Y << 21 | (ulong)end.Y << 28 | (ulong)start.Z << 35 | (ulong)end.Z << 42 | 127ul << 49 | 127ul << 56 | 1ul << 63;
		into[1] = 1 | (indices & 7) << 1 | (indices >> 4) << 4;
	}

	// The nearest of the ends' values, which are the odd ones
	static Vector3 Quantize( Vector3 colour ) => Vector3.Truncate( Vector3.Clamp( colour * 0.5f, Vector3.Zero, new Vector3( 127 ) ) );
}
