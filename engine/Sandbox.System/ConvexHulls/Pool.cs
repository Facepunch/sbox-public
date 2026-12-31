namespace Sandbox.ConvexHulls;

/// <summary>Objects that are used again once everything they were for is done.</summary>
sealed class Pool<T> where T : class, new()
{
	readonly List<T> items = [];
	int used;

	/// <summary>One that still has what it was last used for.</summary>
	public T Take()
	{
		if ( used == items.Count ) items.Add( new T() );
		return items[used++];
	}

	/// <summary>Everything that's been taken can be again.</summary>
	public void Reset() => used = 0;
}
