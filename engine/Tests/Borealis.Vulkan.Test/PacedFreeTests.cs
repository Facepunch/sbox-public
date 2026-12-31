using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Vulkan.Memory;
using Borealis.Vulkan.Bindings;

namespace BorealisVulkanTests;

/// <summary>
/// With <see cref="MemoryAllocator.PaceFrees"/> (a device's allocator), blocks let go reach the driver a few at a time over
/// seconds, not in one burst, and no drain begins while they wait.
/// </summary>
[TestClass]
public class PacedFreeTests : GpuTest
{
	static VkMemoryRequirements Half( MemoryAllocator allocator ) => new() { size = allocator.BlockSize / 2, alignment = 256, memoryTypeBits = ~0u };

	[TestMethod]
	public void BlocksLetGoReachTheDriverAFewAtATime()
	{
		using var allocator = new MemoryAllocator( Device.Vk, Device.Allocator.MemoryProperties, false ) { QuietSeconds = 0, GrowBlocks = false, MakeBlocksAhead = false, ShareLargeBlocks = true, PaceFrees = true };
		var big = Half( allocator );
		var allocations = new List<Allocation>();
		for ( int i = 0; i < 8; i++ ) allocations.Add( allocator.Allocate( big, MemoryLocation.Device, image: true, target: true ) );
		var heap = (int)allocator.MemoryProperties.Type( allocations[0].Block.TypeIndex ).heapIndex;
		foreach ( var allocation in allocations ) allocator.Free( allocation );

		// Let go at once (not reserved), but none freed by the driver yet: they wait, counted as the heap's until freed
		Assert.AreEqual( 0ul, allocator.Reserved );
		Assert.AreEqual( 8, allocator.PacedFreesWaiting );
		Assert.AreEqual( 8 * (long)allocator.BlockSize / 2, allocator.PacedBytesWaiting );
		Assert.AreEqual( 8 * (long)allocator.BlockSize / 2, allocator.FreeingBytes( heap ) );

		// One frame hands the worker one, the next waits for its share of time
		ulong frame = 1;
		allocator.Trim( frame++ );
		allocator.Trim( frame++ );
		Assert.AreEqual( 7, allocator.PacedFreesWaiting, "one a frame at first, then one per share of time" );

		var clock = System.Diagnostics.Stopwatch.StartNew();
		while ( allocator.PacedFreesWaiting > 0 && clock.Elapsed.TotalSeconds < 10 )
		{
			allocator.Trim( frame++ );
			System.Threading.Thread.Sleep( 1 );
		}

		Assert.AreEqual( 0, allocator.PacedFreesWaiting, "all handed to the worker in the end" );
		var expected = 7 / MemoryAllocator.PacedFreesPerSecond;
		Assert.IsTrue( clock.Elapsed.TotalSeconds >= expected * 0.8, $"spread over {clock.Elapsed.TotalSeconds:0.00} s, expected about {expected:0.00} s" );
		Assert.IsTrue( clock.Elapsed.TotalSeconds < MemoryAllocator.PaceSeconds + 1, $"took {clock.Elapsed.TotalSeconds:0.00} s" );

		allocator.FinishReleases();
		Assert.AreEqual( 0, allocator.FreeingBytes( heap ) );
	}

	/// <summary>Many let go together are spread over at most about <see cref="MemoryAllocator.PaceSeconds"/>, not one per share of time each.</summary>
	[TestMethod]
	public void ManyLetGoTogetherGoWithinThePace()
	{
		using var allocator = new MemoryAllocator( Device.Vk, Device.Allocator.MemoryProperties, false ) { QuietSeconds = 0, GrowBlocks = false, MakeBlocksAhead = false, ShareLargeBlocks = true, PaceFrees = true };
		var count = 60;
		var allocations = new List<Allocation>();
		for ( int i = 0; i < count; i++ ) allocations.Add( allocator.Allocate( Half( allocator ), MemoryLocation.Device, image: true, target: true ) );
		foreach ( var allocation in allocations ) allocator.Free( allocation );
		Assert.AreEqual( count, allocator.PacedFreesWaiting );

		ulong frame = 1;
		var clock = System.Diagnostics.Stopwatch.StartNew();
		var most = 0L;
		while ( allocator.PacedFreesWaiting > 0 && clock.Elapsed.TotalSeconds < 15 )
		{
			var before = allocator.PacedFreesWaiting;
			allocator.Trim( frame++ );
			most = Math.Max( most, before - allocator.PacedFreesWaiting );
			System.Threading.Thread.Sleep( 1 );
		}

		Assert.AreEqual( 0, allocator.PacedFreesWaiting );
		Assert.IsTrue( most <= MemoryAllocator.PacedFreesPerFrame, $"{most} in one frame" );
		Assert.IsTrue( clock.Elapsed.TotalSeconds < MemoryAllocator.PaceSeconds + 1, $"took {clock.Elapsed.TotalSeconds:0.00} s for {count}" );
		Assert.IsTrue( clock.Elapsed.TotalSeconds > MemoryAllocator.PaceSeconds / 2, $"took only {clock.Elapsed.TotalSeconds:0.00} s for {count}" );
		allocator.FinishReleases();
	}

	/// <summary>Near a heap's budget, what's waiting goes in one frame; with room to spare, it's paced.</summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void PressureFreesWhatWaitsInOneFrame( bool pressured )
	{
		using var allocator = new MemoryAllocator( Device.Vk, Device.Allocator.MemoryProperties, false ) { QuietSeconds = 0, GrowBlocks = false, MakeBlocksAhead = false, ShareLargeBlocks = true, PaceFrees = true };
		var allocations = new List<Allocation>();
		for ( int i = 0; i < 8; i++ ) allocations.Add( allocator.Allocate( Half( allocator ), MemoryLocation.Device, image: true, target: true ) );

		var heaps = (int)allocator.MemoryProperties.memoryHeapCount;
		var used = (ulong)allocator.BlockSize * 4;
		allocator.UpdateBudget( Enumerable.Repeat( used, heaps ).ToArray(), Enumerable.Repeat( pressured ? used : used * 2, heaps ).ToArray() );
		foreach ( var allocation in allocations ) allocator.Free( allocation );

		allocator.Trim( 1 );
		Assert.AreEqual( pressured ? 0 : 7, allocator.PacedFreesWaiting );
		allocator.FinishReleases();
	}

	/// <summary>Holding to the budget, an allocation waits for the worker's frees rather than going to system memory.</summary>
	[TestMethod]
	public void HoldingToTheBudgetWaitsForBlocksWithTheWorker()
	{
		var properties = Device.Allocator.MemoryProperties;
		using var allocator = new MemoryAllocator( Device.Vk, properties, false ) { QuietSeconds = 0, GrowBlocks = false, MakeBlocksAhead = false, PaceFrees = true, HoldToBudget = true, HoldReleasesForTests = true };
		allocator.Free( allocator.Allocate( Half( allocator ), MemoryLocation.Device, image: true, target: true ) );

		var used = allocator.BlockSize / 2;
		var budget = new ulong[(int)properties.memoryHeapCount];
		for ( int i = 0; i < budget.Length; i++ )
			budget[i] = (ulong)Math.Clamp( (long)(properties.Heap( i ).size / 100), MemoryAllocator.MinBudgetReserve, MemoryAllocator.MaxBudgetReserve ) + used + used / 16;
		allocator.UpdateBudget( Enumerable.Repeat( used, budget.Length ).ToArray(), budget );
		allocator.Trim( 1 );
		Assert.AreEqual( 0, allocator.PacedFreesWaiting, "all with the worker" );

		var next = allocator.Allocate( Half( allocator ), MemoryLocation.Device, image: true, target: true );
		Assert.IsFalse( next.Block.Fallback );
		allocator.Free( next );
	}

	/// <summary>Running out of memory, disposing, and the tests' waits free what's waiting at once.</summary>
	[TestMethod]
	public void FinishingReleasesFreesWhatWaits()
	{
		using var allocator = new MemoryAllocator( Device.Vk, Device.Allocator.MemoryProperties, false ) { QuietSeconds = 0, GrowBlocks = false, MakeBlocksAhead = false, ShareLargeBlocks = true, PaceFrees = true };
		var first = allocator.Allocate( Half( allocator ), MemoryLocation.Device, image: true, target: true );
		var heap = (int)allocator.MemoryProperties.Type( first.Block.TypeIndex ).heapIndex;
		allocator.Free( first );
		allocator.Free( allocator.Allocate( Half( allocator ), MemoryLocation.Device, image: true, target: true ) );
		Assert.AreEqual( 2, allocator.PacedFreesWaiting );

		allocator.FinishReleases();
		Assert.AreEqual( 0, allocator.PacedFreesWaiting );
		Assert.AreEqual( 0, allocator.FreeingBytes( heap ) );
	}

	/// <summary>
	/// A sparse content block that would drain at once waits while paced frees wait: a close's moves don't start in the
	/// burst it lets go. Once they've gone, it drains.
	/// </summary>
	[TestMethod]
	public void DrainsWaitForPacedFrees()
	{
		using var allocator = new MemoryAllocator( Device.Vk, Device.Allocator.MemoryProperties, false ) { QuietSeconds = 0, GrowBlocks = false, MakeBlocksAhead = false, ShareLargeBlocks = true, PaceFrees = true };
		var eighth = new VkMemoryRequirements { size = allocator.BlockSize / 8, alignment = 256, memoryTypeBits = ~0u };
		var first = new List<Allocation>();
		for ( int i = 0; i < 8; i++ ) first.Add( allocator.Allocate( eighth, MemoryLocation.Device, image: true, content: true ) );
		var second = new List<Allocation>();
		for ( int i = 0; i < 8; i++ ) second.Add( allocator.Allocate( eighth, MemoryLocation.Device, image: true, content: true ) );
		for ( int i = 0; i < 6; i++ ) allocator.Free( first[i] );
		for ( int i = 0; i < 2; i++ ) allocator.Free( second[i] );

		// Paced frees waiting: many, so they're still waiting at the next drain check
		var own = new List<Allocation>();
		for ( int i = 0; i < 40; i++ ) own.Add( allocator.Allocate( Half( allocator ), MemoryLocation.Device, image: true, target: true ) );
		foreach ( var allocation in own ) allocator.Free( allocation );

		allocator.Trim( 30 );
		allocator.Trim( MemoryAllocator.QuietFrames + 30 );
		Assert.IsTrue( allocator.PacedFreesWaiting > 0 );
		Assert.IsFalse( allocator.AnyDraining, "no drain while paced frees wait" );

		var frame = MemoryAllocator.QuietFrames + 31;
		var clock = System.Diagnostics.Stopwatch.StartNew();
		while ( !allocator.AnyDraining && clock.Elapsed.TotalSeconds < MemoryAllocator.PaceSeconds + 3 )
		{
			allocator.Trim( frame++ );
			System.Threading.Thread.Sleep( 1 );
		}

		Assert.AreEqual( 0, allocator.PacedFreesWaiting );
		Assert.IsTrue( allocator.Draining( first[6] ), "the sparse block drains once they've gone" );

		foreach ( var allocation in first.Skip( 6 ) ) allocator.Free( allocation );
		foreach ( var allocation in second.Skip( 2 ) ) allocator.Free( allocation );
		allocator.FinishReleases();
	}

	/// <summary>Drains of different kinds begin <see cref="MemoryAllocator.PacedDrainSeconds"/> apart, not in one frame.</summary>
	[TestMethod]
	public void DrainsBeginOneAtATime()
	{
		using var allocator = new MemoryAllocator( Device.Vk, Device.Allocator.MemoryProperties, false ) { QuietSeconds = 0, GrowBlocks = false, MakeBlocksAhead = false, PaceFrees = true };
		var eighth = new VkMemoryRequirements { size = allocator.BlockSize / 8, alignment = 256, memoryTypeBits = ~0u };
		var kept = new List<Allocation>();

		// Two kinds (content images, and content buffers' blocks don't drain, so images that aren't content in device memory
		// are the second): each with a sparse block and room for it
		foreach ( var content in new[] { true, false } )
		{
			var first = new List<Allocation>();
			for ( int i = 0; i < 8; i++ ) first.Add( allocator.Allocate( eighth, MemoryLocation.Device, image: true, content: content ) );
			var second = new List<Allocation>();
			for ( int i = 0; i < 8; i++ ) second.Add( allocator.Allocate( eighth, MemoryLocation.Device, image: true, content: content ) );
			for ( int i = 0; i < 6; i++ ) allocator.Free( first[i] );
			for ( int i = 0; i < 2; i++ ) allocator.Free( second[i] );
			kept.AddRange( first.Skip( 6 ) );
			kept.AddRange( second.Skip( 2 ) );
		}

		allocator.FinishReleases();
		allocator.Trim( 30 );
		allocator.Trim( MemoryAllocator.QuietFrames + 30 );
		Assert.AreEqual( 1, allocator.DrainsBegun, "one drain begins in a check" );
		allocator.Trim( MemoryAllocator.QuietFrames + 60 );
		Assert.AreEqual( 1, allocator.DrainsBegun, "the next waits for its gap" );
		System.Threading.Thread.Sleep( (int)(MemoryAllocator.PacedDrainSeconds * 1000) + 100 );
		allocator.Trim( MemoryAllocator.QuietFrames + 90 );
		Assert.AreEqual( 2, allocator.DrainsBegun, "then it begins" );

		foreach ( var allocation in kept ) allocator.Free( allocation );
		allocator.FinishReleases();
	}
}
