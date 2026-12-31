using System.Numerics;
using System.Runtime.InteropServices;

namespace Sandbox.AssetCompiler.Sounds.Mp3;

/// <summary>Reads layer 3, which has the spectrum of each of 32 bands.</summary>
sealed class Mp3Layer3
{
	const int Bands = Mp3Synthesis.Bands;

	/// <summary>Slots in half a frame, and lines in each band.</summary>
	public const int Slots = 18;

	const int Lines = Bands * Slots;

	/// <summary>More than there are scales in one.</summary>
	const int Scales = 40;

	/// <summary>The biggest value that can be stored.</summary>
	const int MostValue = 15 + (1 << 13) - 1;

	/// <summary>Each value to the power of 4/3.</summary>
	static readonly float[] Powers = MakePowers();

	/// <summary>
	/// For each kind of block, how 18 lines of a band turn into 18 samples that end the block before and 18 the next
	/// one ends, with 18 factors for each.
	/// </summary>
	static readonly float[][] Turns = [MakeTurns( 0 ), MakeTurns( 1 ), MakeTurns( 2 ), MakeTurns( 3 )];

	static readonly float[] Fades = MakeFades( false );
	static readonly float[] Leaks = MakeFades( true );

	/// <summary>1 and -1 by turns.</summary>
	static readonly float[] Flips = [.. Enumerable.Range( 0, Bands ).Select( x => x % 2 == 0 ? 1f : -1f )];

	/// <summary>How much of a band is on the left for each position it can have in MPEG-1.</summary>
	static readonly float[] Pans = [.. Enumerable.Range( 0, 7 ).Select( x => MakePan( x * Math.PI / 12 ) )];

	readonly Mp3SideInfo side = new();
	readonly float[][] lines = [new float[Lines], new float[Lines]];
	readonly byte[][] factors = [new byte[Scales], new byte[Scales]];
	readonly float[][] tails = [new float[Lines], new float[Lines]];
	readonly float[] turned = new float[2 * Lines];
	readonly float[] sorted = new float[Lines];

	static float[] MakePowers()
	{
		var powers = new float[MostValue + 1];
		for ( var i = 0; i < powers.Length; i++ ) powers[i] = (float)Math.Pow( i, 4 / 3.0 );
		return powers;
	}

	static float[] MakeTurns( int block )
	{
		var turns = new float[2 * Slots * Slots];
		if ( block == 2 )
		{
			// Three short blocks next to each other, whose lines take turns
			for ( var i = 0; i < 12; i++ )
			{
				for ( var k = 0; k < 6; k++ )
				{
					var value = (float)(Math.Sin( Math.PI / 12 * (i + .5) ) * Math.Cos( Math.PI / 24 * (2 * i + 7) * (2 * k + 1) ));
					for ( var part = 0; part < 3; part++ ) turns[(6 + 6 * part + i) * Slots + 3 * k + part] = value;
				}
			}
			return turns;
		}
		for ( var i = 0; i < 2 * Slots; i++ )
		{
			// After short blocks it's what it is before them, backwards
			var at = block == 3 ? 2 * Slots - 1 - i : i;
			var window = at switch
			{
				_ when block == 0 || at < 18 => Math.Sin( Math.PI / 36 * (at + .5) ),
				< 24 => 1,
				< 30 => Math.Sin( Math.PI / 12 * (at - 18 + .5) ),
				_ => 0,
			};
			for ( var k = 0; k < Slots; k++ ) turns[i * Slots + k] = (float)(window * Math.Cos( Math.PI / 72 * (2 * i + 19) * (2 * k + 1) ));
		}
		return turns;
	}

	static float MakePan( double angle ) => (float)(Math.Sin( angle ) / (Math.Sin( angle ) + Math.Cos( angle )));

	static float[] MakeFades( bool leak )
	{
		ReadOnlySpan<double> amounts = [.6, .535, .33, .185, .095, .041, .0142, .0037];
		var fades = new float[8];
		for ( var i = 0; i < 8; i++ ) fades[i] = (float)((leak ? amounts[i] : 1) / Math.Sqrt( 1 + amounts[i] * amounts[i] ));
		return fades;
	}

	public void Clear()
	{
		foreach ( var tail in tails ) Array.Clear( tail );
	}

	/// <summary>
	/// Reads the values: 32 bands for each slot in <paramref name="slots"/>, for each channel.
	/// </summary>
	/// <param name="frame">The frame after its header.</param>
	/// <param name="data">The sound of all frames, at where this one's starts.</param>
	public void Read( ReadOnlySpan<byte> frame, Mp3Header header, BitReader data, float[][] slots )
	{
		var info = new BitReader( frame );
		side.Read( ref info, header );
		var channels = header.Channels;
		Span<float> gains = stackalloc float[Scales];
		for ( var half = 0; half < header.Granules; half++ )
		{
			var granules = side.Granules.AsSpan( half * channels, channels );
			for ( var i = 0; i < channels; i++ )
			{
				var end = data.Position + granules[i].Length;
				ReadScales( ref data, header, granules[i], i, half == 0 ? 0 : side.Shared[i], gains );
				ReadLines( ref data, header, granules[i], end, gains, lines[i] );
				data.Position = end;
			}
			if ( header.Intensity ) JoinIntensity( header, granules );
			else if ( header.MidSide ) JoinMidSide( lines[0], lines[1] );
			for ( var i = 0; i < channels; i++ ) Turn( header, granules[i], lines[i], tails[i], slots[i].AsSpan( half * Lines, Lines ) );
		}
	}

	static ReadOnlySpan<byte> BandSizes( Mp3Header header, Mp3Granule granule )
	{
		var table = !granule.Short ? Mp3Tables.LongBands : granule.Mixed ? Mp3Tables.MixedBands : Mp3Tables.ShortBands;
		var length = granule.Short ? 40 : 23;
		return table.Slice( header.BandTable * length, length );
	}

	/// <summary>Reads how much each band is scaled by.</summary>
	void ReadScales( ref BitReader bits, Mp3Header header, Mp3Granule granule, int channel, int shared, scoped Span<float> gains )
	{
		// They come in four parts, whose factors have a number of bits each
		Span<int> sizes = stackalloc int[4];
		var kind = !granule.Short ? 0 : granule.Mixed ? 1 : 2;
		var code = granule.ScaleCode;
		var set = 0;
		var positions = !header.Mpeg1 && header.Intensity && channel == 1;
		if ( header.Mpeg1 )
		{
			int both = Mp3Tables.ScaleSizes[code];
			sizes[0] = sizes[1] = both >> 2;
			sizes[2] = sizes[3] = both & 3;
		}
		else
		{
			if ( positions ) (code, set) = (code >> 1, 3);
			for ( ; ; set++ )
			{
				var counts = Mp3Tables.ScaleSizeCounts.Slice( 4 * set, 4 );
				var all = counts[0] * counts[1] * counts[2] * counts[3];
				if ( code >= all )
				{
					code -= all;
					continue;
				}
				for ( var i = 3; i >= 0; i-- )
				{
					sizes[i] = code % counts[i];
					code /= counts[i];
				}
				break;
			}
			set++;
		}

		var own = factors[channel];
		var scale = 0;
		foreach ( var count in Mp3Tables.ScalePartitions.Slice( kind * 28 + 4 * set, 4 ) )
		{
			if ( count == 0 ) break;
			if ( (shared & 8) == 0 )
			{
				for ( var i = 0; i < count; i++ ) own[scale + i] = (byte)bits.Read( sizes[0] );

				// The highest of each size says a band isn't panned
				if ( positions && sizes[0] > 0 )
				{
					var most = (1 << sizes[0]) - 1;
					foreach ( ref var factor in own.AsSpan( scale, count ) ) factor = factor == most ? NotPanned : factor;
				}
			}
			scale += count;
			shared <<= 1;
			sizes[1..].CopyTo( sizes );
		}
		own.AsSpan( scale ).Clear();

		// In quarters of a power of two
		var gain = granule.Gain - 210 - (header.MidSide ? 2 : 0);
		var bands = granule.LongBands + granule.ShortBands;
		for ( var i = 0; i < bands; i++ )
		{
			int factor = own[i];
			if ( granule.HighBoost && !granule.Short && i is >= 11 and < 21 ) factor += Mp3Tables.HighBoost[i - 11];
			var less = factor << granule.ScaleShift;
			if ( i >= granule.LongBands ) less += 8 * granule.BlockGains[(i - granule.LongBands) % 3];
			gains[i] = QuarterPower( gain - less );
		}
	}

	/// <summary>The position of a band that has none.</summary>
	const byte NotPanned = 255;

	/// <summary>2 to the power of a quarter of <paramref name="value"/>.</summary>
	static float QuarterPower( int value )
	{
		ReadOnlySpan<float> parts = [1, 1.18920712f, 1.41421356f, 1.68179283f];
		return parts[value & 3] * BitConverter.Int32BitsToSingle( Math.Clamp( 127 + (value >> 2), 0, 254 ) << 23 );
	}

	static void ReadLines( ref BitReader bits, Mp3Header header, Mp3Granule granule, int end, scoped ReadOnlySpan<float> gains, float[] lines )
	{
		var bands = BandSizes( header, granule );
		var powers = Powers.AsSpan();
		var band = 0;
		var at = 0;

		// How many lines are left in the band
		var left = 0;
		var gain = 0f;
		var pairs = granule.Pairs;
		for ( var region = 0; pairs > 0; region++ )
		{
			var table = granule.Tables[region];
			var codes = Mp3Tables.Pairs[Mp3Tables.PairTables[table]..];
			int more = Mp3Tables.MoreBits[table];
			for ( var count = granule.Regions[region]; pairs > 0 && count >= 0; count-- )
			{
				left = bands[band];
				gain = gains[band++];
				for ( ; left > 0 && pairs > 0; left -= 2, pairs-- )
				{
					var next = bits.Peek();
					var width = 5;
					int code = codes[(int)(next >> 59)];
					while ( code < 0 )
					{
						next <<= width;
						bits.Position += width;
						width = code & 7;
						code = codes[(int)(next >> (64 - width)) - (code >> 3)];
					}
					next <<= code >> 8;
					bits.Position += code >> 8;
					for ( var end2 = at + 2; at < end2; at++, code >>= 4 )
					{
						var value = code & 15;
						if ( value == 0 )
						{
							lines[at] = 0;
							continue;
						}
						if ( value == 15 && more > 0 )
						{
							value += (int)(next >> (64 - more));
							next <<= more;
							bits.Position += more;
						}
						lines[at] = (next >> 63 != 0 ? -gain : gain) * powers[value];
						next <<= 1;
						bits.Position++;
					}
				}
			}
		}

		// Then four at a time of at most 1, up to the end or until the bits run out
		var fours = granule.PlainFours ? Mp3Tables.PlainFours : Mp3Tables.Fours;
		while ( at < Lines )
		{
			var next = bits.Peek();
			int code = fours[(int)(next >> 60)];
			if ( (code & 8) == 0 ) code = fours[(code >> 3) + (int)(next << 4 >> (64 - (code & 3)))];
			next <<= code & 7;
			bits.Position += code & 7;
			if ( bits.Position > end ) break;
			for ( var i = 0; i < 4 && at < Lines; i++, at++ )
			{
				if ( left == 0 )
				{
					left = bands[band];
					gain = gains[band++];
				}
				left--;
				var value = 0f;
				if ( (code & 128 >> i) != 0 )
				{
					value = next >> 63 != 0 ? -gain : gain;
					next <<= 1;
					bits.Position++;
				}
				lines[at] = value;
			}
		}
		Array.Clear( lines, at, Lines - at );
	}

	static void JoinMidSide( Span<float> left, Span<float> right )
	{
		var one = MemoryMarshal.Cast<float, Vector<float>>( left );
		var other = MemoryMarshal.Cast<float, Vector<float>>( right );
		for ( var i = 0; i < one.Length; i++ ) (one[i], other[i]) = (one[i] + other[i], one[i] - other[i]);
		for ( var i = one.Length * Vector<float>.Count; i < left.Length; i++ ) (left[i], right[i]) = (left[i] + right[i], left[i] - right[i]);
	}

	/// <summary>Makes both channels of what's only in the left, in bands above the last the right has.</summary>
	void JoinIntensity( Mp3Header header, ReadOnlySpan<Mp3Granule> granules )
	{
		var granule = granules[1];
		var bands = BandSizes( header, granule );
		var positions = factors[1];
		var count = granule.LongBands + granule.ShortBands;
		var parts = granule.Short ? 3 : 1;
		var (left, right) = (lines[0], lines[1]);

		// Short blocks have a last band each, unless they share it with a normal one
		Span<int> last = [-1, -1, -1];
		for ( int band = 0, at = 0; band < count; at += bands[band++] )
		{
			if ( right.AsSpan( at, bands[band] ).ContainsAnyExcept( 0f ) ) last[band % 3] = band;
		}
		if ( granule.LongBands > 0 ) last.Fill( Math.Max( last[0], Math.Max( last[1], last[2] ) ) );

		// The highest band has no position. It goes on from the one below, or is in the middle.
		for ( var i = 0; i < parts; i++ )
		{
			var top = count - parts + i;
			positions[top] = last[i] >= top - parts ? (byte)(header.Mpeg1 ? 3 : 0) : positions[top - parts];
		}

		for ( int band = 0, at = 0; band < count; at += bands[band++] )
		{
			int position = positions[band];
			if ( band > last[band % 3] && position < (header.Mpeg1 ? 7 : 64) )
			{
				float toLeft, toRight;
				if ( header.Mpeg1 )
				{
					toLeft = Pans[position];
					toRight = 1 - toLeft;
				}
				else
				{
					var less = QuarterPower( -((position + 1) / 2 << (granule.ScaleCode & 1)) );
					(toLeft, toRight) = position % 2 == 1 ? (less, 1f) : (1f, less);
				}

				// The gains have half the power for a sum and difference
				if ( header.MidSide ) (toLeft, toRight) = (toLeft * 1.41421356f, toRight * 1.41421356f);
				for ( var i = at; i < at + bands[band]; i++ ) (left[i], right[i]) = (left[i] * toLeft, left[i] * toRight);
			}
			else if ( header.MidSide )
			{
				JoinMidSide( left.AsSpan( at, bands[band] ), right.AsSpan( at, bands[band] ) );
			}
		}
	}

	/// <summary>Turns the spectrum of each band into what it is in each slot.</summary>
	void Turn( Mp3Header header, Mp3Granule granule, float[] lines, float[] tail, Span<float> slots )
	{
		var longBands = !granule.Mixed ? 0 : header.Slowest ? 4 : 2;
		if ( granule.Short ) Sort( BandSizes( header, granule )[granule.LongBands..], lines.AsSpan( longBands * Slots ) );

		// Bands leak into their neighbours, other than those of short blocks
		for ( var band = 1; band < (granule.Short ? longBands : Bands); band++ )
		{
			var at = band * Slots;
			for ( var i = 0; i < 8; i++ )
			{
				var up = lines[at + i];
				var down = lines[at - 1 - i];
				lines[at + i] = up * Fades[i] - down * Leaks[i];
				lines[at - 1 - i] = down * Fades[i] + up * Leaks[i];
			}
		}

		// All bands at once
		for ( var i = 0; i < Slots; i++ )
		{
			for ( var band = 0; band < Bands; band++ ) sorted[i * Bands + band] = lines[band * Slots + i];
		}
		Turn( Turns[granule.Block], sorted, turned );
		if ( longBands > 0 && granule.Block != 0 )
		{
			Array.Copy( turned, lines, Lines );
			var rest = turned.AsSpan( Lines ).ToArray();
			Turn( Turns[0], sorted, turned );
			for ( var i = 0; i < Slots; i++ )
			{
				lines.AsSpan( i * Bands + longBands, Bands - longBands ).CopyTo( turned.AsSpan( i * Bands + longBands ) );
				rest.AsSpan( i * Bands + longBands, Bands - longBands ).CopyTo( turned.AsSpan( Lines + i * Bands + longBands ) );
			}
		}

		// Every other band is upside down
		for ( var i = 0; i < Slots; i++ )
		{
			for ( var band = 0; band < Bands; band++ )
			{
				var value = turned[i * Bands + band] + tail[i * Bands + band];
				slots[i * Bands + band] = i % 2 == 0 ? value : value * Flips[band];
			}
		}
		turned.AsSpan( Lines ).CopyTo( tail );
	}

	static void Turn( float[] turns, float[] from, float[] to )
	{
		var rows = MemoryMarshal.Cast<float, Vector<float>>( from.AsSpan() );
		var made = MemoryMarshal.Cast<float, Vector<float>>( to.AsSpan() );
		var wide = Bands / Vector<float>.Count;
		for ( var i = 0; i < 2 * Slots; i++ )
		{
			var row = turns.AsSpan( i * Slots, Slots );
			for ( var j = 0; j < wide; j++ )
			{
				var sum = Vector<float>.Zero;
				for ( var k = 0; k < row.Length; k++ ) sum += rows[k * wide + j] * row[k];
				made[i * wide + j] = sum;
			}
		}
	}

	/// <summary>Puts the lines of three short blocks by turns, from bands with those of each block together.</summary>
	void Sort( ReadOnlySpan<byte> bands, Span<float> lines )
	{
		var at = 0;
		for ( var band = 0; bands[band] > 0; band += 3 )
		{
			int size = bands[band];
			for ( var i = 0; i < size; i++ )
			{
				for ( var part = 0; part < 3; part++ ) sorted[at + 3 * i + part] = lines[at + part * size + i];
			}
			at += 3 * size;
		}
		sorted.AsSpan( 0, at ).CopyTo( lines );
	}
}
