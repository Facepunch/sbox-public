using System.Diagnostics;
using System.Threading;

namespace Borealis.Vulkan;

/// <summary>
/// Reasons for CPU waits on GPU work. Frame slot waits are tracked separately in
/// <see cref="Device.FrameSlotWaitTicks"/>.
/// </summary>
public enum QueueWaitReason
{
	/// <summary>Streamed and moved textures' new images swapped in (<see cref="Device.Replace"/>): both queues drained first.</summary>
	Replacement,

	/// <summary>A memory block's resources moved (<see cref="Device.RelocateDraining"/>): both queues drained, then the copy waited for.</summary>
	Relocation,

	/// <summary>A copy outside a <see cref="Device.DeferUploads"/> scope, submitted and waited for (<see cref="Device.WriteBuffer"/> and friends).</summary>
	Upload,

	/// <summary>A caller's own <see cref="Device.Wait(SyncPoint)"/>: readbacks, tests, tools.</summary>
	Caller,

	/// <summary>A swap chain's present waiting for its frame to be drawn (<see cref="SwapChain.PresentWaitsForGpu"/>): pacing, not a stall.</summary>
	Present,

	/// <summary>Everything earlier waited for at once: <see cref="Device.WaitForEarlierFrames"/> (a growing cache), <see cref="Device.WaitIdle"/>.</summary>
	Drain,
}

public sealed partial class Device
{
	const int QueueWaitReasons = 6;
	readonly long[] queueWaitTicks = new long[QueueWaitReasons];
	readonly long[] queueWaitCounts = new long[QueueWaitReasons];

	/// <summary>Cumulative <see cref="Stopwatch"/> ticks spent waiting for <paramref name="reason"/> across threads.</summary>
	public long QueueWaitTicksFor( QueueWaitReason reason ) => Interlocked.Read( ref queueWaitTicks[(int)reason] );

	/// <summary>Number of queue waits for <paramref name="reason"/> that blocked the caller.</summary>
	public long QueueWaitsFor( QueueWaitReason reason ) => Interlocked.Read( ref queueWaitCounts[(int)reason] );

	/// <summary>Queue wait time in ticks, excluding presentation pacing and frame-slot waits.</summary>
	public long QueueWaitTicks
	{
		get
		{
			long ticks = 0;
			for ( int i = 0; i < QueueWaitReasons; i++ )
			{
				if ( i != (int)QueueWaitReason.Present ) ticks += Interlocked.Read( ref queueWaitTicks[i] );
			}

			return ticks;
		}
	}

	void Waited( QueueWaitReason reason, long ticks )
	{
		if ( ticks <= 0 ) return;
		Interlocked.Add( ref queueWaitTicks[(int)reason], ticks );
		Interlocked.Increment( ref queueWaitCounts[(int)reason] );
	}

	/// <summary>
	/// Wait for both queues' submitted work. Return false on device loss, when a host timeout may leave resources in use.
	/// </summary>
	bool WaitSubmitted( QueueWaitReason reason )
	{
		var (graphics, compute) = (graphicsQueue.Submitted, computeQueue.Submitted);
		Waited( reason, graphicsQueue.Wait( graphics ) );
		if ( computeQueue != graphicsQueue ) Waited( reason, computeQueue.Wait( compute ) );
		return SeenToFinish( new SyncPoint( QueueType.Graphics, graphics ) ) && SeenToFinish( new SyncPoint( QueueType.Compute, compute ) );
	}

	/// <summary>
	/// Check for device loss after reading the timeline because the query itself can detect a loss and report the point
	/// as reached.
	/// </summary>
	internal bool SeenToFinish( SyncPoint point ) => IsComplete( point ) && !IsLost;
}
