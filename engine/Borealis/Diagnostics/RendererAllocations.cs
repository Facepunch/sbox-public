using System.Threading;

namespace Borealis;

/// <summary>
/// Counts managed bytes allocated during renderer work across recording and culling threads.
/// Only the outermost scope on each thread contributes, so nested views count once.
/// </summary>
public static class RendererAllocations
{
	[ThreadStatic] static int depth;
	[ThreadStatic] static long start;
	static long total;

	/// <summary>Count what this thread allocates until the scope is disposed.</summary>
	public static Scope Measure()
	{
		if ( depth++ == 0 ) start = GC.GetAllocatedBytesForCurrentThread();
		return default;
	}

	/// <summary>Bytes counted since the last call, on every thread; resets the count.</summary>
	public static long TakeFrame() => Interlocked.Exchange( ref total, 0 );

	/// <summary>Bytes counted since the last <see cref="TakeFrame"/>, without resetting.</summary>
	public static long Pending => Interlocked.Read( ref total );

	static long allTime;

	/// <summary>Total bytes counted since process startup.</summary>
	public static long Total => Interlocked.Read( ref allTime );

	static void Exit()
	{
		if ( --depth != 0 ) return;
		var bytes = GC.GetAllocatedBytesForCurrentThread() - start;
		Interlocked.Add( ref total, bytes );
		Interlocked.Add( ref allTime, bytes );
	}

	/// <summary>A measured stretch of this thread's work.</summary>
	public readonly struct Scope : IDisposable
	{
		/// <summary>Stop counting this stretch.</summary>
		public void Dispose() => Exit();
	}
}
