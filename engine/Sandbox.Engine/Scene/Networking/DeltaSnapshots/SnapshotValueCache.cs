using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Sandbox.Engine;

namespace Sandbox.Network;

internal class SnapshotValueCache
{
	private struct Cached
	{
		public int Hash;
		public UInt128 InlineValue;
		public byte InlineSize;
		public Type CachedType;
		public object BoxedValue;
		public byte[] Bytes;
		public byte[] Spare;
	}

	// The network object's own slots are small numbers and looked up for every object every tick
	private readonly Cached[] _direct = new Cached[8];
	private Dictionary<int, Cached> _bySlot;

	private ref Cached Get( int slot )
	{
		if ( (uint)slot < (uint)_direct.Length )
			return ref _direct[slot];

		_bySlot ??= new();
		return ref CollectionsMarshal.GetValueRefOrAddDefault( _bySlot, slot, out _ );
	}

	/// <summary>
	/// Get cached bytes from the specified value if they exist. If the value is different,
	/// then re-serialize and cache again.
	/// </summary>
	public byte[] GetCached<T>( int slot, in T value, out bool isEqual )
	{
		ref var cached = ref Get( slot );

		if ( !RuntimeHelpers.IsReferenceOrContainsReferences<T>() )
		{
			var size = Unsafe.SizeOf<T>();

			if ( size <= 16 )
			{
				if ( cached.Bytes is not null
					&& cached.InlineSize == size
					&& cached.CachedType == typeof( T )
					&& EqualityComparer<T>.Default.Equals( Unsafe.ReadUnaligned<T>( ref Unsafe.As<UInt128, byte>( ref cached.InlineValue ) ), value ) )
				{
					isEqual = true;
					return cached.Bytes;
				}

				isEqual = false;
				SerializeIntoCache( ref cached, value );

				cached.InlineValue = default;
				Unsafe.WriteUnaligned( ref Unsafe.As<UInt128, byte>( ref cached.InlineValue ), value );
				cached.InlineSize = (byte)size;
				cached.CachedType = typeof( T );
				cached.BoxedValue = null;
				return cached.Bytes;
			}

			if ( cached.Bytes is not null
				&& cached.InlineSize == 0
				&& cached.CachedType == typeof( T )
				&& cached.BoxedValue is StrongBox<T> box
				&& EqualityComparer<T>.Default.Equals( box.Value, value ) )
			{
				isEqual = true;
				return cached.Bytes;
			}

			isEqual = false;
			SerializeIntoCache( ref cached, value );

			if ( cached.CachedType == typeof( T ) && cached.BoxedValue is StrongBox<T> existing )
				existing.Value = value;
			else
				cached.BoxedValue = new StrongBox<T>( value );

			cached.InlineSize = 0;
			cached.CachedType = typeof( T );
			return cached.Bytes;
		}

		var hash = value?.GetHashCode() ?? 0;

		if ( cached.Bytes is not null
			&& cached.InlineSize == byte.MaxValue
			&& cached.Hash == hash
			&& (value is null ? cached.BoxedValue is null : cached.BoxedValue is T prev && EqualityComparer<T>.Default.Equals( prev, value )) )
		{
			isEqual = true;
			return cached.Bytes;
		}

		isEqual = false;
		SerializeIntoCache( ref cached, value );

		cached.Hash = hash;
		cached.BoxedValue = value;
		cached.InlineSize = byte.MaxValue;
		cached.CachedType = null;
		return cached.Bytes;
	}

	private static void SerializeIntoCache<T>( ref Cached cached, in T value )
	{
		var bs = ByteStream.Create( 64 );

		try
		{
			GlobalContext.Current.TypeLibrary.ToBytes( value, ref bs );
			var span = bs.ToSpan();

			// Values like transforms keep their size, write over the previous bytes instead of allocating. Only
			// the snapshot state shares this array and it hashes the new bytes, it doesn't keep the old ones.
			if ( cached.Bytes is not null && cached.Bytes.Length == span.Length )
				span.CopyTo( cached.Bytes );
			else
				cached.Bytes = span.ToArray();
		}
		finally
		{
			bs.Dispose();
		}
	}

	/// <summary>
	/// Like <see cref="GetCached{T}"/>, for a value the caller encoded.
	/// </summary>
	public byte[] GetCachedBytes( int slot, ReadOnlySpan<byte> bytes, out bool isEqual )
	{
		ref var cached = ref Get( slot );

		if ( cached.Bytes is not null && bytes.SequenceEqual( cached.Bytes ) )
		{
			isEqual = true;
			return cached.Bytes;
		}

		isEqual = false;

		// Encoded positions change size when they cross a step boundary, keep the other size for crossing back
		if ( cached.Bytes is null || cached.Bytes.Length != bytes.Length )
			(cached.Bytes, cached.Spare) = (cached.Spare?.Length == bytes.Length ? cached.Spare : bytes.ToArray(), cached.Bytes);

		bytes.CopyTo( cached.Bytes );
		cached.Hash = 0;
		cached.InlineSize = 0;
		cached.CachedType = null;
		cached.BoxedValue = null;
		return cached.Bytes;
	}

	public void Remove( int slot )
	{
		if ( (uint)slot < (uint)_direct.Length )
			_direct[slot] = default;
		else
			_bySlot?.Remove( slot );
	}

	public void Clear()
	{
		Array.Clear( _direct );
		_bySlot?.Clear();
	}
}
