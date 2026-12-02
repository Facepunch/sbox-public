using System.Threading;
namespace Borealis.Vulkan;

/// <summary>
/// Device-owned records named by an index and a generation. Records live in fixed pages that never move, so a
/// reference to one stays good while other threads add more. Index 0 is never used, so a default handle names nothing.
/// A generation's top byte is the pool's tag, different for each pool made, so a handle from another pool (another
/// device's) names nothing here rather than whichever record has its index.
/// </summary>
internal sealed class HandlePool<T> where T : struct
{
	const int PageBits = 10;
	const int PageSize = 1 << PageBits;
	const int MaxPages = 4096;
	const int TagShift = 24;
	const uint CountMask = (1u << TagShift) - 1;

	static int lastTag;

	readonly T[][] pages = new T[MaxPages][];
	readonly uint[][] generations = new uint[MaxPages][];
	readonly Stack<uint> free = new();
	readonly string kind;
	readonly uint tag;
	uint next = 1;
	int live;

	public HandlePool( string kind )
	{
		this.kind = kind;
		tag = (uint)(Interlocked.Increment( ref lastTag ) % 255 + 1) << TagShift;
	}

	// The generation after this one, keeping the pool's tag
	uint Next( uint generation )
	{
		var count = (generation + 1) & CountMask;
		return tag | (count == 0 ? 1 : count);
	}

	/// <summary>How many records are alive.</summary>
	public int Count => live;

	public (uint Index, uint Generation) Add( in T record )
	{
		lock ( free )
		{
			var index = free.Count > 0 ? free.Pop() : next++;
			var page = (int)(index >> PageBits);
			if ( page >= MaxPages ) throw new GpuException( $"Too many {kind}s" );

			if ( pages[page] is null )
			{
				generations[page] = new uint[PageSize];
				pages[page] = new T[PageSize];
			}

			var slot = (int)(index & (PageSize - 1));
			pages[page][slot] = record;
			var generation = Next( generations[page][slot] );
			generations[page][slot] = generation;
			live++;
			return (index, generation);
		}
	}

	/// <summary>
	/// The record a handle names. Throws for a default, stale or foreign handle.
	/// </summary>
	public ref T Get( uint index, uint generation )
	{
		var page = (int)(index >> PageBits);
		var slot = (int)(index & (PageSize - 1));
		if ( generation == 0 || page >= MaxPages || generations[page] is not { } gens || gens[slot] != generation )
			throw Invalid( index, generation );

		return ref pages[page][slot];
	}

	/// <summary>
	/// Told of a handle of this pool's that names a destroyed record (a stale resource used), with the pool's kind and what
	/// was wrong, before it throws: the device puts it in the crash reports (<c>render_resource_stale</c>).
	/// </summary>
	public Action<string, string> Stale { get; set; }

	Exception Invalid( uint index, uint generation )
	{
		var foreign = (generation & ~CountMask) != tag;
		var text = generation == 0 ? $"No {kind} (a default handle)"
			: foreign ? $"{kind} {index} belongs to another device"
			: $"{kind} {index} was destroyed or never existed";
		if ( generation != 0 && !foreign ) Stale?.Invoke( kind, $"{text} (generation {generation & CountMask}, now {(index >> PageBits < MaxPages && generations[index >> PageBits] is { } gens ? gens[index & (PageSize - 1)] & CountMask : 0)})" );
		return new ArgumentException( text );
	}

	/// <summary>Whether a handle names a live record.</summary>
	public bool IsAlive( uint index, uint generation )
	{
		var page = (int)(index >> PageBits);
		var slot = (int)(index & (PageSize - 1));
		return generation != 0 && page < MaxPages && generations[page] is { } gens && gens[slot] == generation;
	}

	/// <summary>
	/// Forget a record and return it; its index is reused with a new generation.
	/// </summary>
	public T Remove( uint index, uint generation )
	{
		lock ( free )
		{
			ref var record = ref Get( index, generation );
			var removed = record;
			record = default;

			var page = (int)(index >> PageBits);
			var slot = (int)(index & (PageSize - 1));
			generations[page][slot] = Next( generations[page][slot] );

			free.Push( index );
			live--;
			return removed;
		}
	}

	/// <summary>One past the highest index handed out, for walking every record with <see cref="At"/>.</summary>
	public uint Limit
	{
		get { lock ( free ) return next; }
	}

	/// <summary>
	/// The record at <paramref name="index"/> (below <see cref="Limit"/>) and its current generation: a removed record is
	/// default. Allocates nothing.
	/// </summary>
	public ref T At( uint index, out uint generation )
	{
		var page = (int)(index >> PageBits);
		var slot = (int)(index & (PageSize - 1));
		generation = generations[page][slot];
		return ref pages[page][slot];
	}

	/// <summary>Every live record with its handle's index and generation, for profiling.</summary>
	public List<(uint Index, uint Generation, T Record)> AllWithHandles()
	{
		lock ( free )
		{
			var freeSet = new HashSet<uint>( free );
			var all = new List<(uint, uint, T)>();
			for ( uint i = 1; i < next; i++ )
			{
				if ( !freeSet.Contains( i ) ) all.Add( (i, generations[i >> PageBits][i & (PageSize - 1)], pages[i >> PageBits][i & (PageSize - 1)]) );
			}

			return all;
		}
	}

	/// <summary>Every live record, for shutdown.</summary>
	public List<T> All()
	{
		lock ( free )
		{
			var freeSet = new HashSet<uint>( free );
			var all = new List<T>();
			for ( uint i = 1; i < next; i++ )
			{
				if ( !freeSet.Contains( i ) ) all.Add( pages[i >> PageBits][i & (PageSize - 1)] );
			}

			return all;
		}
	}
}
