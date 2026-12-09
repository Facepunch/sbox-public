using System.Runtime.CompilerServices;

namespace Nav.Build;

// The solid spans the triangles rasterize to. Every column owns a fixed number of slots, so a column
// is found by multiplication and neighbours are read without an index.
internal sealed class SolidField
{
	public int Width, Height;
	public int SpanCount;

	const int FirstCapacity = 4;

	// Slots per column. Doubles when a column overflows, back to the first on Reset: a field with fewer
	// slots is smaller in the cache, and most tiles need no more.
	public int Capacity = FirstCapacity;

	// min | max << 16 | area << 32, sorted by min inside a column, never touching each other.
	public ulong[] Spans = [];

	public ushort[] Counts = [];

	// Set when rounding, far from the origin, bent a polygon into more points than a convex one has, and the
	// rasterizer left the rest of its triangle out.
	public bool Bent;

	public void Reset( int width, int height )
	{
		Width = width;
		Height = height;
		SpanCount = 0;
		Bent = false;
		Capacity = FirstCapacity;
		int columns = width * height;
		if ( Counts.Length < columns ) Counts = new ushort[columns];
		if ( Spans.Length < columns * Capacity ) Spans = new ulong[columns * Capacity];
		Array.Clear( Counts, 0, columns );
	}

	public static int Min( ulong span ) => (int)(span & 0xFFFF);
	public static int Max( ulong span ) => (int)((span >> 16) & 0xFFFF);
	public static int Area( ulong span ) => (int)(span >> 32);
	public static ulong Pack( int min, int max, int area ) => (uint)min | ((uint)max << 16) | ((ulong)(uint)area << 32);

	// Adds a span to a column, merging it with every span it overlaps or touches. A merged span takes the
	// higher area when the tops are within mergeThreshold of each other, else the new span's area.
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	public void Add( int column, int min, int max, int area, int mergeThreshold )
	{
		// The first span of a column, and one above all the others that does not touch them, needs none of the
		// merging. Columns mostly fill bottom up.
		int count = Counts[column];
		int at = column * Capacity + count;
		if ( count != 0 && (count == Capacity || Max( Spans[at - 1] ) >= min) )
		{
			Merge( column, min, max, area, mergeThreshold );
			return;
		}
		Spans[at] = Pack( min, max, area );
		Counts[column] = (ushort)(count + 1);
		SpanCount++;
	}

	[MethodImpl( MethodImplOptions.AggressiveOptimization )]
	void Merge( int column, int min, int max, int area, int mergeThreshold )
	{
		var spans = Spans;
		int count = Counts[column];
		int start = column * Capacity;

		// first..end are the existing spans the new one swallows. Those below it that it does not touch come
		// first and their tops rise, so they are skipped by bisection.
		int first = 0, high = count;
		while ( first < high )
		{
			int middle = (first + high) >> 1;
			if ( Max( spans[start + middle] ) < min ) first = middle + 1;
			else high = middle;
		}

		int end = first;
		for ( int i = first; i < count; i++ )
		{
			ulong current = spans[start + i];
			int currentMin = Min( current ), currentMax = Max( current );
			if ( currentMin > max )
			{
				end = i;
				break;
			}

			if ( currentMin < min ) min = currentMin;
			if ( currentMax > max ) max = currentMax;
			if ( Math.Abs( max - currentMax ) <= mergeThreshold ) area = Math.Max( area, Area( current ) );
			end = i + 1;
		}

		int swallowed = end - first;
		if ( swallowed > 1 )
		{
			int removed = swallowed - 1;
			for ( int i = end; i < count; i++ ) spans[start + i - removed] = spans[start + i];
			Counts[column] = (ushort)(count - removed);
			SpanCount -= removed;
		}
		else if ( swallowed <= 0 )
		{
			if ( count == Capacity )
			{
				Grow();
				spans = Spans;
				start = column * Capacity;
			}

			for ( int i = count; i > first; i-- ) spans[start + i] = spans[start + i - 1];
			Counts[column] = (ushort)(count + 1);
			SpanCount++;
		}

		spans[start + first] = Pack( min, max, area );
	}

	[MethodImpl( MethodImplOptions.AggressiveOptimization )]
	void Grow()
	{
		int columns = Width * Height;
		int capacity = Capacity * 2;
		var spans = Spans.Length < columns * capacity ? new ulong[columns * capacity] : Spans;

		// From the last column down: spread out in the array it is in, a column lands on none that is still to move.
		for ( int c = columns - 1; c >= 0; c-- ) Array.Copy( Spans, c * Capacity, spans, c * capacity, Counts[c] );
		Spans = spans;
		Capacity = capacity;
	}
}
