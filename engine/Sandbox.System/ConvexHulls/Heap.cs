namespace Sandbox.ConvexHulls;

/// <summary>Keeps the best of its items first.</summary>
/// <param name="isWorse">Whether the first of two should come out after the second.</param>
/// <param name="placed">Told where an item is now, or -1 when it's out, for items that get removed or change.</param>
sealed class Heap<T>( Func<T, T, bool> isWorse, Action<T, int> placed = null )
{
	readonly List<T> items = [];

	public int Count => items.Count;

	public T First => items[0];

	public T this[int index] => items[index];

	/// <summary>Takes everything out.</summary>
	public void Clear()
	{
		if ( placed is not null )
		{
			foreach ( var item in items ) placed( item, -1 );
		}
		items.Clear();
	}

	public void Add( T item )
	{
		items.Add( item );
		Raise( items.Count - 1 );
	}

	public T TakeFirst()
	{
		var first = items[0];
		RemoveAt( 0 );
		return first;
	}

	public void RemoveAt( int index )
	{
		placed?.Invoke( items[index], -1 );
		var last = items[^1];
		items.RemoveAt( items.Count - 1 );
		if ( index == items.Count ) return;
		items[index] = last;
		Update( index );
	}

	/// <summary>Moves an item to where it belongs after it changed.</summary>
	public void Update( int index )
	{
		if ( Lower( index ) == index ) Raise( index );
	}

	void Put( T item, int index )
	{
		items[index] = item;
		placed?.Invoke( item, index );
	}

	void Raise( int index )
	{
		var item = items[index];
		while ( index > 0 )
		{
			var parent = (index - 1) / 2;
			if ( isWorse( item, items[parent] ) ) break;
			Put( items[parent], index );
			index = parent;
		}
		Put( item, index );
	}

	int Lower( int index )
	{
		var item = items[index];
		while ( index < items.Count / 2 )
		{
			var (best, at) = (item, index);
			var child = index * 2 + 1;
			if ( isWorse( best, items[child] ) ) (best, at) = (items[child], child);
			if ( child + 1 < items.Count && isWorse( best, items[child + 1] ) ) (best, at) = (items[child + 1], child + 1);
			if ( at == index ) break;

			Put( best, index );
			index = at;
		}
		Put( item, index );
		return index;
	}
}
