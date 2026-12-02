using Borealis.Vulkan.Bindings;
using System.Diagnostics;
using System.Threading;

namespace Borealis.Vulkan;

public sealed unsafe partial class Device
{
	// Frame-thread activity sampled by the watchdog. Activity names have process lifetime.
	int frameThread;
	string doing;
	long doingSince;

	long frameBegan;

	// Snapshot used to report allocator activity during a stalled frame.
	(long Allocations, long Frees, ulong Reserved) frameMemory;
	volatile string stallNote;
	Thread watchThread;
	volatile bool watching;

	/// <summary>A frame lasting longer than this is noted by the hang watch (<see cref="DeviceOptions.HangWatch"/>).</summary>
	internal const double StallSeconds = 1;

	/// <summary>Frames that lasted longer than <see cref="StallSeconds"/> while the hang watch ran.</summary>
	public int FrameStalls { get; private set; }

	/// <summary>
	/// Open a profiler zone on the calling thread. On the watched frame thread, also expose the current operation until
	/// the scope ends.
	/// </summary>
	internal Doing Enter( string what )
	{
		var profiler = Profiler;
		profiler?.BeginZone( ZoneName( what ), 0x8080FFFF );

		if ( watchThread is null || Environment.CurrentManagedThreadId != frameThread ) return new Doing( null, null, profiler );
		var outer = doing;
		doing = what;
		Volatile.Write( ref doingSince, Stopwatch.GetTimestamp() );
		return new Doing( this, outer, profiler );
	}

	internal readonly struct Doing( Device device, string outer, IDeviceProfiler profiler ) : IDisposable
	{
		public void Dispose()
		{
			profiler?.EndZone();
			if ( device is null ) return;
			device.doing = outer;
			Volatile.Write( ref device.doingSince, Stopwatch.GetTimestamp() );
		}
	}

	// UTF-8 copies of Enter's names (constants) for profiler zones, made once each and kept for the process
	static readonly System.Collections.Concurrent.ConcurrentDictionary<string, nint> zoneNames = new( ReferenceEqualityComparer.Instance );

	static nint ZoneName( string what ) => zoneNames.TryGetValue( what, out var name ) ? name : zoneNames.GetOrAdd( what, static w => System.Runtime.InteropServices.Marshal.StringToCoTaskMemUTF8( "Borealis.Vulkan " + w ) );

	void StartWatch()
	{
		watching = true;
		watchThread = new Thread( Watch ) { IsBackground = true, Name = "Borealis.Vulkan hang watch", Priority = ThreadPriority.AboveNormal };
		watchThread.Start();
	}

	void StopWatch()
	{
		watching = false;
		watchThread?.Join();
	}

	/// <summary>Report the duration of a stalled frame and restart the watchdog timer for the next frame.</summary>
	void WatchFrame()
	{
		if ( watchThread is null ) return;
		frameThread = Environment.CurrentManagedThreadId;
		var now = Stopwatch.GetTimestamp();
		var began = Volatile.Read( ref frameBegan );
		frameMemory = (Allocator.DriverAllocations, Allocator.DriverFrees, Allocator.Reserved);
		Volatile.Write( ref frameBegan, now );
		if ( stallNote is not { } note || began == 0 ) return;

		stallNote = null;
		FrameStalls++;
		var seconds = Stopwatch.GetElapsedTime( began, now ).TotalSeconds;
		RememberEvent( "watch: the frame ended, ms:", (long)(seconds * 1000) );
		Warn( "Borealis.Vulkan.FrameStall", $"Frame {FrameNumber} took {seconds:F1} s; {note}" );
	}

	/// <summary>
	/// Record the frame thread's activity and queue progress at the stall threshold and each time the duration doubles.
	/// </summary>
	void Watch()
	{
		var next = StallSeconds;
		long noted = 0;
		while ( watching )
		{
			Thread.Sleep( 50 );
			var began = Volatile.Read( ref frameBegan );
			if ( began == 0 || IsLost ) continue;
			if ( began != noted ) next = StallSeconds;

			var stalled = Stopwatch.GetElapsedTime( began ).TotalSeconds;
			if ( stalled < next ) continue;
			noted = began;
			next *= 2;

			var what = doing;
			var since = Stopwatch.GetElapsedTime( Volatile.Read( ref doingSince ) ).TotalMilliseconds;
			var note = $"frame thread {(what is null ? "outside the device" : $"in {what}")} for {since:F0} ms; {DescribeTimeline( graphicsQueue )}"
				+ (computeQueue != graphicsQueue ? $", {DescribeTimeline( computeQueue )}" : "")
				+ $"; since the frame began {Allocator.DriverAllocations - frameMemory.Allocations} driver allocations and {Allocator.DriverFrees - frameMemory.Frees} frees, reserved {frameMemory.Reserved >> 20} -> {Allocator.Reserved >> 20} MiB"
				+ DescribeAcquires();
			RememberEvent( $"watch: {note}; frame going on, ms:", (long)(stalled * 1000) );
			stallNote = $"at {stalled:F1} s: {note}";
		}
	}

	/// <summary>Sample queue progress without marking the device lost from the watchdog thread.</summary>
	string DescribeTimeline( DeviceQueue queue )
	{
		ulong value;
		var result = Vk.vkGetSemaphoreCounterValue( Vk.Device, queue.Timeline, &value );
		var reached = result == VkResult.Success ? value.ToString() : result.ToString();
		return $"{queue.Type} reached {reached} of {Volatile.Read( ref queue.Flushed )} flushed ({queue.Submitted} submitted)";
	}
}
