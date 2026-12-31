namespace Sandbox.AssetCompiler.Sounds.Opus;

/// <summary>
/// Divides a frame's bits, in eighths, between bands. Reading and writing work it out the same way, from the few choices
/// that are written.
/// </summary>
sealed class BitAllocation
{
	const int Bands = CeltMode.Bands;
	const int Steps = 6;

	/// <summary>The logarithm of how many bands there are, in eighths, rounded up.</summary>
	static ReadOnlySpan<byte> LogBands => [0, 8, 13, 16, 19, 21, 23, 24, 26, 27, 28, 29, 30, 31, 32, 32, 33, 34, 34, 35, 36, 36, 37, 37];

	/// <summary>Bits for each band's shape.</summary>
	public int[] Shape { get; } = new int[Bands];

	/// <summary>Whole bits for each band's fine energy.</summary>
	public int[] Fine { get; } = new int[Bands];

	/// <summary>Bands that get a bit left at the end for their energy only after the others.</summary>
	public bool[] FineLater { get; } = new bool[Bands];

	/// <summary>Bits left over, for bands to use as they come.</summary>
	public int Balance { get; private set; }

	/// <summary>The first of the bands at the end that get no bits for their shape.</summary>
	public int Coded { get; private set; }

	/// <summary>The first band where only the middle of stereo is coded.</summary>
	public int Intensity { get; private set; }

	/// <summary>Left and right are coded apart.</summary>
	public bool Dual { get; private set; }

	/// <summary>What's asked for when writing. What's coded can be less.</summary>
	public readonly record struct Wanted( int Intensity, bool Dual, int LastCoded, int Bandwidth );

	/// <param name="boosts">Extra bits for bands that need them.</param>
	/// <param name="trim">Tilts bits to low bands (0) or high ones (10).</param>
	public void Divide( RangeCoder coder, int start, int end, ReadOnlySpan<int> boosts, ReadOnlySpan<int> caps, int trim, int total, int channels, int size, Wanted wanted = default )
	{
		var edges = CeltMode.Edges;
		var table = CeltMode.Allocation;
		var rows = table.Length / Bands;
		Span<int> low = stackalloc int[Bands];
		Span<int> range = stackalloc int[Bands];
		Span<int> least = stackalloc int[Bands];
		Span<int> tilt = stackalloc int[Bands];

		total = Math.Max( total, 0 );
		var skipBit = total >= 8 ? 8 : 0;
		total -= skipBit;
		var (intensityBits, dualBit) = (0, 0);
		if ( channels == 2 )
		{
			intensityBits = LogBands[end - start];
			if ( intensityBits > total ) intensityBits = 0;
			else
			{
				total -= intensityBits;
				dualBit = total >= 8 ? 8 : 0;
				total -= dualBit;
			}
		}

		for ( var i = start; i < end; i++ )
		{
			var width = edges[i + 1] - edges[i];
			least[i] = Math.Max( channels << 3, 3 * width << size << 3 >> 4 );
			tilt[i] = channels * width * (trim - 5 - size) * (end - i - 1) * (1 << (size + 3)) >> 6;
			if ( width << size == 1 ) tilt[i] -= channels << 3;
		}

		// The two rows of the table the total is between
		var (from, to) = (1, rows - 1);
		while ( from <= to )
		{
			var middle = (from + to) >> 1;
			var sum = 0;
			var done = false;
			for ( var i = end - 1; i >= start; i-- )
			{
				var bits = RowBits( table, middle, i, tilt, channels, size ) + boosts[i];
				done |= bits >= least[i];
				if ( done ) sum += Math.Min( bits, caps[i] );
				else if ( bits >= channels << 3 ) sum += channels << 3;
			}
			if ( sum > total ) to = middle - 1;
			else from = middle + 1;
		}

		var high = from;
		var row = from - 1;
		var skipStart = start;
		for ( var i = start; i < end; i++ )
		{
			var one = RowBits( table, row, i, tilt, channels, size );
			var other = high >= rows ? Math.Max( 0, caps[i] + (caps[i] > 0 ? tilt[i] : 0) ) : RowBits( table, high, i, tilt, channels, size );
			if ( row > 0 ) one += boosts[i];
			other += boosts[i];
			if ( boosts[i] > 0 ) skipStart = i;
			low[i] = one;
			range[i] = Math.Max( 0, other - one );
		}

		Between( coder, start, end, skipStart, low, range, least, caps, total, skipBit, intensityBits, dualBit, channels, size, wanted );
	}

	static int RowBits( ReadOnlySpan<byte> table, int row, int band, ReadOnlySpan<int> tilt, int channels, int size )
	{
		var edges = CeltMode.Edges;
		var bits = channels * (edges[band + 1] - edges[band]) * table[row * Bands + band] << size >> 2;
		return bits > 0 ? Math.Max( 0, bits + tilt[band] ) : bits;
	}

	/// <summary>Finds how far between the rows the total is, then which bands at the end do better without any bits.</summary>
	void Between( RangeCoder coder, int start, int end, int skipStart, ReadOnlySpan<int> low, ReadOnlySpan<int> range, ReadOnlySpan<int> least, ReadOnlySpan<int> caps,
		int total, int skipBit, int intensityBits, int dualBit, int channels, int size, Wanted wanted )
	{
		var edges = CeltMode.Edges;
		var floor = channels << 3;
		var (from, to) = (0, 1 << Steps);
		for ( var i = 0; i < Steps; i++ )
		{
			var middle = (from + to) >> 1;
			var trial = 0;
			var done = false;
			for ( var j = end - 1; j >= start; j-- )
			{
				var bits = low[j] + (middle * range[j] >> Steps);
				done |= bits >= least[j];
				if ( done ) trial += Math.Min( bits, caps[j] );
				else if ( bits >= floor ) trial += floor;
			}
			if ( trial > total ) to = middle;
			else from = middle;
		}

		var sum = 0;
		var enough = false;
		for ( var j = end - 1; j >= start; j-- )
		{
			var bits = low[j] + (from * range[j] >> Steps);
			enough |= bits >= least[j];
			if ( !enough ) bits = bits >= floor ? floor : 0;
			Shape[j] = Math.Min( bits, caps[j] );
			sum += Shape[j];
		}

		var coded = end;
		for ( ; ; coded-- )
		{
			var last = coded - 1;
			if ( last <= skipStart )
			{
				total += skipBit;
				break;
			}
			var spare = total - sum;
			var each = spare / (edges[coded] - edges[start]);
			spare -= (edges[coded] - edges[start]) * each;
			var width = edges[coded] - edges[last];
			var bits = Shape[last] + each * width + Math.Max( spare - (edges[last] - edges[start]), 0 );
			if ( bits >= Math.Max( least[last], floor + 8 ) )
			{
				var keep = false;
				if ( coder.Encoding )
				{
					// A band that was coded stays so with less, so it doesn't come and go
					var depth = coded > 17 ? last < wanted.LastCoded ? 7 : 9 : 0;
					keep = coded <= start + 2 || bits > (depth * width << size << 3) >> 4 && last <= wanted.Bandwidth;
				}
				if ( coder.Flag( keep, 1 ) ) break;
				sum += 8;
				bits -= 8;
			}
			sum -= Shape[last] + intensityBits;
			if ( intensityBits > 0 ) intensityBits = LogBands[last - start];
			sum += intensityBits;
			Shape[last] = bits >= floor ? floor : 0;
			sum += Shape[last];
		}

		Intensity = intensityBits > 0 ? start + (int)coder.Uniform( (uint)(Math.Min( wanted.Intensity, coded ) - start), (uint)(coded + 1 - start) ) : 0;
		if ( Intensity <= start )
		{
			total += dualBit;
			dualBit = 0;
		}
		Dual = dualBit > 0 && coder.Flag( wanted.Dual, 1 );
		Coded = coded;

		var remaining = total - sum;
		var share = remaining / (edges[coded] - edges[start]);
		remaining -= (edges[coded] - edges[start]) * share;
		for ( var j = start; j < coded; j++ )
		{
			var width = edges[j + 1] - edges[j];
			var extra = Math.Min( remaining, width );
			Shape[j] += share * width + extra;
			remaining -= extra;
		}
		DivideFine( start, end, caps, channels, size );
	}

	/// <summary>Takes the bits for bands' fine energy out of what they got.</summary>
	void DivideFine( int start, int end, ReadOnlySpan<int> caps, int channels, int size )
	{
		var edges = CeltMode.Edges;
		var stereo = channels - 1;
		var balance = 0;
		var j = start;
		for ( ; j < Coded; j++ )
		{
			var width = edges[j + 1] - edges[j] << size;
			var bits = Shape[j] + balance;
			int excess;
			if ( width > 1 )
			{
				excess = Math.Max( bits - caps[j], 0 );
				bits -= excess;
				var freedom = channels * width + (channels == 2 && width > 2 && !Dual && j < Intensity ? 1 : 0);
				var log = freedom * (CeltMode.LogWidth[j] + (size << 3));
				var offset = (log >> 1) - freedom * 21;
				if ( width == 2 ) offset += freedom << 3 >> 2;
				if ( bits + offset < freedom * 2 << 3 ) offset += log >> 2;
				else if ( bits + offset < freedom * 3 << 3 ) offset += log >> 3;

				var fine = Math.Max( 0, bits + offset + (freedom << 2) ) / freedom >> 3;
				if ( channels * fine > bits >> 3 ) fine = bits >> stereo >> 3;
				Fine[j] = Math.Min( fine, CeltMode.MaxFineBits );
				FineLater[j] = Fine[j] * (freedom << 3) >= bits + offset;
				bits -= channels * Fine[j] << 3;
			}
			else
			{
				// A single coefficient has nothing but its sign besides its energy
				excess = Math.Max( 0, bits - (channels << 3) );
				bits -= excess;
				Fine[j] = 0;
				FineLater[j] = true;
			}
			if ( excess > 0 )
			{
				var extra = Math.Min( excess >> (stereo + 3), CeltMode.MaxFineBits - Fine[j] );
				Fine[j] += extra;
				var used = extra * channels << 3;
				FineLater[j] = used >= excess - balance;
				excess -= used;
			}
			balance = excess;
			Shape[j] = bits;
		}
		Balance = balance;

		for ( ; j < end; j++ )
		{
			Fine[j] = Shape[j] >> stereo >> 3;
			Shape[j] = 0;
			FineLater[j] = Fine[j] < 1;
		}
	}
}
