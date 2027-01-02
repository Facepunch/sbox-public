using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sandbox.Utility;

// 1. Be as fast as possible to iterate
// 2. Queue modifications while iterating
// 3. Don't allow duplicate entries
// 4. Fast as possible removal
// 5. Thread concurrency doesn't matter

/// <summary>
/// Wrapper around a set that supports items being added / removed
/// during enumeration. Enumerate the set with <see cref="EnumerateLocked"/>.
/// </summary>
internal class HashSetEx<T> : IHotloadManaged
{
	[SuppressNullKeyWarning]
	private readonly Dictionary<T, int> _indices = new( 16 );
	private readonly List<T> _cachedList = new( 16 );

	// Lazily allocated only when mutations occur while enumerators are active.
	private List<T> _pendingAdds;
	private List<int> _pendingRemovedIndices;

	private bool _listInvalid;
	private int _activeEnumerators;

	// Tracks null items for reference types without throwing from Dictionary<T, int>:
	// -2 = absent, -1 = present (pending add or invalid list), >= 0 = index in _cachedList.
	private int _nullIndex = -2;

	private bool HasPending => (_pendingAdds is { Count: > 0 }) || (_pendingRemovedIndices is { Count: > 0 });

	/// <summary>
	/// Current number of unique items in the set.
	/// </summary>
	public int Count => _indices.Count + (_nullIndex != -2 ? 1 : 0);

	/// <summary>
	/// List view of the set. This is only updated when there are no
	/// active enumerators created by <see cref="EnumerateLocked"/>.
	/// </summary>
	public IReadOnlyList<T> List
	{
		get
		{
			UpdateList();
			return _cachedList;
		}
	}

	/// <summary>
	/// Adds an item to the set, returning true if it wasn't already present.
	/// If any enumerators are active, they won't see this new item yet.
	/// </summary>
	public bool Add( T obj )
	{
		if ( _activeEnumerators == 0 && !_listInvalid && HasPending )
			UpdateList();

		bool direct = _activeEnumerators == 0 && !_listInvalid;

		if ( obj is null )
		{
			if ( _nullIndex != -2 ) return false;

			if ( direct )
			{
				_nullIndex = _cachedList.Count;
				_cachedList.Add( default );
			}
			else
			{
				_nullIndex = -1;
				if ( !_listInvalid ) (_pendingAdds ??= new()).Add( default );
			}

			return true;
		}

		if ( direct )
		{
			if ( !_indices.TryAdd( obj, _cachedList.Count ) ) return false;
			_cachedList.Add( obj );
			return true;
		}

		if ( !_indices.TryAdd( obj, -1 ) ) return false;
		if ( !_listInvalid ) (_pendingAdds ??= new()).Add( obj );
		return true;
	}

	/// <summary>
	/// Removes an item from the set, returning true if it was present.
	/// If any enumerators are active, they will still see the removed item.
	/// </summary>
	public bool Remove( T obj )
	{
		if ( _activeEnumerators == 0 && !_listInvalid && HasPending )
			UpdateList();

		bool direct = _activeEnumerators == 0 && !_listInvalid;

		if ( obj is null )
		{
			if ( _nullIndex == -2 ) return false;

			var idx = _nullIndex;
			_nullIndex = -2;

			if ( direct )
			{
				SwapRemoveAt( idx );
			}
			else if ( !_listInvalid && idx >= 0 )
			{
				(_pendingRemovedIndices ??= new()).Add( idx );
			}

			return true;
		}

		if ( !_indices.Remove( obj, out var index ) ) return false;

		if ( direct )
		{
			SwapRemoveAt( index );
		}
		else if ( !_listInvalid && index >= 0 )
		{
			(_pendingRemovedIndices ??= new()).Add( index );
		}

		return true;
	}

	/// <summary>
	/// Removes matching items, including additions not yet visible to active enumerators.
	/// Active enumerators keep their current list until they finish.
	/// </summary>
	public int RemoveWhere( Predicate<T> match )
	{
		int removed = 0;
		try
		{
			if ( _nullIndex != -2 && match( default ) )
			{
				_nullIndex = -2;
				removed++;
			}

			foreach ( var key in _indices.Keys )
			{
				if ( match( key ) )
				{
					_indices.Remove( key );
					removed++;
				}
			}

			return removed;
		}
		finally
		{
			// Predicates can refresh the cache or throw after removing some items.
			InvalidateAll();
		}
	}

	/// <summary>
	/// Determines whether this set contains the given object.
	/// </summary>
	public bool Contains( T obj ) => obj is null ? _nullIndex != -2 : _indices.ContainsKey( obj );

	/// <summary>
	/// Remove all items from the set. If any enumerators are active, they won't be affected.
	/// </summary>
	public void Clear()
	{
		if ( Count <= 0 ) return;

		_indices.Clear();
		_nullIndex = -2;
		_pendingAdds?.Clear();
		_pendingRemovedIndices?.Clear();

		if ( _activeEnumerators == 0 )
		{
			_cachedList.Clear();
			_listInvalid = false;
		}
		else
		{
			_listInvalid = true;
		}
	}

	private void InvalidateAll()
	{
		_listInvalid = true;
		_pendingAdds?.Clear();
		_pendingRemovedIndices?.Clear();
	}

	private void SwapRemoveAt( int index )
	{
		int last = _cachedList.Count - 1;
		if ( index != last )
		{
			var moved = _cachedList[last];
			_cachedList[index] = moved;
			if ( moved is null )
				_nullIndex = index;
			else
				_indices[moved] = index;
		}

		_cachedList.RemoveAt( last );
	}

	/// <summary>
	/// If any items were added / removed, and there are no active enumerators, synchronize
	/// <see cref="_cachedList"/> with the current set contents.
	/// </summary>
	private void UpdateList()
	{
		if ( _activeEnumerators > 0 ) return;

		if ( _listInvalid )
		{
			RebuildList();
			return;
		}

		int removeCount = _pendingRemovedIndices?.Count ?? 0;
		int addCount = _pendingAdds?.Count ?? 0;
		if ( removeCount == 0 && addCount == 0 ) return;

		// Fall back to a full rebuild when pending edits touch a large fraction of the list.
		if ( removeCount + addCount >= Math.Max( 16, _cachedList.Count >> 2 ) )
		{
			RebuildList();
			return;
		}

		if ( removeCount > 0 )
		{
			// Descending order guarantees every swap-removed tail element is still live.
			if ( removeCount > 1 )
				_pendingRemovedIndices.Sort( static ( a, b ) => b.CompareTo( a ) );

			for ( int i = 0; i < removeCount; i++ )
				SwapRemoveAt( _pendingRemovedIndices[i] );

			_pendingRemovedIndices.Clear();
		}

		if ( addCount > 0 )
		{
			for ( int i = 0; i < addCount; i++ )
			{
				var item = _pendingAdds[i];
				if ( item is null )
				{
					if ( _nullIndex == -1 )
					{
						_nullIndex = _cachedList.Count;
						_cachedList.Add( default );
					}
				}
				else
				{
					ref var indexRef = ref CollectionsMarshal.GetValueRefOrNullRef( _indices, item );
					if ( !Unsafe.IsNullRef( ref indexRef ) && indexRef == -1 )
					{
						indexRef = _cachedList.Count;
						_cachedList.Add( item );
					}
				}
			}

			_pendingAdds.Clear();
		}
	}

	private void RebuildList()
	{
		_listInvalid = false;
		_pendingAdds?.Clear();
		_pendingRemovedIndices?.Clear();

		_cachedList.Clear();
		if ( _nullIndex != -2 )
		{
			_nullIndex = 0;
			_cachedList.Add( default );
		}

		foreach ( var key in _indices.Keys )
		{
			CollectionsMarshal.GetValueRefOrNullRef( _indices, key ) = _cachedList.Count;
			_cachedList.Add( key );
		}
	}

	/// <summary>
	/// Enumerates the list, incrementing <see cref="_activeEnumerators"/> for the duration so
	/// <see cref="_cachedList"/> can't be rebuilt underneath us.
	/// IMPORTANT: Don't expose this to users directly - because they might purposefully not dispose it?
	/// </summary>
	public LockedEnumerable EnumerateLocked( bool nullChecks = false ) => new( this, nullChecks );

	/// <summary>
	/// Struct enumerable so <c>foreach</c> over <see cref="EnumerateLocked"/> doesn't allocate.
	/// </summary>
	internal readonly struct LockedEnumerable
	{
		private readonly HashSetEx<T> _set;
		private readonly bool _nullChecks;

		internal LockedEnumerable( HashSetEx<T> set, bool nullChecks )
		{
			_set = set;
			_nullChecks = nullChecks;
		}

		// The foreach pattern requires these members be public, even though the type isn't
		public LockedEnumerator GetEnumerator() => new( _set, _nullChecks );
	}

	/// <summary>
	/// Holds the enumeration lock until disposed, which <c>foreach</c> does for us.
	/// </summary>
	internal struct LockedEnumerator : IDisposable
	{
		private readonly HashSetEx<T> _set;
		private readonly bool _nullChecks;
		private int _index;
		private bool _disposed;

		internal LockedEnumerator( HashSetEx<T> set, bool nullChecks )
		{
			_set = set;
			_nullChecks = nullChecks;
			_index = -1;
			_disposed = false;
			Current = default;

			set.UpdateList();
			set._activeEnumerators++;
		}

		public T Current { get; private set; }

		public bool MoveNext()
		{
			var list = _set._cachedList;

			// The list can't be rebuilt while we're active, so indexing it is safe
			while ( ++_index < list.Count )
			{
				var item = list[_index];

				if ( _nullChecks && item is IValid { IsValid: false } )
				{
					_set.Remove( item );
					continue;
				}

				Current = item;
				return true;
			}

			Current = default;
			return false;
		}

		public void Dispose()
		{
			if ( _disposed ) return;

			_disposed = true;
			_set._activeEnumerators--;
		}
	}

	// If types are removed during hotload, items of those types are
	// automatically removed from _indices because it can't contain null keys.
	// Therefore, we'll need to rebuild _cachedList too.

	void IHotloadManaged.Created( IReadOnlyDictionary<string, object> state )
	{
		InvalidateAll();
		_nullIndex = -2;
	}

	void IHotloadManaged.Persisted()
	{
		InvalidateAll();
		_nullIndex = -2;
	}
}
