using System.Collections.Concurrent;
using System.Diagnostics;

namespace Sandbox.Diagnostics;

public static partial class PerformanceStats
{
	public struct Block
	{
		public float FrameAvg;
		public float FrameMin;
		public float FrameMax;

		public long ByteAlloc;
		public int Gc0;
		public int Gc1;
		public int Gc2;
		public long GcPause;

		/// <summary>Satori's thread-local collections (<see cref="ManagedHeap.LocalCollectionCount"/>); 0 on the stock collector.</summary>
		internal int GcLocal;
	}

	/// <summary>
	/// Get the time taken, in seconds, that were required to process the previous frame.
	/// </summary>
	public static double FrameTime { get; internal set; }

	/// <summary>
	/// Latest available GPU frametime, in ms.
	/// </summary>
	public static float GpuFrametime { get; internal set; }

	/// <summary>
	/// Frame number of the last reported <see cref="GpuFrametime"/>.
	/// </summary>
	public static uint GpuFrameNumber { get; internal set; }

	/// <summary>
	/// The number of bytes that were allocated on the managed heap in the last frame.
	/// <remarks>This may not include allocations from threads other than the game thread.</remarks>
	/// </summary>
	public static long BytesAllocated { get; internal set; }

	/// <summary>
	/// The managed bytes the renderer allocated in the last frame, on every thread it runs on (Borealis's camera frames on
	/// the main thread, its recording and culling jobs on workers): none in steady state.
	/// </summary>
	internal static long RendererBytesAllocated { get; set; }

	/// <summary>
	/// Number of garbage collections of generation 0 or older (the fastest) that stopped every thread in the last frame. On
	/// the Satori collector those are all generation 1 or 2, so this is <see cref="Gen1Collections"/>; its thread-local
	/// collections, which stop only the thread that allocates, aren't counted.
	/// </summary>
	public static int Gen0Collections { get; internal set; }

	/// <summary>
	/// Number of generation 1 or 2 (fast) garbage collections were done in the last frame.
	/// </summary>
	public static int Gen1Collections { get; internal set; }

	/// <summary>
	/// Number of generation 2 (slow) garbage collections were done in the last frame.
	/// </summary>
	public static int Gen2Collections { get; internal set; }

	/// <summary>Satori's thread-local collections in the last frame (<see cref="ManagedHeap.LocalCollectionCount"/>); 0 on the stock collector.</summary>
	internal static int LocalCollections { get; set; }

	/// <summary>
	/// How many ticks every thread was stopped for garbage collection in the last frame
	/// (<see cref="GC.GetTotalPauseDuration"/>). Satori's thread-local collections stop only their own thread and aren't in it.
	/// </summary>
	public static long GcPause { get; internal set; }

	/// <summary>
	/// Number of exceptions in the last frame.
	/// </summary>
	public static int Exceptions { get; internal set; }

	/// <summary>
	/// Approximate working set of this process.
	/// </summary>
	public static ulong ApproximateProcessMemoryUsage { get; internal set; }

	/// <summary>
	/// Performance statistics over the last period, which is dictated by "perf_time" console command.
	/// </summary>
	public static Block LastSecond { get; internal set; }

	private static Stopwatch frameTimer;
	private static Stopwatch secondTimer;
	private static List<Block> _history = new List<Block>( 1024 );
	private static long _prevAllocatedBytes;
	private static long _prevPauseTime;
	private static int _prevGen0, _prevGen1, _prevGen2, _prevLocal;
	private static int _exceptions;
	private static int _lastSecond; // the actual rounded second of RealTime.Now when we last captured

	internal static bool Frame()
	{
		frameTimer ??= Stopwatch.StartNew();
		secondTimer ??= Stopwatch.StartNew();

		// What the managed scene renderer drew last frame, for the frame stats
		Rendering.ManagedSceneRendering.EndFrame();

		float frameMs = (float)frameTimer.Elapsed.TotalMilliseconds;

		PerformanceStats.FrameTime = frameTimer.Elapsed.TotalSeconds;
		frameTimer.Restart();

		// On Borealis.Vulkan Source 2's device draws nothing: the game window times its frames itself
		if ( RenderBackend.Default is BorealisVulkanRenderBackend { GpuBusyMs: { } busy } borealisVulkan )
		{
			// The GPU's busy time in a recent frame, every window's and block's work added up, as native's
			GpuFrametime = (float)busy;
			GpuFrameNumber = (uint)borealisVulkan.GpuBusyFrame;
		}

		var allocatedBytes = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize;
		PerformanceStats.BytesAllocated = allocatedBytes - _prevAllocatedBytes;
		PerformanceStats.RendererBytesAllocated = Borealis.RendererAllocations.TakeFrame();
		_prevAllocatedBytes = allocatedBytes;

		var pauseTicks = GC.GetTotalPauseDuration().Ticks;
		GcPause = pauseTicks - _prevPauseTime;
		_prevPauseTime = pauseTicks;

		Timings.GcPause.AddMilliseconds( TimeSpan.FromTicks( GcPause ).TotalMilliseconds );

		var gen0 = ManagedHeap.CollectionCount( 0 );
		var gen1 = ManagedHeap.CollectionCount( 1 );
		var gen2 = ManagedHeap.CollectionCount( 2 );
		var local = ManagedHeap.LocalCollectionCount;
		PerformanceStats.Gen0Collections = gen0 - _prevGen0;
		PerformanceStats.Gen1Collections = gen1 - _prevGen1;
		PerformanceStats.Gen2Collections = gen2 - _prevGen2;
		PerformanceStats.LocalCollections = Math.Max( 0, local - _prevLocal );
		_prevGen0 = gen0;
		_prevGen1 = gen1;
		_prevGen2 = gen2;
		_prevLocal = local;

		PerformanceStats.ApproximateProcessMemoryUsage = NativeEngine.EngineGlue.ApproximateProcessMemoryUsage();

		Timings.FlipAll();

		// how many exceptions happened between now and the last one
		Exceptions = Application.ExceptionCount - _exceptions;
		if ( Exceptions < 0 ) Exceptions = 0;
		_exceptions = Application.ExceptionCount;


		_history.Add( new Block
		{
			FrameAvg = frameMs,
			ByteAlloc = BytesAllocated,
			Gc0 = PerformanceStats.Gen0Collections,
			Gc1 = PerformanceStats.Gen1Collections,
			Gc2 = PerformanceStats.Gen2Collections,
			GcPause = GcPause,
			GcLocal = PerformanceStats.LocalCollections
		} );

		var second = RealTime.Now.FloorToInt();
		if ( _lastSecond == second )
			return false;

		_lastSecond = second;

		var ls = new Block { FrameMin = float.MaxValue, FrameMax = float.MinValue };
		float frameSum = 0;

		foreach ( var b in _history )
		{
			frameSum += b.FrameAvg;
			ls.FrameMin = Math.Min( ls.FrameMin, b.FrameAvg );
			ls.FrameMax = Math.Max( ls.FrameMax, b.FrameAvg );
			ls.ByteAlloc += b.ByteAlloc;
			ls.Gc0 += b.Gc0;
			ls.Gc1 += b.Gc1;
			ls.Gc2 += b.Gc2;
			ls.GcPause += b.GcPause;
			ls.GcLocal += b.GcLocal;
		}

		ls.FrameAvg = frameSum / _history.Count;

		LastSecond = ls;

		_history.Clear();
		secondTimer.Restart();

		// A dedicated server loads no scene system and draws nothing: no frame stats
		if ( Application.IsDedicatedServer ) return true;

		// The drawing device's summary is made when read (GpuStatsSummary)
		FrameStats._current = new FrameStats( Rendering.ManagedSceneRendering.LastFrame, NativeEngine.g_pResourceSystem.GetNumPendingStreamingRequests() );

		return true;
	}

	public record struct PeriodMetric( float Min, float Max, float Avg, int Calls );
}


internal static class ObjectPool<T> where T : class, new()
{
	public static T Get()
	{
		if ( _pool.TryDequeue( out var o ) )
			return o;

		return new T();
	}

	public static void Return( T obj )
	{
		_pool.Enqueue( obj );
	}

	static ConcurrentQueue<T> _pool = new();
}
