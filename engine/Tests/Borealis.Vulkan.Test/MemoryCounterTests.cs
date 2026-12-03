using Borealis.Gpu;
using Borealis.Vulkan;
using System.Threading;

namespace BorealisVulkanTests;

/// <summary>
/// The device's memory and wait counters the upload budget reads: memory let go but not free yet
/// (<see cref="Device.RetiringBytes"/>), replacements' images (<see cref="Device.ReplacingBytes"/>,
/// <see cref="Device.ReplacedBytes"/>), and time spent waiting for the GPU by reason (<see cref="Device.QueueWaitsFor"/>).
/// </summary>
[TestClass]
[DoNotParallelize]
public class MemoryCounterTests : GpuTest
{
	/// <summary>
	/// A destroyed allocation counts as retiring by its memory type, mapped or not: device-local memory does (an integrated
	/// GPU's and host-visible video memory are mapped), system memory doesn't. It stops counting once it's collected.
	/// </summary>
	[TestMethod]
	public void RetiringBytesFollowTheMemoryTypeUntilCollected()
	{
		foreach ( var location in new[] { MemoryLocation.Device, MemoryLocation.Upload } )
		{
			var buffer = Device.CreateBuffer( new BufferInfo { Size = 1 << 20, Usage = BufferUsage.Storage, Memory = location, Name = $"Retiring {location}" } );
			var memory = Device.Get( buffer ).Memory;
			var type = Device.Allocator.MemoryProperties.Type( memory.Block.TypeIndex );
			var deviceLocal = (type.propertyFlags & Borealis.Vulkan.Bindings.Vk.MemoryDeviceLocal) != 0;
			Assert.AreEqual( deviceLocal, memory.Block.DeviceLocal, $"{location}: the block knows its type" );
			if ( location == MemoryLocation.Device ) Assert.IsTrue( deviceLocal );

			var before = Device.RetiringBytes;
			Device.Destroy( buffer );
			Assert.AreEqual( before + (deviceLocal ? (long)memory.Size : 0), Device.RetiringBytes, $"{location}, mapped {memory.Block.Mapped != 0}" );

			for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
			Device.WaitIdle();
			Device.BeginFrame();
			Assert.AreEqual( before, Device.RetiringBytes, $"{location}: collected" );
		}
	}

	/// <summary>
	/// A texture destroyed while a new image waits to be swapped in for it: the replacement is forgotten, and both images are
	/// counted once, as retiring (they were counted as replaced and replacing, then retiring too, until the batch ran).
	/// </summary>
	[TestMethod]
	public void DestroyedBeforeItsSwapCountsOnce()
	{
		var live = Device.CreateTexture( TextureInfo.Texture2D( 256, 256, Format.RGBA8Unorm, name: "Live" ) );
		var image = Device.CreateTexture( TextureInfo.Texture2D( 512, 512, Format.RGBA8Unorm, name: "New" ) );
		var (liveBytes, imageBytes) = (Device.MemorySizeOf( live ), Device.MemorySizeOf( image ));
		var (replacing, replaced, retiring) = (Device.ReplacingBytes, Device.ReplacedBytes, Device.RetiringBytes);

		Device.Replace( live, image );
		Assert.AreEqual( replacing + imageBytes, Device.ReplacingBytes );
		Assert.AreEqual( replaced + liveBytes, Device.ReplacedBytes );

		Device.Destroy( live );
		Assert.IsFalse( Device.IsReplacing( live ) );
		Assert.AreEqual( replacing, Device.ReplacingBytes, "the waiting image isn't replacing any more" );
		Assert.AreEqual( replaced, Device.ReplacedBytes, "nor is the live one replaced" );
		Assert.AreEqual( retiring + liveBytes + imageBytes, Device.RetiringBytes, "both retire, once each" );

		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
		Device.WaitIdle();
		Device.BeginFrame();
		Assert.AreEqual( retiring, Device.RetiringBytes, "and both are freed" );
	}

	/// <summary>
	/// A wait the GPU has already passed counts nothing; each queue that blocks counts once under the wait's reason: one for
	/// a caller's wait on graphics, two for a drain (<see cref="Device.WaitIdle"/>) that blocks on both queues.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public unsafe void EachBlockingQueueWaitIsCounted()
	{
		var compute = Device.QueueFor( QueueType.Compute );
		if ( compute == Device.QueueFor( QueueType.Graphics ) ) Assert.Inconclusive( "No separate compute queue" );

		// Passed already
		var done = Device.BeginCommandList( QueueType.Graphics, "Done" );
		var point = Device.Submit( done );
		Device.WaitIdle();
		var (callers, drains) = (Device.QueueWaitsFor( QueueWaitReason.Caller ), Device.QueueWaitsFor( QueueWaitReason.Drain ));
		Device.Wait( point );
		Assert.AreEqual( callers, Device.QueueWaitsFor( QueueWaitReason.Caller ), "nothing to wait for" );

		// Graphics held by a compute value only the host signals: a caller's wait blocks on graphics alone
		var gate = TakeComputeValue( compute );
		var held = Device.BeginCommandList( QueueType.Graphics, "Held" );
		var stalled = Device.Submit( held, [new SyncPoint( QueueType.Compute, gate )] );
		var signal = SignalLater( compute, gate, 100 );
		var ticks = Device.QueueWaitTicksFor( QueueWaitReason.Caller );
		Device.Wait( stalled );
		signal.Join();
		Assert.AreEqual( callers + 1, Device.QueueWaitsFor( QueueWaitReason.Caller ) );
		Assert.IsTrue( Device.QueueWaitTicksFor( QueueWaitReason.Caller ) - ticks >= System.Diagnostics.Stopwatch.Frequency / 20, "about the 100 ms it was held" );

		// Both queues held, graphics until the first value and compute until a second: a drain blocks on each
		var first = TakeComputeValue( compute );
		var second = TakeComputeValue( compute );
		held = Device.BeginCommandList( QueueType.Graphics, "Held again" );
		Device.Submit( held, [new SyncPoint( QueueType.Compute, first )] );
		var signals = new Thread( () =>
		{
			Thread.Sleep( 100 );
			Signal( compute, first );
			Thread.Sleep( 100 );
			Signal( compute, second );
		} );
		signals.Start();
		Device.WaitIdle();
		signals.Join();
		Assert.AreEqual( drains + 2, Device.QueueWaitsFor( QueueWaitReason.Drain ), "a drain counts each queue it blocked on" );
		Assert.AreEqual( callers + 1, Device.QueueWaitsFor( QueueWaitReason.Caller ) );
	}

	// A compute value taken as sent, which only the host signals
	static ulong TakeComputeValue( DeviceQueue compute )
	{
		lock ( compute.SubmitLock )
		{
			var value = compute.Next();
			Volatile.Write( ref compute.Flushed, value );
			return value;
		}
	}

	Thread SignalLater( DeviceQueue queue, ulong value, int ms )
	{
		var thread = new Thread( () =>
		{
			Thread.Sleep( ms );
			Signal( queue, value );
		} );
		thread.Start();
		return thread;
	}

	unsafe void Signal( DeviceQueue queue, ulong value )
	{
		var info = new Borealis.Vulkan.Bindings.VkSemaphoreSignalInfo { sType = Borealis.Vulkan.Bindings.VkStructureType.SemaphoreSignalInfo, semaphore = queue.Timeline, value = value };
		Assert.AreEqual( 0, (int)Device.Vk.vkSignalSemaphore( Device.Vk.Device, &info ) );
	}
}
