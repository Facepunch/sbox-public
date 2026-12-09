using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Borealis.Backend;

/// <summary>
/// Reuses scratch arrays for builds and cache reads, then releases retained arrays after a gap between rentals.
/// Device-independent builds use <see cref="Shared"/>.
/// </summary>
public sealed class ScratchPools
{
	/// <summary>Default idle time in seconds before <see cref="TrimIdle"/> releases pooled arrays.</summary>
	public const double IdleSeconds = 3;

	/// <summary>Scratch pools for builds without a device.</summary>
	public static ScratchPools Shared { get; } = new();

	/// <summary>Maximum bytes retained across all element types.</summary>
	public long MaxKeptBytes { get; set; } = 512L << 20;

	internal long keptBytes, lastRentTicks;

	/// <summary>Bytes currently retained across all element types.</summary>
	public long KeptBytes => Interlocked.Read( ref keptBytes );

	// Indexed by ScratchType<T>.Index and published when a type is first rented.
	object[] pools = [];
	readonly Lock adding = new();

	internal ScratchPool<T> Of<T>()
	{
		var index = ScratchType<T>.Index;
		var all = Volatile.Read( ref pools );
		if ( index < all.Length && all[index] is ScratchPool<T> pool ) return pool;
		lock ( adding )
		{
			all = pools;
			if ( index < all.Length && all[index] is ScratchPool<T> made ) return made;
			var grown = new object[Math.Max( index + 1, all.Length )];
			Array.Copy( all, grown, all.Length );
			var added = new ScratchPool<T>( this );
			grown[index] = added;
			Volatile.Write( ref pools, grown );
			return added;
		}
	}

	internal T[] Rent<T>( int length ) => Of<T>().Rent( length );

	internal void Return<T>( T[] array ) => Of<T>().Return( array );

	/// <summary>Release retained arrays after <paramref name="seconds"/> without a pooled rental.</summary>
	public void TrimIdle( double seconds = IdleSeconds )
	{
		if ( Interlocked.Read( ref keptBytes ) == 0 ) return;
		if ( System.Diagnostics.Stopwatch.GetElapsedTime( Volatile.Read( ref lastRentTicks ) ).TotalSeconds < seconds ) return;
		Clear();
	}

	/// <summary>Release all retained arrays.</summary>
	public void Clear()
	{
		foreach ( var pool in Volatile.Read( ref pools ) ) (pool as IScratchPool)?.Clear();
	}
}

/// <summary>Allows pools of different element types to be cleared together.</summary>
internal interface IScratchPool
{
	void Clear();
}

/// <summary>Assigns each element type a process-wide pool index.</summary>
internal static class ScratchType
{
	internal static int next = -1;
}

/// <inheritdoc cref="ScratchType"/>
internal static class ScratchType<T>
{
	public static readonly int Index = Interlocked.Increment( ref ScratchType.next );
}

/// <summary>Thread-safe pool with power-of-two buckets. Arrays over <see cref="LargestPooled"/> bypass the pool.</summary>
internal sealed class ScratchPool<T> : IScratchPool
{
	const int SmallestShift = 4, LargestShift = 28;

	/// <summary>Maximum pooled array length in elements.</summary>
	public const int LargestPooled = 1 << LargestShift;

	readonly ScratchPools owner;
	readonly Stack<T[]>[] free;

	internal ScratchPool( ScratchPools owner )
	{
		this.owner = owner;
		free = new Stack<T[]>[LargestShift - SmallestShift + 1];
		for ( int i = 0; i < free.Length; i++ ) free[i] = new Stack<T[]>();
	}

	static long BytesOf( T[] array ) => (long)array.Length * Unsafe.SizeOf<T>();

	static int ShiftOf( int length ) => Math.Max( BitOperations.Log2( (uint)Math.Max( length, 1 ) - 1 ) + 1, SmallestShift );

	/// <summary>Rent an array of at least <paramref name="length"/> elements. Its contents are undefined.</summary>
	public T[] Rent( int length )
	{
		if ( length > LargestPooled ) return GC.AllocateUninitializedArray<T>( length );

		Volatile.Write( ref owner.lastRentTicks, System.Diagnostics.Stopwatch.GetTimestamp() );
		var shift = ShiftOf( length );
		var stack = free[shift - SmallestShift];
		lock ( stack )
		{
			if ( stack.TryPop( out var kept ) )
			{
				Interlocked.Add( ref owner.keptBytes, -BytesOf( kept ) );
				return kept;
			}
		}

		return GC.AllocateUninitializedArray<T>( 1 << shift );
	}

	/// <summary>Return a rented array for reuse within the shared byte limit.</summary>
	public void Return( T[] array )
	{
		if ( array is null || array.Length > LargestPooled || array.Length < 1 << SmallestShift || !BitOperations.IsPow2( array.Length ) ) return;
		var bytes = BytesOf( array );
		if ( Interlocked.Add( ref owner.keptBytes, bytes ) > owner.MaxKeptBytes )
		{
			Interlocked.Add( ref owner.keptBytes, -bytes );
			return;
		}

		var stack = free[BitOperations.Log2( (uint)array.Length ) - SmallestShift];
		lock ( stack ) stack.Push( array );
	}

	public void Clear()
	{
		foreach ( var stack in free )
		{
			lock ( stack )
			{
				while ( stack.TryPop( out var array ) ) Interlocked.Add( ref owner.keptBytes, -BytesOf( array ) );
			}
		}
	}
}
