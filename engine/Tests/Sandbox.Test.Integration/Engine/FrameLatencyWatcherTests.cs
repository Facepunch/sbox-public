using System;
using System.Threading;

namespace EngineTests;

/// <summary>
/// The game window's input-to-GPU latency watcher (<see cref="BorealisVulkanFrameLatency"/>) on real devices: it times the frames
/// presented on the device it watches, has let go of the device once <see cref="BorealisVulkanFrameLatency.Forget"/> returns, and
/// watches a device made after that one.
/// </summary>
[TestClass]
[DoNotParallelize]
public class FrameLatencyWatcherTests
{
	// The GPU's last work for a frame presented on the device: an empty list, submitted
	static global::Borealis.Vulkan.SyncPoint Submitted( BorealisVulkanRenderBackend backend )
	{
		var list = backend.Device.BeginCommandList( global::Borealis.Vulkan.QueueType.Graphics, "Latency test" );
		return backend.Device.Submit( list );
	}

	static void AssertTimed( BorealisVulkanRenderBackend backend, ulong frame )
	{
		var timed = BorealisVulkanFrameLatency.Timed;
		BorealisVulkanFrameLatency.InputSampled( frame );
		BorealisVulkanFrameLatency.Presented( backend.Device, frame, Submitted( backend ) );

		var clock = System.Diagnostics.Stopwatch.StartNew();
		while ( BorealisVulkanFrameLatency.Timed == timed && clock.Elapsed < TimeSpan.FromSeconds( 5 ) ) Thread.Sleep( 1 );
		Assert.AreEqual( timed + 1, BorealisVulkanFrameLatency.Timed, $"frame {frame} was timed" );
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
		if ( !BorealisVulkanFrameLatency.Timing ) Assert.Inconclusive( "Latency timing is off in this process" );
		if ( BorealisVulkanFrameLatency.WatcherThread is not null ) Assert.Inconclusive( "Another device is watched in this process" );
		BorealisVulkanFrameLatency.ResetForTests();

		using ( var first = BorealisVulkanRenderBackend.Create() )
		{
			AssertTimed( first, 1_000 );
			var thread = BorealisVulkanFrameLatency.WatcherThread;
			Assert.IsNotNull( thread, "watched" );

			// A point the device can't wait for (never sent) isn't timed, and the watcher goes on to the next frame
			BorealisVulkanFrameLatency.InputSampled( 1_001 );
			BorealisVulkanFrameLatency.Presented( first.Device, 1_001, new global::Borealis.Vulkan.SyncPoint( Submitted( first ).Queue, ulong.MaxValue / 2 ) );
			AssertTimed( first, 1_002 );
			Assert.IsTrue( thread.IsAlive, "the watcher lives on" );

			var clock = System.Diagnostics.Stopwatch.StartNew();
			BorealisVulkanFrameLatency.Forget( first.Device );
			Assert.IsFalse( thread.IsAlive, "the watcher ended" );
			Assert.IsTrue( clock.Elapsed < TimeSpan.FromSeconds( 1 ), $"the forget took {clock.Elapsed}" );
			Assert.IsNull( BorealisVulkanFrameLatency.WatcherThread );
		}

		using ( var second = BorealisVulkanRenderBackend.Create() )
		{
			AssertTimed( second, 2_000 );
			BorealisVulkanFrameLatency.Forget( second.Device );
			Assert.IsNull( BorealisVulkanFrameLatency.WatcherThread );
		}
	}
}
