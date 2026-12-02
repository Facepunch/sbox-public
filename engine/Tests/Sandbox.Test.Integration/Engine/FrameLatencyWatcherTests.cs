using System;
using System.Threading;

namespace EngineTests;

/// <summary>
/// The game window's input-to-GPU latency watcher (<see cref="BorealisGpuFrameLatency"/>) on real devices: it times the frames
/// presented on the device it watches, has let go of the device once <see cref="BorealisGpuFrameLatency.Forget"/> returns, and
/// watches a device made after that one.
/// </summary>
[TestClass]
[DoNotParallelize]
public class FrameLatencyWatcherTests
{
	// The GPU's last work for a frame presented on the device: an empty list, submitted
	static global::Borealis.Gpu.SyncPoint Submitted( BorealisGpuRenderBackend backend )
	{
		var list = backend.Device.BeginCommandList( global::Borealis.Gpu.QueueType.Graphics, "Latency test" );
		return backend.Device.Submit( list );
	}

	static void AssertTimed( BorealisGpuRenderBackend backend, ulong frame )
	{
		var timed = BorealisGpuFrameLatency.Timed;
		BorealisGpuFrameLatency.InputSampled( frame );
		BorealisGpuFrameLatency.Presented( backend.Device, frame, Submitted( backend ) );

		var clock = System.Diagnostics.Stopwatch.StartNew();
		while ( BorealisGpuFrameLatency.Timed == timed && clock.Elapsed < TimeSpan.FromSeconds( 5 ) ) Thread.Sleep( 1 );
		Assert.AreEqual( timed + 1, BorealisGpuFrameLatency.Timed, $"frame {frame} was timed" );
	}

	/// <summary>
	/// A device presented on, then forgotten (it's going), then another: the first watcher's thread has ended when the forget
	/// returns, and the second device is watched. A frame whose point the device can't wait for is skipped. Before, the forget
	/// left the watcher stopped for good, so no later device was timed, and such a point ended the process.
	/// </summary>
	[TestMethod]
	public void AForgottenDevicesWatcherEndsAndALaterDeviceIsWatched()
	{
		TestGraphics.Require();
		if ( !BorealisGpuFrameLatency.Timing ) Assert.Inconclusive( "Latency timing is off in this process" );
		if ( BorealisGpuFrameLatency.WatcherThread is not null ) Assert.Inconclusive( "Another device is watched in this process" );
		BorealisGpuFrameLatency.ResetForTests();

		using ( var first = BorealisGpuRenderBackend.Create() )
		{
			AssertTimed( first, 1_000 );
			var thread = BorealisGpuFrameLatency.WatcherThread;
			Assert.IsNotNull( thread, "watched" );

			// A point the device can't wait for (never sent) isn't timed, and the watcher goes on to the next frame
			BorealisGpuFrameLatency.InputSampled( 1_001 );
			BorealisGpuFrameLatency.Presented( first.Device, 1_001, new global::Borealis.Gpu.SyncPoint( Submitted( first ).Queue, ulong.MaxValue / 2 ) );
			AssertTimed( first, 1_002 );
			Assert.IsTrue( thread.IsAlive, "the watcher lives on" );

			var clock = System.Diagnostics.Stopwatch.StartNew();
			BorealisGpuFrameLatency.Forget( first.Device );
			Assert.IsFalse( thread.IsAlive, "the watcher ended" );
			Assert.IsTrue( clock.Elapsed < TimeSpan.FromSeconds( 1 ), $"the forget took {clock.Elapsed}" );
			Assert.IsNull( BorealisGpuFrameLatency.WatcherThread );
		}

		using ( var second = BorealisGpuRenderBackend.Create() )
		{
			AssertTimed( second, 2_000 );
			BorealisGpuFrameLatency.Forget( second.Device );
			Assert.IsNull( BorealisGpuFrameLatency.WatcherThread );
		}
	}
}
