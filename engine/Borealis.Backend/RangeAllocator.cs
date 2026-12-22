namespace Borealis.Backend;

/// <summary>First-fit allocator for a fixed span. Callers synchronize access.</summary>
internal sealed class RangeAllocator( long capacity )
{
	/// <summary>Free ranges below <see cref="Top"/>, sorted by start and coalesced.</summary>
	readonly List<(long Start, long Length)> gaps = new();

	public long Capacity => capacity;

	/// <summary>One past the highest range in use: everything at or above it is free.</summary>
	public long Top { get; private set; }

	/// <summary>The total length of the ranges in use.</summary>
	public long Used { get; private set; }

	public int Gaps => gaps.Count;

	/// <summary>Number of allocations served from gaps.</summary>
	public int Reused { get; private set; }

	/// <summary>Snapshot another allocator of the same size to project a batch of requests without reserving them.</summary>
	public void CopyFreeRanges( RangeAllocator source )
	{
		System.Diagnostics.Debug.Assert( source.Capacity == Capacity );
		Top = source.Top;
		Used = source.Used;
		gaps.Clear();
		gaps.AddRange( source.gaps );
	}

	/// <summary>Allocate a positive-length range. Returns false if it will not fit.</summary>
	public bool TryAllocate( long length, out long start )
	{
		for ( int i = 0; i < gaps.Count; i++ )
		{
			var (at, size) = gaps[i];
			if ( size < length ) continue;

			if ( size == length ) gaps.RemoveAt( i );
			else gaps[i] = (at + length, size - length);
			start = at;
			Used += length;
			Reused++;
			return true;
		}

		if ( length > capacity - Top )
		{
			start = -1;
			return false;
		}

		start = Top;
		Top += length;
		Used += length;
		return true;
	}

	/// <summary>Return a range obtained from <see cref="TryAllocate"/>.</summary>
	public void Free( long start, long length )
	{
		Used -= length;

		int lo = 0, hi = gaps.Count;
		while ( lo < hi )
		{
			var mid = (lo + hi) >> 1;
			if ( gaps[mid].Start < start ) lo = mid + 1;
			else hi = mid;
		}

		var end = start + length;
		if ( lo > 0 && gaps[lo - 1].Start + gaps[lo - 1].Length == start )
		{
			lo--;
			start = gaps[lo].Start;
			gaps.RemoveAt( lo );
		}

		if ( lo < gaps.Count && gaps[lo].Start == end )
		{
			end += gaps[lo].Length;
			gaps.RemoveAt( lo );
		}

		if ( end == Top ) Top = start;
		else gaps.Insert( lo, (start, end - start) );
	}
}
