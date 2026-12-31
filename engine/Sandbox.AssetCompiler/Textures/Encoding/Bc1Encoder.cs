using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Sandbox.AssetCompiler.Textures;

using Floats = Vector256<float>;
using Ints = Vector256<int>;

/// <summary>
/// Encodes the colors of eight blocks at once, as BC1 and BC3 have them. Texels are put in order along the line that fits them
/// best, and every way to share that order between a block's four (or three) colors is tried, each with the ends that are
/// best for it. Then the ends' channels are moved by single steps while that helps.
/// </summary>
static class Bc1Encoder
{
	/// <summary>One way to share 16 texels in order between colors, with what finding the best ends for it takes.</summary>
	readonly record struct Split( byte First, byte Second, byte Third, float AA, float AB, float BB, float Factor );

	static readonly Split[] four = Splits( 4 ), three = Splits( 3 );

	/// <summary>For each value of a channel, the pair of ends whose first color between them is nearest, for red and blue and then green.</summary>
	static readonly float[] singlesOfFour = [.. Singles( 31, 2 / 3f ), .. Singles( 63, 2 / 3f )], singlesOfThree = [.. Singles( 31, 0.5f ), .. Singles( 63, 0.5f )];

	static Split[] Splits( int colors )
	{
		var splits = new List<Split>();
		for ( var i = 0; i <= 16; i++ )
		{
			for ( var j = i; j <= 16; j++ )
			{
				for ( var k = colors == 3 ? j : 16; k >= j; k-- )
				{
					int second = j - i, third = colors == 3 ? 0 : k - j, last = 16 - (colors == 3 ? j : k);
					var near = colors == 3 ? 0.5f : 2 / 3f;
					var far = 1 - near;
					var aa = i + second * near * near + third * far * far;
					var bb = last + second * far * far + third * near * near;
					var ab = (second + third) * near * far;
					var determinant = aa * bb - ab * ab;
					if ( determinant > 1e-3f ) splits.Add( new( (byte)i, (byte)j, (byte)k, aa, ab, bb, 1 / determinant ) );
				}
			}
		}
		return [.. splits];
	}

	static float[] Singles( int most, float near )
	{
		var pairs = new float[512];
		for ( var value = 0; value < 256; value++ )
		{
			var best = float.MaxValue;
			for ( var a = 0; a <= most; a++ )
			{
				for ( var b = 0; b <= most; b++ )
				{
					// Cards round what's between the ends differently, less so the closer those are
					var error = MathF.Abs( float.Lerp( Expand( b, most ), Expand( a, most ), near ) - value ) + MathF.Abs( Expand( a, most ) - Expand( b, most ) ) * 0.01f;
					if ( error >= best ) continue;
					(best, pairs[value * 2], pairs[value * 2 + 1]) = (error, a, b);
				}
			}
		}
		return pairs;
	}

	static float Expand( int value, int most ) => most == 31 ? value << 3 | value >> 2 : value << 2 | value >> 4;

	/// <summary>Two colors in steps of 5, 6 and 5 bits.</summary>
	struct Ends
	{
		public Floats R0, G0, B0, R1, G1, B1;

		public static Ends Select( Floats mask, in Ends one, in Ends other ) => new()
		{
			R0 = Vector256.ConditionalSelect( mask, one.R0, other.R0 ),
			G0 = Vector256.ConditionalSelect( mask, one.G0, other.G0 ),
			B0 = Vector256.ConditionalSelect( mask, one.B0, other.B0 ),
			R1 = Vector256.ConditionalSelect( mask, one.R1, other.R1 ),
			G1 = Vector256.ConditionalSelect( mask, one.G1, other.G1 ),
			B1 = Vector256.ConditionalSelect( mask, one.B1, other.B1 ),
		};
	}

	/// <param name="texels">16 texels of eight blocks for red, then green, then blue. Each a whole number up to 255.</param>
	/// <param name="blocks">Gets eight blocks, each <paramref name="step"/> after the one before.</param>
	/// <param name="weights">How much errors of each channel count.</param>
	/// <param name="canHaveThree">Blocks can have three colors, which BC3's can't.</param>
	[SkipLocalsInit]
	public static void Encode( ReadOnlySpan<Floats> texels, Span<ulong> blocks, int step, System.Numerics.Vector3 weights, bool canHaveThree, bool fast )
	{
		texels = texels[..48];
		var best = new Best { Error = Vector256.Create( float.MaxValue ) };
		best.Try( texels, Single( texels, singlesOfFour ), Floats.Zero, weights );
		if ( canHaveThree ) best.Try( texels, Single( texels, singlesOfThree ), Floats.AllBitsSet, weights );
		if ( Vector256.GreaterThanAny( best.Error, Vector256.Create( 2f ) ) )
		{
			Span<Floats> sums = stackalloc Floats[17 * 3];
			Sort( texels, weights, sums );
			best.Try( texels, Fit( sums, four, weights ), Floats.Zero, weights );
			if ( canHaveThree ) best.Try( texels, Fit( sums, three, weights ), Floats.AllBitsSet, weights );
		}

		for ( var pass = 0; pass < (fast ? 0 : 4); pass++ )
		{
			var before = best.Error;
			for ( var channel = 0; channel < 6; channel++ )
			{
				best.Nudge( texels, channel, 1, weights );
				best.Nudge( texels, channel, -1, weights );
			}
			if ( Vector256.EqualsAll( before, best.Error ) ) break;
		}
		Store( texels, best.Ends, best.IsThree, weights, blocks, step );
	}

	/// <summary>The best ends found so far.</summary>
	struct Best
	{
		public Ends Ends;
		public Floats IsThree, Error;

		public void Try( ReadOnlySpan<Floats> texels, in Ends ends, Floats three, System.Numerics.Vector3 weights )
		{
			var tried = Measure( texels, ends, three, weights );
			var better = Vector256.LessThan( tried, Error );
			Error = Vector256.ConditionalSelect( better, tried, Error );
			IsThree = Vector256.ConditionalSelect( better, three, IsThree );
			Ends = Ends.Select( better, ends, Ends );
		}

		public void Nudge( ReadOnlySpan<Floats> texels, int channel, float by, System.Numerics.Vector3 weights )
		{
			var ends = Ends;
			ref var value = ref Unsafe.Add( ref ends.R0, channel );
			value = Vector256.Clamp( value + Vector256.Create( by ), Floats.Zero, Vector256.Create( channel % 3 == 1 ? 63f : 31f ) );
			Try( texels, ends, IsThree, weights );
		}
	}

	/// <summary>The best ends for blocks that only have one color. Others get those for their average.</summary>
	static Ends Single( ReadOnlySpan<Floats> texels, float[] singles )
	{
		var ends = new Ends();
		for ( var c = 0; c < 3; c++ )
		{
			var sum = Floats.Zero;
			for ( var i = 0; i < 16; i++ ) sum += texels[c * 16 + i];
			var at = Vector256.ConvertToInt32( Vector256.Round( sum * (1 / 16f) ) ) * 2 + Vector256.Create( c == 1 ? 512 : 0 );
			var (one, other) = (Floats.Zero, Floats.Zero);
			for ( var lane = 0; lane < 8; lane++ )
			{
				one = one.WithElement( lane, singles[at[lane]] );
				other = other.WithElement( lane, singles[at[lane] + 1] );
			}
			Unsafe.Add( ref ends.R0, c ) = one;
			Unsafe.Add( ref ends.R1, c ) = other;
		}
		return ends;
	}

	/// <summary>
	/// Puts each block's texels in order along the line through them, and adds them up: the sum of the first n is at n.
	/// </summary>
	[SkipLocalsInit]
	static void Sort( ReadOnlySpan<Floats> texels, System.Numerics.Vector3 weights, Span<Floats> sums )
	{
		var (wr, wg, wb) = (Vector256.Create( MathF.Sqrt( weights.X ) ), Vector256.Create( MathF.Sqrt( weights.Y ) ), Vector256.Create( MathF.Sqrt( weights.Z ) ));
		var (mr, mg, mb) = (Floats.Zero, Floats.Zero, Floats.Zero);
		for ( var i = 0; i < 16; i++ )
		{
			mr += texels[i];
			mg += texels[16 + i];
			mb += texels[32 + i];
		}
		(mr, mg, mb) = (mr * (1 / 16f), mg * (1 / 16f), mb * (1 / 16f));

		var (rr, rg, rb, gg, gb, bb) = (Floats.Zero, Floats.Zero, Floats.Zero, Floats.Zero, Floats.Zero, Floats.Zero);
		for ( var i = 0; i < 16; i++ )
		{
			var r = (texels[i] - mr) * wr;
			var g = (texels[16 + i] - mg) * wg;
			var b = (texels[32 + i] - mb) * wb;
			rr += r * r;
			rg += r * g;
			rb += r * b;
			gg += g * g;
			gb += g * b;
			bb += b * b;
		}
		var (x, y, z) = Axis( rr, rg, rb, gg, gb, bb );
		(x, y, z) = (x * wr, y * wg, z * wb);

		// Places along the line, as whole numbers so that sorting is exact, and the colors that go with them
		Span<Ints> keys = stackalloc Ints[16];
		Span<Ints> colors = stackalloc Ints[16];
		for ( var i = 0; i < 16; i++ )
		{
			keys[i] = Vector256.ConvertToInt32( (texels[i] * x + texels[16 + i] * y + texels[32 + i] * z) * 4096f );
			colors[i] = Vector256.ConvertToInt32( texels[i] + texels[16 + i] * 256f + texels[32 + i] * 65536f );
		}
		foreach ( var (one, other) in network )
		{
			var (a, b) = (keys[one], keys[other]);
			var swap = Vector256.GreaterThan( a, b );
			keys[one] = Vector256.Min( a, b );
			keys[other] = Vector256.Max( a, b );
			var difference = (colors[one] ^ colors[other]) & swap;
			colors[one] ^= difference;
			colors[other] ^= difference;
		}

		sums[0] = sums[17] = sums[34] = Floats.Zero;
		for ( var i = 0; i < 16; i++ )
		{
			sums[i + 1] = sums[i] + Vector256.ConvertToSingle( colors[i] & Vector256.Create( 255 ) );
			sums[i + 18] = sums[i + 17] + Vector256.ConvertToSingle( colors[i] >>> 8 & Vector256.Create( 255 ) );
			sums[i + 35] = sums[i + 34] + Vector256.ConvertToSingle( colors[i] >>> 16 );
		}
	}

	/// <summary>The direction points are spread most in, from how their channels vary together.</summary>
	public static (Floats X, Floats Y, Floats Z) Axis( Floats rr, Floats rg, Floats rb, Floats gg, Floats gb, Floats bb )
	{
		// Starts from the row of the channel that varies most, which is never at a right angle to it
		var isRed = Vector256.GreaterThanOrEqual( rr, gg ) & Vector256.GreaterThanOrEqual( rr, bb );
		var isGreen = Vector256.GreaterThanOrEqual( gg, bb );
		var x = Vector256.ConditionalSelect( isRed, rr, Vector256.ConditionalSelect( isGreen, rg, rb ) );
		var y = Vector256.ConditionalSelect( isRed, rg, Vector256.ConditionalSelect( isGreen, gg, gb ) );
		var z = Vector256.ConditionalSelect( isRed, rb, Vector256.ConditionalSelect( isGreen, gb, bb ) );
		for ( var i = 0; i < 6; i++ )
		{
			var scale = Floats.One / Vector256.Max( Vector256.Max( Vector256.Abs( x ), Vector256.Abs( y ) ), Vector256.Max( Vector256.Abs( z ), Vector256.Create( 1e-12f ) ) );
			(x, y, z) = (x * scale, y * scale, z * scale);
			(x, y, z) = (rr * x + rg * y + rb * z, rg * x + gg * y + gb * z, rb * x + gb * y + bb * z);
		}
		var length = Vector256.Sqrt( x * x + y * y + z * z );
		var isNone = Vector256.LessThan( length, Vector256.Create( 1e-12f ) );
		length = Vector256.ConditionalSelect( isNone, Floats.One, length );
		return (x / length, y / length, z / length);
	}

	/// <summary>Pairs of 16 to put in order, one after another, so that all are.</summary>
	static readonly (int, int)[] network =
	[
		(0, 13), (1, 12), (2, 15), (3, 14), (4, 8), (5, 6), (7, 11), (9, 10),
		(0, 5), (1, 7), (2, 9), (3, 4), (6, 13), (8, 14), (10, 15), (11, 12),
		(0, 1), (2, 3), (4, 5), (6, 8), (7, 9), (10, 11), (12, 13), (14, 15),
		(0, 2), (1, 3), (4, 10), (5, 11), (6, 7), (8, 9), (12, 14), (13, 15),
		(1, 2), (3, 12), (4, 6), (5, 7), (8, 10), (9, 11), (13, 14),
		(1, 4), (2, 6), (5, 8), (7, 10), (9, 13), (11, 14),
		(2, 4), (3, 6), (9, 12), (11, 13),
		(3, 5), (6, 8), (7, 9), (10, 12),
		(3, 4), (5, 6), (7, 8), (9, 10), (11, 12),
		(6, 7), (8, 9),
	];

	/// <summary>Tries every split of the texels in order, and returns the ends of the best.</summary>
	[SkipLocalsInit]
	[MethodImpl( MethodImplOptions.AggressiveOptimization )]
	static Ends Fit( ReadOnlySpan<Floats> sums, Split[] splits, System.Numerics.Vector3 weights )
	{
		var near = Vector256.Create( splits == three ? 0.5f : 2 / 3f );
		var far = Floats.One - near;
		var best = new Ends();
		var error = Vector256.Create( float.MaxValue );
		Span<Floats> tried = stackalloc Floats[6];
		ref var sum = ref System.Runtime.InteropServices.MemoryMarshal.GetReference( sums );
		foreach ( ref readonly var split in splits.AsSpan() )
		{
			var (aa, ab, bb, factor) = (Vector256.Create( split.AA ), Vector256.Create( split.AB ), Vector256.Create( split.BB ), Vector256.Create( split.Factor ));
			var total = Floats.Zero;
			for ( var c = 0; c < 3; c++ )
			{
				ref var channel = ref Unsafe.Add( ref sum, c * 17 );
				var first = Unsafe.Add( ref channel, split.First );
				var second = Unsafe.Add( ref channel, split.Second );
				var third = Unsafe.Add( ref channel, split.Third );
				var xa = first + (second - first) * near + (third - second) * far;
				var xb = Unsafe.Add( ref channel, 16 ) - xa;

				var most = Vector256.Create( c == 1 ? 63f : 31f );
				var scale = Vector256.Create( c == 1 ? 63 / 255f : 31 / 255f );
				var size = Vector256.Create( c == 1 ? 255 / 63f : 255 / 31f );
				var a = Vector256.Clamp( Vector256.Round( (xa * bb - xb * ab) * factor * scale ), Floats.Zero, most );
				var b = Vector256.Clamp( Vector256.Round( (xb * aa - xa * ab) * factor * scale ), Floats.Zero, most );
				tried[c] = a;
				tried[c + 3] = b;
				a *= size;
				b *= size;
				total += Vector256.Create( weights[c] ) * (a * (a * aa - xa * 2) + b * (b * bb - xb * 2) + a * b * ab * 2);
			}

			var better = Vector256.LessThan( total, error );
			if ( better == Floats.Zero ) continue;
			error = Vector256.ConditionalSelect( better, total, error );
			best.R0 = Vector256.ConditionalSelect( better, tried[0], best.R0 );
			best.G0 = Vector256.ConditionalSelect( better, tried[1], best.G0 );
			best.B0 = Vector256.ConditionalSelect( better, tried[2], best.B0 );
			best.R1 = Vector256.ConditionalSelect( better, tried[3], best.R1 );
			best.G1 = Vector256.ConditionalSelect( better, tried[4], best.G1 );
			best.B1 = Vector256.ConditionalSelect( better, tried[5], best.B1 );
		}
		return best;
	}

	/// <summary>The colors a block has, one after another for red, green and blue. The fourth of three is the third again.</summary>
	static void Palette( in Ends ends, Floats isThree, Span<Floats> colors )
	{
		for ( var c = 0; c < 3; c++ )
		{
			var a = Unsafe.Add( ref Unsafe.AsRef( in ends.R0 ), c );
			var b = Unsafe.Add( ref Unsafe.AsRef( in ends.R1 ), c );
			var (up, down) = c == 1 ? (4f, 1 / 16f) : (8f, 1 / 4f);
			a = a * up + Vector256.Floor( a * down );
			b = b * up + Vector256.Floor( b * down );
			var middle = (a + b) * 0.5f;
			colors[c * 4] = a;
			colors[c * 4 + 1] = b;
			colors[c * 4 + 2] = Vector256.ConditionalSelect( isThree, middle, (a * 2 + b) * (1 / 3f) );
			colors[c * 4 + 3] = Vector256.ConditionalSelect( isThree, middle, (a + b * 2) * (1 / 3f) );
		}
	}

	/// <summary>How far the texels are from the nearest colors, squared.</summary>
	[SkipLocalsInit]
	[MethodImpl( MethodImplOptions.AggressiveOptimization )]
	static Floats Measure( ReadOnlySpan<Floats> texels, in Ends ends, Floats isThree, System.Numerics.Vector3 weights )
	{
		Span<Floats> colors = stackalloc Floats[12];
		Palette( ends, isThree, colors );
		var (wr, wg, wb) = (Vector256.Create( weights.X ), Vector256.Create( weights.Y ), Vector256.Create( weights.Z ));
		var error = Floats.Zero;
		for ( var i = 0; i < 16; i++ )
		{
			var (r, g, b) = (texels[i], texels[16 + i], texels[32 + i]);
			var least = Vector256.Create( float.MaxValue );
			for ( var c = 0; c < 4; c++ )
			{
				var dr = r - colors[c];
				var dg = g - colors[4 + c];
				var db = b - colors[8 + c];
				least = Vector256.Min( least, dr * dr * wr + dg * dg * wg + db * db * wb );
			}
			error += least;
		}
		return error;
	}

	[SkipLocalsInit]
	static void Store( ReadOnlySpan<Floats> texels, in Ends ends, Floats isThree, System.Numerics.Vector3 weights, Span<ulong> blocks, int step )
	{
		Span<Floats> colors = stackalloc Floats[12];
		Palette( ends, isThree, colors );
		var (wr, wg, wb) = (Vector256.Create( weights.X ), Vector256.Create( weights.Y ), Vector256.Create( weights.Z ));
		var a = Vector256.ConvertToInt32( ends.R0 * 2048f + ends.G0 * 32f + ends.B0 );
		var b = Vector256.ConvertToInt32( ends.R1 * 2048f + ends.G1 * 32f + ends.B1 );

		// Four colors need the first end to be larger, and three need it not to be. The other way round the indices swap too.
		// Equal ends always mean three, but then every index is 0
		var three = isThree.AsInt32();
		var swap = Vector256.ConditionalSelect( three, Vector256.GreaterThan( a, b ), Vector256.LessThan( a, b ) );
		var flip = swap & Vector256<int>.One;
		var isEqual = Vector256.Equals( a, b );
		var indices = Ints.Zero;
		for ( var i = 0; i < 16; i++ )
		{
			var (r, g, blue) = (texels[i], texels[16 + i], texels[32 + i]);
			var least = Vector256.Create( float.MaxValue );
			var index = Ints.Zero;
			for ( var c = 0; c < 4; c++ )
			{
				var dr = r - colors[c];
				var dg = g - colors[4 + c];
				var db = blue - colors[8 + c];
				var distance = dr * dr * wr + dg * dg * wg + db * db * wb;
				var better = Vector256.LessThan( distance, least );
				least = Vector256.Min( least, distance );
				index = Vector256.ConditionalSelect( better.AsInt32(), Vector256.Create( c ), index );
			}
			index ^= Vector256.AndNot( flip, three & Vector256.Equals( index, Vector256.Create( 2 ) ) );
			indices |= Vector256.AndNot( index, isEqual ) << (i * 2);
		}

		var first = Vector256.ConditionalSelect( swap, b, a );
		var second = Vector256.ConditionalSelect( swap, a, b );
		for ( var lane = 0; lane < 8; lane++ ) blocks[lane * step] = (uint)first[lane] | (ulong)(uint)second[lane] << 16 | (ulong)(uint)indices[lane] << 32;
	}
}
