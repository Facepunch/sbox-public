using static Sandbox.AssetCompiler.Sounds.Opus.FixedPoint;

namespace Sandbox.AssetCompiler.Sounds.Opus;

/// <summary>
/// The filter that gives a voice its shape. It's stored as pairs of frequencies, which stay a working filter when they're
/// a little off.
/// </summary>
static class SilkFilter
{
	public const int MostOrder = 16;

	/// <summary>Reads the frequencies. The first number picks a set of them, and the others say how far each is from it.</summary>
	public static void DecodeLines( RangeCoder coder, bool wide, bool voiced, Span<short> lines )
	{
		var order = lines.Length;
		var set = coder.DecodeSymbol( (wide ? SilkTables.WideLineSet : SilkTables.NarrowLineSet)[(voiced ? 32 : 0)..], 8 );
		var kinds = (wide ? SilkTables.WideLineKinds : SilkTables.NarrowLineKinds)[(set * order / 2)..];
		var odds = wide ? SilkTables.WideLineOdds : SilkTables.NarrowLineOdds;
		var leaks = wide ? SilkTables.WideLineLeaks : SilkTables.NarrowLineLeaks;
		Span<int> steps = stackalloc int[order], leak = stackalloc int[order];
		for ( var i = 0; i < order; i++ )
		{
			var kind = kinds[i >> 1] >> (i & 1) * 4;
			if ( i < order - 1 ) leak[i] = leaks[i + (kind & 1) * (order - 1)];
			steps[i] = coder.DecodeSymbol( odds.Slice( (kind >> 1 & 7) * 9, 9 ), 8 );
			if ( steps[i] == 0 ) steps[i] -= coder.DecodeSymbol( SilkTables.FarLine, 8 );
			else if ( steps[i] == 8 ) steps[i] += coder.DecodeSymbol( SilkTables.FarLine, 8 );
			steps[i] -= 4;
		}

		var middle = (wide ? SilkTables.WideLines : SilkTables.NarrowLines).Slice( set * order, order );
		var weights = (wide ? SilkTables.WideLineWeights : SilkTables.NarrowLineWeights).Slice( set * order, order );
		var size = wide ? 9830 : 11796;
		var last = 0;
		for ( var i = order - 1; i >= 0; i-- )
		{
			var step = (steps[i] << 10) - Math.Sign( steps[i] ) * 102;
			last = ((short)last * leak[i] >> 8) + Mul16( step, size );
			lines[i] = (short)Math.Clamp( (last << 14) / weights[i] + (middle[i] << 7), 0, short.MaxValue );
		}
		Separate( lines, wide ? SilkTables.WideLineGaps : SilkTables.NarrowLineGaps );
	}

	/// <summary>Keeps the frequencies in order, and far enough apart.</summary>
	static void Separate( Span<short> lines, ReadOnlySpan<short> gaps )
	{
		const int Top = 1 << 15;
		var count = lines.Length;
		for ( var pass = 0; pass < 20; pass++ )
		{
			var (worst, at) = (lines[0] - gaps[0], 0);
			for ( var i = 1; i <= count; i++ )
			{
				var room = (i < count ? lines[i] : Top) - (lines[i - 1] + gaps[i]);
				if ( room < worst ) (worst, at) = (room, i);
			}
			if ( worst >= 0 ) return;

			if ( at == 0 ) lines[0] = gaps[0];
			else if ( at == count ) lines[^1] = (short)(Top - gaps[count]);
			else
			{
				var (least, most) = (gaps[at] >> 1, Top - (gaps[at] >> 1));
				foreach ( var gap in gaps[..at] ) least += gap;
				foreach ( var gap in gaps[(at + 1)..(count + 1)] ) most -= gap;
				var middle = Round( lines[at - 1] + lines[at], 1 );
				middle = least > most ? Math.Clamp( middle, most, least ) : Math.Clamp( middle, least, most );
				lines[at - 1] = (short)(middle - (gaps[at] >> 1));
				lines[at] = (short)(lines[at - 1] + gaps[at]);
			}
		}

		lines.Sort();
		lines[0] = Math.Max( lines[0], gaps[0] );
		for ( var i = 1; i < count; i++ ) lines[i] = Math.Max( lines[i], To16( lines[i - 1] + gaps[i] ) );
		lines[^1] = (short)Math.Min( lines[^1], Top - gaps[count] );
		for ( var i = count - 2; i >= 0; i-- ) lines[i] = (short)Math.Min( lines[i], lines[i + 1] - gaps[i + 1] );
	}

	static ReadOnlySpan<byte> WideOrder => [0, 15, 8, 7, 4, 11, 12, 3, 2, 13, 10, 5, 6, 9, 14, 1];
	static ReadOnlySpan<byte> NarrowOrder => [0, 9, 6, 3, 4, 5, 8, 1, 2, 7];

	/// <summary>Turns the frequencies into the filter's weights, in 4096ths.</summary>
	public static void Create( ReadOnlySpan<short> lines, Span<short> filter )
	{
		var order = lines.Length;
		var places = order == MostOrder ? WideOrder : NarrowOrder;
		Span<int> cosines = stackalloc int[order];
		for ( var i = 0; i < order; i++ )
		{
			var (whole, part) = (lines[i] >> 8, lines[i] & 255);
			var cosine = SilkTables.Cosines[whole];
			cosines[places[i]] = Round( (cosine << 8) + (SilkTables.Cosines[whole + 1] - cosine) * part, 4 );
		}

		var half = order / 2;
		Span<int> even = stackalloc int[half + 1], odd = stackalloc int[half + 1];
		Multiply( even, cosines );
		Multiply( odd, cosines[1..] );
		Span<int> weights = stackalloc int[order];
		for ( var i = 0; i < half; i++ )
		{
			var (a, b) = (even[i + 1] + even[i], odd[i + 1] - odd[i]);
			weights[i] = -b - a;
			weights[order - i - 1] = b - a;
		}

		const int Extra = 5;
		if ( !Fit( weights, Extra ) )
		{
			for ( var i = 0; i < order; i++ )
			{
				filter[i] = To16( Round( weights[i], Extra ) );
				weights[i] = filter[i] << Extra;
			}
		}
		else for ( var i = 0; i < order; i++ ) filter[i] = (short)Round( weights[i], Extra );

		for ( var pass = 0; pass < 16 && !IsStable( filter ); pass++ )
		{
			Soften( weights, 65536 - (2 << pass) );
			for ( var i = 0; i < order; i++ ) filter[i] = (short)Round( weights[i], Extra );
		}
	}

	/// <summary>The polynomial with roots at every other frequency.</summary>
	static void Multiply( Span<int> result, ReadOnlySpan<int> cosines )
	{
		result[0] = 1 << 16;
		result[1] = -cosines[0];
		for ( var i = 1; i < result.Length - 1; i++ )
		{
			long cosine = cosines[2 * i];
			result[i + 1] = (result[i - 1] << 1) - (int)Round( cosine * result[i], 16 );
			for ( var j = i; j > 1; j-- ) result[j] += result[j - 2] - (int)Round( cosine * result[j - 1], 16 );
			result[1] -= (int)cosine;
		}
	}

	/// <summary>Makes the weights small enough for 16 bits. False if it can't.</summary>
	static bool Fit( Span<int> weights, int extra )
	{
		for ( var pass = 0; pass < 10; pass++ )
		{
			var (most, at) = (0, 0);
			for ( var i = 0; i < weights.Length; i++ )
			{
				if ( Math.Abs( (long)weights[i] ) > most ) (most, at) = (To32( Math.Abs( (long)weights[i] ) ), i);
			}
			most = Round( most, extra );
			if ( most <= short.MaxValue ) return true;
			most = Math.Min( most, 163838 );
			Soften( weights, 65470 - (most - short.MaxValue << 14) / (most * (at + 1) >> 2) );
		}
		return false;
	}

	/// <summary>Moves the filter's peaks away from where they'd ring forever.</summary>
	static void Soften( Span<int> weights, int by )
	{
		var change = by - 65536;
		foreach ( ref var weight in weights )
		{
			weight = Mul( by, weight );
			by += Round( by * change, 16 );
		}
	}

	/// <summary>Whether what the filter makes dies out, and it doesn't get too loud.</summary>
	static bool IsStable( ReadOnlySpan<short> filter )
	{
		const int One = 1 << 30, Limit = 16773022, LeastGain = 107374;
		Span<int> a = stackalloc int[filter.Length];
		var sum = 0;
		for ( var i = 0; i < a.Length; i++ )
		{
			sum += filter[i];
			a[i] = filter[i] << 12;
		}
		if ( sum >= 4096 ) return false;

		var gain = One;
		for ( var k = a.Length - 1; ; k-- )
		{
			if ( a[k] is > Limit or < -Limit ) return false;
			var reflection = -(a[k] << 7);
			var left = One - High( reflection, reflection );
			gain = High( gain, left ) << 2;
			if ( gain < LeastGain ) return false;
			if ( k == 0 ) return true;

			var bits = 32 - System.Numerics.BitOperations.LeadingZeroCount( (uint)left );
			long scale = Inverse( left, bits + 30 );
			for ( var i = 0; i < k + 1 >> 1; i++ )
			{
				var (one, other) = (a[i], a[k - i - 1]);
				var first = Round( To32( (long)one - (int)Round( (long)other * reflection, 31 ) ) * scale, bits );
				var second = Round( To32( (long)other - (int)Round( (long)one * reflection, 31 ) ) * scale, bits );
				if ( first != (int)first || second != (int)second ) return false;
				a[i] = (int)first;
				a[k - i - 1] = (int)second;
			}
		}
	}
}
