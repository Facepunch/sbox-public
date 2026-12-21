namespace Borealis.Vulkan;

/// <summary>
/// A memory heap's budget and use (<see cref="Device.GetMemoryHeaps"/>). <see cref="Usage"/> and <see cref="Budget"/> come
/// from the driver (VK_EXT_memory_budget) every <see cref="Device.MemoryBudgetFrames"/> frames, with what this device's
/// allocator reserved since added in between; without the extension, usage is this device's alone and the budget 80% of
/// the heap.
/// </summary>
public readonly record struct MemoryHeapBudget
{
	/// <summary>The heap's index among the device's.</summary>
	public int Index { get; init; }

	/// <summary>Whether it's video memory.</summary>
	public bool DeviceLocal { get; init; }

	/// <summary>The heap's size in bytes.</summary>
	public long Size { get; init; }

	/// <summary>
	/// Bytes the process may use before the OS starts moving its memory out: the driver's budget, or less with
	/// <see cref="DeviceOptions.MemoryBudgetBytes"/> on a device-local heap.
	/// </summary>
	public long Budget { get; init; }

	/// <summary>Bytes the process uses (every device it has, Source 2's too), estimated since the driver last said.</summary>
	public long Usage { get; init; }

	/// <summary>Bytes this device's allocator has from the driver in it.</summary>
	public long Reserved { get; init; }

	/// <summary>Bytes of <see cref="Reserved"/> handed out to buffers and textures.</summary>
	public long Used { get; init; }

	/// <summary>
	/// Bytes of <see cref="Reserved"/> in memory types the CPU can see. On a device-local heap that's video memory through
	/// the PCI BAR (all of it with resizable BAR); on a host heap it's system memory, which counts toward the OS's commit.
	/// </summary>
	public long HostVisible { get; init; }

	/// <summary>Bytes of <see cref="HostVisible"/> mapped into the process's address space.</summary>
	public long Mapped { get; init; }

	/// <summary>Bytes reserved but not handed out: free room in part-used blocks, and empty blocks kept as spares.</summary>
	public long Stranded => Reserved - Used;

	/// <summary>Bytes in entirely empty blocks cached for reuse, including dedicated image allocations.</summary>
	public long CachedEmpty { get; init; }

	/// <summary>Unused bytes in blocks that still have a live allocation.</summary>
	public long LiveSlack => Stranded - CachedEmpty;
}
