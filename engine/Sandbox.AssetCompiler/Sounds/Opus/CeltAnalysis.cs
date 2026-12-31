namespace Sandbox.AssetCompiler.Sounds.Opus;

/// <summary>Works out how a frame is best coded: what the ear can't hear past, and where bits do most.</summary>
static class CeltAnalysis
{
	const int Bands = CeltMode.Bands;
	const int Size = 3;

	static ReadOnlySpan<short> Edges => CeltMode.Edges;

	/// <summary>
	/// Whether something starts suddenly enough that what's wrong with a long block would be heard before it. <paramref name="suddenness"/>
	/// is from 0 to 1.
	/// </summary>
	public static bool IsTransient( float[][] sound, Span<float> scratch, out float suddenness, out int channel )
	{
		ReadOnlySpan<byte> inverse =
		[
			255, 255, 156, 110, 86, 70, 59, 51, 45, 40, 37, 33, 31, 28, 26, 25, 23, 22, 21, 20, 19, 18, 17, 16, 16, 15, 15, 14, 13, 13, 12, 12,
			12, 12, 11, 11, 11, 10, 10, 10, 9, 9, 9, 9, 9, 9, 8, 8, 8, 8, 8, 7, 7, 7, 7, 7, 7, 6, 6, 6, 6, 6, 6, 6,
			6, 6, 6, 6, 6, 6, 6, 6, 6, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4,
			4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 4, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 3, 2,
		];
		channel = 0;
		var most = 0;
		for ( var c = 0; c < sound.Length; c++ )
		{
			// The energy of pairs of samples, without the lows, as it's masked after louder ones
			var x = sound[c];
			var energy = scratch[..(x.Length / 2)];
			var (memory0, memory1, sum, after) = (0f, 0f, 0f, 0f);
			for ( var i = 0; i < energy.Length; i++ )
			{
				var pair = 0f;
				for ( var j = 0; j < 2; j++ )
				{
					var value = x[2 * i + j];
					var high = memory0 + value;
					var before = memory0;
					memory0 = memory0 - value + .5f * memory1;
					memory1 = value - before;
					if ( i >= 6 ) pair += high * high;
				}
				sum += pair;
				after = pair + (1 - .0625f) * after;
				energy[i] = .0625f * after;
			}

			// And before them
			var (peak, ahead) = (0f, 0f);
			for ( var i = energy.Length - 1; i >= 0; i-- )
			{
				ahead = energy[i] + .875f * ahead;
				energy[i] = .125f * ahead;
				peak = Math.Max( peak, energy[i] );
			}

			// How much of the frame is quieter than it is on average
			var scale = 64 * energy.Length / (1e-15f + MathF.Sqrt( sum * peak * .5f * energy.Length ));
			var quiet = 0;
			for ( var i = 12; i < energy.Length - 5; i += 4 ) quiet += inverse[(int)Math.Clamp( scale * (energy[i] + 1e-15f), 0, 127 )];
			quiet = 64 * quiet * 4 / (6 * (energy.Length - 17));
			if ( quiet <= most ) continue;
			(most, channel) = (quiet, c);
		}
		var amount = Math.Clamp( MathF.Sqrt( 27 * most ) - 42, 0, 163 );
		suddenness = MathF.Sqrt( Math.Max( 0, .0069f * amount - .139f ) );
		return most > 200;
	}

	/// <summary>Whether most bands got much louder than they were, which can be missed when a sound starts with highs.</summary>
	public static bool IsSuddenlyLouder( ReadOnlySpan<float> energies, ReadOnlySpan<float> last, int channels )
	{
		Span<float> spread = stackalloc float[Bands];
		for ( var i = 0; i < Bands; i++ )
		{
			spread[i] = channels == 2 ? Math.Max( last[i], last[i + Bands] ) : last[i];
			if ( i > 0 ) spread[i] = Math.Max( spread[i], spread[i - 1] - 1 );
		}
		for ( var i = Bands - 2; i >= 0; i-- ) spread[i] = Math.Max( spread[i], spread[i + 1] - 1 );
		var sum = 0f;
		for ( var c = 0; c < channels; c++ )
		{
			for ( var i = 2; i < Bands - 1; i++ ) sum += Math.Max( 0, Math.Max( 0, energies[i + c * Bands] ) - Math.Max( 0, spread[i] ) );
		}
		return sum > channels * (Bands - 3);
	}

	/// <summary>What <see cref="FindBoosts"/> finds besides the boosts.</summary>
	public ref struct Boosts
	{
		/// <summary>Steps of extra bits for each band.</summary>
		public Span<int> Steps;

		/// <summary>How much each band stands out from those around it, 13 for not at all.</summary>
		public Span<int> Importance;

		/// <summary>How much each band is heard, up to 32.</summary>
		public Span<int> Weight;

		/// <summary>All the extra bits, in eighths.</summary>
		public int Bits;

		/// <summary>How far the loudest band is above the quietest sound there can be.</summary>
		public float Depth;
	}

	/// <summary>
	/// Bands that are louder than those around them need more than the usual bits. <paramref name="whole"/> has energies
	/// for the whole frame when <paramref name="energies"/> are for short blocks.
	/// </summary>
	public static void FindBoosts( ReadOnlySpan<float> energies, ReadOnlySpan<float> whole, int channels, Tonality tonality, ref Boosts result )
	{
		Span<float> quietest = stackalloc float[Bands];
		Span<float> level = stackalloc float[Bands];
		Span<float> mask = stackalloc float[Bands];
		result.Depth = -31.9f;
		for ( var i = 0; i < Bands; i++ )
		{
			quietest[i] = .0625f * CeltMode.LogWidth[i] + .5f - 15 - CeltMode.MeanEnergy[i] / 16f + .0062f * (i + 5) * (i + 5);
			level[i] = energies[i] - quietest[i];
			if ( channels == 2 ) level[i] = Math.Max( level[i], energies[i + Bands] - quietest[i] );
			result.Depth = Math.Max( result.Depth, level[i] );
			mask[i] = i > 0 ? Math.Max( level[i], mask[i - 1] - 2 ) : level[i];
		}
		for ( var i = Bands - 1; i >= 0; i-- )
		{
			if ( i < Bands - 1 ) mask[i] = Math.Max( mask[i], mask[i + 1] - 3 );
			var heard = level[i] - Math.Max( Math.Max( 0, result.Depth - 12 ), mask[i] );
			result.Weight[i] = 32 >> Math.Clamp( -(int)MathF.Floor( .5f + heard ), 0, 5 );
		}

		Span<float> usual = stackalloc float[2 * Bands];
		for ( var c = 0; c < channels; c++ ) Follow( whole.Slice( c * Bands, Bands ), quietest, usual.Slice( c * Bands, Bands ) );

		for ( var i = 0; i < Bands; i++ )
		{
			float above;
			if ( channels == 2 )
			{
				var right = Math.Max( usual[Bands + i], usual[i] - 4 );
				var left = Math.Max( usual[i], right - 4 );
				above = .5f * (Math.Max( 0, energies[i] - left ) + Math.Max( 0, energies[Bands + i] - right ));
			}
			else above = Math.Max( 0, energies[i] - usual[i] );
			result.Importance[i] = (int)MathF.Floor( .5f + 13 * float.Exp2( Math.Min( above, 4 ) ) );

			if ( i < 8 ) above *= 2;
			else if ( i >= 12 ) above *= .5f;
			if ( tonality.Valid && i < Tonality.LeakBands ) above += tonality.Leaks[i];
			above = Math.Min( above, 4 );

			var width = channels * (Edges[i + 1] - Edges[i]) << Size;
			result.Steps[i] = width > 48 ? (int)(above * 8) : (int)(above * width / 6);
			result.Bits += width > 48 ? result.Steps[i] * width : result.Steps[i] * 48;
		}
	}

	/// <summary>A smooth curve under the bands' energies.</summary>
	static void Follow( ReadOnlySpan<float> energies, ReadOnlySpan<float> quietest, Span<float> usual )
	{
		var last = 0;
		usual[0] = energies[0];
		for ( var i = 1; i < Bands; i++ )
		{
			// Past the last rise there may be nothing at all, which isn't what the others are compared to
			if ( energies[i] > energies[i - 1] + .5f ) last = i;
			usual[i] = Math.Min( usual[i - 1] + 1.5f, energies[i] );
		}
		for ( var i = last - 1; i >= 0; i-- ) usual[i] = Math.Min( usual[i], Math.Min( usual[i + 1] + 2, energies[i] ) );

		Span<float> sorted = stackalloc float[5];
		for ( var i = 0; i < Bands; i++ )
		{
			var from = Math.Clamp( i - 2, 0, Bands - 3 );
			var count = i < 2 || i >= Bands - 2 ? 3 : 5;
			if ( i >= Bands - 2 ) from = Bands - 3;
			var some = sorted[..count];
			energies.Slice( from, count ).CopyTo( some );
			some.Sort();
			usual[i] = Math.Max( Math.Max( usual[i], some[count / 2] - 1 ), quietest[i] );
		}
	}

	/// <summary>
	/// Finds the bands that are better told apart by moment than by frequency, or the other way around. Changing from one
	/// band to the next costs <paramref name="change"/>. Returns which of the two choices for the frame is better.
	/// </summary>
	public static int FindResolutions( ReadOnlySpan<float> shapes, bool transient, float suddenness, int change, ReadOnlySpan<int> importance, Span<int> flags )
	{
		Span<float> long1 = stackalloc float[PulseCoder.LongestBand];
		Span<float> long2 = stackalloc float[PulseCoder.LongestBand];
		Span<int> wanted = stackalloc int[Bands];
		var bias = .04f * Math.Max( -.25f, .5f - suddenness );
		for ( var i = 0; i < Bands; i++ )
		{
			// The fewer coefficients have most of the energy, the smaller they add up
			var narrow = Edges[i + 1] - Edges[i] == 1;
			var x = long1[..(Edges[i + 1] - Edges[i] << Size)];
			shapes.Slice( Edges[i] << Size, x.Length ).CopyTo( x );
			var least = Sum( x ) * (1 + (transient ? Size : 0) * bias);
			var best = 0;
			if ( transient && !narrow )
			{
				var divided = long2[..x.Length];
				x.CopyTo( divided );
				BandCoder.Haar( divided, 1 << Size );
				var sum = Sum( divided ) * (1 + (Size + 1) * bias);
				if ( sum < least ) (least, best) = (sum, -1);
			}
			for ( var k = 0; k < Size + (transient || narrow ? 0 : 1); k++ )
			{
				BandCoder.Haar( x, 1 << k );
				var sum = Sum( x ) * (1 + (transient ? Size - k - 1 : k + 1) * bias);
				if ( sum < least ) (least, best) = (sum, k + 1);
			}
			wanted[i] = transient ? 2 * best : -2 * best;
			if ( narrow && wanted[i] is 0 or -2 * Size ) wanted[i]--;
		}

		Span<int> path = stackalloc int[Bands];
		var select = 0;
		if ( transient && Cheapest( wanted, importance, true, 1, change, path ) < Cheapest( wanted, importance, true, 0, change, path ) ) select = 1;
		Cheapest( wanted, importance, transient, select, change, path );
		path.CopyTo( flags );
		return select;
	}

	static float Sum( ReadOnlySpan<float> x )
	{
		var sum = 0f;
		foreach ( var value in x ) sum += Math.Abs( value );
		return sum;
	}

	/// <summary>The flags that come closest to what bands want without changing too often.</summary>
	static int Cheapest( ReadOnlySpan<int> wanted, ReadOnlySpan<int> importance, bool transient, int select, int change, Span<int> flags )
	{
		var level0 = 2 * CeltMode.Resolution( Size, transient, select, 0 );
		var level1 = 2 * CeltMode.Resolution( Size, transient, select, 1 );
		var cost0 = importance[0] * Math.Abs( wanted[0] - level0 );
		var cost1 = importance[0] * Math.Abs( wanted[0] - level1 ) + (transient ? 0 : change);
		Span<bool> from0 = stackalloc bool[Bands];
		Span<bool> from1 = stackalloc bool[Bands];
		for ( var i = 1; i < Bands; i++ )
		{
			from0[i] = cost0 >= cost1 + change;
			from1[i] = cost0 + change >= cost1;
			var (next0, next1) = (Math.Min( cost0, cost1 + change ), Math.Min( cost0 + change, cost1 ));
			cost0 = next0 + importance[i] * Math.Abs( wanted[i] - level0 );
			cost1 = next1 + importance[i] * Math.Abs( wanted[i] - level1 );
		}
		var flag = cost0 >= cost1;
		for ( var i = Bands - 1; i >= 0; i-- )
		{
			flags[i] = flag ? 1 : 0;
			flag = flag ? from1[i] : from0[i];
		}
		return Math.Min( cost0, cost1 );
	}

	/// <summary>Whether left and right take fewer bits than their middle and side.</summary>
	public static bool IsDual( ReadOnlySpan<float> left, ReadOnlySpan<float> right )
	{
		var count = Edges[13] << Size;
		var (apart, together) = (1e-15f, 1e-15f);
		for ( var i = 0; i < count; i++ )
		{
			apart += Math.Abs( left[i] ) + Math.Abs( right[i] );
			together += Math.Abs( left[i] + right[i] ) + Math.Abs( left[i] - right[i] );
		}
		return (2 * count + 13) * .707107f * together > 2 * count * apart;
	}

	/// <summary>
	/// How far to tilt bits to low bands (0) or high ones (10). <paramref name="saving"/> is how many bits stereo saves by
	/// its channels being alike.
	/// </summary>
	public static int FindTrim( ReadOnlySpan<float> left, ReadOnlySpan<float> right, ReadOnlySpan<float> energies, int intensity, int bitrate, float suddenness, Tonality tonality, ref float saving )
	{
		var channels = right.IsEmpty ? 1 : 2;
		var trim = bitrate < 64000 ? 4 : bitrate < 80000 ? 4 + (bitrate - 64000 >> 10) / 16f : 5;
		if ( channels == 2 )
		{
			var sum = 0f;
			var least = 1f;
			for ( var i = 0; i < Math.Max( 8, intensity ); i++ )
			{
				var (from, to) = (Edges[i] << Size, Edges[i + 1] << Size);
				var alike = Vectors.Dot( left[from..to], right[from..to] );
				if ( i < 8 ) sum += alike / 8;
				else least = Math.Min( least, Math.Abs( alike ) );
			}
			sum = Math.Min( 1, Math.Abs( sum ) );
			least = Math.Min( least, sum );
			var low = MathF.Log2( 1.001f - sum * sum );
			trim += Math.Max( -4, .75f * low );
			saving = Math.Min( saving + .25f, -.5f * Math.Max( .5f * low, MathF.Log2( 1.001f - least * least ) ) );
		}

		var tilt = 0f;
		for ( var c = 0; c < channels; c++ )
		{
			for ( var i = 0; i < Bands - 1; i++ ) tilt += energies[i + c * Bands] * (2 + 2 * i - Bands);
		}
		tilt /= channels * (Bands - 1);
		trim -= Math.Clamp( (tilt + 1) / 6, -2, 2 );
		trim -= 2 * suddenness;
		if ( tonality.Valid ) trim -= Math.Clamp( 2 * (tonality.Slope + .05f), -2, 2 );
		return Math.Clamp( (int)MathF.Floor( .5f + trim ), 0, 10 );
	}

	/// <summary>How much pulses are spread so noise doesn't turn to tones, and which taps the pitch filter has, by how noisy a frame is.</summary>
	public struct Spreading()
	{
		int average = 256;
		int high;

		public int Spread { get; set; } = 2;

		public int Tapset { get; private set; }

		public void Update( ReadOnlySpan<float> shapes, int channels, ReadOnlySpan<int> weight, bool pitched )
		{
			var (sum, weights, highs) = (0, 0, 0);
			for ( var c = 0; c < channels; c++ )
			{
				for ( var i = 8; i < Bands; i++ )
				{
					var x = shapes.Slice( c * CeltMode.LongestFrame + (Edges[i] << Size), Edges[i + 1] - Edges[i] << Size );
					var (few, fewer, fewest) = (0, 0, 0);
					foreach ( var value in x )
					{
						var energy = value * value * x.Length;
						if ( energy < .25f ) few++;
						if ( energy < .0625f ) fewer++;
						if ( energy < .015625f ) fewest++;
					}
					if ( i > Bands - 4 ) highs += 32 * (fewer + few) / x.Length;
					var quiet = (2 * fewest >= x.Length ? 1 : 0) + (2 * fewer >= x.Length ? 1 : 0) + (2 * few >= x.Length ? 1 : 0);
					sum += quiet * weight[i];
					weights += weight[i];
				}
			}
			if ( pitched )
			{
				high = (high + highs / (channels * 4)) >> 1;
				var now = high + (Tapset == 2 ? 4 : Tapset == 0 ? -4 : 0);
				Tapset = now > 22 ? 2 : now > 18 ? 1 : 0;
			}
			sum = ((sum << 8) / weights + average) >> 1;
			average = sum;
			sum = (3 * sum + ((3 - Spread) << 7) + 64 + 2) >> 2;
			Spread = sum < 80 ? 3 : sum < 256 ? 2 : sum < 384 ? 1 : 0;
		}
	}
}
