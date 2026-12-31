using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Sandbox.AssetCompiler.Textures;

using Floats = Vector256<float>;
using Ints = Vector256<int>;

/// <summary>Fits lines of colors to the texels of eight blocks at once, for formats whose blocks have the ends of a few lines.</summary>
static class ColorLines
{
	/// <summary>What one try needs, kept together so that it's only made room for once.</summary>
	public ref struct Work
	{
		public Span<Floats> Texels;
		public Span<Floats> Weights;
		public Span<Floats> Masks;
		public Span<Floats> Solution;
		public Span<Floats> Best;
		public Floats Error;

		/// <summary>Keeps the solution for the blocks it's better for.</summary>
		public void Take( Floats error )
		{
			var better = Vector256.LessThan( error, Error );
			if ( better == Floats.Zero ) return;
			Error = Vector256.Min( Error, error );
			for ( var i = 0; i < Best.Length; i++ ) Best[i] = Vector256.ConditionalSelect( better, Solution[i], Best[i] );
		}
	}

	/// <summary>The ends of the line that fits the masked texels best, before they're stored: the channels of one and then the other.</summary>
	[SkipLocalsInit]
	[MethodImpl( MethodImplOptions.AggressiveOptimization )]
	public static void FindLine( in Work work, int channels, Span<Floats> ends )
	{
		ref var texels = ref MemoryMarshal.GetReference( work.Texels );
		ref var masks = ref MemoryMarshal.GetReference( work.Masks );
		Span<Floats> mean = stackalloc Floats[4];
		Span<Floats> scale = stackalloc Floats[4];
		Span<Floats> axis = stackalloc Floats[4];
		Span<Floats> together = stackalloc Floats[16];
		var count = Floats.Zero;
		for ( var i = 0; i < 16; i++ ) count += Floats.One & Unsafe.Add( ref masks, i );
		var each = Floats.One / count;
		for ( var c = 0; c < channels; c++ )
		{
			var sum = Floats.Zero;
			for ( var i = 0; i < 16; i++ ) sum += Unsafe.Add( ref texels, c * 16 + i ) & Unsafe.Add( ref masks, i );
			mean[c] = sum * each;
			scale[c] = Vector256.Sqrt( work.Weights[c] );
		}

		for ( var c = 0; c < channels; c++ )
		{
			for ( var d = c; d < channels; d++ )
			{
				var sum = Floats.Zero;
				for ( var i = 0; i < 16; i++ )
				{
					var one = Unsafe.Add( ref texels, c * 16 + i ) - mean[c];
					var other = Unsafe.Add( ref texels, d * 16 + i ) - mean[d];
					sum += one * other & Unsafe.Add( ref masks, i );
				}
				together[c * 4 + d] = together[d * 4 + c] = sum * scale[c] * scale[d];
			}
		}
		LargestAxis( together, channels, axis );

		var (first, last) = (Vector256.Create( float.MaxValue ), Vector256.Create( float.MinValue ));
		for ( var i = 0; i < 16; i++ )
		{
			var along = Floats.Zero;
			for ( var c = 0; c < channels; c++ ) along += (Unsafe.Add( ref texels, c * 16 + i ) - mean[c]) * scale[c] * axis[c];
			var mask = Unsafe.Add( ref masks, i );
			first = Vector256.ConditionalSelect( mask, Vector256.Min( first, along ), first );
			last = Vector256.ConditionalSelect( mask, Vector256.Max( last, along ), last );
		}
		for ( var c = 0; c < channels; c++ )
		{
			var by = axis[c] / scale[c];
			ends[c] = mean[c] + by * first;
			ends[4 + c] = mean[c] + by * last;
		}
	}

	/// <summary>The direction points are spread most in, from how their channels vary together. Returns how much, times how many there are.</summary>
	static Floats LargestAxis( ReadOnlySpan<Floats> together, int channels, Span<Floats> axis )
	{
		// Starts from the row of the channel that varies most, which is never at a right angle to it
		var most = together[0];
		for ( var c = 0; c < channels; c++ ) axis[c] = together[c];
		for ( var row = 1; row < channels; row++ )
		{
			var isMore = Vector256.GreaterThan( together[row * 5], most );
			most = Vector256.Max( most, together[row * 5] );
			for ( var c = 0; c < channels; c++ ) axis[c] = Vector256.ConditionalSelect( isMore, together[row * 4 + c], axis[c] );
		}

		var length = Normalize( axis, channels );
		Span<Floats> next = stackalloc Floats[4];
		for ( var pass = 0; pass < 4; pass++ )
		{
			for ( var row = 0; row < channels; row++ )
			{
				var sum = Floats.Zero;
				for ( var c = 0; c < channels; c++ ) sum += together[row * 4 + c] * axis[c];
				next[row] = sum;
			}
			length = Normalize( next, channels );
			next[..channels].CopyTo( axis );
		}
		return length;

		static Floats Normalize( Span<Floats> axis, int channels )
		{
			var squared = Floats.Zero;
			for ( var c = 0; c < channels; c++ ) squared += axis[c] * axis[c];
			var length = Vector256.Sqrt( squared );
			var scale = Floats.One / Vector256.Max( length, Vector256.Create( 1e-12f ) );
			for ( var c = 0; c < channels; c++ ) axis[c] *= scale;
			return length;
		}
	}

	/// <summary>How far the masked texels are from the nearest colors on a line, squared.</summary>
	/// <param name="limit">The largest value an end can have.</param>
	/// <param name="leansToFirst">The first texel's place has to be in the half nearer the first end.</param>
	/// <param name="places">Gets where on the line each texel's color is.</param>
	/// <param name="better">Gets the ends that would be best for those places.</param>
	[SkipLocalsInit]
	[MethodImpl( MethodImplOptions.AggressiveOptimization )]
	public static Floats Measure( in Work work, int first, int last, int levels, float limit, bool leansToFirst, ReadOnlySpan<Floats> ends, Span<Floats> places, Span<Floats> better )
	{
		ref var texels = ref MemoryMarshal.GetReference( work.Texels );
		ref var masks = ref MemoryMarshal.GetReference( work.Masks );
		ref var weights = ref MemoryMarshal.GetReference( work.Weights );
		Span<Floats> starts = stackalloc Floats[4];
		Span<Floats> steps = stackalloc Floats[4];
		Span<Floats> toward = stackalloc Floats[4];
		Span<Floats> xa = stackalloc Floats[4];
		Span<Floats> xb = stackalloc Floats[4];
		var squared = Floats.Zero;
		var fraction = Vector256.Create( 1 / 64f );
		for ( var c = first; c < last; c++ )
		{
			var step = ends[4 + c] - ends[c];
			steps[c] = step * fraction;
			starts[c] = ends[c] + Vector256.Create( 0.5f );
			toward[c] = step * Unsafe.Add( ref weights, c );
			squared += toward[c] * step;
			xa[c] = xb[c] = Floats.Zero;
		}

		var top = Vector256.Create( levels - 1f );
		var weightStep = Vector256.Create( 64f / (levels - 1) );
		var scale = Vector256.ConditionalSelect( Vector256.Equals( squared, Floats.Zero ), Floats.Zero, top / squared );
		var (error, aa, ab, bb) = (Floats.Zero, Floats.Zero, Floats.Zero, Floats.Zero);
		for ( var i = 0; i < 16; i++ )
		{
			var along = Floats.Zero;
			for ( var c = first; c < last; c++ ) along += (Unsafe.Add( ref texels, c * 16 + i ) - ends[c]) * toward[c];

			// Indices aren't quite evenly far apart, so the nearest is one of two
			var most = i == 0 && leansToFirst ? Vector256.Create( levels / 2 - 1f ) : top;
			var low = Vector256.Floor( Vector256.Clamp( along * scale, Floats.Zero, most ) );
			var high = Vector256.Min( low + Floats.One, most );
			var lowWeight = Vector256.Round( low * weightStep );
			var highWeight = Vector256.Round( high * weightStep );
			var (lowError, highError) = (Floats.Zero, Floats.Zero);
			for ( var c = first; c < last; c++ )
			{
				var texel = Unsafe.Add( ref texels, c * 16 + i );
				var weight = Unsafe.Add( ref weights, c );
				var a = Vector256.Floor( starts[c] + lowWeight * steps[c] ) - texel;
				var b = Vector256.Floor( starts[c] + highWeight * steps[c] ) - texel;
				lowError += a * a * weight;
				highError += b * b * weight;
			}
			var isHigh = Vector256.LessThan( highError, lowError );
			var mask = Unsafe.Add( ref masks, i );
			error += Vector256.Min( lowError, highError ) & mask;
			places[i] = Vector256.ConditionalSelect( isHigh, high, low );
			var toB = Vector256.ConditionalSelect( isHigh, highWeight, lowWeight ) * fraction;
			var toA = Floats.One - toB & mask;
			toB &= mask;
			aa += toA * toA;
			ab += toA * toB;
			bb += toB * toB;
			for ( var c = first; c < last; c++ )
			{
				var texel = Unsafe.Add( ref texels, c * 16 + i );
				xa[c] += toA * texel;
				xb[c] += toB * texel;
			}
		}

		var determinant = aa * bb - ab * ab;
		var canSolve = Vector256.GreaterThan( determinant, Vector256.Create( 1e-4f ) );
		var largest = Vector256.Create( limit );
		for ( var c = first; c < last; c++ )
		{
			better[c] = Vector256.ConditionalSelect( canSolve, Vector256.Clamp( (xa[c] * bb - xb[c] * ab) / determinant, Floats.Zero, largest ), ends[c] );
			better[4 + c] = Vector256.ConditionalSelect( canSolve, Vector256.Clamp( (xb[c] * aa - xa[c] * ab) / determinant, Floats.Zero, largest ), ends[4 + c] );
		}
		return error;
	}

	/// <summary>
	/// Finds the ways to share texels between two lines that leave the least of them off the lines, best first. The first half is
	/// for lines with 8 colors, where what's off them matters most, and the others for ones with 4.
	/// </summary>
	/// <param name="count">How many of the ways can be used.</param>
	[SkipLocalsInit]
	[MethodImpl( MethodImplOptions.AggressiveOptimization )]
	public static void FindPartitions( in Work work, int channels, int count, Span<Ints> found )
	{
		// Each texel's channels, and those times each other, with what they are for all of them
		var products = channels * (channels + 1) / 2;
		var size = channels + products;
		Span<Floats> values = stackalloc Floats[14 * 16];
		Span<Floats> totals = stackalloc Floats[14];
		for ( var c = 0; c < channels; c++ )
		{
			var scale = Vector256.Sqrt( work.Weights[c] );
			var sum = Floats.Zero;
			for ( var i = 0; i < 16; i++ ) sum += work.Texels[c * 16 + i];
			sum *= 1 / 16f;
			for ( var i = 0; i < 16; i++ ) values[i * size + c] = (work.Texels[c * 16 + i] - sum) * scale;
		}
		for ( var i = 0; i < 16; i++ )
		{
			var at = i * size + channels;
			for ( var c = 0; c < channels; c++ ) for ( var d = c; d < channels; d++ ) values[at++] = values[i * size + c] * values[i * size + d];
		}
		for ( var v = 0; v < size; v++ )
		{
			totals[v] = Floats.Zero;
			for ( var i = 0; i < 16; i++ ) totals[v] += values[i * size + v];
		}

		Span<Floats> sums = stackalloc Floats[14];
		Span<Floats> together = stackalloc Floats[16];
		Span<Floats> axis = stackalloc Floats[4];
		Span<Floats> least = stackalloc Floats[8];
		least.Fill( Vector256.Create( float.MaxValue ) );
		found.Clear();
		var half = found.Length / 2;
		for ( var partition = 0; partition < count; partition++ )
		{
			var pattern = Partitions.Two[partition];
			sums[..size].Clear();
			for ( var rest = (uint)pattern; rest != 0; rest &= rest - 1 )
			{
				var from = BitOperations.TrailingZeroCount( rest ) * size;
				for ( var v = 0; v < size; v++ ) sums[v] += values[from + v];
			}

			var (off, along) = (Floats.Zero, Floats.Zero);
			for ( var subset = 0; subset < 2; subset++ )
			{
				var texels = BitOperations.PopCount( pattern );
				if ( subset == 1 )
				{
					texels = 16 - texels;
					for ( var v = 0; v < size; v++ ) sums[v] = totals[v] - sums[v];
				}
				var each = Vector256.Create( 1f / texels );
				var at = channels;
				var all = Floats.Zero;
				for ( var c = 0; c < channels; c++ )
				{
					for ( var d = c; d < channels; d++ ) together[c * 4 + d] = together[d * 4 + c] = sums[at++] - sums[c] * sums[d] * each;
					all += together[c * 5];
				}
				var most = LargestAxis( together, channels, axis );
				off += all - most;
				along += most;
			}

			Keep( off + along * (1 / 49f), partition, least, found[..half] );
			Keep( off + along * (1 / 9f), partition, least[half..], found[half..] );
		}

		static void Keep( Floats error, int partition, Span<Floats> least, Span<Ints> best )
		{
			// Whatever a place had moves on to the next one when this takes it
			var here = Vector256.Create( partition );
			for ( var i = 0; i < best.Length; i++ )
			{
				var isLess = Vector256.LessThan( error, least[i] );
				(best[i], here) = (Vector256.ConditionalSelect( isLess.AsInt32(), here, best[i] ), Vector256.ConditionalSelect( isLess.AsInt32(), best[i], here ));
				(least[i], error) = (Vector256.Min( error, least[i] ), Vector256.Max( error, least[i] ));
			}
		}
	}

	/// <summary>Finds the way to share texels between three lines that leaves the least of them off the lines, and about how much error that has.</summary>
	[SkipLocalsInit]
	[MethodImpl( MethodImplOptions.AggressiveOptimization )]
	public static Floats FindThree( in Work work, out Ints found )
	{
		const int Size = 9;
		Span<Floats> values = stackalloc Floats[Size * 16];
		for ( var c = 0; c < 3; c++ )
		{
			var scale = Vector256.Sqrt( work.Weights[c] );
			for ( var i = 0; i < 16; i++ ) values[i * Size + c] = (work.Texels[c * 16 + i] - work.Texels[c * 16]) * scale;
		}
		for ( var i = 0; i < 16; i++ )
		{
			var at = i * Size + 3;
			for ( var c = 0; c < 3; c++ ) for ( var d = c; d < 3; d++ ) values[at++] = values[i * Size + c] * values[i * Size + d];
		}

		Span<Floats> sums = stackalloc Floats[Size * 3];
		Span<Floats> together = stackalloc Floats[16];
		Span<Floats> axis = stackalloc Floats[4];
		Span<int> counts = stackalloc int[3];
		var least = Vector256.Create( float.MaxValue );
		found = Ints.Zero;
		for ( var partition = 0; partition < 16; partition++ )
		{
			sums.Clear();
			counts.Clear();
			for ( var i = 0; i < 16; i++ )
			{
				var subset = (int)(Partitions.Three[partition] >> i * 2 & 3);
				counts[subset]++;
				for ( var v = 0; v < Size; v++ ) sums[subset * Size + v] += values[i * Size + v];
			}

			var error = Floats.Zero;
			for ( var subset = 0; subset < 3; subset++ )
			{
				var each = Vector256.Create( 1f / counts[subset] );
				var own = sums.Slice( subset * Size, Size );
				var at = 3;
				var all = Floats.Zero;
				for ( var c = 0; c < 3; c++ )
				{
					for ( var d = c; d < 3; d++ ) together[c * 4 + d] = together[d * 4 + c] = own[at++] - own[c] * own[d] * each;
					all += together[c * 5];
				}
				var most = LargestAxis( together, 3, axis );
				error += all - most + most * (1 / 49f);
			}
			found = Vector256.ConditionalSelect( Vector256.LessThan( error, least ).AsInt32(), Vector256.Create( partition ), found );
			least = Vector256.Min( least, error );
		}
		return least;
	}
}
