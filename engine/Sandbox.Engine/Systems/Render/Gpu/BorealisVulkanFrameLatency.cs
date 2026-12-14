using Sdl = Borealis.Sdl.SdlApi;
using Borealis.Gpu;
using Borealis.Vulkan;
using NativeEngine;
using Sandbox.Utility;
using System.Diagnostics;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Measures time from input sampling to GPU completion. Deadline mode delays the next input sample using recent GPU
/// completion intervals
/// and CPU work durations, excluding frames drawn behind a loading screen.
/// </summary>
internal static class BorealisVulkanFrameLatency
{
	/// <summary>Whether frames' latency is timed at all: not with <c>BOREALIS_LATENCY=0</c>.</summary>
	internal static readonly bool Timing = System.Environment.GetEnvironmentVariable( "BOREALIS_LATENCY" ) != "0";

	/// <summary>Whether the main thread sleeps to the deadline before input when the render thread draws.</summary>
	internal static readonly bool DeadlineMode = Timing && !CommandLine.HasSwitch( "-nolatencymode" );

	const int Ring = 64;
	const int Window = 16;
	const double MarginMs = 1;
	const double GpuPeriodPercentile = 0.25;
	const double CpuWorkPercentile = 0.8;

	// Input and GPU completion timestamps are Stopwatch ticks. Durations are elapsed milliseconds, with join waits excluded from handover.
	static readonly long[] inputAt = new long[Ring];
	static readonly ulong[] inputFrame = new ulong[Ring];
	static readonly double[] preInputMs = new double[Ring];
	static readonly double[] handOverMs = new double[Ring];
	static readonly double[] joinMs = new double[Ring];
	static readonly double[] drawMs = new double[Ring];
	static readonly long[] gpuEndAt = new long[Ring];
	static readonly ulong[] gpuEndFrame = new ulong[Ring];
	static long frameStartAt;
	static double preInputJoinMs;
	static ulong lastGpuFrame;
	static readonly Lock gpuEnds = new();

	/// <summary>
	/// The presenting thread drops new completion points when the ring is full. The watcher holds DeviceUse while waiting on the device.
	/// </summary>
	sealed class Watcher
	{
		public Watcher( Device device ) => Device = device;

		public readonly Device Device;
		public readonly (ulong Frame, SyncPoint Point)[] Presented = new (ulong, SyncPoint)[Ring];
		public long Written, Read;
		public readonly WakeCount Count = new();
		public readonly Lock DeviceUse = new();
		public volatile bool Stopped;
		public Thread Thread;
	}

	/// <summary>A counting wait without spinning. The watcher typically sleeps for most of a frame.</summary>
	internal sealed class WakeCount
	{
		readonly object gate = new();
		int count;

		public void Release()
		{
			lock ( gate )
			{
				count++;
				Monitor.Pulse( gate );
			}
		}

		public void Wait()
		{
			lock ( gate )
			{
				while ( count == 0 ) Monitor.Wait( gate );
				count--;
			}
		}
	}

	static Watcher watcher;
	static readonly Lock watcherChange = new();

	/// <summary>The watcher's thread, while a device is watched, for the tests.</summary>
	internal static Thread WatcherThread => Volatile.Read( ref watcher )?.Thread;

	static readonly Sandbox.Diagnostics.PerformanceStats.Timings LatencyTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis input to GPU" );
	static readonly Sandbox.Diagnostics.PerformanceStats.Timings SleepTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis latency sleep" );
	static readonly Sandbox.Diagnostics.ProfileScope SleepScope = new( "Engine.LatencyWait" );

	/// <summary>The last frame's input-to-GPU latency in milliseconds, 0 before one is known.</summary>
	internal static double LastMs { get; private set; }

	/// <summary>Frames whose latency was timed, for the tests and stats.</summary>
	internal static long Timed { get; private set; }

	/// <summary>Frames whose input waited for the deadline, for the tests and stats.</summary>
	internal static long Slept { get; private set; }

	static double Ms( long ticks ) => ticks * 1000.0 / Stopwatch.Frequency;

	/// <summary>On the main thread, at the start of a loop iteration (right after any previous-frame wait).</summary>
	internal static void FrameStarted() => FrameStarted( Stopwatch.GetTimestamp() );

	internal static void FrameStarted( long at )
	{
		frameStartAt = at;
		preInputJoinMs = 0;
	}

	/// <summary>On the main thread, just before the frame samples input.</summary>
	internal static void InputSampled( ulong frame ) => InputSampled( frame, Stopwatch.GetTimestamp() );

	internal static void InputSampled( ulong frame, long at )
	{
		var i = (int)(frame % Ring);
		var started = frameStartAt;
		var preJoin = preInputJoinMs;
		frameStartAt = 0;
		preInputJoinMs = 0;

		// The watcher reads both when the GPU finishes the frame (GpuFinished)
		lock ( gpuEnds )
		{
			inputAt[i] = at;
			inputFrame[i] = frame;
		}

		preInputMs[i] = started > 0 && at > started ? Math.Clamp( Ms( at - started ) - preJoin, 0, 50 ) : 0;
		handOverMs[i] = 0;
		joinMs[i] = 0;
		drawMs[i] = 0;
	}

	/// <summary>On the main thread: it waited <paramref name="ms"/> to join the render thread in <paramref name="frame"/>.</summary>
	internal static void Joined( ulong frame, double ms )
	{
		if ( frameStartAt > 0 )
		{
			preInputJoinMs += ms;
			return;
		}

		var i = (int)(frame % Ring);
		if ( inputFrame[i] == frame ) joinMs[i] += ms;
	}

	/// <summary>Records main-thread work from input to handover, excluding time spent waiting for the render thread.</summary>
	internal static void HandedOver( ulong frame ) => HandedOver( frame, Stopwatch.GetTimestamp() );

	internal static void HandedOver( ulong frame, long at )
	{
		var i = (int)(frame % Ring);
		if ( inputFrame[i] == frame ) handOverMs[i] = Math.Max( Ms( at - inputAt[i] ) - joinMs[i], 0.01 );
	}

	/// <summary>On the render thread: it drew the frame in <paramref name="ms"/>.</summary>
	internal static void Drawn( ulong frame, double ms ) => drawMs[(int)(frame % Ring)] = ms;

	/// <summary>Queues the final GPU completion point from the thread that presented the frame.</summary>
	internal static void Presented( Device device, ulong frame, SyncPoint point )
	{
		if ( !Timing || device is null || point.Value == 0 ) return;
		var w = Volatile.Read( ref watcher );
		if ( w?.Device != device )
		{
			// Only one device can be watched at a time.
			if ( w is not null ) return;
			lock ( watcherChange )
			{
				w = watcher;
				if ( w is null )
				{
					w = new Watcher( device );
					var started = w;
					w.Thread = new Thread( () => Watch( started ) ) { IsBackground = true, Name = "Borealis.Vulkan latency", Priority = ThreadPriority.AboveNormal };
					Volatile.Write( ref watcher, w );
					w.Thread.Start();
				}
				else if ( w.Device != device ) return;
			}
		}

		if ( w.Stopped ) return;
		var written = Interlocked.Read( ref w.Written );
		if ( written - Interlocked.Read( ref w.Read ) >= Ring ) return;
		w.Presented[written % Ring] = (frame, point);
		Interlocked.Increment( ref w.Written );
		w.Count.Release();
	}

	/// <summary>Stops the watcher from accessing this device before destruction. A later device can start a new watcher.</summary>
	internal static void Forget( Device device )
	{
		Watcher w;
		lock ( watcherChange )
		{
			w = watcher;
			if ( w is null || w.Device != device ) return;
			Volatile.Write( ref watcher, null );
		}

		w.Stopped = true;
		w.Count.Release();

		// Wait out any device call already in progress. The watcher checks Stopped under the same lock before its next call.
		lock ( w.DeviceUse ) { }
		w.Thread.Join( 1000 );
	}

	static void Watch( Watcher w )
	{
		while ( true )
		{
			w.Count.Wait();
			if ( w.Stopped ) return;
			var read = Interlocked.Read( ref w.Read );
			var (frame, point) = w.Presented[read % Ring];
			Interlocked.Increment( ref w.Read );

			var finished = false;
			while ( !finished )
			{
				lock ( w.DeviceUse )
				{
					if ( w.Stopped ) return;
					if ( w.Device.IsLost ) break;
					try
					{
						finished = w.Device.TryWait( point, TimeSpan.FromMilliseconds( 250 ) );
					}
					catch ( Exception )
					{
						// An unsubmitted point cannot be timed. Keep watching subsequent frames.
						break;
					}
				}
			}

			if ( finished ) GpuFinished( frame, Stopwatch.GetTimestamp() );
		}
	}

	/// <summary>The GPU finished <paramref name="frame"/>'s last work at <paramref name="at"/> (a <see cref="Stopwatch"/> timestamp).</summary>
	internal static void GpuFinished( ulong frame, long at )
	{
		var i = (int)(frame % Ring);
		long input;
		lock ( gpuEnds )
		{
			gpuEndAt[i] = at;
			gpuEndFrame[i] = frame;
			if ( frame > lastGpuFrame ) lastGpuFrame = frame;
			if ( inputFrame[i] != frame ) return;
			input = inputAt[i];
		}

		var ms = Ms( at - input );
		LastMs = ms;
		Timed++;
		LatencyTiming.AddMillisecondsFromAnyThread( ms );
	}

	/// <summary>Returns planned milliseconds to sleep before input, or 0 if deadline mode is off or no sleep is needed.</summary>
	internal static double PlanSleepBeforeInput( ulong handedOver )
	{
		if ( !DeadlineMode || Volatile.Read( ref watcher ) is null ) return 0;

		var backend = RenderBackend.Default as BorealisVulkanRenderBackend;
		var sleep = PlannedSleep( handedOver, Stopwatch.GetTimestamp(), LoadingScreen.IsVisible, backend?.GpuBusyMs, backend?.Device.FramesInFlight ?? 2 );
		return sleep < 0.1 ? 0 : sleep;
	}

	/// <summary>Sleeps for <paramref name="sleepMs"/> under the latency-wait scope and returns actual elapsed milliseconds.</summary>
	internal static double Sleep( double sleepMs )
	{
		if ( sleepMs < 0.1 ) return 0;

		var now = Stopwatch.GetTimestamp();
		using ( SleepScope.Start() ) Sdl.DelayPrecise( (ulong)(sleepMs * 1_000_000) );
		var slept = Ms( Stopwatch.GetTimestamp() - now );
		SleepTiming.AddMilliseconds( slept );
		Slept++;
		return slept;
	}

	/// <summary>Sleeps before input until the predicted deadline and returns the elapsed time in milliseconds.</summary>
	internal static double SleepBeforeInput( ulong handedOver ) => Sleep( PlanSleepBeforeInput( handedOver ) );

	// Loading frames would skew the predicted GPU period.
	static ulong firstSteady;

	/// <summary>Marks <paramref name="frame"/> as drawn behind a loading screen so loading-era timings never feed future sleeps.</summary>
	internal static void NoteLoading( ulong frame )
	{
		if ( frame + 1 > firstSteady ) firstSteady = frame + 1;
	}

	/// <summary>
	/// Returns milliseconds to delay input, leaving time for CPU work before the predicted GPU completion.
	/// Bounds projected GPU frame time by recent GPU busy time so idle gaps, caps, or vsync cannot inflate the next delay.
	/// </summary>
	internal static double PlannedSleep( ulong handedOver, long now, bool loading, double? gpuBusyMs = null, int maxInFlight = 2 )
	{
		if ( loading )
		{
			NoteLoading( handedOver );
			return 0;
		}

		Span<double> periods = stackalloc double[Window];
		Span<double> preInputs = stackalloc double[Window];
		Span<double> handOvers = stackalloc double[Window];
		Span<double> draws = stackalloc double[Window];
		int p = 0, pre = 0, h = 0, d = 0;
		ulong lastFrame;
		long lastEnd;
		lock ( gpuEnds )
		{
			lastFrame = lastGpuFrame;
			if ( lastFrame == 0 || gpuEndFrame[(int)(lastFrame % Ring)] != lastFrame ) return 0;
			lastEnd = gpuEndAt[(int)(lastFrame % Ring)];

			for ( ulong f = lastFrame; f > 1 && f - 1 >= firstSteady && p < Window; f-- )
			{
				int a = (int)(f % Ring), b = (int)((f - 1) % Ring);
				if ( gpuEndFrame[a] != f || gpuEndFrame[b] != f - 1 ) break;
				periods[p++] = Ms( gpuEndAt[a] - gpuEndAt[b] );
			}
		}

		for ( ulong f = handedOver; f > 0 && f >= firstSteady && handedOver - f < Window; f-- )
		{
			var i = (int)(f % Ring);
			if ( inputFrame[i] != f ) break;
			if ( preInputMs[i] > 0 ) preInputs[pre++] = preInputMs[i];
			if ( handOverMs[i] > 0 ) handOvers[h++] = handOverMs[i];
			if ( drawMs[i] > 0 ) draws[d++] = drawMs[i];
		}

		if ( p < Window / 2 || h < Window / 2 || d < Window / 2 || handedOver <= lastFrame ) return 0;

		var inFlight = handedOver - lastFrame;
		// More frames than FramesInFlight cannot legitimately be unfinished on the GPU: the watcher thread is just behind,
		// so projecting from its stale timestamp would overestimate the deadline and oversleep.
		if ( maxInFlight > 0 && inFlight > (ulong)maxInFlight ) return 0;

		// Use the lower quartile of GPU completion intervals, capped by measured GPU busy time so GPU idle gaps
		// (from caps, vsync, CPU stalls, or a drop in GPU load) cannot feed back into longer sleeps.
		// Preserve an explicit 0 ms measurement as a 0 ms sleep budget; only null means unavailable.
		var period = Percentile( periods[..p], GpuPeriodPercentile );
		var gpuPeriod = gpuBusyMs is { } busy ? Math.Min( period, Math.Max( busy, 0 ) ) : period;

		// Use a conservative high percentile for CPU and render-thread work so normal jitter does not starve the GPU.
		var cpuPre = pre >= Window / 2 ? Percentile( preInputs[..pre], CpuWorkPercentile ) : 0;
		var cpuHandOver = Percentile( handOvers[..h], CpuWorkPercentile );
		var cpuDraw = Percentile( draws[..d], CpuWorkPercentile );

		var end = Ms( lastEnd ) + inFlight * gpuPeriod;
		var deadline = end - cpuPre - cpuHandOver - cpuDraw - MarginMs;
		return Math.Max( Math.Min( deadline - Ms( now ), gpuPeriod ), 0 );
	}

	/// <summary>Forget every frame timed, for the tests.</summary>
	internal static void ResetForTests()
	{
		lock ( gpuEnds )
		{
			Array.Clear( inputFrame );
			Array.Clear( gpuEndFrame );
			lastGpuFrame = 0;
		}
		Array.Clear( preInputMs );
		Array.Clear( handOverMs );
		Array.Clear( joinMs );
		Array.Clear( drawMs );
		frameStartAt = 0;
		preInputJoinMs = 0;
		firstSteady = 0;
	}

	static double Percentile( Span<double> values, double at )
	{
		values.Sort();
		return values[Math.Clamp( (int)(at * (values.Length - 1) + 0.5), 0, values.Length - 1 )];
	}
}
