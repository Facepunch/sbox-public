using Borealis.Vulkan.Bindings;

namespace Borealis.Vulkan.Memory;

/// <summary>
/// Part of a <see cref="MemoryBlock"/> a buffer or image is bound to.
/// </summary>
internal readonly record struct Allocation( MemoryBlock Block, ulong Offset, ulong Size, int Node )
{
	public ulong Memory => Block.Memory;

	/// <summary>Where it's mapped on the CPU, or 0 for device-only memory.</summary>
	public nint Mapped => Block.Mapped == 0 ? 0 : Block.Mapped + (nint)Offset;
}

/// <summary>
/// Suballocates buffers and images from separate blocks per memory type to satisfy <c>bufferImageGranularity</c>.
/// Allocations prefer the fullest block that fits so emptier blocks can return to the driver.
/// </summary>
internal sealed unsafe class MemoryAllocator : IDisposable
{
	readonly VkDeviceApi vk;
	readonly VkPhysicalDeviceMemoryProperties properties;
	readonly bool integrated;
	readonly ulong blockSize;
	readonly List<MemoryBlock> blocks = new();

	// Index shared blocks by kind to keep allocation searches local.
	readonly record struct BlockKey( int Type, bool Images, bool Large, bool Content, bool Fallback, float Priority )
	{
		public BlockKey( MemoryBlock block ) : this( block.TypeIndex, block.Images, block.Large, block.Content, block.Fallback, block.Priority ) { }
	}

	readonly Dictionary<BlockKey, Kind> kinds = new();

	sealed class Kind
	{
		public readonly List<MemoryBlock> Blocks = new();

		/// <summary>Its empty blocks, each a spare.</summary>
		public int Spares;

		/// <summary>The block being emptied, or null.</summary>
		public MemoryBlock Draining;

		/// <summary>Whether moves out of it may make one block (of <see cref="DrainMakes"/>), and whether they have.</summary>
		public bool DrainMayMake, DrainMade;

		/// <summary>Whether that block is being made on a worker (<see cref="MakeDrainBlocksAhead"/>).</summary>
		public bool DrainMaking;

		/// <summary>The size of the one block moves out of the block being drained may make: <see cref="DrainBlockSize"/> or twice it.</summary>
		public ulong DrainMakes;

		/// <summary>The frame a shared block of this kind was last made in.</summary>
		public ulong LastNewBlock;

		/// <summary>When (<see cref="System.Diagnostics.Stopwatch"/> ticks) a shared block of this kind was last made.</summary>
		public long LastNewBlockTicks;

		/// <summary>
		/// For images that aren't content: the size, at its alignment, of the last allocation to take an empty block of the
		/// kind, so the next block holds a whole number of them (<see cref="WholeUnits"/>); 0 for none.
		/// </summary>
		public ulong Unit;
	}

	// Empty blocks kept as spares (shared ones, and big buffers' own allocations), which Trim frees after a while
	readonly List<MemoryBlock> spares = new();
	readonly object allocationLock = new();
	ulong frame;

	/// <summary>The device, for profiler zones around driver allocations; null for none.</summary>
	internal Device Owner { get; init; }

	/// <summary>Frames an empty block is kept for in case its kind is needed again, before it's freed.</summary>
	public const ulong SpareFrames = 300;

	/// <summary>
	/// Sets the minimum time in seconds before trimming spare blocks and standard upload pages.
	/// A positive value also enables the separate <see cref="Device.CommandListSpareSeconds"/> threshold for command lists.
	/// </summary>
	public double SpareSeconds { get; set; }

	/// <summary><see cref="SpareSeconds"/> for a device's allocator: 5, or <c>BOREALIS_SPARE_SECONDS</c> (0 goes by frames only).</summary>
	public static double DeviceSpareSeconds { get; set; } = double.TryParse( Environment.GetEnvironmentVariable( "BOREALIS_SPARE_SECONDS" ), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds ) ? seconds : 5;

	/// <summary>
	/// Seconds spares are kept while their heap is relaxed (<see cref="Relaxed"/>), in place of <see cref="SpareSeconds"/>, and
	/// then also up to <see cref="RelaxedSharedSpares"/> empty shared blocks a kind and <see cref="RelaxedOwnSpares"/> own
	/// buffers a size: a view drawn every half a minute found its 190 MiB of buffers and targets freed each time. 0 for none.
	/// </summary>
	public double RelaxedSpareSeconds { get; set; }

	/// <summary><see cref="RelaxedSpareSeconds"/> for a device's allocator: 60, or <c>BOREALIS_RELAXED_SPARE_SECONDS</c> (0 for none).</summary>
	public static double DeviceRelaxedSpareSeconds { get; set; } = double.TryParse( Environment.GetEnvironmentVariable( "BOREALIS_RELAXED_SPARE_SECONDS" ), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds ) ? seconds : 60;

	/// <summary>Empty shared blocks a kind keeps, and own buffers of a size, while their heap is relaxed (<see cref="RelaxedSpareSeconds"/>).</summary>
	public const int RelaxedSharedSpares = 2, RelaxedOwnSpares = 4;

	/// <summary>
	/// The share of its budget a heap's usage (with blocks waiting for the driver's free) goes over to stop being relaxed, and
	/// goes back under to be relaxed again.
	/// </summary>
	public const double PressureAbove = 0.9, PressureBelow = 0.8;

	/// <summary>
	/// Bytes of spares (but images', which <see cref="ImageSpareBytes"/> caps) past which a heap is no longer relaxed: 256 MiB,
	/// or a twentieth of its budget if less. Not a cap: past it, spares are kept as they were before relaxing (one a size or
	/// kind, <see cref="SpareSeconds"/>).
	/// </summary>
	public const ulong RelaxedSpareBytes = 256ul << 20;

	// Dedicated image spares have their own limit and don't count towards RelaxedSpareBytes.
	readonly bool[] heapPressured;
	readonly long[] heapSpareBytes, heapImageSpareBytes;

	/// <summary>
	/// Whether <paramref name="heap"/> keeps spares longer and more of them (<see cref="RelaxedSpareSeconds"/>): not under
	/// pressure, and its spares with <paramref name="adding"/> more within <see cref="RelaxedSpareBytes"/>. Under the lock.
	/// </summary>
	bool Relaxed( int heap, ulong adding = 0 ) => RelaxedSpareSeconds > 0 && !heapPressured[heap] && heapSpareBytes[heap] + (long)adding <= Math.Min( (long)RelaxedSpareBytes, HeapBudget( heap ) / 20 );

	int HeapOf( MemoryBlock block ) => (int)properties.Type( block.TypeIndex ).heapIndex;

	// Under the lock: each heap's pressure from its usage now, with blocks queued for the driver's free since its last sample
	// (those queued before it, it counted) and less those freed since
	void UpdatePressure()
	{
		for ( int i = 0; i < heapPressured.Length; i++ )
		{
			var usage = Math.Max( HeapUsage( i ) + System.Threading.Interlocked.Read( ref heapFreeing[i] ) - freeingAtFetch[i], 0 );
			var budget = HeapBudget( i );
			heapPressured[i] = heapPressured[i] ? usage >= budget * PressureBelow : usage > budget * PressureAbove;
		}
	}

	bool FreeingUnderPressure()
	{
		for ( int i = 0; i < heapPressured.Length; i++ )
		{
			if ( heapPressured[i] && FreeingBytes( i ) > 0 ) return true;
		}

		return false;
	}

	// Under the lock: whether a heap is over its budget once the frees queued so far are done, so spares go without waiting
	bool OverBudget( int heap ) => HeapBudget( heap ) > 0 && HeapUsage( heap ) - freeingAtFetch[heap] > HeapBudget( heap );

	/// <summary>Whether <paramref name="since"/> (<see cref="System.Diagnostics.Stopwatch"/> ticks) is <see cref="SpareSeconds"/> ago.</summary>
	internal bool KeptLongEnough( long since ) => SpareSeconds <= 0 || System.Diagnostics.Stopwatch.GetElapsedTime( since ).TotalSeconds >= SpareSeconds;

	/// <summary>Size of the shared blocks; allocations over a quarter of it get their own.</summary>
	public ulong BlockSize => blockSize;

	/// <summary>The device's memory types and heaps.</summary>
	public VkPhysicalDeviceMemoryProperties MemoryProperties => properties;

	/// <summary>Bytes allocated from the driver.</summary>
	public ulong Reserved { get; private set; }

	/// <summary>Bytes handed out.</summary>
	public ulong Used { get; private set; }

	/// <summary>Allocations made so far, for telling whether any happen per frame.</summary>
	public long Allocations { get; private set; }

	public MemoryAllocator( VkDeviceApi vk, in VkPhysicalDeviceMemoryProperties properties, bool integrated )
	{
		this.vk = vk;
		this.properties = properties;
		this.integrated = integrated;

		var heapCount = (int)properties.memoryHeapCount;
		heapReserved = new long[heapCount];
		heapPending = new long[heapCount];
		categoryBytes = new long[heapCount][];
		for ( int i = 0; i < heapCount; i++ ) categoryBytes[i] = new long[(int)MemoryCategory.Count];
		heapUsed = new long[heapCount];
		driverUsage = new long[heapCount];
		driverBudget = new long[heapCount];
		reservedAtFetch = new long[heapCount];
		heapPeak = new long[heapCount];
		heapFreeing = new long[heapCount];
		freeingAtFetch = new long[heapCount];
		heapHostVisible = new long[heapCount];
		heapMapped = new long[heapCount];
		heapPressured = new bool[heapCount];
		heapSpareBytes = new long[heapCount];
		heapImageSpareBytes = new long[heapCount];
		for ( int i = 0; i < heapCount; i++ ) driverBudget[i] = (long)(properties.Heap( i ).size / 10 * 8);

		// Small blocks: a part-used block holds back at most this much, and one emptied by a level or play mode goes back
		// to the driver
		blockSize = 16ul << 20;
	}

	/// <summary>
	/// The most a device-local heap the host sees through holds and is still the small window onto video memory (without
	/// resizable BAR), which uploads keep out of.
	/// </summary>
	public const ulong SmallWindowBytes = 256ul << 20;

	/// <summary>
	/// Choose the memory type for <paramref name="location"/> among <paramref name="typeBits"/>.
	/// </summary>
	public int FindType( uint typeBits, MemoryLocation location )
	{
		var best = -1;
		var bestScore = int.MinValue;

		for ( int i = 0; i < properties.memoryTypeCount; i++ )
		{
			if ( (typeBits & (1u << i)) == 0 ) continue;

			var flags = properties.Type( i ).propertyFlags;
			var deviceLocal = (flags & Vk.MemoryDeviceLocal) != 0;
			var hostVisible = (flags & Vk.MemoryHostVisible) != 0;
			var coherent = (flags & Vk.MemoryHostCoherent) != 0;
			var cached = (flags & Vk.MemoryHostCached) != 0;

			int score;
			switch ( location )
			{
				case MemoryLocation.Device:
					score = (deviceLocal ? 100 : 0) - (hostVisible ? 10 : 0);
					break;

				case MemoryLocation.Upload:
					if ( !hostVisible || !coherent ) continue;
					// Prefer system memory for uploads on discrete GPUs. Even integrated GPUs can expose only a small host-visible window.
					var window = deviceLocal && properties.Heap( (int)properties.Type( i ).heapIndex ).size <= SmallWindowBytes;
					score = integrated && !window ? (deviceLocal ? 100 : 50) : (deviceLocal ? 10 : 100);
					score -= cached ? 5 : 0;
					break;

				default:
					if ( !hostVisible || !coherent ) continue;
					score = (cached ? 100 : 10) - (deviceLocal && !integrated ? 5 : 0);
					break;
			}

			if ( (flags & Vk.MemoryLazilyAllocated) != 0 ) score -= 1000;
			if ( score > bestScore )
			{
				bestScore = score;
				best = i;
			}
		}

		if ( best < 0 ) throw new GpuException( $"No memory type suits {location} memory (type bits {typeBits:X})" );
		return best;
	}

	/// <summary>
	/// Bytes of device allocations in system memory because video memory ran out (<c>VK_ERROR_OUT_OF_DEVICE_MEMORY</c>) or
	/// was over its budget: slower to read on the GPU, but the load goes on rather than failing. They're kept in blocks of
	/// their own, which drain as what's in them is freed.
	/// </summary>
	public long SystemFallbackBytes { get; private set; }

	// Per heap: bytes of blocks and bytes handed out; the driver's usage and budget when last read, and our reserved then
	readonly long[] heapReserved, heapPending, heapUsed, driverUsage, driverBudget, reservedAtFetch, heapPeak, heapFreeing, freeingAtFetch;
	readonly long[][] categoryBytes;

	// Per heap: bytes of blocks in host-visible memory types, and of blocks mapped on the CPU
	readonly long[] heapHostVisible, heapMapped;

	/// <summary>
	/// An artificial budget in bytes for each device-local heap, or 0 for the driver's alone: device-local allocations that
	/// would take the heap's usage past it fail as the driver's would when video memory is full, so out-of-memory handling
	/// can be tried on any machine (<see cref="DeviceOptions.MemoryBudgetBytes"/>).
	/// </summary>
	public long BudgetLimit { get; set; }

	/// <summary>Whether a device allocation that doesn't fit video memory goes to system memory (on), or fails. Off for tests.</summary>
	public bool SystemFallback { get; set; } = true;

	/// <summary>Buffers' blocks are made with device addresses (<see cref="DeviceOptions.BufferAddresses"/>).</summary>
	public bool DeviceAddresses { get; init; }

	/// <summary>For tests: device allocations fail as if video memory were full (going to system memory with <see cref="SystemFallback"/>).</summary>
	internal bool RefuseDeviceLocal { get; set; }

	/// <summary>
	/// Take the driver's usage and budget per heap (VK_EXT_memory_budget), indexed by heap; between calls, usage is estimated
	/// from what this allocator reserves and frees.
	/// </summary>
	public void UpdateBudget( ReadOnlySpan<ulong> usage, ReadOnlySpan<ulong> budget )
	{
		lock ( allocationLock )
		{
			for ( int i = 0; i < heapReserved.Length && i < usage.Length && i < budget.Length; i++ )
			{
				driverUsage[i] = (long)usage[i];
				driverBudget[i] = (long)Math.Min( budget[i], properties.Heap( i ).size );
				reservedAtFetch[i] = heapReserved[i];
				freeingAtFetch[i] = System.Threading.Interlocked.Read( ref heapFreeing[i] );

				// A sample above the peak is the peak, even if the next is lower and no block is made between
				LatchPeak( i );
			}

			if ( overBudget && !AnyOverBudget() ) overBudget = false;
		}
	}

	/// <summary>Without VK_EXT_memory_budget: usage is what this allocator reserved, the budget 80% of each heap.</summary>
	public void UpdateBudgetWithoutDriver()
	{
		lock ( allocationLock )
		{
			for ( int i = 0; i < heapReserved.Length; i++ )
			{
				driverUsage[i] = heapReserved[i];
				reservedAtFetch[i] = heapReserved[i];
			}

			if ( overBudget && !AnyOverBudget() ) overBudget = false;
		}
	}

	/// <summary>Each heap's budget and use, into <paramref name="heaps"/> as far as it reaches; the number of heaps. Allocates nothing.</summary>
	public int GetHeaps( Span<MemoryHeapBudget> heaps )
	{
		lock ( allocationLock )
		{
			for ( int i = 0; i < heapReserved.Length && i < heaps.Length; i++ )
			{
				heaps[i] = new MemoryHeapBudget
				{
					Index = i,
					DeviceLocal = DeviceLocalHeap( i ),
					Size = (long)properties.Heap( i ).size,
					Budget = HeapBudget( i ),
					Usage = HeapUsage( i ),
					Reserved = heapReserved[i],
					Used = heapUsed[i],
					CachedEmpty = heapSpareBytes[i] + heapImageSpareBytes[i],
					HostVisible = heapHostVisible[i],
					Mapped = heapMapped[i],
				};
			}

			return heapReserved.Length;
		}
	}

	/// <summary>Take all the counters under the same lock, including allocations still waiting for an owner.</summary>
	public MemoryHeapBudget DeviceLocalUsage( Span<long> categories, out long fallbackBytes )
	{
		ArgumentOutOfRangeException.ThrowIfLessThan( categories.Length, (int)MemoryCategory.Count );
		Span<MemoryHeapBudget> heaps = stackalloc MemoryHeapBudget[16];
		lock ( allocationLock )
		{
			var count = GetHeaps( heaps );
			MemoryHeapBudget largest = default;
			foreach ( var heap in heaps[..count] )
				if ( heap.DeviceLocal && heap.Size > largest.Size ) largest = heap;

			fallbackBytes = SystemFallbackBytes;
			categories.Clear();
			if ( !largest.DeviceLocal ) return default;
			categoryBytes[largest.Index].CopyTo( categories );
			var remaining = largest.Used;
			foreach ( var bytes in categories ) remaining -= bytes;
			categories[(int)MemoryCategory.Unclassified] = remaining;
			return largest;
		}
	}

	/// <summary>
	/// Peak estimated heap usage since <see cref="ResetPeaks"/>, including blocks awaiting a driver free.
	/// Updating on allocation and driver samples captures peaks between frames.
	/// </summary>
	public long PeakUsage( int heap )
	{
		lock ( allocationLock )
		{
			if ( heap >= heapPeak.Length ) return 0;
			LatchPeak( heap );
			return heapPeak[heap];
		}
	}

	// Under the lock: the heap's usage now, with blocks queued for the driver's free that it hasn't freed yet, into its peak
	void LatchPeak( int heap ) => heapPeak[heap] = Math.Max( heapPeak[heap], HeapUsage( heap ) + System.Threading.Interlocked.Read( ref heapFreeing[heap] ) );

	/// <summary>Start every heap's <see cref="PeakUsage"/> again from its usage now.</summary>
	public void ResetPeaks()
	{
		lock ( allocationLock )
		{
			for ( int i = 0; i < heapPeak.Length; i++ ) heapPeak[i] = HeapUsage( i ) + System.Threading.Interlocked.Read( ref heapFreeing[i] );
		}
	}

	/// <summary>Device allocations refused for going over a heap's budget so far (made in system memory instead, or failed).</summary>
	public long OverBudgetAllocations { get; private set; }

	/// <summary>Where the warning goes, said once each time video memory goes over its budget until it's back under.</summary>
	public Action<string> Warn { get; set; }

	bool overBudget;

	bool DeviceLocalHeap( int heap ) => (properties.Heap( heap ).flags & Vk.HeapDeviceLocal) != 0;

	// Under the lock
	long HeapUsage( int heap ) => Math.Max( driverUsage[heap] + heapReserved[heap] - reservedAtFetch[heap], 0 );

	// Under the lock: HeapUsage less what the driver's last sample counted that has been freed since (blocks that waited for
	// the driver's free then)
	long UsageForBudget( int heap ) => HeapUsage( heap ) + heapPending[heap] - Math.Max( freeingAtFetch[heap] - System.Threading.Interlocked.Read( ref heapFreeing[heap] ), 0 );

	/// <summary>
	/// Enforce the budget before allocating on drivers where oversubscription can cause corruption.
	/// Otherwise let the driver place resources and retry in system memory on device OOM.
	/// </summary>
	public bool HoldToBudget { get; init; }

	/// <summary>Work around reported corruption on older discrete NVIDIA drivers on Windows. Override with BOREALIS_HOLD_TO_BUDGET.</summary>
	public static bool ShouldHoldToBudget( uint vendorId, bool discrete, bool pageable ) => Environment.GetEnvironmentVariable( "BOREALIS_HOLD_TO_BUDGET" ) switch
	{
		"1" => true,
		"0" => false,
		_ => OperatingSystem.IsWindows() && vendorId == 0x10DE && discrete && !pageable,
	};

	/// <summary>
	/// The least and most of a device-local heap's budget kept unused with <see cref="HoldToBudget"/>: a hundredth of the
	/// heap between them, as DXVK keeps, so the driver's own small allocations still fit.
	/// </summary>
	public const long MinBudgetReserve = 4L << 20, MaxBudgetReserve = 256L << 20;

	// A device-local heap's within BudgetLimit, less the reserve when holding to it
	long HeapBudget( int heap )
	{
		if ( !DeviceLocalHeap( heap ) ) return driverBudget[heap];
		var budget = driverBudget[heap];
		if ( HoldToBudget ) budget = Math.Max( budget - Math.Clamp( (long)(properties.Heap( heap ).size / 100), MinBudgetReserve, MaxBudgetReserve ), 0 );
		return BudgetLimit > 0 ? Math.Min( BudgetLimit, budget ) : budget;
	}

	// Whether the over-budget warning stays said: a heap over its budget, or while holding to it (where refusals keep usage
	// just under) within PressureBelow of it
	bool AnyOverBudget()
	{
		for ( int i = 0; i < heapReserved.Length; i++ )
		{
			if ( DeviceLocalHeap( i ) && HeapUsage( i ) > (HoldToBudget ? (long)(HeapBudget( i ) * PressureBelow) : HeapBudget( i )) ) return true;
		}

		return false;
	}

	/// <summary>
	/// Reserve bytes until Add publishes the block, including concurrent calls into the driver.
	/// A speculative block can always wait. Only a hard cap can redirect a real request before device OOM.
	/// </summary>
	void ReserveBudget( int heap, long bytes, bool refusable, bool ahead )
	{
		string warning = null;
		lock ( allocationLock )
		{
			if ( !DeviceLocalHeap( heap ) || !refusable || !(ahead || BudgetLimit > 0 || HoldToBudget)
				|| UsageForBudget( heap ) + bytes <= HeapBudget( heap ) )
			{
				heapPending[heap] += bytes;
				return;
			}

			if ( ahead ) throw NoRoom();

			// The driver's sample may still count spares and blocks waiting for its free, so those go first
			FreeSparesLocked();
			if ( FreeingBytes( heap ) > 0 ) FinishReleases();
			if ( UsageForBudget( heap ) + bytes <= HeapBudget( heap ) )
			{
				heapPending[heap] += bytes;
				return;
			}

			OverBudgetAllocations++;
			if ( !overBudget )
			{
				overBudget = true;
				warning = $"video memory is over its budget ({HeapUsage( heap ) >> 20} MiB used, {HeapBudget( heap ) >> 20} MiB budget{(BudgetLimit > 0 ? ", capped" : "")}): eligible allocations go to system memory and streamed textures drop detail";
			}
		}

		if ( warning is not null ) Warn?.Invoke( warning );
		throw new GpuException( "vkAllocateMemory (over the memory budget)", VkResult.ErrorOutOfDeviceMemory );
	}

	/// <summary>Bytes handed out from a block of <paramref name="type"/> change by <paramref name="bytes"/>; under the lock.</summary>
	void CountUsed( int type, long bytes )
	{
		Used = (ulong)((long)Used + bytes);
		heapUsed[properties.Type( type ).heapIndex] += bytes;
	}

	/// <summary>
	/// Allocates memory for a buffer or image. Large render targets get dedicated allocations, and content uses separate
	/// blocks so long-lived resources cannot keep an unloaded map's memory reserved.
	/// </summary>
	public Allocation Allocate( in VkMemoryRequirements requirements, MemoryLocation location, bool image, bool target = false, bool content = false )
	{
		VkResult? deviceResult = null;
		try
		{
			try
			{
				try
				{
					return AllocateIn( location, requirements, image, target, content );
				}
				catch ( GpuException e ) when ( !ExistingBlocksOnly && e.Result is (int)VkResult.ErrorOutOfDeviceMemory or (int)VkResult.ErrorOutOfHostMemory )
				{
					// Destroyed resources the GPU has finished with hold their memory until the next frame collects them: once
					// that's freed, again, before system memory or failing
					if ( Owner?.ReleaseRetired() != true ) throw;
					return AllocateIn( location, requirements, image, target, content );
				}
			}
			catch ( GpuException e ) when ( e.Result == (int)VkResult.ErrorOutOfDeviceMemory && location == MemoryLocation.Device && SystemFallback && FallbackType( requirements.memoryTypeBits ) is { } fallback )
			{
				deviceResult = (VkResult)e.Result;
				if ( RefuseAllForTests ) throw new GpuException( "vkAllocateMemory (refused for a test)", VkResult.ErrorOutOfHostMemory );
				var allocation = Allocate( requirements, image, target, fallback, content, refusable: false, fallback: true );
				lock ( allocationLock ) SystemFallbackBytes += (long)allocation.Size;
				return allocation;
			}
		}
		catch ( GpuException failed ) when ( failed.Result is (int)VkResult.ErrorOutOfDeviceMemory or (int)VkResult.ErrorOutOfHostMemory )
		{
			// Out of memory for good: the caller reports it with what it was for (Device.ReportAllocationFailure)
			LastFailure = new AllocationFailure( deviceResult ?? (VkResult)failed.Result, deviceResult is null ? null : (VkResult)failed.Result, ownAllocation );
			throw;
		}
	}

	// One try in the memory asked for, without the system memory fallback
	Allocation AllocateIn( MemoryLocation location, in VkMemoryRequirements requirements, bool image, bool target, bool content )
	{
		if ( RefuseDeviceLocal && location == MemoryLocation.Device ) throw new GpuException( "vkAllocateMemory (refused for a test)", VkResult.ErrorOutOfDeviceMemory );
		if ( RefuseAllForTests )
		{
			ownAllocation = OwnsAllocation( requirements.size, image, target, content );
			throw new GpuException( "vkAllocateMemory (refused for a test)", location == MemoryLocation.Device ? VkResult.ErrorOutOfDeviceMemory : VkResult.ErrorOutOfHostMemory );
		}

		var refusable = location == MemoryLocation.Device && SystemFallback && FallbackType( requirements.memoryTypeBits ) is not null;
		return Allocate( requirements, image, target, FindType( requirements.memoryTypeBits, location ), content, refusable, fallback: false );
	}

	/// <summary>Why the calling thread's last allocation failed for good (out of memory), for its report.</summary>
	[ThreadStatic] internal static AllocationFailure? LastFailure;

	/// <summary>An allocation out of memory: what video memory (or the memory asked for) said, what the system memory retry said (null when none was tried), and whether it would have been its own allocation.</summary>
	internal readonly record struct AllocationFailure( VkResult DeviceResult, VkResult? FallbackResult, bool Dedicated );

	/// <summary>For tests: every allocation fails as out of memory, the system memory retry too.</summary>
	internal bool RefuseAllForTests { get; set; }

	// Whether the calling thread's last allocation was to be an allocation of its own rather than room in a shared block
	[ThreadStatic] static bool ownAllocation;

	// Allocations over this size get a block of their own
	ulong OwnAbove( bool target, bool content ) => (ShareLargeBlocks && !target && !(content && OwnBigContentImages) ? LargeBlockSize : blockSize) / 4;

	/// <summary>Whether an allocation is made as one of its own (a block of its own) rather than room in a shared block.</summary>
	bool OwnsAllocation( ulong size, bool image, bool target, bool content ) => (!image && (OwnAllocation || OwnsBuffer( size, content ))) || size > OwnAbove( target, content );

	/// <summary>A memory type among <paramref name="typeBits"/> that isn't video memory, for when video memory is full.</summary>
	int? FallbackType( uint typeBits )
	{
		for ( int i = 0; i < properties.memoryTypeCount; i++ )
		{
			if ( (typeBits & (1u << i)) == 0 ) continue;
			var flags = properties.Type( i ).propertyFlags;
			if ( (flags & Vk.MemoryDeviceLocal) == 0 && (flags & Vk.MemoryLazilyAllocated) == 0 ) return i;
		}

		return null;
	}

	/// <summary>
	/// Size of the large blocks, made only once something needs one: allocations over a quarter of a small block and up to
	/// a quarter of this (a streamed texture's mips, a page of vertices) share them instead of each being the driver's.
	/// </summary>
	public const ulong LargeBlockSize = 128ul << 20;

	/// <summary>
	/// Whether an empty block of a kind is made ahead on a worker once the last one is taken (on), so the next allocation
	/// that needs a block finds one rather than waiting for the driver. Off makes blocks where they're needed.
	/// </summary>
	public bool MakeBlocksAhead { get; init; } = true;

	/// <summary><see cref="MakeBlocksAhead"/> for every allocator, for comparisons.</summary>
	public static bool BlocksAhead { get; set; } = true;

	/// <summary>Whether eligible images larger than a quarter of a small block share large blocks. Set <c>BOREALIS_LARGE_BLOCKS=0</c> to disable sharing.</summary>
	public static bool LargeBlocks { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_LARGE_BLOCKS" ) != "0";

	/// <summary><see cref="LargeBlocks"/> for this allocator.</summary>
	public bool ShareLargeBlocks { get; init; } = LargeBlocks;

	/// <summary>
	/// Whether content images larger than a quarter of a small block get dedicated allocations.
	/// Device allocators use <see cref="BigContentImagesOwn"/>. Standalone allocators default to sharing.
	/// </summary>
	public bool OwnBigContentImages { get; init; }

	/// <summary><see cref="OwnBigContentImages"/> for a device's allocator: on, or off with <c>BOREALIS_SHARED_CONTENT_IMAGES=1</c>, for comparisons.</summary>
	public static bool BigContentImagesOwn { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_SHARED_CONTENT_IMAGES" ) != "1";

	/// <summary>Blocks asked of the driver so far (<c>vkAllocateMemory</c>), shared and dedicated.</summary>
	public long DriverAllocations => System.Threading.Interlocked.Read( ref driverAllocations );

	/// <summary>Blocks given back to the driver so far (<c>vkFreeMemory</c>).</summary>
	public long DriverFrees => System.Threading.Interlocked.Read( ref driverFrees );

	long driverFrees;

	long driverAllocations;

	/// <summary>
	/// The driver's allocations alive now (made and not freed by the driver yet), and the most at once: the driver allows
	/// <c>maxMemoryAllocationCount</c>.
	/// </summary>
	public long LiveDriverAllocations => System.Threading.Interlocked.Read( ref liveDriverAllocations );

	/// <inheritdoc cref="LiveDriverAllocations"/>
	public long PeakDriverAllocations => System.Threading.Interlocked.Read( ref peakDriverAllocations );

	long liveDriverAllocations, peakDriverAllocations;

	/// <summary><see cref="System.Diagnostics.Stopwatch"/> ticks the driver's allocations took, in all and the longest.</summary>
	public long DriverAllocationTicks => System.Threading.Interlocked.Read( ref driverAllocationTicks );

	/// <inheritdoc cref="DriverAllocationTicks"/>
	public long LongestDriverAllocation => System.Threading.Interlocked.Read( ref longestDriverAllocation );

	long driverAllocationTicks, longestDriverAllocation;

	// Kinds (type, images, large) with a block being made ahead
	readonly HashSet<BlockKey> makingAhead = new();
	bool disposed;

	/// <summary>
	/// While set on a thread, its allocations only take room in shared blocks that exist: one that would need a new block,
	/// or an allocation of its own, fails with <c>VK_ERROR_FRAGMENTED_POOL</c>. For moving out of a block being drained
	/// (<see cref="Device.Relocate"/>), where a new block would only swap one part-empty block for another.
	/// </summary>
	[ThreadStatic] internal static bool ExistingBlocksOnly;

	// The one block moves out of a large block being drained made (ChooseDraining), which they may fill though it starts empty
	MemoryBlock movesInto;

	/// <summary>Forces dedicated buffer allocations on the calling thread to keep upload pages from fragmenting shared blocks.</summary>
	[ThreadStatic] internal static bool OwnAllocation;

	/// <summary>While set on a thread, its allocations that fit a large block share large blocks: upload pages (<see cref="CommandList.SharedPages"/>).</summary>
	[ThreadStatic] internal static bool InLargeBlocks;

	static GpuException NoRoom() => new( "vkAllocateMemory (no room in the blocks there are)", VkResult.ErrorFragmentedPool );

	// CMemoryManagerVulkan gives targets first claim on VRAM, ahead of buffers and replaceable texture data.
	internal static float PriorityFor( bool image, bool target, bool content ) => !image ? 0.5f : target ? 1f : content ? 0f : 0.5f;

	Allocation Allocate( in VkMemoryRequirements requirements, bool image, bool target, int type, bool content, bool refusable, bool fallback )
	{
		var size = requirements.size;
		var alignment = Math.Max( requirements.alignment, 1 );
		var ownAbove = OwnAbove( target, content );
		if ( ExistingBlocksOnly && (fallback || (!image && OwnsBuffer( size, content )) || size > ownAbove) ) throw NoRoom();
		ownAllocation = OwnsAllocation( size, image, target, content );

		if ( !image && (OwnAllocation || OwnsBuffer( size, content )) ) return OwnBuffer( type, size, alignment, content, refusable, fallback, ahead: content || OwnAllocation );

		var priority = Owner?.MemoryPriority == true && (properties.Type( type ).propertyFlags & Vk.MemoryDeviceLocal) != 0
			? PriorityFor( image, target, content ) : 0.5f;
		if ( size > ownAbove )
		{
			if ( image && !fallback && ReuseImageAllocations )
			{
				lock ( allocationLock )
				{
					if ( SpareImageAllocation( type, size, priority ) is { } kept )
					{
						Unspare( kept );
						if ( kept.Priority != priority )
						{
							vk.vkSetDeviceMemoryPriorityEXT( vk.Device, kept.Memory, priority );
							kept.Priority = priority;
						}
						kept.Content = content;
						kept.TryAllocate( size, alignment, out var keptOffset, out var keptNode );
						Allocations++;
						ImageAllocationsReused++;
						CountUsed( type, (long)size );
						return new Allocation( kept, keptOffset, size, keptNode );
					}
				}
			}

			var dedicated = NewBlock( type, size, image, content, refusable, AllocationTrace.Dedicated, priority: priority );
			dedicated.Dedicated = true;
			dedicated.Fallback = fallback;
			dedicated.TryAllocate( size, alignment, out var dedicatedOffset, out var dedicatedNode );
			lock ( allocationLock )
			{
				Allocations++;
				Add( dedicated );
				CountUsed( type, (long)size );
			}

			return new Allocation( dedicated, dedicatedOffset, size, dedicatedNode );
		}

		var large = size > blockSize / 4 || (InLargeBlocks && size <= LargeBlockSize / 4);
		var key = new BlockKey( type, image, large, content, fallback, priority );
		ulong freshSize;
		lock ( allocationLock )
		{
			Allocations++;
			while ( true )
			{
				if ( TryShared( key, size, alignment ) is { } shared ) return shared;

				// Wait only for another synchronous allocation of this kind. Waiting on queued allocations can starve the worker pool.
				if ( ExistingBlocksOnly || !OneNewBlock || !makingNow.Contains( key ) ) break;
				System.Threading.Monitor.Wait( allocationLock, 50 );
			}

			// A full geometry page starts at offset zero in its new block, already aligned.
			var fits = content && !image ? size : size + alignment;
			freshSize = large ? LargeBlockSize : NextBlockSize( key, fits, image && !content ? AlignUp( size, alignment ) : 0 );
			if ( !ExistingBlocksOnly ) makingNow.Add( key );
		}

		try
		{
			return AllocateInNewBlock( size, alignment, key, refusable, freshSize );
		}
		finally
		{
			if ( !ExistingBlocksOnly )
			{
				lock ( allocationLock )
				{
					makingNow.Remove( key );
					System.Threading.Monitor.PulseAll( allocationLock );
				}
			}
		}
	}

	/// <summary>Whether one new shared block of a kind is made at a time (on); <c>BOREALIS_ONE_NEW_BLOCK=0</c> turns it off, for comparisons.</summary>
	public static bool OneNewBlock { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_ONE_NEW_BLOCK" ) != "0";

	// Kinds a thread is making a shared block of now
	readonly HashSet<BlockKey> makingNow = new();

	/// <summary>
	/// The result a move out of a block being drained gets while the one block it may make is still being made on a worker
	/// (<see cref="MakeDrainBlock"/>): put the move off and try it again, rather than give the block up.
	/// </summary>
	internal const VkResult DrainBlockComing = VkResult.NotReady;

	static GpuException NotYet() => new( "vkAllocateMemory (the block a drain makes is being made)", DrainBlockComing );

	/// <summary>
	/// Allocates a drain's destination block on a worker so the move can retry without blocking the frame thread.
	/// Device allocators use <see cref="DrainBlocksAheadDefault"/>. Standalone allocators allocate synchronously by default.
	/// </summary>
	public bool MakeDrainBlocksAhead { get; init; }

	/// <summary><see cref="MakeDrainBlocksAhead"/> for a device's allocator: on, or off with <c>BOREALIS_DRAIN_BLOCKS_AHEAD=0</c>, for comparisons.</summary>
	public static bool DrainBlocksAheadDefault { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_DRAIN_BLOCKS_AHEAD" ) != "0";

	Allocation AllocateInNewBlock( ulong size, ulong alignment, BlockKey key, bool refusable, ulong freshSize )
	{
		if ( ExistingBlocksOnly )
		{
			// A move out of a large block being drained may make one smaller block, when that was what made draining it worth it
			lock ( allocationLock )
			{
				if ( !kinds.TryGetValue( key, out var draining ) || draining.Draining is null || !draining.DrainMayMake || draining.DrainMade || size > draining.DrainMakes ) throw NoRoom();
				if ( MakeDrainBlocksAhead && !disposed )
				{
					if ( !draining.DrainMaking )
					{
						draining.DrainMaking = true;
						MakeDrainBlock( key, draining.Draining, draining.DrainMakes, AllocationTrace.Resource );
					}

					throw NotYet();
				}

				draining.DrainMade = true;
				freshSize = draining.DrainMakes;
			}
		}

		// Driver allocation needs no external lock. Recheck for space under the lock because another thread may have added a block.
		var fresh = NewSharedBlock( key, freshSize, refusable );
		lock ( allocationLock )
		{
			Add( fresh );
			if ( ExistingBlocksOnly ) movesInto = fresh;
			if ( TryShared( key, size, alignment ) is { } placed ) return placed;
			throw new GpuException( "A new memory block couldn't fit an allocation" );
		}
	}

	/// <summary>
	/// Make the one block the drain of <paramref name="drained"/> may make on a worker; once made, moves out of it fill it
	/// (<see cref="movesInto"/>). If the drain has ended meanwhile it's kept as a spare like any empty block. Under the lock.
	/// </summary>
	void MakeDrainBlock( BlockKey kind, MemoryBlock drained, ulong size, string name )
	{
		DrainBlocksAhead++;
		drainBlocksMaking++;
		System.Threading.ThreadPool.UnsafeQueueUserWorkItem( static state =>
		{
			var (allocator, kind, drained, size, name) = state;
			MemoryBlock block = null;
			try
			{
				block = allocator.NewSharedBlock( kind, size, refusable: true, ahead: true, name );
			}
			catch ( GpuException )
			{
				// Out of memory: the next move finds the drain has made its block, and gives the drained one up
			}

			lock ( allocator.allocationLock )
			{
				allocator.drainBlocksMaking--;
				var current = allocator.kinds[kind];
				var same = current.Draining == drained;
				current.DrainMaking = false;
				if ( same ) current.DrainMade = true;

				if ( block is null ) return;
				if ( allocator.disposed )
				{
					allocator.FreeBlock( block, counted: false );
					return;
				}

				// Not a load's block: the next drain waits for no quiet after it (Add)
				allocator.Add( block, drainMade: true );
				if ( same ) allocator.movesInto = block;
			}
		}, (this, kind, drained, size, name), preferLocal: false );
	}

	/// <summary>Blocks a drain made on a worker (<see cref="MakeDrainBlocksAhead"/>) so far.</summary>
	public long DrainBlocksAhead { get; private set; }

	// Drains' blocks being made on a worker now
	int drainBlocksMaking;

	/// <summary>
	/// After taking room in <paramref name="taken"/>: when no empty block of its kind is left, make one on a worker (one at a
	/// time per kind). Under the lock.
	/// </summary>
	void MakeAhead( MemoryBlock taken )
	{
		if ( !MakeBlocksAhead || !BlocksAhead || disposed || ExistingBlocksOnly ) return;
		var kind = new BlockKey( taken );
		// A kind that hasn't grown lately took a spare for a burst: making another would only be freed when the burst ends
		if ( makingAhead.Contains( kind ) || KindOf( taken ).Spares > 0 || Quiet( KindOf( taken ) ) || OverBudget( HeapOf( taken ) ) ) return;

		makingAhead.Add( kind );
		var size = kind.Large ? LargeBlockSize : NextBlockSize( kind, 0, KindOf( taken ).Unit );
		System.Threading.ThreadPool.UnsafeQueueUserWorkItem( static state =>
		{
			var (allocator, kind, size, name) = state;
			MemoryBlock block = null;
			try
			{
				block = allocator.NewSharedBlock( kind, size, refusable: true, ahead: true, name );
			}
			catch ( GpuException )
			{
				// Out of memory ahead: the allocation that needs it reports it
			}

			lock ( allocator.allocationLock )
			{
				allocator.makingAhead.Remove( kind );
				if ( block is null ) return;
				if ( allocator.disposed )
				{
					allocator.FreeBlock( block, counted: false );
					return;
				}

				allocator.Add( block );
			}
		}, (this, kind, size, AllocationTrace.Resource), preferLocal: false );
	}

	/// <summary>
	/// Whether a kind's small blocks start small and grow (on): its first is <see cref="FirstBlockSize"/>
	/// (<see cref="FirstReadbackBlockSize"/> for readback memory) and each new one twice its largest, up to
	/// <see cref="BlockSize"/>, so a kind with a little in it (readback buffers, a menu's content) doesn't hold a whole
	/// block. Off makes every small block <see cref="BlockSize"/>, for tests of block placement.
	/// </summary>
	public bool GrowBlocks { get; init; } = true;

	/// <summary>Growth limit for shared upload and geometry pages. Content buffers can't be relocated out of a part-used block.</summary>
	public const ulong PageBlockSize = 4ul << 20;

	/// <summary>The first small block of a kind (<see cref="GrowBlocks"/>).</summary>
	public const ulong FirstBlockSize = 2ul << 20, FirstReadbackBlockSize = 1ul << 20;

	/// <summary>
	/// The size of a kind's next small block: twice its largest, from the first size, up to <see cref="BlockSize"/>, and at
	/// least <paramref name="fits"/>; with a <paramref name="unit"/> (<see cref="Kind.Unit"/>), cut to a whole number of
	/// them (<see cref="WholeUnits"/>). Under the lock; allocates nothing.
	/// </summary>
	ulong NextBlockSize( BlockKey key, ulong fits, ulong unit )
	{
		var next = GrownBlockSize( key, fits );
		return GrowBlocks && WholeUnits && unit >= blockSize / 64 && unit <= next ? next / unit * unit : next;
	}

	/// <summary>
	/// Rounds eligible non-content image block sizes down to a multiple of the current request's aligned size.
	/// Blocks allocated ahead of time use the aligned size of the last allocation that took an empty block of that kind.
	/// </summary>
	public static bool WholeUnits { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_WHOLE_UNITS" ) != "0";

	static ulong AlignUp( ulong size, ulong alignment ) => (size + alignment - 1) / alignment * alignment;

	ulong GrownBlockSize( BlockKey key, ulong fits )
	{
		if ( !GrowBlocks ) return blockSize;
		ulong largest = 0;
		if ( kinds.TryGetValue( key, out var kind ) )
		{
			foreach ( var block in kind.Blocks ) largest = Math.Max( largest, block.Size );
		}

		var flags = properties.Type( key.Type ).propertyFlags;
		var readback = (flags & Vk.MemoryHostCached) != 0 && (flags & Vk.MemoryDeviceLocal) == 0;
		var most = !key.Images && key.Content ? PageBlockSize : blockSize;
		var next = largest == 0 ? (readback ? FirstReadbackBlockSize : FirstBlockSize) : Math.Min( largest * 2, most );
		while ( next < fits && next < most ) next *= 2;
		return Math.Max( Math.Min( next, most ), Math.Min( fits, blockSize ) );
	}

	/// <summary>Buffer size threshold for dedicated allocations (<see cref="OwnBuffer"/>).</summary>
	public ulong OwnBufferSize => blockSize / 4;

	/// <summary>
	/// At the threshold, non-content buffers can also get dedicated allocations. Upload pages requesting
	/// <see cref="InLargeBlocks"/> still share at that size.
	/// </summary>
	bool OwnsBuffer( ulong size, bool content ) => size > OwnBufferSize ? content || OwnBigBuffers : size == OwnBufferSize && !content && OwnBigBuffers && !InLargeBlocks;

	/// <summary>
	/// Whether non-content buffers over <see cref="OwnBufferSize"/> get dedicated allocations, as content buffers do.
	/// Set <c>BOREALIS_SHARED_BIG_BUFFERS=1</c> to share non-content buffers.
	/// </summary>
	public static bool OwnBigBuffers { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_SHARED_BIG_BUFFERS" ) != "1";

	// Own buffer sizes with spares being made ahead (how many), and how often each size has been taken
	readonly Dictionary<(int Type, ulong Size), int> makingPagesAhead = new();
	readonly Dictionary<(int Type, ulong Size), int> pageTakes = new();

	/// <summary>Number of spares to prepare when a recurring page size has no spare ready.</summary>
	public const int PagesAheadInBurst = 3;

	/// <summary>
	/// Reuses a spare dedicated buffer of the same size and type (or, but for <paramref name="ahead"/>, the smallest a little
	/// bigger: <see cref="BufferSpareSlack"/>), or allocates one.
	/// With <paramref name="ahead"/>, repeated requests for upload or geometry pages trigger worker allocations.
	/// </summary>
	Allocation OwnBuffer( int type, ulong size, ulong alignment, bool content, bool refusable, bool fallback, bool ahead )
	{
		lock ( allocationLock )
		{
			Allocations++;
			if ( SpareBuffer( type, size, fallback, exact: ahead ) is { } block )
			{
				Unspare( block );
				block.Content = content;
				block.TryAllocate( size, alignment, out var spareOffset, out var spareNode );
				CountUsed( type, (long)size );
				if ( !fallback && ahead ) PageTaken( type, size, ready: true );
				return new Allocation( block, spareOffset, size, spareNode );
			}
		}

		var page = NewBlock( type, size, image: false, content, refusable, AllocationTrace.Dedicated );
		page.Dedicated = true;
		page.Reusable = true;
		page.Fallback = fallback;
		page.TryAllocate( size, alignment, out var offset, out var node );
		lock ( allocationLock )
		{
			Add( page );
			CountUsed( type, (long)size );
			if ( !fallback && ahead ) PageTaken( type, size, ready: false );
		}

		return new Allocation( page, offset, size, node );
	}

	/// <summary>
	/// A page of <paramref name="size"/> was taken (a spare <paramref name="ready"/>, or the driver's): once the size has been
	/// taken before, make spares of it ahead, one or <see cref="PagesAheadInBurst"/> with those already kept or being made.
	/// Under the lock.
	/// </summary>
	void PageTaken( int type, ulong size, bool ready )
	{
		var key = (type, size);
		var takes = pageTakes.GetValueOrDefault( key ) + 1;
		pageTakes[key] = takes;
		if ( takes < 2 || !MakeBlocksAhead || !BlocksAhead || disposed || OverBudget( (int)properties.Type( type ).heapIndex ) ) return;

		var wanted = ready ? 1 : PagesAheadInBurst;
		for ( var have = SparePages( type, size ) + makingPagesAhead.GetValueOrDefault( key ); have < wanted; have++ )
		{
			makingPagesAhead[key] = makingPagesAhead.GetValueOrDefault( key ) + 1;
			MakePageAhead( type, size );
		}
	}

	/// <summary>Make an empty own buffer allocation of <paramref name="size"/> on a worker and keep it as a spare.</summary>
	void MakePageAhead( int type, ulong size )
	{
		System.Threading.ThreadPool.UnsafeQueueUserWorkItem( static state =>
		{
			var (allocator, type, size, name) = state;
			MemoryBlock block = null;
			try
			{
				block = allocator.NewBlock( type, size, image: false, content: false, refusable: true, AllocationTrace.Dedicated | AllocationTrace.Ahead, name );
				block.Dedicated = true;
				block.Reusable = true;
			}
			catch ( GpuException )
			{
				// Out of memory ahead: the allocation that needs it reports it
			}

			lock ( allocator.allocationLock )
			{
				var making = allocator.makingPagesAhead[(type, size)] - 1;
				if ( making > 0 ) allocator.makingPagesAhead[(type, size)] = making;
				else allocator.makingPagesAhead.Remove( (type, size) );
				if ( block is null ) return;
				if ( allocator.disposed )
				{
					allocator.FreeBlock( block, counted: false );
					return;
				}

				allocator.Add( block );
			}
		}, (this, type, size, AllocationTrace.Resource), preferLocal: false );
	}

	/// <summary>How much bigger than a buffer a spare own allocation it takes may be: a sixteenth. Pages (<c>ahead</c>) take their exact size only.</summary>
	const ulong BufferSpareSlack = 16;

	/// <summary>Own buffer spares from <see cref="LargeSpareSize"/> up are kept only up to <see cref="LargeSpareBytes"/> in all, the oldest going first.</summary>
	public const ulong LargeSpareSize = 32ul << 20, LargeSpareBytes = 256ul << 20;

	// Bytes of large own buffer spares kept (LargeSpare)
	ulong largeSpareBytes;

	static bool LargeSpare( MemoryBlock block ) => block.Dedicated && block.Reusable && !block.Images && block.Size >= LargeSpareSize;

	/// <summary>
	/// The smallest empty own buffer allocation of <paramref name="type"/> that holds <paramref name="size"/>: of exactly that
	/// size, or with up to <see cref="BufferSpareSlack"/> over unless <paramref name="exact"/>; under the lock.
	/// </summary>
	MemoryBlock SpareBuffer( int type, ulong size, bool fallback, bool exact )
	{
		MemoryBlock best = null;
		foreach ( var block in spares )
		{
			if ( !block.Dedicated || !block.Reusable || block.Used != 0 || block.Size < size || block.TypeIndex != type || block.Images || block.Fallback != fallback ) continue;
			if ( block.Size != size && (exact || block.Size - size > size / BufferSpareSlack) ) continue;
			if ( best is not null && block.Size >= best.Size ) continue;
			best = block;
			if ( block.Size == size ) break;
		}

		return best;
	}

	/// <summary>
	/// Makes room for <paramref name="block"/>, which just emptied, among the large spares: frees the oldest until it fits
	/// <see cref="LargeSpareBytes"/>, or says it can't be kept. Under the lock.
	/// </summary>
	bool FitsLargeSpares( MemoryBlock block )
	{
		if ( !LargeSpare( block ) || block.Spare ) return true;
		if ( block.Size > LargeSpareBytes ) return false;
		for ( int i = 0; i < spares.Count && largeSpareBytes + block.Size > LargeSpareBytes; )
		{
			var old = spares[i];
			if ( !LargeSpare( old ) ) i++;
			else
			{
				Remove( old );
				FreeBlock( old );
			}
		}

		return true;
	}

	/// <summary>Empty own buffer allocations of <paramref name="size"/> kept, but for <paramref name="except"/>; under the lock.</summary>
	int SparePages( int type, ulong size, bool fallback = false, MemoryBlock except = null )
	{
		var count = 0;
		foreach ( var block in spares )
		{
			if ( block != except && block.Dedicated && block.Reusable && block.Used == 0 && block.Size == size && block.TypeIndex == type && !block.Images && block.Fallback == fallback ) count++;
		}

		return count;
	}

	/// <summary>
	/// Caches dedicated image allocations for reuse during texture streaming, up to <see cref="ImageSparesPerSize"/> per size
	/// and <see cref="ImageSpareBytes"/> overall. Device allocators use <see cref="ImageAllocationReuse"/>.
	/// </summary>
	public bool ReuseImageAllocations { get; init; }

	/// <summary><see cref="ReuseImageAllocations"/> for a device's allocator: on, or off with <c>BOREALIS_REUSE_IMAGE_ALLOCATIONS=0</c>, for comparisons.</summary>
	public static bool ImageAllocationReuse { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_REUSE_IMAGE_ALLOCATIONS" ) != "0";

	/// <summary>Spare image allocations kept of one size, and bytes of them in all (<see cref="ReuseImageAllocations"/>).</summary>
	public const int ImageSparesPerSize = 4;

	/// <inheritdoc cref="ImageSparesPerSize"/>
	public const ulong ImageSpareBytes = 256ul << 20;

	/// <summary>How much bigger than an image a spare allocation it takes may be: a sixteenth.</summary>
	const ulong ImageSpareSlack = 16;

	/// <summary>Image allocations that took a spare (<see cref="ReuseImageAllocations"/>) so far.</summary>
	public long ImageAllocationsReused { get; private set; }

	// Bytes of image allocations kept as spares
	ulong imageSpareBytes;

	/// <summary>The smallest spare image allocation of <paramref name="type"/> that holds <paramref name="size"/> with at most <see cref="ImageSpareSlack"/> over; under the lock.</summary>
	MemoryBlock SpareImageAllocation( int type, ulong size, float priority )
	{
		MemoryBlock best = null;
		foreach ( var block in spares )
		{
			if ( !block.Dedicated || !block.Images || block.Fallback || block.Used != 0 || block.TypeIndex != type ) continue;
			if ( block.Priority != priority && (Owner?.PageableMemory != true || vk.vkSetDeviceMemoryPriorityEXT == null) ) continue;
			if ( block.Size < size || block.Size - size > size / ImageSpareSlack || (best is not null && block.Size >= best.Size) ) continue;
			best = block;
		}

		return best;
	}

	/// <summary>Whether an image's own allocation that emptied is kept as a spare (<see cref="ReuseImageAllocations"/>); under the lock.</summary>
	bool KeepsImageSpare( MemoryBlock block )
	{
		if ( !ReuseImageAllocations || block.Fallback || disposed || imageSpareBytes + block.Size > ImageSpareBytes ) return false;
		var same = 0;
		foreach ( var spare in spares )
		{
			if ( spare.Dedicated && spare.Images && spare.Size == block.Size && spare.TypeIndex == block.TypeIndex && ++same >= ImageSparesPerSize ) return false;
		}

		return true;
	}

	/// <summary>Room in the fullest shared block of its kind with room, so the emptier ones drain; under the lock.</summary>
	Allocation? TryShared( BlockKey key, ulong size, ulong alignment )
	{
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		try
		{
			return FindShared( key, size, alignment );
		}
		finally
		{
			SharedLookups++;
			SharedLookupTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start;
		}
	}

	/// <summary>Shared-block lookups (<see cref="TryShared"/>) so far, and the <see cref="System.Diagnostics.Stopwatch"/> ticks they took under the lock.</summary>
	public long SharedLookups { get; private set; }

	/// <inheritdoc cref="SharedLookups"/>
	public long SharedLookupTicks { get; private set; }

	/// <summary>Frees so far, and the <see cref="System.Diagnostics.Stopwatch"/> ticks their blocks took to give the range back.</summary>
	public long Releases { get; private set; }

	/// <inheritdoc cref="Releases"/>
	public long ReleaseTicks { get; private set; }

	Allocation? FindShared( BlockKey key, ulong size, ulong alignment )
	{
		if ( !kinds.TryGetValue( key, out var kind ) ) return null;

		// A move out of a draining block never fills an empty one: that block would only be the next to drain. But for the
		// one block the drain may make, when an empty one of that size is kept as a spare (one drained just before)
		var spareMayTake = ExistingBlocksOnly && kind.Draining is not null && kind.DrainMayMake && !kind.DrainMade;
		MemoryBlock best = null;
		foreach ( var block in kind.Blocks )
		{
			if ( block.Draining || (best is not null && block.Used <= best.Used) ) continue;
			if ( ExistingBlocksOnly && block.Used == 0 && block != movesInto && !(spareMayTake && block.Size == kind.DrainMakes) ) continue;
			if ( block.Fits( size, alignment ) ) best = block;
		}

		if ( ExistingBlocksOnly && best is { Used: 0 } && best != movesInto )
		{
			kind.DrainMade = true;
			movesInto = best;
		}

		var empty = best is not null && best.Used == 0;
		if ( empty ) Unspare( best );
		if ( best is null || !best.TryAllocate( size, alignment, out var offset, out var node ) ) return null;
		CountUsed( key.Type, (long)size );
		if ( empty && key.Images && !key.Content ) kind.Unit = AlignUp( size, alignment );

		// Replenish a spare only when an allocation takes an empty block, so trimming a spare can reclaim memory.
		if ( empty ) MakeAhead( best );
		return new Allocation( best, offset, size, node );
	}

	public void Free( in Allocation allocation )
	{
		if ( allocation.Block is null ) return;

		lock ( allocationLock )
		{
			var block = allocation.Block;
			var start = System.Diagnostics.Stopwatch.GetTimestamp();
			var category = block.Release( allocation.Node );
			if ( category != MemoryCategory.Unclassified ) categoryBytes[HeapOf( block )][(int)category] -= (long)allocation.Size;
			ReleaseTicks += System.Diagnostics.Stopwatch.GetTimestamp() - start;
			Releases++;
			CountUsed( block.TypeIndex, -(long)allocation.Size );
			if ( block.Fallback ) SystemFallbackBytes -= (long)allocation.Size;

			// Dedicated blocks go at once, but for big buffers' of each size and a few images' kept as spares for a while (Trim);
			// shared ones once empty, keeping a spare or two per kind for a while
			var relaxed = Relaxed( HeapOf( block ), block.Size );
			if ( block.Dedicated && block.Reusable && SparePages( block.TypeIndex, block.Size, block.Fallback, block ) + (relaxed && !block.Fallback ? makingPagesAhead.GetValueOrDefault( (block.TypeIndex, block.Size) ) : 0) < (relaxed ? RelaxedOwnSpares : 1) && FitsLargeSpares( block ) ) KeepSpare( block );
			else if ( block.Dedicated && block.Images && block.Used == 0 && KeepsImageSpare( block ) ) KeepSpare( block );
			else if ( block.Dedicated || (block.Used == 0 && KindOf( block ).Spares - (block.Spare ? 1 : 0) >= (relaxed ? RelaxedSharedSpares : 1)) )
			{
				Remove( block );
				FreeBlock( block );
			}
			else if ( block.Used == 0 ) KeepSpare( block );
		}
	}

	/// <summary>Maximum expired spares to free per trim. Drivers can serialize worker frees with presentation and allocation.</summary>
	public int SparesFreedPerTrim { get; init; } = int.MaxValue;

	/// <summary><see cref="SparesFreedPerTrim"/> for a device's allocator.</summary>
	public const int DeviceSparesFreedPerTrim = 2;

	long endRelaxedBefore;

	/// <summary>Use the normal idle timeout for blocks already empty, even on heaps with room to spare.</summary>
	internal void EndRelaxedRetention()
	{
		lock ( allocationLock ) endRelaxedBefore = System.Diagnostics.Stopwatch.GetTimestamp();
	}

	/// <summary>
	/// Move on to <paramref name="newFrame"/>: free the empty blocks kept as spares for <see cref="SpareFrames"/> frames, up
	/// to <see cref="SparesFreedPerTrim"/>. Once per frame; allocates nothing.
	/// </summary>
	public void Trim( ulong newFrame )
	{
		lock ( allocationLock )
		{
			frame = newFrame;
			UpdatePressure();
			if ( FreeingUnderPressure() ) ReleasePaced();
			else PaceReleases();
			var freed = 0;
			for ( int i = 0; i < spares.Count && freed < SparesFreedPerTrim; )
			{
				var block = spares[i];
				var heap = HeapOf( block );
				var seconds = block.EmptySinceTicks > endRelaxedBefore && Relaxed( heap ) ? RelaxedSpareSeconds : SpareSeconds;
				if ( !OverBudget( heap ) && (frame - block.EmptySince < SpareFrames || (seconds > 0 && System.Diagnostics.Stopwatch.GetElapsedTime( block.EmptySinceTicks ).TotalSeconds < seconds)) )
				{
					i++;
					continue;
				}

				Remove( block );
				FreeBlock( block );
				freed++;
			}

			if ( Defragment && frame % DrainCheckFrames == 0 ) ChooseDraining();
		}
	}

	/// <summary>
	/// Enables draining after a kind has gone both <see cref="QuietFrames"/> and <see cref="QuietSeconds"/> without a new shared block.
	/// The texture streamer moves content images out of the selected block while new allocations skip it.
	/// </summary>
	public bool Defragment { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_DEFRAGMENT" ) != "0";

	/// <summary>How full a content block may be to be drained into the room its kind has.</summary>
	public const double DrainBelow = 0.5;

	/// <summary>
	/// Allows compaction of content image blocks above <see cref="DrainBelow"/> occupancy when the kind has at least
	/// one and a quarter blocks free in total. Subsequent drains can fill the new destination block.
	/// </summary>
	public bool CompactContent { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_COMPACT_CONTENT" ) != "0";

	/// <summary>
	/// How full a block that isn't content may be to be drained: any, as long as the kind's other blocks have room for what
	/// it holds and a block's worth is free in all. A move costs a copy and one wait for the GPU between frames, not a
	/// texture's rebuild, and what these blocks hold (cube captures, targets, tables) leaves them part-used, not near empty.
	/// </summary>
	public const double MoveBelow = 1.0;

	/// <summary>Minimum size of a new destination block for a large-block drain (<see cref="SmallerBlockFor"/>).</summary>
	public const ulong DrainBlockSize = 32ul << 20;

	/// <summary>Frames a block is drained for before it's left as it is (what's left in it can't move), and not tried again for <see cref="DrainRetryFrames"/>.</summary>
	public const ulong DrainFrames = 900, DrainRetryFrames = 3600;

	const ulong DrainCheckFrames = 30;

	/// <summary>Blocks drained so far: begun, emptied, and given up on.</summary>
	public long DrainsBegun { get; private set; }

	/// <inheritdoc cref="DrainsBegun"/>
	public long DrainsEmptied { get; private set; }

	/// <inheritdoc cref="DrainsBegun"/>
	public long DrainsAbandoned { get; private set; }

	/// <summary>Frames without a new block before blocks are drained: while a map loads, blocks fill and empty by themselves.</summary>
	public const ulong QuietFrames = 120;

	/// <summary>Seconds without a new block of a kind before its blocks are drained, as well as <see cref="QuietFrames"/>.</summary>
	public double QuietSeconds { get; set; } = 2;


	// Whether a kind has gone QuietFrames and QuietSeconds without a new shared block
	bool Quiet( Kind kind ) => frame - kind.LastNewBlock >= QuietFrames && System.Diagnostics.Stopwatch.GetElapsedTime( kind.LastNewBlockTicks ).TotalSeconds >= QuietSeconds;

	// Under the lock; allocates nothing
	void ChooseDraining()
	{
		var mayBegin = DrainMayBegin();
		foreach ( var (key, kind) in kinds )
		{
			if ( kind.Draining is { } draining )
			{
				if ( frame - draining.DrainFrame < DrainFrames ) continue;

				// What's left can't move (textures that don't stream): leave it, and try it again much later
				StopDrain( draining );
				draining.DrainFrame = frame + DrainRetryFrames;
				DrainsAbandoned++;
				continue;
			}

			if ( !mayBegin ) continue;

			// Track activity per kind so frequent upload allocations do not delay unrelated drains.
			if ( !Quiet( kind ) || !Movable( key.Type, key.Images, key.Content ) || key.Fallback || kind.Blocks.Count == 0 ) continue;

			ulong free = 0;
			foreach ( var block in kind.Blocks )
			{
				if ( block.Used != 0 ) free += block.Size - block.Used;
			}

			MemoryBlock emptiest = null;
			var emptiestPacks = true;
			var emptiestCompacts = false;
			foreach ( var block in kind.Blocks )
			{
				if ( block.Used == 0 || block.Pinned || block.NoRoom || frame < block.DrainFrame ) continue;
				if ( emptiest is not null && emptiestPacks && block.Used >= emptiest.Used ) continue;

				// A content block over half full is compacted (CompactContent) once its kind has a block and a quarter free. The
				// block the moves before made is what the next drains fill, not drained itself while that goes on
				var compacting = key.Content && CompactContent && free >= block.Size + block.Size / 4;
				var compacts = key.Content && block.Used > block.Size * DrainBelow;
				if ( (compacts && !compacting) || (compacting && block == movesInto) ) continue;
				if ( !key.Content && block.Used > block.Size * MoveBelow ) continue;

				// What the device moves is made again at once, all of it or none: only a block whose contents would pack into the
				// others' room (making the copies to find out costs the frame a driver call per resource), or into one smaller
				// block of their own. One that packs is taken before one that needs a block made, then the emptiest
				var packs = (key.Content && !compacts) || (!key.Content && PacksElsewhere( kind, block ));
				if ( !packs && !compacts && SmallerBlockFor( block, 0 ) == 0 ) continue;
				if ( emptiest is not null && (packs == emptiestPacks ? block.Used >= emptiest.Used : !packs) ) continue;
				emptiest = block;
				emptiestPacks = packs;
				emptiestCompacts = compacts;
			}

			// None: the part-used block with the most to give back may drain into one block the size of what it holds (TailDrain)
			if ( emptiest is null )
			{
				if ( TailFor( kind ) is not { } tail ) continue;
				kind.DrainMayMake = true;
				kind.DrainMakes = TailBlockFor( tail );
				kind.DrainMade = false;
				StartDrain( kind, tail );
				TailDrains++;
				mayBegin = DrainMayBegin();
				continue;
			}

			// Prefer existing space. If the allocations cannot pack there, check the allowed destination block size.
			var elsewhere = free - (emptiest.Size - emptiest.Used);
			var mayMake = false;
			if ( !emptiestPacks || elsewhere < emptiest.Used || free < emptiest.Size )
			{
				var makes = emptiestCompacts ? emptiest.Size : SmallerBlockFor( emptiest, emptiestPacks ? elsewhere : 0 );
				if ( makes == 0 ) continue;
				mayMake = true;
				kind.DrainMakes = makes;
			}

			kind.DrainMayMake = mayMake;
			kind.DrainMade = false;
			StartDrain( kind, emptiest );
			mayBegin = DrainMayBegin();
		}
	}

	/// <summary>
	/// The one block a drain of <paramref name="block"/> may make, when the room elsewhere in its kind
	/// (<paramref name="elsewhere"/>) isn't enough: the smallest that holds what doesn't fit there with a quarter to spare,
	/// from <see cref="DrainBlockSize"/> for a large block and <see cref="FirstBlockSize"/> for a small one, and at most half
	/// the block, so draining it gives back at least as much as it makes; 0 for none. Allocates nothing.
	/// </summary>
	ulong SmallerBlockFor( MemoryBlock block, ulong elsewhere )
	{
		for ( var makes = block.Large ? DrainBlockSize : FirstBlockSize; makes <= block.Size / 2; makes *= 2 )
		{
			if ( (elsewhere + makes) * 4 >= block.Used * 5 ) return makes;
		}

		return 0;
	}

	/// <summary>
	/// Allows a partially occupied small block to drain into a new block sized for its contents.
	/// The drain must reclaim at least <see cref="TailGain"/> and at least an eighth of the original block.
	/// </summary>
	public bool TailDrain { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_TAIL_DRAIN" ) != "0";

	/// <summary>The least a drain into a block the size of what it holds (<see cref="TailDrain"/>) gives back, and the size its block is rounded up to.</summary>
	public const ulong TailGain = 2ul << 20, TailRounding = 1ul << 20;

	/// <summary>Drains into a block the size of what the drained one held (<see cref="TailDrain"/>) so far.</summary>
	public long TailDrains { get; private set; }

	/// <summary>
	/// The size of the block a drain of <paramref name="block"/> into one of its own size makes (<see cref="TailDrain"/>):
	/// what it holds and a sixteenth for alignment, rounded up to <see cref="TailRounding"/>; 0 when that doesn't give back
	/// <see cref="TailGain"/> and an eighth of the block, or for a large block. Allocates nothing.
	/// </summary>
	ulong TailBlockFor( MemoryBlock block )
	{
		if ( !TailDrain || block.Large || block.Dedicated || block.Used == 0 ) return 0;
		var makes = (block.Used + block.Used / 16 + TailRounding - 1) & ~(TailRounding - 1);
		return makes + Math.Max( TailGain, block.Size / 8 ) <= block.Size ? makes : 0;
	}

	/// <summary>The part-used block of a kind whose drain into one of its own size gives back most (<see cref="TailBlockFor"/>), or null; under the lock.</summary>
	MemoryBlock TailFor( Kind kind )
	{
		MemoryBlock tail = null;
		ulong most = 0;
		foreach ( var block in kind.Blocks )
		{
			if ( block.Used == 0 || block.Pinned || block.Draining || block == movesInto || frame < block.DrainFrame ) continue;
			var makes = TailBlockFor( block );
			if ( makes == 0 || block.Size - makes <= most ) continue;
			tail = block;
			most = block.Size - makes;
		}

		return tail;
	}

	readonly List<ulong> packSizes = new();
	readonly List<(ulong Offset, ulong Size)> packRanges = new();

	/// <summary>
	/// Whether what <paramref name="candidate"/> holds would fit in the free room of its kind's other part-used blocks,
	/// largest first, each at the first range that holds it at a cautious alignment (64 KiB for images of that size or
	/// more, 4 KiB for smaller ones, 256 bytes for buffers). A guess the copies then prove; under the lock, allocates nothing
	/// once its scratch has room.
	/// </summary>
	bool PacksElsewhere( Kind kind, MemoryBlock candidate )
	{
		packSizes.Clear();
		packRanges.Clear();
		candidate.CollectSizes( packSizes );
		foreach ( var block in kind.Blocks )
		{
			if ( block != candidate && !block.Draining && block.Used != 0 ) block.CollectFree( packRanges );
		}

		packSizes.Sort();
		for ( int i = packSizes.Count - 1; i >= 0; i-- )
		{
			var size = packSizes[i];
			var alignment = !candidate.Images ? 256ul : size >= 65536 ? 65536ul : 4096ul;
			var placed = false;
			for ( int r = 0; r < packRanges.Count && !placed; r++ )
			{
				var (offset, length) = packRanges[r];
				var start = (offset + alignment - 1) & ~(alignment - 1);
				if ( start + size > offset + length ) continue;
				packRanges[r] = (start + size, offset + length - start - size);
				placed = true;
			}

			if ( !placed ) return false;
		}

		return true;
	}

	/// <summary>
	/// Whether blocks of a kind can be drained: content images (the texture streamer moves them) and, with
	/// <see cref="Relocation"/>, device buffers and images in video memory that aren't content (the device moves them in
	/// place between frames, <see cref="Device"/>'s relocation).
	/// </summary>
	bool Movable( int type, bool images, bool content )
	{
		if ( content ) return images;
		if ( !Relocation || (properties.Type( type ).propertyFlags & Vk.MemoryDeviceLocal) == 0 ) return false;
		return images ? RelocateImages : RelocateBuffers;
	}

	/// <summary>
	/// Whether blocks of device buffers and images that aren't content are drained too, by moving what's in them in place
	/// (on). <c>BOREALIS_RELOCATE=0</c> turns it off, for comparisons.
	/// </summary>
	public static bool Relocation { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_RELOCATE" ) != "0";

	/// <summary>Which of <see cref="Relocation"/>'s kinds are drained: device buffers, and images.</summary>
	public bool RelocateBuffers { get; set; } = true;

	/// <inheritdoc cref="RelocateBuffers"/>
	public bool RelocateImages { get; set; } = true;

	// Under the lock
	void StartDrain( Kind kind, MemoryBlock block )
	{
		block.Draining = true;
		block.DrainFrame = frame;
		kind.Draining = block;
		lastDrainBegan = System.Diagnostics.Stopwatch.GetTimestamp();
		Owner?.Breadcrumb( block.Content ? "drain of a content block begins, KiB used:" : "drain of a block begins, KiB used:", (long)(block.Used >> 10) );
		drainingCount++;
		if ( !block.Content ) drainingToMove++;
		DrainsBegun++;
	}

	// Under the lock: a block stops draining, emptied or not
	void StopDrain( MemoryBlock block )
	{
		block.Draining = false;
		drainingCount--;
		if ( !block.Content ) drainingToMove--;
		var kind = KindOf( block );
		if ( kind.Draining == block ) kind.Draining = null;
	}

	/// <summary>Whether a block that isn't content (which the device moves, not the streamer) is being drained.</summary>
	public bool AnyDrainingToMove => System.Threading.Volatile.Read( ref drainingToMove ) > 0;

	int drainingToMove;

	/// <summary>The blocks that aren't content being drained, into <paramref name="into"/>; allocates nothing past its room.</summary>
	internal void DrainingToMove( List<MemoryBlock> into )
	{
		lock ( allocationLock )
		{
			foreach ( var kind in kinds.Values )
			{
				if ( kind.Draining is { Content: false } block ) into.Add( block );
			}
		}
	}

	/// <summary>Every block and what's allocated in it, for diagnostics; allocates.</summary>
	internal List<MemoryMapBlock> Map()
	{
		var map = new List<MemoryMapBlock>();
		var ranges = new List<(ulong Offset, ulong Size, ulong Owner)>();
		lock ( allocationLock )
		{
			foreach ( var block in blocks )
			{
				ranges.Clear();
				block.CollectAllocated( ranges );
				ranges.Sort();

				var allocations = new MemoryMapAllocation[ranges.Count];
				var owners = new ulong[ranges.Count];
				for ( int i = 0; i < ranges.Count; i++ )
				{
					allocations[i] = new( (long)ranges[i].Offset, (long)ranges[i].Size, null, false );
					owners[i] = ranges[i].Owner;
				}

				map.Add( new MemoryMapBlock
				{
					Size = (long)block.Size,
					Used = (long)block.Used,
					LargestFree = (long)block.LargestFree,
					Images = block.Images,
					Dedicated = block.Dedicated,
					Content = block.Content,
					Fallback = block.Fallback,
					Allocations = allocations,
					Owners = owners,
				} );
			}
		}

		return map;
	}

	/// <summary>What the allocations in <paramref name="block"/> hold (<see cref="SetOwner"/>), into <paramref name="owners"/>.</summary>
	internal void CollectOwners( MemoryBlock block, List<ulong> owners )
	{
		lock ( allocationLock ) block.CollectOwners( owners );
	}

	/// <summary>Never drain the block <paramref name="allocation"/> is in: it holds something that can't move.</summary>
	public void Pin( in Allocation allocation )
	{
		if ( allocation.Block is null ) return;
		lock ( allocationLock ) allocation.Block.Pinned = true;
	}

	/// <summary>Note what <paramref name="allocation"/> holds, so moving out of a block being drained can find it.</summary>
	public void SetOwner( in Allocation allocation, ulong owner, MemoryCategory category = MemoryCategory.Unclassified )
	{
		if ( allocation.Block is null ) return;
		lock ( allocationLock )
		{
			var block = allocation.Block;
			block.SetOwner( allocation.Node, owner );
			// Swapping handles during relocation or streaming leaves the classification on the allocation.
			if ( category != MemoryCategory.Unclassified && block.Classify( allocation.Node, category ) )
				categoryBytes[HeapOf( block )][(int)category] += (long)allocation.Size;
		}
	}

	/// <summary>Stop draining <paramref name="block"/>: something in it can't move. Not tried again for <see cref="DrainRetryFrames"/>.</summary>
	internal void Abandon( MemoryBlock block )
	{
		lock ( allocationLock )
		{
			if ( !block.Draining ) return;
			StopDrain( block );
			block.DrainFrame = frame + DrainRetryFrames;
			DrainsAbandoned++;
		}
	}

	/// <summary>For tests: drain <paramref name="block"/> now, as <see cref="Trim"/> would pick it.</summary>
	internal void Drain( MemoryBlock block )
	{
		lock ( allocationLock )
		{
			var kind = KindOf( block );
			if ( block.Dedicated || block.Draining || kind.Draining is not null ) return;
			StartDrain( kind, block );
		}
	}

	/// <summary>For tests: stop draining <paramref name="block"/>.</summary>
	internal void Undrain( MemoryBlock block )
	{
		lock ( allocationLock ) EndDrain( block );
	}

	/// <summary>
	/// Stop draining the block <paramref name="allocation"/> is in, as <see cref="Trim"/> does when it hasn't emptied in
	/// <see cref="DrainFrames"/>: something in it has no room elsewhere.
	/// </summary>
	public void Abandon( in Allocation allocation )
	{
		lock ( allocationLock )
		{
			var block = allocation.Block;
			if ( block is not { Draining: true } ) return;
			var couldMake = KindOf( block ).DrainMayMake;
			StopDrain( block );

			// If existing blocks cannot fit the allocations, let the next drain check consider a new destination block.
			block.NoRoom = true;
			block.DrainFrame = frame + (couldMake ? DrainRetryFrames : DrainCheckFrames);
			DrainsAbandoned++;
		}
	}

	/// <summary>Whether any block is being drained.</summary>
	public bool AnyDraining => System.Threading.Volatile.Read( ref drainingCount ) > 0;

	/// <summary>Whether a content block (which the texture streamer moves textures out of) is being drained.</summary>
	public bool AnyDrainingContent => System.Threading.Volatile.Read( ref drainingCount ) > System.Threading.Volatile.Read( ref drainingToMove );

	int drainingCount;

	/// <summary>Whether <paramref name="allocation"/> is in a block being drained, so it should be made again elsewhere.</summary>
	public bool Draining( in Allocation allocation ) => allocation.Block is { Draining: true };

	MemoryBlock NewSharedBlock( BlockKey key, ulong size, bool refusable, bool ahead = false, string name = null )
	{
		var trace = (byte)((ahead ? AllocationTrace.Ahead : 0) | (key.Large ? AllocationTrace.Large : 0));
		var block = NewBlock( key.Type, size, key.Images, key.Content, refusable, trace, name, key.Priority );
		block.Large = key.Large;
		block.Fallback = key.Fallback;
		return block;
	}

	/// <summary>A block from the driver, not yet in <see cref="blocks"/> (<see cref="Add"/>): made without the lock.</summary>
	MemoryBlock NewBlock( int type, ulong size, bool image, bool content, bool refusable, byte trace = 0, string name = null, float priority = 0.5f )
	{
		var heap = (int)properties.Type( type ).heapIndex;
		ReserveBudget( heap, (long)size, refusable, (trace & AllocationTrace.Ahead) != 0 );
		try
		{
			return AllocateBlock( type, size, image, content, trace, name, priority );
		}
		catch
		{
			lock ( allocationLock ) heapPending[heap] -= (long)size;
			throw;
		}
	}

	MemoryBlock AllocateBlock( int type, ulong size, bool image, bool content, byte trace, string name, float priority )
	{
		System.Threading.Interlocked.Increment( ref driverAllocations );
		var info = new VkMemoryAllocateInfo
		{
			sType = VkStructureType.MemoryAllocateInfo,
			allocationSize = size,
			memoryTypeIndex = (uint)type,
		};

		// Buffers' blocks with device addresses, for the device-loss report's buffer ranges (DeviceAddresses)
		var addressFlags = new VkMemoryAllocateFlagsInfo { sType = VkStructureType.MemoryAllocateFlagsInfo, flags = Vk.MemoryAllocateDeviceAddress };
		if ( DeviceAddresses && !image ) info.pNext = &addressFlags;

		var hint = new VkMemoryPriorityAllocateInfoEXT { sType = VkStructureType.MemoryPriorityAllocateInfoExt, pNext = info.pNext, priority = priority };
		if ( Owner?.MemoryPriority == true && (properties.Type( type ).propertyFlags & Vk.MemoryDeviceLocal) != 0 ) info.pNext = &hint;

		ulong memory;
		var startFrame = frame;
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		using ( Owner is { } owner ? owner.AllocateMemoryZone() : default )
		using ( Owner is { } watched ? watched.Enter( "vkAllocateMemory" ) : default )
		{
			var result = vk.vkAllocateMemory( vk.Device, &info, null, &memory );

			// Out of memory with spares kept or blocks still waiting for the driver's free on the worker: once they're freed, again
			if ( result is VkResult.ErrorOutOfDeviceMemory or VkResult.ErrorOutOfHostMemory && ReleaseUnused() )
				result = vk.vkAllocateMemory( vk.Device, &info, null, &memory );

			result.Check( "vkAllocateMemory" );
		}

		var live = System.Threading.Interlocked.Increment( ref liveDriverAllocations );
		long peak;
		while ( live > (peak = System.Threading.Interlocked.Read( ref peakDriverAllocations )) && System.Threading.Interlocked.CompareExchange( ref peakDriverAllocations, live, peak ) != peak ) { }
		Owner?.Breadcrumb( image ? "vkAllocateMemory for images, KiB:" : "vkAllocateMemory, KiB:", (long)(size >> 10) );
		var ticks = System.Diagnostics.Stopwatch.GetTimestamp() - start;
		System.Threading.Interlocked.Add( ref driverAllocationTicks, ticks );
		long longest;
		while ( ticks > (longest = System.Threading.Interlocked.Read( ref longestDriverAllocation )) && System.Threading.Interlocked.CompareExchange( ref longestDriverAllocation, ticks, longest ) != longest ) { }

		var block = new MemoryBlock( size ) { Memory = memory, Priority = priority, TypeIndex = type, Images = image, Content = content, DeviceLocal = (properties.Type( type ).propertyFlags & Vk.MemoryDeviceLocal) != 0 };
		if ( AllocationTrace.Enabled )
		{
			block.Name = name ?? AllocationTrace.Resource;
			AllocationTrace.Note( false, size, type, (byte)(trace | (image ? AllocationTrace.Image : 0) | (content ? AllocationTrace.Content : 0)), startFrame, start, ticks, block.Name, memory );
		}

		// Mapped only where writes need no flush: what isn't coherent is written through staging like device memory
		if ( (properties.Type( type ).propertyFlags & (Vk.MemoryHostVisible | Vk.MemoryHostCoherent)) == (Vk.MemoryHostVisible | Vk.MemoryHostCoherent) )
		{
			void* mapped = null;
			var mapping = FailMapsForTests != VkResult.Success ? FailMapsForTests : vk.vkMapMemory( vk.Device, memory, 0, Vk.WholeSize, 0, &mapped );

			// Nothing has the block yet: its memory goes back before the failure is thrown
			if ( mapping != VkResult.Success )
			{
				FreeMemory( block );
				System.Threading.Interlocked.Increment( ref driverFrees );
				mapping.Check( "vkMapMemory" );
			}

			block.Mapped = (nint)mapped;
		}

		return block;
	}

	/// <summary>Free every spare now (out of memory, or over the budget); whether there were any. Takes the lock.</summary>
	bool FreeSpares()
	{
		lock ( allocationLock ) return FreeSparesLocked();
	}

	/// <summary>Out of memory: spares and blocks waiting for the driver's free are freed in the driver now; whether there were any.</summary>
	internal bool ReleaseUnused()
	{
		if ( !FreeSpares() && releasing.IsEmpty && paced.IsEmpty ) return false;
		FinishReleases();
		return true;
	}

	// Under the lock
	bool FreeSparesLocked()
	{
		if ( spares.Count == 0 ) return false;
		for ( int i = spares.Count - 1; i >= 0; i-- )
		{
			var block = spares[i];
			Remove( block );
			FreeBlock( block );
		}

		return true;
	}

	/// <summary>A result mapping a new block takes in place of calling <c>vkMapMemory</c> while it isn't success, for the tests.</summary>
	internal VkResult FailMapsForTests { get; set; }

	/// <summary>Keep a block made by <see cref="NewBlock"/>; under the lock. <paramref name="drainMade"/>: the block a drain made on a worker.</summary>
	void Add( MemoryBlock block, bool drainMade = false )
	{
		blocks.Add( block );
		if ( !block.Dedicated ) KindOf( block ).Blocks.Add( block );
		if ( block.Used == 0 ) KeepSpare( block );
		Reserved += block.Size;
		var heap = (int)properties.Type( block.TypeIndex ).heapIndex;
		heapPending[heap] -= (long)block.Size;
		heapReserved[heap] += (long)block.Size;
		if ( HostVisible( block.TypeIndex ) ) heapHostVisible[heap] += (long)block.Size;
		if ( block.Mapped != 0 ) heapMapped[heap] += (long)block.Size;
		lock ( allocationLock ) LatchPeak( heap );

		// Only ordinary shared-block growth restarts the quiet period. Dedicated allocations leave no holes,
		// and a drain allocating its destination should not delay the next drain.
		if ( !block.Dedicated && !ExistingBlocksOnly && !drainMade )
		{
			var kind = KindOf( block );
			kind.LastNewBlock = frame;
			kind.LastNewBlockTicks = System.Diagnostics.Stopwatch.GetTimestamp();
		}
	}

	/// <summary>Take a block out of the lists before it's freed; under the lock.</summary>
	void Remove( MemoryBlock block )
	{
		blocks.Remove( block );
		if ( !block.Dedicated ) KindOf( block ).Blocks.Remove( block );
		Unspare( block );
		EndDrain( block );
		if ( movesInto == block ) movesInto = null;
	}

	// A drained block emptied (or went): it takes allocations again
	void EndDrain( MemoryBlock block )
	{
		if ( !block.Draining ) return;
		StopDrain( block );
		DrainsEmptied++;
	}

	/// <summary>
	/// Returns the used bytes of a lightly used page-only block if other blocks have enough estimated room for its spare pages.
	/// The estimate sums the largest free range per eligible block and checks that one range can hold the largest spare page.
	/// </summary>
	internal ulong? PagesMayMove( MemoryBlock block, ulong pages, ulong spare, ulong largest )
	{
		lock ( allocationLock )
		{
			if ( block.Dedicated || block.Draining || block.Used == 0 || block.Used != pages || block.Used > block.Size / 4 ) return null;
			ulong room = 0, widest = 0;
			foreach ( var other in KindOf( block ).Blocks )
			{
				if ( other == block || other.Used == 0 || other.Draining ) continue;
				var free = other.LargestFree;
				room += free;
				widest = Math.Max( widest, free );
			}

			return room >= spare && widest >= largest ? block.Used : null;
		}
	}

	Kind KindOf( MemoryBlock block )
	{
		var key = new BlockKey( block );
		if ( !kinds.TryGetValue( key, out var kind ) ) kinds[key] = kind = new Kind();
		return kind;
	}

	ref long SpareBytes( MemoryBlock block ) => ref (block.Dedicated && block.Images ? heapImageSpareBytes : heapSpareBytes)[HeapOf( block )];

	/// <summary>An empty block kept as a spare from now, until <see cref="Trim"/> frees it or something takes it; under the lock.</summary>
	void KeepSpare( MemoryBlock block )
	{
		EndDrain( block );
		block.EmptySince = frame;
		block.EmptySinceTicks = System.Diagnostics.Stopwatch.GetTimestamp();
		if ( block.Spare ) return;
		block.Spare = true;
		spares.Add( block );
		SpareBytes( block ) += (long)block.Size;
		if ( !block.Dedicated ) KindOf( block ).Spares++;
		else if ( block.Images ) imageSpareBytes += block.Size;
		if ( LargeSpare( block ) ) largeSpareBytes += block.Size;
	}

	void Unspare( MemoryBlock block )
	{
		if ( !block.Spare ) return;
		block.Spare = false;
		spares.Remove( block );
		SpareBytes( block ) -= (long)block.Size;
		if ( !block.Dedicated ) KindOf( block ).Spares--;
		else if ( block.Images ) imageSpareBytes -= block.Size;
		if ( LargeSpare( block ) ) largeSpareBytes -= block.Size;
	}

	void FreeBlock( MemoryBlock block, bool counted = true )
	{
		if ( !counted ) heapPending[HeapOf( block )] -= (long)block.Size;
		System.Threading.Interlocked.Increment( ref driverFrees );
		Owner?.Breadcrumb( block.Images ? "driver block for images let go, KiB:" : "driver block let go, KiB:", (long)(block.Size >> 10) );

		// Removing the block from the allocator makes it safe for the worker to free and implicitly unmap its memory.
		if ( disposed ) FreeMemory( block );
		else
		{
			// Include queued frees in peak heap usage until the driver releases the memory.
			var heap = (int)properties.Type( block.TypeIndex ).heapIndex;
			var bytes = counted ? (long)block.Size : 0;
			if ( bytes > 0 ) System.Threading.Interlocked.Add( ref heapFreeing[heap], bytes );
			var queued = (block, heap, bytes);
			if ( PaceFrees )
			{
				paced.Enqueue( (queued, System.Diagnostics.Stopwatch.GetTimestamp()) );
				System.Threading.Interlocked.Add( ref pacedBytes, (long)block.Size );
				System.Threading.Interlocked.Increment( ref pacedCount );
			}
			else QueueRelease( queued );
		}

		if ( !counted ) return;
		Reserved -= block.Size;
		var freedHeap = (int)properties.Type( block.TypeIndex ).heapIndex;
		heapReserved[freedHeap] -= (long)block.Size;
		if ( HostVisible( block.TypeIndex ) ) heapHostVisible[freedHeap] -= (long)block.Size;
		if ( block.Mapped != 0 ) heapMapped[freedHeap] -= (long)block.Size;
	}

	bool HostVisible( int type ) => (properties.Type( type ).propertyFlags & Vk.MemoryHostVisible) != 0;

	void FreeQueued( (MemoryBlock Block, int Heap, long Bytes) queued )
	{
		FreeMemory( queued.Block );
		if ( queued.Bytes > 0 ) System.Threading.Interlocked.Add( ref heapFreeing[queued.Heap], -queued.Bytes );
	}

	void FreeMemory( MemoryBlock block )
	{
		var startFrame = frame;
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		using ( Owner is { } watched ? watched.Enter( "vkFreeMemory" ) : default )
			vk.vkFreeMemory( vk.Device, block.Memory, null );
		System.Threading.Interlocked.Decrement( ref liveDriverAllocations );

		if ( AllocationTrace.Enabled ) AllocationTrace.Note( true, block.Size, block.TypeIndex, (byte)((block.Images ? AllocationTrace.Image : 0) | (block.Content ? AllocationTrace.Content : 0) | (block.Large ? AllocationTrace.Large : 0) | (block.Dedicated ? AllocationTrace.Dedicated : 0)), startFrame, start, System.Diagnostics.Stopwatch.GetTimestamp() - start, block.Name, block.Memory );
	}

	// Blocks' memory waiting for the driver's free on a worker (FreeBlock), and whether the worker is queued
	readonly System.Collections.Concurrent.ConcurrentQueue<(MemoryBlock Block, int Heap, long Bytes)> releasing = new();
	int releaserQueued, releasesRunning;
	Releaser releaser;
	long freesOnWorker;

	// Hand a block's memory to the worker for the driver's free
	void QueueRelease( (MemoryBlock Block, int Heap, long Bytes) queued )
	{
		releasing.Enqueue( queued );
		if ( System.Threading.Interlocked.Exchange( ref releaserQueued, 1 ) == 0 ) System.Threading.ThreadPool.UnsafeQueueUserWorkItem( releaser ??= new Releaser( this ), preferLocal: false );
	}

	/// <summary>
	/// Spreads frees across frames by pacing when blocks go to the worker.
	/// Memory pressure flushes the pacing queue, and new drains require an empty queue and the minimum interval between drains.
	/// </summary>
	public bool PaceFrees { get; init; }

	/// <summary><see cref="PaceFrees"/> for a device's allocator: on; <c>BOREALIS_PACE_FREES=0</c> turns it off, for comparisons.</summary>
	public static bool DevicePacesFrees { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_PACE_FREES" ) != "0";

	/// <summary>The most paced frees (<see cref="PaceFrees"/>) handed to the worker in one frame.</summary>
	public const int PacedFreesPerFrame = 2;

	/// <summary>The most paced frees a second, and bytes of them: a free waits until the one before it has had its share of time.</summary>
	public const double PacedFreesPerSecond = 12, PacedBytesPerSecond = 192 << 20;

	/// <summary>
	/// About the longest a block waits for its paced free: with many waiting, they go faster than
	/// <see cref="PacedFreesPerSecond"/>, so the oldest goes by then (at most <see cref="PacedFreesPerFrame"/> a frame still).
	/// </summary>
	public const double PaceSeconds = 4;

	// Blocks let go that wait for their turn (PaceFrees), their count and bytes, and when the next may go (Stopwatch ticks)
	readonly System.Collections.Concurrent.ConcurrentQueue<((MemoryBlock Block, int Heap, long Bytes) Release, long Queued)> paced = new();
	long pacedBytes, pacedCount, nextPacedFree;

	/// <summary>Blocks let go and waiting for their paced free (<see cref="PaceFrees"/>), and their bytes.</summary>
	public long PacedFreesWaiting => System.Threading.Interlocked.Read( ref pacedCount );

	/// <inheritdoc cref="PacedFreesWaiting"/>
	public long PacedBytesWaiting => System.Threading.Interlocked.Read( ref pacedBytes );

	// In Trim, under the lock: hand the worker what the pace allows. Allocates nothing
	void PaceReleases()
	{
		if ( paced.IsEmpty ) return;
		var now = System.Diagnostics.Stopwatch.GetTimestamp();
		for ( int i = 0; i < PacedFreesPerFrame && now >= nextPacedFree && paced.TryDequeue( out var queued ); i++ )
		{
			var waiting = System.Threading.Interlocked.Decrement( ref pacedCount );
			System.Threading.Interlocked.Add( ref pacedBytes, -(long)queued.Release.Block.Size );
			QueueRelease( queued.Release );

			// The next waits for this one's share of time, less when the oldest left would wait past PaceSeconds
			var seconds = Math.Max( 1 / PacedFreesPerSecond, (long)queued.Release.Block.Size / PacedBytesPerSecond );
			if ( waiting > 0 && paced.TryPeek( out var oldest ) )
			{
				var left = PaceSeconds - System.Diagnostics.Stopwatch.GetElapsedTime( oldest.Queued, now ).TotalSeconds;
				seconds = Math.Min( seconds, Math.Max( left, 0 ) / waiting );
			}

			nextPacedFree = now + (long)(seconds * System.Diagnostics.Stopwatch.Frequency);
		}
	}

	/// <summary>With <see cref="PaceFrees"/>, the least time between two drains beginning (one at a time across kinds).</summary>
	public const double PacedDrainSeconds = 1;

	// When a drain last began (Stopwatch ticks), 0 for never
	long lastDrainBegan;

	// Under the lock: whether a drain may begin now (PaceFrees: no paced free waits, and PacedDrainSeconds since the last)
	bool DrainMayBegin() => !PaceFrees || paced.IsEmpty && (lastDrainBegan == 0 || System.Diagnostics.Stopwatch.GetElapsedTime( lastDrainBegan ).TotalSeconds >= PacedDrainSeconds);

	// Every paced free waiting goes to the worker now (out of memory, over the budget, disposing)
	bool ReleasePaced()
	{
		var any = false;
		while ( paced.TryDequeue( out var queued ) )
		{
			System.Threading.Interlocked.Decrement( ref pacedCount );
			System.Threading.Interlocked.Add( ref pacedBytes, -(long)queued.Release.Block.Size );
			QueueRelease( queued.Release );
			any = true;
		}

		return any;
	}

	/// <summary>Driver frees the worker made (<see cref="FreeBlock"/>), for the tests.</summary>
	internal long DriverFreesOnWorker => System.Threading.Interlocked.Read( ref freesOnWorker );

	sealed class Releaser( MemoryAllocator allocator ) : System.Threading.IThreadPoolWorkItem
	{
		public void Execute() => allocator.ReleaseQueued();
	}

	/// <summary>For tests: blocks queued for the driver's free stay queued (counted as the heap's, <see cref="PeakUsage"/>) until <see cref="ReleaseHeldForTests"/>.</summary>
	internal bool HoldReleasesForTests { get; set; }

	/// <summary>For tests: free what <see cref="HoldReleasesForTests"/> held.</summary>
	internal void ReleaseHeldForTests()
	{
		HoldReleasesForTests = false;
		ReleasePaced();
		while ( releasing.TryDequeue( out var queued ) ) FreeQueued( queued );
	}

	/// <summary>Bytes of a heap's blocks queued for the driver's free and not freed yet.</summary>
	internal long FreeingBytes( int heap ) => System.Threading.Interlocked.Read( ref heapFreeing[heap] );

	void ReleaseQueued()
	{
		if ( HoldReleasesForTests )
		{
			System.Threading.Volatile.Write( ref releaserQueued, 0 );
			return;
		}

		System.Threading.Interlocked.Increment( ref releasesRunning );
		try
		{
			while ( true )
			{
				while ( releasing.TryDequeue( out var queued ) )
				{
					var count = System.Threading.Interlocked.Read( ref freesOnWorker );
					Owner?.Breadcrumb( "vkFreeMemory on a worker begins, frees there so far:", count );
					FreeQueued( queued );
					System.Threading.Interlocked.Increment( ref freesOnWorker );
					Owner?.Breadcrumb( "vkFreeMemory on a worker done, frees there so far:", count + 1 );
				}

				System.Threading.Volatile.Write( ref releaserQueued, 0 );

				// One queued after the last dequeue and before the flag cleared found it set: take it here
				if ( releasing.IsEmpty || System.Threading.Interlocked.Exchange( ref releaserQueued, 1 ) != 0 ) return;
			}
		}
		finally
		{
			System.Threading.Interlocked.Decrement( ref releasesRunning );
		}
	}

	/// <summary>Wait for the driver's frees handed to the worker; any still queued are freed here. For disposing and the tests.</summary>
	internal void FinishReleases()
	{
		ReleasePaced();
		while ( releasing.TryDequeue( out var queued ) ) FreeQueued( queued );
		while ( System.Threading.Volatile.Read( ref releasesRunning ) > 0 || System.Threading.Volatile.Read( ref releaserQueued ) != 0 && !releasing.IsEmpty ) System.Threading.Thread.Sleep( 1 );
		while ( releasing.TryDequeue( out var queued ) ) FreeQueued( queued );
	}

	public void Dispose()
	{
		// Blocks being made ahead finish first: the device must outlive their allocations
		lock ( allocationLock ) disposed = true;
		FinishReleases();
		while ( true )
		{
			lock ( allocationLock )
			{
				if ( makingAhead.Count == 0 && makingPagesAhead.Count == 0 && drainBlocksMaking == 0 ) break;
			}

			System.Threading.Thread.Sleep( 1 );
		}

		lock ( allocationLock )
		{
			foreach ( var block in blocks ) FreeBlock( block );
			blocks.Clear();
		}
	}
}
