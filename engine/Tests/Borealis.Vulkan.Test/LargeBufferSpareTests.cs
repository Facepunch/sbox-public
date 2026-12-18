using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Vulkan.Memory;
using Borealis.Vulkan.Bindings;

namespace BorealisVulkanTests;

/// <summary>
/// Big own buffers (a view's cull chunks grow a megabyte at a time) are replaced by a bigger one as they grow; the old ones
/// kept as spares of their exact size once held 2.7 GiB of empty buffers in 23 sizes. A spare is now taken by a buffer a
/// little smaller, and the large ones kept stay within <see cref="MemoryAllocator.LargeSpareBytes"/>.
/// </summary>
[TestClass]
public class LargeBufferSpareTests : GpuTest
{
	const ulong MiB = 1ul << 20;

	MemoryAllocator Make() => new( Device.Vk, Device.Allocator.MemoryProperties, false ) { QuietSeconds = 0, GrowBlocks = false, MakeBlocksAhead = false, SpareSeconds = 0, RelaxedSpareSeconds = 0 };

	static VkMemoryRequirements Buffer( ulong size ) => new() { size = size, alignment = 256, memoryTypeBits = ~0u };

	/// <summary>A buffer grown a megabyte at a time through twelve sizes, each replacing the last, leaves a bounded set of spares, the newest.</summary>
	[TestMethod]
	public void GrowingBuffersLeaveBoundedLargeSpares()
	{
		using var allocator = Make();

		var current = allocator.Allocate( Buffer( 40 * MiB ), MemoryLocation.Device, image: false );
		for ( ulong mib = 41; mib < 52; mib++ )
		{
			var next = allocator.Allocate( Buffer( mib * MiB ), MemoryLocation.Device, image: false );
			allocator.Free( current );
			current = next;
			Assert.IsTrue( allocator.Reserved - current.Size <= MemoryAllocator.LargeSpareBytes, $"{mib} MiB: {allocator.Reserved >> 20} MiB reserved" );
		}

		allocator.Free( current );
		Assert.IsTrue( allocator.Reserved <= MemoryAllocator.LargeSpareBytes, $"{allocator.Reserved >> 20} MiB reserved" );
		Assert.AreEqual( 0ul, allocator.Used );

		// The newest size survived: taking it again makes no block
		var reserved = allocator.Reserved;
		var again = allocator.Allocate( Buffer( 51 * MiB ), MemoryLocation.Device, image: false );
		Assert.AreSame( current.Block, again.Block );
		Assert.AreEqual( reserved, allocator.Reserved );
		allocator.Free( again );

		allocator.Trim( MemoryAllocator.SpareFrames + 1 );
		Assert.AreEqual( 0ul, allocator.Reserved, "spares still go with time" );
	}

	/// <summary>A spare within a sixteenth over takes a buffer, the smallest first, and is accounted by what the buffer asked; others don't.</summary>
	[TestMethod]
	public void BuffersTakeTheSmallestSpareJustBigEnough()
	{
		using var allocator = Make();
		var big = allocator.Allocate( Buffer( 66 * MiB ), MemoryLocation.Device, image: false );
		var small = allocator.Allocate( Buffer( 64 * MiB ), MemoryLocation.Device, image: false );
		allocator.Free( big );
		allocator.Free( small );
		var reserved = allocator.Reserved;
		Assert.AreEqual( 130 * MiB, reserved );

		var first = allocator.Allocate( Buffer( 63 * MiB ), MemoryLocation.Device, image: false );
		Assert.AreSame( small.Block, first.Block, "the smallest that holds it" );
		Assert.AreEqual( 63 * MiB, allocator.Used );
		var second = allocator.Allocate( Buffer( 63 * MiB ), MemoryLocation.Device, image: false );
		Assert.AreSame( big.Block, second.Block, "the other is within a sixteenth too" );
		Assert.AreEqual( reserved, allocator.Reserved );

		// None left: a new block, not one in use
		var third = allocator.Allocate( Buffer( 63 * MiB ), MemoryLocation.Device, image: false );
		Assert.AreNotSame( first.Block, third.Block );
		Assert.AreNotSame( second.Block, third.Block );
		Assert.AreEqual( reserved + 63 * MiB, allocator.Reserved );

		// A spare is no use to a buffer bigger than it, or one over a sixteenth smaller; pages and content take their size only
		allocator.Free( first );
		var smallerStill = allocator.Allocate( Buffer( 59 * MiB ), MemoryLocation.Device, image: false );
		Assert.AreNotSame( first.Block, smallerStill.Block );
		var bigger = allocator.Allocate( Buffer( 65 * MiB ), MemoryLocation.Device, image: false );
		Assert.AreNotSame( first.Block, bigger.Block );
		var content = allocator.Allocate( Buffer( 63 * MiB ), MemoryLocation.Device, image: false, content: true );
		Assert.AreNotSame( first.Block, content.Block );

		foreach ( var allocation in (Allocation[])[second, third, smallerStill, bigger, content] ) allocator.Free( allocation );
		Assert.AreEqual( 0ul, allocator.Used );
	}
}
