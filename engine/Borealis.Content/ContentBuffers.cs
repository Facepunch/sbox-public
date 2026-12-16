using System.Numerics;
using System.Threading;

namespace Borealis.Content;

/// <summary>
/// A slice of a slab or a standalone array. Return each rental to <see cref="ContentBuffers.Return"/> exactly once.
/// </summary>
public readonly struct ContentBuffer
{
	internal ContentBuffer( byte[] array, int offset, int length, int capacity )
	{
		Array = array;
		Offset = offset;
		Length = length;
		Capacity = capacity;
	}

	/// <summary>The array the piece is in; null for none.</summary>
	public byte[] Array { get; }

	/// <summary>Where the piece starts in <see cref="Array"/>.</summary>
	public int Offset { get; }

	/// <summary>Bytes asked for (or read into it).</summary>
	public int Length { get; }

	/// <summary>Bytes of the piece, at least <see cref="Length"/>.</summary>
	public int Capacity { get; }

	/// <summary>Whether there's no piece.</summary>
	public bool IsNull => Array is null;

	/// <summary>Its <see cref="Length"/> bytes.</summary>
	public Span<byte> Span => Array is null ? default : Array.AsSpan( Offset, Length );

	/// <summary>The same piece with <paramref name="length"/> bytes of it used, at most <see cref="Capacity"/>.</summary>
	public ContentBuffer WithLength( int length )
	{
		ArgumentOutOfRangeException.ThrowIfGreaterThan( length, Capacity );
		return new ContentBuffer( Array, Offset, length, Capacity );
	}
}

/// <summary>
/// Thread-safe buffer pool for streaming content. Requests up to <see cref="SlabBytes"/> use standalone arrays
/// when no slab has room and adding one would exceed <see cref="BusyKeptBytes"/>.
/// </summary>
public static class ContentBuffers
{
	const int MinShift = 12, SlabShift = 24, LargestShift = 26;
	const int Orders = SlabShift - MinShift + 1;

	/// <summary>Bytes of a slab (16 MiB): the largest piece cut from one.</summary>
	public const int SlabBytes = 1 << SlabShift;

	/// <summary>Smallest piece a rental can occupy.</summary>
	public const int MinPieceBytes = 1 << MinShift;

	/// <summary>The largest array kept between uses (64 MiB); larger ones are made each time.</summary>
	public const int LargestPooled = 1 << LargestShift;

	sealed class Slab
	{
		public byte[] Array;

		// Each set bit represents a free block of 4 KiB << order.
		public ulong[][] Free;
		public int FreeBytes;
	}

	static readonly object gate = new();
	static readonly List<Slab> slabs = [];

	// Arrays above a slab, per size (32 and 64 MiB)
	static readonly Stack<byte[]>[] large = [new(), new()];

	static long slabBytes, freeSlabBytes, largeKeptBytes;
	static long madeBytes, droppedBytes, outBytes, peakOutBytes;
	static long lastRentTicks;

	/// <summary>Bytes held between uses once nothing has been rented for <see cref="QuietSeconds"/> (128 MiB).</summary>
	public static long MaxKeptBytes { get; set; } = 128L << 20;

	/// <summary>Bytes of slabs and kept arrays held at most while content streams (512 MiB).</summary>
	public static long BusyKeptBytes { get; set; } = 512L << 20;

	/// <summary>Seconds without a rent after which <see cref="TrimIdle"/> lets go down to <see cref="MaxKeptBytes"/>.</summary>
	public static double QuietSeconds { get; set; } = 2;

	/// <summary>Seconds without a rent after which <see cref="TrimIdle"/> lets everything free go.</summary>
	public const double IdleSeconds = 30;

	/// <summary>Bytes available for reuse in slabs and pooled arrays.</summary>
	public static long KeptBytes => Interlocked.Read( ref freeSlabBytes ) + Interlocked.Read( ref largeKeptBytes );

	/// <summary>Bytes held in slabs and pooled arrays, including rented slab space.</summary>
	public static long HeldBytes => Interlocked.Read( ref slabBytes ) + Interlocked.Read( ref largeKeptBytes );

	/// <summary>Total bytes allocated for slabs and individual arrays.</summary>
	public static long MadeBytes => Interlocked.Read( ref madeBytes );

	/// <summary>Total bytes discarded during trimming or when a returned array is not kept for reuse.</summary>
	public static long DroppedBytes => Interlocked.Read( ref droppedBytes );

	/// <summary>Total capacity of outstanding rentals in bytes.</summary>
	public static long OutBytes => Interlocked.Read( ref outBytes );

	/// <summary>Peak capacity of outstanding rentals in bytes.</summary>
	public static long PeakOutBytes => Interlocked.Read( ref peakOutBytes );

	static void CountOut( long bytes )
	{
		var now = Interlocked.Add( ref outBytes, bytes );
		for ( var peak = Interlocked.Read( ref peakOutBytes ); now > peak; peak = Interlocked.Read( ref peakOutBytes ) )
		{
			if ( Interlocked.CompareExchange( ref peakOutBytes, now, peak ) == peak ) break;
		}
	}

	static int ShiftOf( int size ) => Math.Max( BitOperations.Log2( (uint)Math.Max( size, 1 ) - 1 ) + 1, MinShift );

	/// <summary>A piece of at least <paramref name="size"/> bytes, its contents undefined. Give it back with <see cref="Return"/>.</summary>
	public static ContentBuffer Rent( int size )
	{
		ArgumentOutOfRangeException.ThrowIfNegative( size );
		Volatile.Write( ref lastRentTicks, System.Diagnostics.Stopwatch.GetTimestamp() );
		if ( size > LargestPooled ) return Made( size, size );

		var shift = ShiftOf( size );
		if ( shift > SlabShift )
		{
			var stack = large[shift - SlabShift - 1];
			lock ( stack )
			{
				if ( stack.TryPop( out var kept ) )
				{
					Interlocked.Add( ref largeKeptBytes, -kept.Length );
					CountOut( kept.Length );
					return new ContentBuffer( kept, 0, size, kept.Length );
				}
			}

			return Made( size, 1 << shift );
		}

		var order = shift - MinShift;
		lock ( gate )
		{
			if ( !TryCut( order, out var piece ) )
			{
				if ( HeldBytes + SlabBytes > BusyKeptBytes ) return Made( size, 1 << shift );
				AddSlab();
				TryCut( order, out piece );
			}

			CountOut( 1 << shift );
			return piece.WithLength( size );
		}
	}

	static ContentBuffer Made( int size, int capacity )
	{
		Interlocked.Add( ref madeBytes, capacity );
		CountOut( capacity );
		return new ContentBuffer( GC.AllocateUninitializedArray<byte>( capacity ), 0, size, capacity );
	}

	static void AddSlab()
	{
		var slab = new Slab { Array = GC.AllocateUninitializedArray<byte>( SlabBytes ), Free = new ulong[Orders][], FreeBytes = SlabBytes };
		for ( int o = 0; o < Orders; o++ ) slab.Free[o] = new ulong[Math.Max( (SlabBytes >> (MinShift + o)) / 64, 1 )];
		slab.Free[Orders - 1][0] = 1;
		slabs.Add( slab );
		Interlocked.Add( ref madeBytes, SlabBytes );
		Interlocked.Add( ref slabBytes, SlabBytes );
		Interlocked.Add( ref freeSlabBytes, SlabBytes );
	}

	// Requires gate. Prefer older slabs within each size class so newer slabs can drain.
	static bool TryCut( int order, out ContentBuffer piece )
	{
		for ( int o = order; o < Orders; o++ )
		{
			foreach ( var slab in slabs )
			{
				if ( slab.FreeBytes < 1 << (MinShift + o) ) continue;
				var bits = slab.Free[o];
				for ( int w = 0; w < bits.Length; w++ )
				{
					if ( bits[w] == 0 ) continue;
					var index = w * 64 + BitOperations.TrailingZeroCount( bits[w] );
					bits[w] &= bits[w] - 1;

					// Keep the first half of each split and mark its buddy free.
					for ( var at = o; at > order; at-- )
					{
						index *= 2;
						var buddy = index + 1;
						slab.Free[at - 1][buddy >> 6] |= 1UL << (buddy & 63);
					}

					var bytes = 1 << (MinShift + order);
					slab.FreeBytes -= bytes;
					Interlocked.Add( ref freeSlabBytes, -bytes );
					piece = new ContentBuffer( slab.Array, index << (MinShift + order), bytes, bytes );
					return true;
				}
			}
		}

		piece = default;
		return false;
	}

	/// <summary>Return a buffer obtained from <see cref="Rent"/>.</summary>
	public static void Return( ContentBuffer buffer )
	{
		var array = buffer.Array;
		if ( array is null ) return;
		CountOut( -buffer.Capacity );

		if ( array.Length == SlabBytes && buffer.Capacity <= SlabBytes )
		{
			lock ( gate )
			{
				foreach ( var slab in slabs )
				{
					if ( !ReferenceEquals( slab.Array, array ) ) continue;
					Join( slab, buffer.Offset, BitOperations.Log2( (uint)buffer.Capacity ) - MinShift );
					return;
				}
			}
		}

		var shift = BitOperations.Log2( (uint)array.Length );
		if ( array.Length == buffer.Capacity && BitOperations.IsPow2( array.Length ) && shift > SlabShift && shift <= LargestShift && HeldBytes + array.Length <= BusyKeptBytes )
		{
			var stack = large[shift - SlabShift - 1];
			Interlocked.Add( ref largeKeptBytes, array.Length );
			lock ( stack ) stack.Push( array );
			return;
		}

		Interlocked.Add( ref droppedBytes, array.Length );
	}

	// Requires gate. Merge free buddies up to the slab size.
	static void Join( Slab slab, int offset, int order )
	{
		var bytes = 1 << (MinShift + order);
		slab.FreeBytes += bytes;
		Interlocked.Add( ref freeSlabBytes, bytes );
		var index = offset >> (MinShift + order);
		while ( order < Orders - 1 )
		{
			var buddy = index ^ 1;
			var bits = slab.Free[order];
			var mask = 1UL << (buddy & 63);
			if ( (bits[buddy >> 6] & mask) == 0 ) break;
			bits[buddy >> 6] &= ~mask;
			index >>= 1;
			order++;
		}

		slab.Free[order][index >> 6] |= 1UL << (index & 63);
	}

	/// <summary>
	/// After <see cref="QuietSeconds"/> without a rent, trim toward <see cref="MaxKeptBytes"/>. After
	/// <paramref name="seconds"/>, release all free arrays and empty slabs, starting with arrays and then the newest slabs.
	/// </summary>
	public static void TrimIdle( double seconds = IdleSeconds )
	{
		if ( KeptBytes == 0 ) return;
		var quiet = System.Diagnostics.Stopwatch.GetElapsedTime( Volatile.Read( ref lastRentTicks ) ).TotalSeconds;
		if ( quiet >= seconds ) Trim( 0 );
		else if ( quiet >= Math.Min( QuietSeconds, seconds ) && HeldBytes > MaxKeptBytes ) Trim( MaxKeptBytes );
	}

	/// <summary>Release the load's peak before the post-load collection. Keep one slab for the first frames.</summary>
	public static void TrimAfterLoad() => Trim( SlabBytes );

	/// <summary>Let every free slab and kept array go.</summary>
	public static void Clear() => Trim( 0 );

	static void Trim( long keep )
	{
		foreach ( var stack in large )
		{
			lock ( stack )
			{
				while ( HeldBytes > keep && stack.TryPop( out var array ) )
				{
					Interlocked.Add( ref largeKeptBytes, -array.Length );
					Interlocked.Add( ref droppedBytes, array.Length );
				}
			}
		}

		lock ( gate )
		{
			for ( int i = slabs.Count - 1; i >= 0 && HeldBytes > keep; i-- )
			{
				if ( slabs[i].FreeBytes != SlabBytes ) continue;
				slabs.RemoveAt( i );
				Interlocked.Add( ref slabBytes, -SlabBytes );
				Interlocked.Add( ref freeSlabBytes, -SlabBytes );
				Interlocked.Add( ref droppedBytes, SlabBytes );
			}
		}
	}
}
