using Borealis.Vulkan.Bindings;
using System.Diagnostics;
using System.Threading;

namespace Borealis.Vulkan;

public sealed partial class Device
{
	int lost;

	// Whether the driver lost the device: a call returned VK_ERROR_DEVICE_LOST, or it signalled everything pending
	volatile bool driverLost;

	// Whether a call returned VK_ERROR_DEVICE_LOST: the driver has said the device is lost, so its fault report may be read
	volatile bool lostReturned;

	// Whether a queue's timeline was read past everything submitted: the driver lost the device and signalled what was
	// pending, before any call said so. Its fault report is read then too
	volatile bool timelinePast;

	/// <summary>
	/// Whether the driver reported device loss or a GPU wait timed out. Further submissions throw
	/// <see cref="GpuException"/> and waits return immediately.
	/// </summary>
	public bool IsLost => Volatile.Read( ref lost ) != 0;

	/// <summary>
	/// Whether the host timed out without driver-confirmed loss. Submitted work may still run, so keep its resources
	/// alive.
	/// </summary>
	internal bool IsHung => IsLost && !driverLost;

	/// <summary>Record driver-confirmed loss and return true for VK_ERROR_DEVICE_LOST.</summary>
	internal bool DriverSaysLost( VkResult result, string call, QueueType? queue = null )
	{
		if ( result != VkResult.ErrorDeviceLost ) return false;
		lostReturned = true;
		MarkLost( $"{call} returned VK_ERROR_DEVICE_LOST", byDriver: true, call: call, queue: queue );
		return true;
	}

	/// <summary>
	/// Diagnostics captured by the thread that detects the loss. May be null briefly after <see cref="IsLost"/> becomes
	/// true.
	/// </summary>
	public string LostReport => Volatile.Read( ref lostReport );

	// Publish last so a reader that sees the report also sees the loss context.
	string lostReport;
	long lostTicks;

	/// <summary>How long after the loss <see cref="WaitForLostReport"/> waits for its report at most.</summary>
	public const double LostReportWaitSeconds = 5;

	/// <summary>
	/// Wait for the loss report and return whether it is available. All callers share the deadline measured from device
	/// loss.
	/// </summary>
	public bool WaitForLostReport()
	{
		if ( !IsLost ) return false;
		while ( Volatile.Read( ref lostReport ) is null )
		{
			var ticks = Interlocked.Read( ref lostTicks );
			if ( ticks != 0 && System.Diagnostics.Stopwatch.GetElapsedTime( ticks ).TotalSeconds >= LostReportWaitSeconds ) return false;
			Thread.Sleep( 1 );
		}

		return true;
	}

	/// <summary>For the tests: run once the device is marked lost, before the report is written.</summary>
	internal Action LostMarkedForTests { get; set; }

	/// <summary>
	/// Seconds a GPU wait can go without progress before declaring a hang. Software rasterisers get a longer default
	/// because they can compile shaders during submission.
	/// </summary>
	public double HangSeconds
	{
		get => hangSeconds ?? (Adapter?.Software == true ? SoftwareHangSeconds : 20);
		set => hangSeconds = value;
	}

	double? hangSeconds;

	/// <summary><see cref="HangSeconds"/> on a software rasteriser unless set.</summary>
	const double SoftwareHangSeconds = 120;

	/// <summary>How long a wait goes before it's said once in the device's messages, with what was in flight.</summary>
	const double SlowWaitSeconds = 5;

	/// <summary>Capture the first loss, including the failing call and queue, and notify the message callback.</summary>
	internal void MarkLost( string reason, bool byDriver = false, string call = null, string result = null, QueueType? queue = null )
	{
		if ( byDriver ) driverLost = true;
		if ( Interlocked.Exchange( ref lost, 1 ) != 0 ) return;
		Interlocked.Exchange( ref lostTicks, System.Diagnostics.Stopwatch.GetTimestamp() );
		LostMarkedForTests?.Invoke();
		lostCall = call;
		lostResult = result ?? (byDriver ? "VK_ERROR_DEVICE_LOST" : null);
		lostQueue = queue;
		lostFrame = FrameNumber;

		string report;
		try { report = DescribeRecentSubmissions(); }
		catch ( Exception e ) { report = $"(couldn't describe the recent submissions: {e.Message})"; }

		Volatile.Write( ref lostReport, $"{reason}\n{report}" );
		message?.Invoke( new DeviceMessage( MessageSeverity.Error, "Borealis.Vulkan.DeviceLost", $"Device lost: {reason}" ) );
	}

	/// <summary>
	/// A queue's timeline read <paramref name="value"/>, past the <paramref name="submitted"/> submitted to it: the driver
	/// lost the device and signalled everything pending before any call returned VK_ERROR_DEVICE_LOST (AMD's reads
	/// UINT64_MAX then, and a wait for the device still succeeds). It's the driver's loss: the device is taken as lost by the
	/// driver and its fault report read (<see cref="ReadFault"/>) as the loss's report is written.
	/// </summary>
	internal void TimelinePastSubmitted( QueueType queue, ulong value, ulong submitted )
	{
		timelinePast = true;
		var max = value == ulong.MaxValue ? " (UINT64_MAX)" : "";
		MarkLost( $"The {queue} timeline jumped to {value}{max} past the {submitted} submitted: the driver lost the device", byDriver: true, call: "vkGetSemaphoreCounterValue", result: $"the timeline signalled past what was submitted{max}", queue: queue );
	}

	/// <summary>A warning in the device's messages.</summary>
	internal void Warn( string id, string text ) => message?.Invoke( new DeviceMessage( MessageSeverity.Warning, id, text ) );

	/// <summary>Throw for a failed Vulkan call, taking the device as lost first when that's why it failed.</summary>
	internal void Check( VkResult result, string call, QueueType? queue = null )
	{
		DriverSaysLost( result, call, queue );
		result.Check( call );
	}

	/// <summary>Throw if the device is lost, before work that would go to it.</summary>
	internal void ThrowIfLost( string call )
	{
		if ( IsLost ) throw new GpuException( call, VkResult.ErrorDeviceLost );
	}

	/// <summary>
	/// Wait on the CPU for a queue's timeline to reach <paramref name="value"/>, in slices: said once in the messages after
	/// <see cref="SlowWaitSeconds"/>, and the device taken as lost once the queue has finished nothing for
	/// <see cref="HangSeconds"/>. Returns at once when the device is lost. The timeline is read after each slice
	/// (<see cref="DeviceQueue.Completed"/>).
	/// </summary>
	internal unsafe void WaitForTimeline( DeviceQueue queue, ulong value )
	{
		var semaphore = queue.Timeline;
		var info = new VkSemaphoreWaitInfo { sType = VkStructureType.SemaphoreWaitInfo, semaphoreCount = 1, pSemaphores = &semaphore, pValues = &value };
		var said = false;
		using var _ = Enter( "vkWaitSemaphores" );

		// Time in the profiler's zone callback isn't time the GPU was waited for
		var start = Stopwatch.GetTimestamp();

		// A queue still finishing earlier submissions is behind, not hung: the hang time counts from the last one finished
		var progressed = start;
		var completed = queue.CompletedSeen;

		while ( !IsLost )
		{
			var result = Vk.vkWaitSemaphores( Vk.Device, &info, 500_000_000 );
			if ( result == VkResult.Success )
			{
				// Read what it reached: a driver that lost the device signalled everything, which the read finds (past what was
				// submitted), and what's read before the loss is what a loss report takes as seen finished
				queue.HasReached( value );
				return;
			}
			if ( result != VkResult.Timeout )
			{
				Check( result, "vkWaitSemaphores", queue.Type );
				return;
			}

			// Reached since the slice ended, or the read found the device lost
			if ( queue.HasReached( value ) ) return;
			if ( queue.CompletedSeen > completed )
			{
				completed = queue.CompletedSeen;
				progressed = Stopwatch.GetTimestamp();
			}

			var waited = Stopwatch.GetElapsedTime( start ).TotalSeconds;
			var stalled = Stopwatch.GetElapsedTime( progressed ).TotalSeconds;
			if ( stalled >= HangSeconds )
			{
				MarkLost( $"The GPU didn't reach {queue.Type} {value} in {waited:F0} s (completed {queue.CompletedSeen})", call: "host_timeout", result: $"no progress in {stalled:F0} s (vkWaitSemaphores)", queue: queue.Type );
				return;
			}

			if ( !said && waited >= SlowWaitSeconds )
			{
				said = true;
				message?.Invoke( new DeviceMessage( MessageSeverity.Warning, "Borealis.Vulkan.SlowWait", $"Waited {waited:F0} s for {queue.Type} {value} (completed {queue.CompletedSeen}): {DescribeRecentSubmissions()}" ) );
			}
		}
	}

	/// <summary>
	/// After a host timeout, the GPU may still use flushed resources. Give both queues one final shared deadline
	/// before teardown, especially for software rasterisers running on process threads. Returns whether what they use may
	/// be freed: the device isn't hung, the queues finished, or the driver now says the device is lost.
	/// </summary>
	unsafe bool WaitHungQueues()
	{
		if ( !IsHung ) return true;
		var deadline = Stopwatch.GetTimestamp() + (long)(HangSeconds * Stopwatch.Frequency);
		foreach ( var queue in computeQueue == graphicsQueue ? [graphicsQueue] : (ReadOnlySpan<DeviceQueue>)[graphicsQueue, computeQueue] )
		{
			var semaphore = queue.Timeline;
			var value = Volatile.Read( ref queue.Flushed );
			var info = new VkSemaphoreWaitInfo { sType = VkStructureType.SemaphoreWaitInfo, semaphoreCount = 1, pSemaphores = &semaphore, pValues = &value };
			var left = Math.Max( 0, deadline - Stopwatch.GetTimestamp() ) * 1_000_000_000.0 / Stopwatch.Frequency;
			var result = Vk.vkWaitSemaphores( Vk.Device, &info, (ulong)left );
			if ( DriverSaysLost( result, "vkWaitSemaphores", queue.Type ) ) return true;
			if ( result != VkResult.Success ) return false;
		}

		return true;
	}
}
