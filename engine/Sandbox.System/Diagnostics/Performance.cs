

namespace Sandbox.Diagnostics;

public static unsafe class Performance
{
	/// <summary>
	/// Record a frame state section in PerformanceStats
	/// </summary>
	public static ScopeSection Scope( string title )
	{
		return PerformanceServices.Start( title );
	}

	/// <summary>
	/// This exists to allow the creation of performance scopes without
	/// </summary>
	public ref struct ScopeSection
	{
		internal IPerformanceTiming Source;
		internal ProfileScope.Instance CpuSample;
		// The scope that was open on this thread when this one opened, open again once this one closes.
		internal IPerformanceTiming Outer;
		internal FastTimer Timer;
		// Snapshot of total GC pause ticks at scope open so we can subtract
		// GC pause time from this scope's elapsed (keeping per-system times accurate).
		// -1 on non-main threads where attribution is unreliable.
		internal long GcPauseTicksAtStart;
		// How many scopes of the same timing were already open on this thread. Above zero, theirs covers this time.
		internal int Depth;

		public void Dispose()
		{
			Source?.ScopeFinished( this );
			CpuSample.Dispose();
		}
	}
}
