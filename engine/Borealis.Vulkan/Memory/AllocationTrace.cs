using System.Text;

namespace Borealis.Vulkan.Memory;

/// <summary>
/// A record of the driver's allocations and frees (<c>vkAllocateMemory</c>, <c>vkFreeMemory</c>) for finding where a burst
/// of video memory comes from: size, memory type, kind, thread, how long the call took, the allocator's frame, the memory's
/// handle and the name of the resource that made it. Off unless <c>BOREALIS_ALLOC_TRACE=1</c>; then a fixed ring of
/// <see cref="Capacity"/> entries, read with <see cref="Dump"/>.
/// </summary>
internal static class AllocationTrace
{
	public static readonly bool Enabled = Environment.GetEnvironmentVariable( "BOREALIS_ALLOC_TRACE" ) == "1";

	public const int Capacity = 1 << 18;

	struct Entry
	{
		public long Ticks, Duration;
		public ulong Size, Frame, Memory;
		public int Type, Thread;
		public byte Flags;
		public bool Free;
		public string Name;
	}

	static readonly Entry[] entries = Enabled ? new Entry[Capacity] : null;
	static readonly object entriesLock = new();
	static long next;

	/// <summary>Flags for an entry: an image, content, large block, own allocation, made ahead on a worker; or a present.</summary>
	public const byte Image = 1, Content = 2, Large = 4, Dedicated = 8, Ahead = 16, Present = 32;

	/// <summary>The resource the calling thread is allocating memory for (<see cref="For"/>), or null.</summary>
	[ThreadStatic] static string resource;

	/// <summary>The resource the calling thread is allocating memory for, or null.</summary>
	public static string Resource => resource;

	/// <summary>Name the resource the calling thread's allocations are for until the scope ends; nothing when the trace is off.</summary>
	public static Scope For( string name )
	{
		if ( !Enabled ) return default;
		var previous = resource;
		resource = name;
		return new Scope( previous, true );
	}

	public readonly struct Scope( string previous, bool set ) : IDisposable
	{
		public void Dispose()
		{
			if ( set ) resource = previous;
		}
	}

	public static void Note( bool free, ulong size, int type, byte flags, ulong frame, long start, long duration, string name = null, ulong memory = 0 )
	{
		var entry = new Entry
		{
			Ticks = start,
			Duration = duration,
			Size = size,
			Frame = frame,
			Memory = memory,
			Type = type,
			Thread = Environment.CurrentManagedThreadId,
			Flags = flags,
			Free = free,
			Name = name,
		};

		lock ( entriesLock ) entries[next++ & (Capacity - 1)] = entry;
	}

	/// <summary>
	/// The entries noted since <paramref name="sinceTicks"/> (<see cref="System.Diagnostics.Stopwatch"/> ticks, 0 for all), one
	/// per line: ms since <paramref name="sinceTicks"/> (or the first), alloc or free, MiB, type, kind, thread, ms the call took,
	/// frame, memory handle, and the resource that made it.
	/// </summary>
	public static string Dump( long sinceTicks = 0 )
	{
		if ( !Enabled ) return "allocation trace off (BOREALIS_ALLOC_TRACE=1)";
		Entry[] copy;
		lock ( entriesLock )
		{
			var count = (int)Math.Min( next, Capacity );
			copy = new Entry[count];
			for ( long n = next - count, i = 0; i < count; n++, i++ ) copy[i] = entries[n & (Capacity - 1)];
		}

		var sb = new StringBuilder();
		var origin = sinceTicks;
		foreach ( var e in copy )
		{
			if ( e.Ticks < sinceTicks ) continue;
			if ( origin == 0 ) origin = e.Ticks;
			var ms = (e.Ticks - origin) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
			var took = e.Duration * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
			if ( (e.Flags & Present) != 0 )
			{
				sb.Append( $"{ms:F1} present th{e.Thread} {took:F2}\n" );
				continue;
			}

			sb.Append( $"{ms:F1} {(e.Free ? "free" : "alloc")} {e.Size / 1048576.0:F2} t{e.Type} " );
			sb.Append( (e.Flags & Image) != 0 ? "img" : "buf" );
			if ( (e.Flags & Content) != 0 ) sb.Append( "+content" );
			if ( (e.Flags & Large) != 0 ) sb.Append( "+large" );
			if ( (e.Flags & Dedicated) != 0 ) sb.Append( "+own" );
			if ( (e.Flags & Ahead) != 0 ) sb.Append( "+ahead" );
			sb.Append( $" th{e.Thread} {took:F2} f{e.Frame} m{e.Memory:X} '{e.Name}'\n" );
		}

		return sb.ToString();
	}
}
