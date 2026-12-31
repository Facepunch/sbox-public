namespace Sandbox.AssetCompiler.Sounds.Vorbis;

/// <summary>The rough shape of a spectrum, which its details are scaled by.</summary>
abstract class VorbisFloor
{
	/// <summary>The most values a shape has.</summary>
	public const int MostValues = 256;

	/// <summary>Reads a shape. Returns false if the channel is silent.</summary>
	public abstract bool Read( ref VorbisBits bits, VorbisCodebook[] books, Span<float> values );

	/// <summary>Scales a spectrum by a shape that was read.</summary>
	public abstract void Scale( ReadOnlySpan<float> values, Span<float> spectrum );

	public static VorbisFloor Read( ref VorbisBits bits, VorbisCodebook[] books ) => bits.Read( 16 ) switch
	{
		0 => new VorbisCurveFloor( ref bits, books ),
		1 => new VorbisLineFloor( ref bits, books ),
		_ => throw new CompileException( "It has a Vorbis floor of an unknown type" ),
	};

	protected static int Book( uint index, VorbisCodebook[] books )
	{
		return index < books.Length ? (int)index : throw new CompileException( "A Vorbis floor uses a codebook there isn't" );
	}
}

/// <summary>Lines between points.</summary>
sealed class VorbisLineFloor : VorbisFloor
{
	/// <summary>A kind of group of points.</summary>
	/// <param name="Bits">How many bits say which book each point uses.</param>
	/// <param name="Chooser">The book for those, or -1.</param>
	/// <param name="Books">Books, or -1 where the point is as expected.</param>
	readonly record struct Kind( int Points, int Bits, int Chooser, int[] Books );

	const int MostPoints = 65;

	/// <summary>Loudness by step.</summary>
	static readonly float[] Levels = [.. Enumerable.Range( 0, 256 ).Select( x => (float)Math.Pow( 10, (x - 255) * .02734375 ) )];

	readonly int[] groups;
	readonly Kind[] kinds;
	readonly int step;
	readonly int range;

	/// <summary>Where the points are, and in which order.</summary>
	readonly int[] places;
	readonly int[] order;

	/// <summary>The closest points before each at both sides.</summary>
	readonly int[] below;
	readonly int[] above;

	public VorbisLineFloor( ref VorbisBits bits, VorbisCodebook[] books )
	{
		groups = new int[bits.Read( 5 )];
		for ( var i = 0; i < groups.Length; i++ ) groups[i] = (int)bits.Read( 4 );
		kinds = new Kind[groups.Length == 0 ? 0 : groups.Max() + 1];
		foreach ( ref var kind in kinds.AsSpan() )
		{
			var points = (int)bits.Read( 3 ) + 1;
			var choices = (int)bits.Read( 2 );
			var chooser = choices > 0 ? Book( bits.Read( 8 ), books ) : -1;
			var used = new int[1 << choices];
			foreach ( ref var book in used.AsSpan() )
			{
				var index = bits.Read( 8 );
				book = index == 0 ? -1 : Book( index - 1, books );
			}
			kind = new Kind( points, choices, chooser, used );
		}
		step = (int)bits.Read( 2 ) + 1;
		range = step switch { 1 => 256, 2 => 128, 3 => 86, _ => 64 };
		var size = (int)bits.Read( 4 );
		List<int> at = [0, 1 << size];
		foreach ( var group in groups )
		{
			for ( var i = 0; i < kinds[group].Points; i++ ) at.Add( (int)bits.Read( size ) );
		}
		if ( at.Count > MostPoints ) throw new CompileException( "A Vorbis floor has too many points" );
		if ( at.Distinct().Count() < at.Count ) throw new CompileException( "A Vorbis floor has two points in one place" );
		places = [.. at];
		order = [.. Enumerable.Range( 0, at.Count ).OrderBy( x => at[x] )];
		below = new int[at.Count];
		above = new int[at.Count];
		for ( var i = 2; i < at.Count; i++ )
		{
			below[i] = Enumerable.Range( 0, i ).Where( x => at[x] < at[i] ).MaxBy( x => at[x] );
			above[i] = Enumerable.Range( 0, i ).Where( x => at[x] > at[i] ).DefaultIfEmpty( 1 ).MinBy( x => at[x] );
		}
	}

	/// <summary>The value for each point, or -1 where the line goes on.</summary>
	public override bool Read( ref VorbisBits bits, VorbisCodebook[] books, Span<float> values )
	{
		if ( !bits.ReadFlag() ) return false;
		Span<int> read = stackalloc int[MostPoints];
		var size = VorbisCodebook.Bits( range - 1 );
		read[0] = (int)bits.Read( size );
		read[1] = (int)bits.Read( size );
		var at = 2;
		foreach ( var group in groups )
		{
			var kind = kinds[group];
			var choice = 0;
			if ( kind.Bits > 0 && (choice = books[kind.Chooser].Read( ref bits )) < 0 ) return false;
			for ( var i = 0; i < kind.Points; i++, choice >>= kind.Bits )
			{
				var book = kind.Books[choice & kind.Books.Length - 1];
				read[at++] = book < 0 ? 0 : books[book].Read( ref bits );
				if ( read[at - 1] < 0 ) return false;
			}
		}
		if ( bits.Ended ) return false;

		// Points are stored by how far they are from the line between those around them
		Span<bool> used = stackalloc bool[MostPoints];
		used.Clear();
		used[0] = used[1] = true;
		for ( var i = 2; i < at; i++ )
		{
			var (from, to) = (below[i], above[i]);
			var expected = Between( places[from], read[from], places[to], read[to], places[i] );
			var value = read[i];
			var (up, down) = (range - expected, expected);
			read[i] = expected;
			if ( value == 0 ) continue;
			used[i] = used[from] = used[to] = true;
			if ( value >= 2 * Math.Min( up, down ) ) read[i] = up > down ? value : range - 1 - value;
			else read[i] = (value & 1) != 0 ? expected - (value + 1) / 2 : expected + value / 2;
			read[i] = Math.Clamp( read[i], 0, range - 1 );
		}
		for ( var i = 0; i < at; i++ ) values[i] = used[i] ? read[i] : -1;
		return true;
	}

	static int Between( int x0, int y0, int x1, int y1, int x )
	{
		var off = Math.Abs( y1 - y0 ) * (x - x0) / (x1 - x0);
		return y1 < y0 ? y0 - off : y0 + off;
	}

	public override void Scale( ReadOnlySpan<float> values, Span<float> spectrum )
	{
		var (x, y) = (0, (int)values[0] * step);
		foreach ( var point in order.AsSpan( 1 ) )
		{
			if ( values[point] < 0 ) continue;
			var (nextX, nextY) = (places[point], (int)values[point] * step);
			Line( x, y, nextX, nextY, spectrum );
			(x, y) = (nextX, nextY);
		}
		if ( x < spectrum.Length ) Vectors.Scale( spectrum[x..], Levels[Math.Min( y, 255 )], spectrum[x..] );
	}

	static void Line( int x, int y, int toX, int toY, Span<float> spectrum )
	{
		var length = toX - x;
		var whole = (toY - y) / length;
		var rest = Math.Abs( toY - y ) - Math.Abs( whole * length );
		var side = toY < y ? -1 : 1;
		var error = 0;
		for ( var end = Math.Min( toX, spectrum.Length ); x < end; x++ )
		{
			spectrum[x] *= Levels[Math.Min( y, 255 )];
			y += whole;
			error += rest;
			if ( error < length ) continue;
			error -= length;
			y += side;
		}
	}
}

/// <summary>A curve that a filter's poles give.</summary>
sealed class VorbisCurveFloor : VorbisFloor
{
	readonly int count;
	readonly int rate;
	readonly int steps;
	readonly int levelBits;
	readonly int levels;
	readonly int[] used;

	public VorbisCurveFloor( ref VorbisBits bits, VorbisCodebook[] books )
	{
		count = (int)bits.Read( 8 );
		rate = (int)bits.Read( 16 );
		steps = (int)bits.Read( 16 );
		levelBits = (int)bits.Read( 6 );
		levels = (int)bits.Read( 8 );
		used = new int[bits.Read( 4 ) + 1];
		foreach ( ref var book in used.AsSpan() )
		{
			book = Book( bits.Read( 8 ), books );
			if ( books[book].Values is null or [] ) throw new CompileException( "A Vorbis floor's codebook has no values" );
		}
		if ( count == 0 || rate == 0 || steps == 0 || levelBits > 32 ) throw new CompileException( "A Vorbis floor isn't valid" );
	}

	/// <summary>The loudness, then the frequency of each pole.</summary>
	public override bool Read( ref VorbisBits bits, VorbisCodebook[] books, Span<float> values )
	{
		var level = bits.Read( levelBits );
		if ( level == 0 || bits.Ended ) return false;
		values[0] = (float)((double)level * levels / ((1ul << levelBits) - 1));
		var choice = bits.Read( VorbisCodebook.Bits( used.Length ) );
		if ( choice >= used.Length ) return false;
		var book = books[used[choice]];
		var last = 0f;
		for ( var i = 0; i < count; )
		{
			var entry = book.Read( ref bits );
			if ( entry < 0 ) return false;
			foreach ( var value in book.Values.AsSpan( entry * book.Dimensions, Math.Min( book.Dimensions, count - i ) ) ) values[++i] = value + last;
			last = values[i];
		}
		return true;
	}

	static double Bark( double hertz ) => 13.1 * Math.Atan( .00074 * hertz ) + 2.24 * Math.Atan( .0000000185 * hertz * hertz ) + .0001 * hertz;

	public override void Scale( ReadOnlySpan<float> values, Span<float> spectrum )
	{
		Span<double> poles = stackalloc double[MostValues];
		for ( var i = 0; i < count; i++ ) poles[i] = 2 * Math.Cos( values[i + 1] );
		var before = -1;
		var scale = 0f;
		for ( var i = 0; i < spectrum.Length; i++ )
		{
			var at = Math.Min( steps - 1, (int)(Bark( rate * .5 * i / spectrum.Length ) * steps / Bark( rate * .5 )) );
			if ( at != before )
			{
				before = at;
				scale = Level( poles[..count], 2 * Math.Cos( Math.PI * at / steps ), values[0] );
			}
			spectrum[i] *= scale;
		}
	}

	float Level( ReadOnlySpan<double> poles, double at, double level )
	{
		var (even, odd) = (1.0, 1.0);
		for ( var i = 0; i < poles.Length; i++ )
		{
			var off = poles[i] - at;
			if ( i % 2 == 0 ) even *= off * off;
			else odd *= off * off;
		}
		if ( poles.Length % 2 != 0 )
		{
			odd *= 1 - at * at / 4;
			even /= 4;
		}
		else
		{
			odd *= .5 - at / 4;
			even *= .5 + at / 4;
		}
		return (float)Math.Pow( 10, .05 * (level / Math.Sqrt( even + odd ) - levels) );
	}
}
