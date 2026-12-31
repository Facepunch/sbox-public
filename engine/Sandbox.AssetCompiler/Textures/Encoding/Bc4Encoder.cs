using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Sandbox.AssetCompiler.Textures;

using Floats = Vector256<float>;

/// <summary>
/// Encodes one channel of eight blocks at once, as BC4 has it. A block has two values and either six between them, or four and
/// both 0 and 255. Both ways are fitted, and then every pair of values near the best is tried.
/// </summary>
static class Bc4Encoder
{
	/// <summary>Texels this close to 0 or 255 can be better off as exactly that, with the values for the rest closer together.</summary>
	const float NearEnd = 24;

	/// <summary>How much closer other ends have to be than a block's own least and most, which more blocks share.</summary>
	const float CompactGain = 4;

	/// <summary>How many of a block's values are past its texels at each end.</summary>
	static readonly (int Before, int After)[] outside = [(1, 0), (0, 1), (1, 1)];

	static readonly (int A, int B)[] neighbours = [(1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (-1, -1), (1, -1), (-1, 1)];

	/// <param name="texels">16 texels of eight blocks, each a whole number up to 255.</param>
	/// <param name="blocks">Gets eight blocks, each <paramref name="step"/> after the one before.</param>
	[SkipLocalsInit]
	public static void Encode( ReadOnlySpan<Floats> texels, Span<ulong> blocks, int step, bool fast, bool compact )
	{
		texels = texels[..16];
		var (low, high) = (texels[0], texels[0]);
		var limit = Vector256.Create( 255f );
		foreach ( var texel in texels )
		{
			low = Vector256.Min( low, texel );
			high = Vector256.Max( high, texel );
		}

		var (a, b) = (high, low);
		var error = Fit( texels, ref a, ref b, false, fast, compact );
		var six = Vector256<int>.Zero;

		// When both ways are as close, one whose 0 and 255 don't change with the values is better to share bytes with
		var isSteady = Vector256.Equals( low, Floats.Zero ) | Vector256.Equals( high, limit ) | Vector256.Equals( low, high );
		TrySix( texels, 0 );
		var near = Vector256.Create( NearEnd );
		if ( !fast && Vector256.GreaterThanAny( error, Floats.Zero ) && Vector256.LessThanOrEqualAny( low, near ) | Vector256.GreaterThanOrEqualAny( high, limit - near ) ) TrySix( texels, NearEnd );

		// Blocks of one color get the same indices as white ones have, whatever the color, which compresses best
		a = Vector256.ConditionalSelect( Vector256.Equals( a, b ) & Vector256.GreaterThan( b, Floats.Zero ), b - Floats.One, a );

		// Where each texel is between the values, then its index
		var steps = Vector256.ConditionalSelect( six.AsSingle(), Vector256.Create( 5f ), Vector256.Create( 7f ) );
		var scale = Divide( steps, b - a );
		var each = (b - a) / steps;
		Span<ulong> indices = stackalloc ulong[8];
		indices.Clear();
		for ( var i = 0; i < 16; i++ )
		{
			var at = Vector256.Clamp( Vector256.Round( (texels[i] - a) * scale ), Floats.Zero, steps );
			var distance = Vector256.Abs( texels[i] - (a + at * each) );
			var index = Vector256.ConvertToInt32( at ) + Vector256<int>.One;
			index = Vector256.ConditionalSelect( Vector256.Equals( at, steps ).AsInt32(), Vector256<int>.One, index );
			index = Vector256.ConditionalSelect( Vector256.Equals( at, Floats.Zero ).AsInt32(), Vector256<int>.Zero, index );
			index = Vector256.ConditionalSelect( Vector256.LessThan( texels[i], distance ).AsInt32() & six, Vector256.Create( 6 ), index );
			index = Vector256.ConditionalSelect( Vector256.LessThan( limit - texels[i], distance ).AsInt32() & six, Vector256.Create( 7 ), index );
			for ( var lane = 0; lane < 8; lane++ ) indices[lane] |= (ulong)index[lane] << (16 + i * 3);
		}
		for ( var lane = 0; lane < 8; lane++ ) blocks[lane * step] = indices[lane] | (ulong)a[lane] | (ulong)b[lane] << 8;

		void TrySix( ReadOnlySpan<Floats> texels, float near )
		{
			var (c, d) = (limit, Floats.Zero);
			foreach ( var texel in texels )
			{
				var isEnd = Vector256.LessThanOrEqual( texel, Vector256.Create( near ) ) | Vector256.GreaterThanOrEqual( texel, Vector256.Create( 255 - near ) );
				c = Vector256.ConditionalSelect( isEnd, c, Vector256.Min( c, texel ) );
				d = Vector256.ConditionalSelect( isEnd, d, Vector256.Max( d, texel ) );
			}

			// All black and white, there's nothing between them to fit
			var isEmpty = Vector256.GreaterThan( c, d );
			c = Vector256.ConditionalSelect( isEmpty, Floats.Zero, c );
			d = Vector256.ConditionalSelect( isEmpty, limit, d );
			var other = Fit( texels, ref c, ref d, true, fast, compact );
			var better = Vector256.LessThan( other, error ) | Vector256.Equals( other, error ) & isSteady;
			error = Vector256.Min( error, other );
			six |= better.AsInt32();
			a = Vector256.ConditionalSelect( better, c, a );
			b = Vector256.ConditionalSelect( better, d, b );
		}
	}

	/// <summary>Moves two values to where they're closest to the texels, and returns how far they are then, squared.</summary>
	/// <param name="six">The first is the lower one, and 0 and 255 can be used as well.</param>
	static Floats Fit( ReadOnlySpan<Floats> texels, ref Floats a, ref Floats b, bool six, bool fast, bool compact )
	{
		var (startA, startB, range) = (a, b, b - a);
		var error = Vector256.Create( float.MaxValue );
		if ( compact )
		{
			Take( Measure( texels, startA, startB, six, out _, out _ ), startA, startB, ref error, ref a, ref b );
			error = Vector256.Max( Floats.Zero, error - Vector256.Create( CompactGain ) );
		}
		Settle( texels, startA, startB, ref error, ref a, ref b );
		if ( fast || Vector256.EqualsAll( error, Floats.Zero ) ) return error;

		// Values past the block's darkest or brightest texel can put the ones between them in better places
		foreach ( var (before, after) in outside )
		{
			var step = range / ((six ? 5 : 7) - before - after);
			var limit = Vector256.Create( 255f );
			Settle( texels, Vector256.Clamp( Vector256.Round( startA - step * before ), Floats.Zero, limit ), Vector256.Clamp( Vector256.Round( startB + step * after ), Floats.Zero, limit ), ref error, ref a, ref b );
		}

		for ( var pass = 0; pass < 3; pass++ )
		{
			var (fromA, fromB, before) = (a, b, error);
			foreach ( var (stepA, stepB) in neighbours )
			{
				var tryA = Vector256.Clamp( fromA + Vector256.Create( (float)stepA ), Floats.Zero, Vector256.Create( 255f ) );
				var tryB = Vector256.Clamp( fromB + Vector256.Create( (float)stepB ), Floats.Zero, Vector256.Create( 255f ) );
				Take( Measure( texels, tryA, tryB, six, out _, out _ ), tryA, tryB, ref error, ref a, ref b );
			}
			if ( Vector256.EqualsAll( error, before ) ) break;
		}
		return error;

		void Settle( ReadOnlySpan<Floats> texels, Floats tryA, Floats tryB, ref Floats error, ref Floats a, ref Floats b )
		{
			for ( var pass = 0; pass < (fast ? 2 : 4); pass++ )
			{
				var tried = Measure( texels, tryA, tryB, six, out var betterA, out var betterB );
				Take( tried, tryA, tryB, ref error, ref a, ref b );
				if ( Vector256.EqualsAll( betterA, tryA ) && Vector256.EqualsAll( betterB, tryB ) ) break;
				(tryA, tryB) = (betterA, betterB);
			}
		}

		void Take( Floats tried, Floats tryA, Floats tryB, ref Floats error, ref Floats a, ref Floats b )
		{
			// Which of the values is larger says what the indices mean
			var isRight = six ? Vector256.LessThanOrEqual( tryA, tryB ) : Vector256.GreaterThan( tryA, tryB );
			var better = Vector256.LessThan( tried, error ) & isRight;
			error = Vector256.ConditionalSelect( better, tried, error );
			a = Vector256.ConditionalSelect( better, tryA, a );
			b = Vector256.ConditionalSelect( better, tryB, b );
		}
	}

	/// <summary>How far the texels are from the nearest values, squared, and which two values would have been best for the same indices.</summary>
	[MethodImpl( MethodImplOptions.AggressiveOptimization )]
	static Floats Measure( ReadOnlySpan<Floats> texels, Floats a, Floats b, bool six, out Floats betterA, out Floats betterB )
	{
		var steps = Vector256.Create( six ? 5f : 7f );
		var scale = Divide( steps, b - a );
		var each = (b - a) * Vector256.Create( six ? 1 / 5f : 1 / 7f );
		var (error, aa, ab, bb, xa, xb) = (Floats.Zero, Floats.Zero, Floats.Zero, Floats.Zero, Floats.Zero, Floats.Zero);
		var fraction = Vector256.Create( six ? 1 / 5f : 1 / 7f );
		foreach ( var texel in texels )
		{
			var at = Vector256.Clamp( Vector256.Round( (texel - a) * scale ), Floats.Zero, steps );
			var off = texel - (a + at * each);
			var squared = off * off;
			var toB = at * fraction;
			var toA = Floats.One - toB;
			if ( six )
			{
				var white = Vector256.Create( 255f ) - texel;
				var ends = Vector256.Min( texel * texel, white * white );
				var isBetween = Vector256.LessThanOrEqual( squared, ends );
				squared = Vector256.Min( squared, ends );
				toA &= isBetween;
				toB &= isBetween;
			}
			error += squared;
			aa += toA * toA;
			ab += toA * toB;
			bb += toB * toB;
			xa += toA * texel;
			xb += toB * texel;
		}

		var determinant = aa * bb - ab * ab;
		var canSolve = Vector256.GreaterThan( determinant, Vector256.Create( 1e-4f ) );
		var most = Vector256.Create( 255f );
		betterA = Vector256.ConditionalSelect( canSolve, Vector256.Clamp( Vector256.Round( (xa * bb - xb * ab) / determinant ), Floats.Zero, most ), a );
		betterB = Vector256.ConditionalSelect( canSolve, Vector256.Clamp( Vector256.Round( (xb * aa - xa * ab) / determinant ), Floats.Zero, most ), b );
		return error;
	}

	static Floats Divide( Floats value, Floats by ) => Vector256.ConditionalSelect( Vector256.Equals( by, Floats.Zero ), Floats.Zero, value / by );
}
