using Borealis.Vulkan.Bindings;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Vulkan;

/// <summary>
/// A Vulkan queue and the timeline semaphore its submissions signal, one value each.
/// </summary>
internal sealed unsafe class DeviceQueue : IDisposable
{
	readonly VkDeviceApi vk;
	readonly Device device;
	public readonly nint Handle;
	public readonly uint Family;
	public readonly QueueType Type;
	public readonly ulong Timeline;
	public readonly object SubmitLock = new();

	/// <summary>
	/// Serializes Vulkan queue calls. Submissions take this lock inside <see cref="SubmitLock"/>. Presentation takes it
	/// alone.
	/// </summary>
	public readonly object HandleLock = new();

	/// <summary>Command pools its lists record into.</summary>
	public readonly CommandPools Pools;

	ulong submitted;
	ulong completed;

	/// <summary>Lists submitted to go with the next submission (<see cref="Device.SubmitLater"/>). Use with <see cref="SubmitLock"/> held.</summary>
	public readonly List<nint> Pending = new();

	/// <summary>The last value a submission made to the GPU signals; <see cref="Submitted"/> is past it while lists are pending.</summary>
	public ulong Flushed;

	/// <summary>Queue progress at the last reported refusal. Protected by SubmitLock.</summary>
	public ulong? LastRefusalAt;

	/// <summary>The last pending list, when it ended with its rendering scope suspended (<see cref="CommandList.EndsSuspended"/>).</summary>
	public CommandList Suspended;

	/// <summary>The value the last submission signals.</summary>
	public ulong Submitted => Volatile.Read( ref submitted );

	public DeviceQueue( Device device, VkDeviceApi vk, uint family, QueueType type )
	{
		this.vk = vk;
		this.device = device;
		Family = family;
		Type = type;
		Pools = new CommandPools( device, family );

		nint queue;
		vk.vkGetDeviceQueue( vk.Device, family, 0, &queue );
		Handle = queue;

		var timelineInfo = new VkSemaphoreTypeCreateInfo { sType = VkStructureType.SemaphoreTypeCreateInfo, semaphoreType = Bindings.Vk.SemaphoreTimeline };
		var info = new VkSemaphoreCreateInfo { sType = VkStructureType.SemaphoreCreateInfo, pNext = &timelineInfo };
		ulong semaphore;
		vk.vkCreateSemaphore( vk.Device, &info, null, &semaphore ).Check( "vkCreateSemaphore (timeline)" );
		Timeline = semaphore;
		device.SetName( VkObjectType.Semaphore, semaphore, $"{type} timeline" );
	}

	/// <summary>
	/// Last value reached by the GPU. A confirmed device loss retires submissions, but a host timeout still requires a
	/// timeline query.
	/// </summary>
	public ulong Completed
	{
		get
		{
			if ( Volatile.Read( ref completed ) >= Submitted ) return completed;

			// Nothing more will finish on a lost device: what was submitted counts as done, so its resources can be freed
			if ( device.IsLost && !device.IsHung ) return Submitted;

			ulong value;
			var result = vk.vkGetSemaphoreCounterValue( vk.Device, Timeline, &value );
			if ( result != VkResult.Success && device.IsHung )
			{
				if ( device.DriverSaysLost( result, "vkGetSemaphoreCounterValue", Type ) ) return Submitted;
				return Volatile.Read( ref completed );
			}

			device.Check( result, "vkGetSemaphoreCounterValue", Type );

			// A value past all submissions indicates driver loss. A subsequent submission would signal a value below the timeline.
			if ( value > Submitted )
			{
				device.TimelinePastSubmitted( Type, value, Submitted );
				return Submitted;
			}

			if ( value > Volatile.Read( ref completed ) ) Volatile.Write( ref completed, value );
			return value;
		}
	}

	/// <summary>The value the GPU had reached when last asked, without asking it.</summary>
	public ulong CompletedSeen => Volatile.Read( ref completed );

	/// <summary>Reuse the last known progress before asking Vulkan for the current counter.</summary>
	public bool HasReached( ulong value ) => CompletedSeen >= value || Completed >= value;

	/// <summary>Take the next value for a submission. Call with <see cref="SubmitLock"/> held.</summary>
	public ulong Next() => ++submitted;

	/// <summary>Give back the value <see cref="Next"/> took for a submission Vulkan didn't take. Call with <see cref="SubmitLock"/> held.</summary>
	public void GiveBack( ulong value )
	{
		if ( Volatile.Read( ref submitted ) == value ) Volatile.Write( ref submitted, value - 1 );
	}

	/// <summary>
	/// Wait for a submitted value, returning the wait in <see cref="Stopwatch"/> ticks or zero if already reached.
	/// Return immediately on device loss and mark a stalled queue lost after <see cref="Device.HangSeconds"/>.
	/// </summary>
	public long Wait( ulong value )
	{
		if ( device.IsLost || HasReached( value ) ) return 0;

		// A value nothing will signal would be waited for forever
		if ( value > Volatile.Read( ref Flushed ) ) throw new InvalidOperationException( $"{Type} {value} hasn't been submitted to the GPU (flushed {Volatile.Read( ref Flushed )}, submitted {Submitted})" );

		var start = Stopwatch.GetTimestamp();
		device.WaitForTimeline( this, value );
		return Stopwatch.GetTimestamp() - start;
	}

	public void Dispose() => vk.vkDestroySemaphore( vk.Device, Timeline, null );
}

public sealed unsafe partial class Device
{
	DeviceQueue graphicsQueue;
	DeviceQueue computeQueue;

	internal DeviceQueue QueueFor( QueueType type ) => type == QueueType.Compute ? computeQueue : graphicsQueue;

	/// <summary>
	/// What one frame in flight used: the command lists recorded in it and how far each queue had got when it closed.
	/// </summary>
	sealed class Frame
	{
		public ulong Graphics, Compute;
		public readonly List<CommandList> Lists = new();
	}

	Frame[] frames;
	Frame frame;
	readonly ConcurrentBag<CommandList>[] freeLists = [new(), new()];
	/// <summary>Free upload pages of each size (<see cref="CommandList.PageSizes"/>).</summary>
	internal readonly ConcurrentBag<UploadPage>[] FreePages = [new(), new(), new()];

	/// <summary>Bytes of upload pages there are, free or in lists.</summary>
	internal long UploadPageBytes;

	/// <summary>Upload pages lists have taken so far (made or recycled), for measuring.</summary>
	internal long UploadPagesTaken;

	/// <summary>Pages of the biggest size lists had to make since the last frame began, none being free.</summary>
	internal long UploadPageMisses;

	/// <summary>Pages of the biggest size made ahead on a worker so far (<see cref="MakeUploadPagesAhead"/>), for tests.</summary>
	internal long UploadPagesAhead;

	/// <summary>The most pages of the biggest size made ahead at a frame's start.</summary>
	internal const int MaxUploadPagesAhead = 16;

	int makingUploadPages;

	/// <summary>Whether pages are being made ahead on a worker now (<see cref="MakeUploadPagesAhead"/>), for tests.</summary>
	internal bool MakingUploadPagesAhead => Volatile.Read( ref makingUploadPages ) != 0;

	/// <summary>
	/// After large-page misses, preallocate up to twice the missed pages on a worker to avoid driver allocations during
	/// recording.
	/// </summary>
	void MakeUploadPagesAhead()
	{
		var misses = Interlocked.Exchange( ref UploadPageMisses, 0 );
		if ( misses == 0 || IsLost || Volatile.Read( ref makingUploadPages ) != 0 ) return;
		var count = (int)Math.Min( misses * 2, MaxUploadPagesAhead );
		Interlocked.Exchange( ref makingUploadPages, 1 );
		ThreadPool.UnsafeQueueUserWorkItem( static state =>
		{
			var (device, count) = state;
			try
			{
				var largest = CommandList.PageSizes.Length - 1;
				for ( int i = 0; i < count && !device.disposed && !device.IsLost; i++ )
				{
					device.FreePages[largest].Add( CommandList.CreatePage( device, CommandList.PageSizes[largest], largest ) );
					Interlocked.Increment( ref device.UploadPagesAhead );
				}
			}
			catch ( GpuException )
			{
				// Out of memory ahead: the list that needs a page reports it
			}
			finally
			{
				Volatile.Write( ref device.makingUploadPages, 0 );
			}
		}, (this, count), preferLocal: false );
	}

	// Reuse oversized upload pages to keep repeated allocations off the recording thread.
	readonly List<UploadPage> freeBigPages = new();
	long freeBigPageBytes;

	/// <summary>Bytes of big upload pages kept free at most (<see cref="ReturnBigPage"/>); the oldest go past it.</summary>
	internal const long MaxFreeBigPageBytes = 64L << 20;

	/// <summary>Big upload pages made so far, and those taken again from the free ones, for tests.</summary>
	internal long BigPagesMade, BigPagesReused;

	/// <summary>A kept big page holding at least <paramref name="size"/> bytes, the smallest; null when none does. Any thread.</summary>
	internal UploadPage TakeBigPage( long size )
	{
		lock ( freeBigPages )
		{
			var best = -1;
			for ( int i = 0; i < freeBigPages.Count; i++ )
			{
				if ( freeBigPages[i].Size >= size && (best < 0 || freeBigPages[i].Size < freeBigPages[best].Size) ) best = i;
			}

			if ( best < 0 )
			{
				BigPagesMade++;
				return null;
			}

			var page = freeBigPages[best];
			freeBigPages.RemoveAt( best );
			freeBigPageBytes -= page.Size;
			BigPagesReused++;
			return page;
		}
	}

	/// <summary>A big page its list is done with: kept for the next big request, unless that keeps more than <see cref="MaxFreeBigPageBytes"/>.</summary>
	internal void ReturnBigPage( UploadPage page )
	{
		page.Used = 0;
		page.FreeFrame = FrameNumber;
		lock ( freeBigPages )
		{
			freeBigPages.Add( page );
			freeBigPageBytes += page.Size;
			while ( freeBigPageBytes > MaxFreeBigPageBytes )
			{
				var oldest = freeBigPages[0];
				freeBigPages.RemoveAt( 0 );
				freeBigPageBytes -= oldest.Size;
				DestroyPage( oldest );
			}
		}
	}

	/// <summary>Free the big pages unused for <see cref="UploadPageIdleFrames"/> (<see cref="TrimSpares"/>), the oldest first.</summary>
	void TrimBigPages()
	{
		UploadPage idle = null;
		lock ( freeBigPages )
		{
			if ( freeBigPages.Count > 0 && FrameNumber - freeBigPages[0].FreeFrame >= UploadPageIdleFrames )
			{
				idle = freeBigPages[0];
				freeBigPages.RemoveAt( 0 );
				freeBigPageBytes -= idle.Size;
			}
		}

		// One a frame: each is a free in the driver
		if ( idle is not null ) DestroyPage( idle );
	}

	/// <summary>Big upload pages kept free, for tests.</summary>
	internal int FreeBigPageCount
	{
		get
		{
			lock ( freeBigPages ) return freeBigPages.Count;
		}
	}

	/// <summary>Out of memory: free every upload page no list or GPU work holds, small and big, in the driver for a retry; whether there were any. Any thread.</summary>
	internal bool ReleaseFreePages()
	{
		var any = false;
		foreach ( var pages in FreePages )
		{
			while ( pages.TryTake( out var page ) )
			{
				ReleaseIdlePage( page );
				any = true;
			}
		}

		lock ( freeBigPages )
		{
			foreach ( var page in freeBigPages ) ReleaseIdlePage( page );
			any |= freeBigPages.Count > 0;
			freeBigPages.Clear();
			freeBigPageBytes = 0;
		}

		// Their blocks, kept as spares or queued for a paced free, go back to the driver before the retry
		if ( any ) Allocator.ReleaseUnused();
		return any;
	}

	// A page no list or work holds: its memory now. One with a bindless slot is retired the usual way, as the slot's removal expects.
	void ReleaseIdlePage( UploadPage page )
	{
		if ( Volatile.Read( ref Get( page.Buffer ).BindlessSlot ) > 0 )
		{
			DestroyPage( page );
			return;
		}

		Interlocked.Add( ref UploadPageBytes, -page.Size );
		CountPage( Get( page.Buffer ).Memory.Block, -page.Size );
		BufferRecord record;
		var gated = EnterGate();
		try
		{
			record = Buffers.Remove( page.Buffer.Index, page.Buffer.Generation );
		}
		finally
		{
			if ( gated ) ExitGate();
		}

		FreeBuffer( record );
	}

	internal void DestroyPage( UploadPage page )
	{
		Interlocked.Add( ref UploadPageBytes, -page.Size );
		CountPage( Get( page.Buffer ).Memory.Block, -page.Size );
		Destroy( page.Buffer );
	}

	// Lists keep one transient descriptor pool at retirement and return the rest for reuse. A worker replenishes the shared spares.
	readonly ConcurrentBag<ulong> freeDescriptorPools = new();
	int makingDescriptorPools;
	const int DescriptorPoolsLow = 8;

	/// <summary>Descriptor pools made for command lists so far, for tests and reports.</summary>
	public int DescriptorPoolsMade => descriptorPoolsMade;

	int descriptorPoolsMade;

	/// <summary>Descriptor pools made where a recording thread asked, for want of a spare, for tests.</summary>
	internal int DescriptorPoolsMadeTaking => descriptorPoolsMadeTaking;

	int descriptorPoolsMadeTaking;

	/// <summary>A reset descriptor pool for a command list's transient sets: a spare, else a new one.</summary>
	internal ulong TakeDescriptorPool()
	{
		if ( !freeDescriptorPools.TryTake( out var pool ) )
		{
			pool = CreateDescriptorPool();
			Interlocked.Increment( ref descriptorPoolsMadeTaking );
		}

		if ( freeDescriptorPools.Count < DescriptorPoolsLow && Interlocked.CompareExchange( ref makingDescriptorPools, 1, 0 ) == 0 )
		{
			ThreadPool.UnsafeQueueUserWorkItem( static device =>
			{
				try
				{
					for ( int i = 0; i < DescriptorPoolsLow; i++ ) device.freeDescriptorPools.Add( device.CreateDescriptorPool() );
				}
				catch ( GpuException )
				{
					// Out of memory ahead: the list that needs a pool reports it
				}
				finally
				{
					Volatile.Write( ref device.makingDescriptorPools, 0 );
				}
			}, this, preferLocal: false );
		}

		return pool;
	}

	/// <summary>A command list's descriptor pool, reset, back for any list.</summary>
	internal void ReturnDescriptorPool( ulong pool ) => freeDescriptorPools.Add( pool );

	ulong CreateDescriptorPool()
	{
		var sizes = stackalloc VkDescriptorPoolSize[5];
		sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.UniformBuffer, descriptorCount = 1024 };
		sizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 1024 };
		sizes[2] = new VkDescriptorPoolSize { type = VkDescriptorType.SampledImage, descriptorCount = 1024 };
		sizes[3] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = 256 };
		sizes[4] = new VkDescriptorPoolSize { type = VkDescriptorType.Sampler, descriptorCount = 256 };

		var info = new VkDescriptorPoolCreateInfo { sType = VkStructureType.DescriptorPoolCreateInfo, maxSets = 512, poolSizeCount = 5, pPoolSizes = sizes };
		ulong descriptorPool;
		Vk.vkCreateDescriptorPool( Vk.Device, &info, null, &descriptorPool ).Check( "vkCreateDescriptorPool" );
		Interlocked.Increment( ref descriptorPoolsMade );
		return descriptorPool;
	}
	readonly List<SwapChain> swapChains = new();

	/// <summary>Frames begun so far; the first is 0. Read on any thread: frames may begin on a thread of their own.</summary>
	public ulong FrameNumber
	{
		get => Volatile.Read( ref frameNumber );
		private set => Volatile.Write( ref frameNumber, value );
	}

	ulong frameNumber;

	/// <summary>Which of the <see cref="FramesInFlight"/> slots the current frame uses.</summary>
	public int FrameSlot => (int)(FrameNumber % (ulong)FramesInFlight);

	/// <summary>
	/// Wait for the previous use of a frame slot before overwriting mapped memory shared across frames.
	/// Recording can start as soon as <see cref="FrameNumber"/> advances, before <see cref="BeginFrame"/> finishes this wait.
	/// </summary>
	public void WaitForFrameSlot( int slot )
	{
		var previous = frames[slot];
		graphicsQueue.Wait( previous.Graphics );
		computeQueue.Wait( previous.Compute );
	}

	/// <summary>Wait for all earlier frames without submitting work from the current frame.</summary>
	public void WaitForEarlierFrames()
	{
		for ( int i = 0; i < frames.Length; i++ )
		{
			if ( i == FrameSlot ) continue;
			Waited( QueueWaitReason.Drain, graphicsQueue.Wait( frames[i].Graphics ) );
			Waited( QueueWaitReason.Drain, computeQueue.Wait( frames[i].Compute ) );
		}
	}

	void CreateFrames()
	{
		frames = new Frame[FramesInFlight];
		for ( int i = 0; i < frames.Length; i++ ) frames[i] = new Frame();
		frame = frames[0];
	}

	/// <summary>
	/// Close the current frame and start the next: wait until the GPU has finished the frame that last used this slot,
	/// then recycle its command lists, upload space and descriptor sets, and free what's been destroyed since. Lists still
	/// recording, or closed and not submitted, are carried forward until submitted or discarded (see <see cref="CarryRecording"/>).
	/// </summary>
	public void BeginFrame()
	{
		FrameStarts[(int)((FrameNumber + 1) & (FrameHistory - 1))] = System.Diagnostics.Stopwatch.GetTimestamp();
		WatchFrame();

		SwitchFrame();
		var doing = Enter( "BeginFrame: collect garbage" );
		CollectGarbage();
		doing.Dispose();
		doing = Enter( "BeginFrame: trim spares" );
		TrimSpares();
		doing.Dispose();
		doing = Enter( "BeginFrame: upload pages ahead" );
		MakeUploadPagesAhead();
		doing.Dispose();
		doing = Enter( "BeginFrame: trim the allocator" );
		Allocator.Trim( FrameNumber );
		doing.Dispose();
		ApplySamplerSettings();
		doing = Enter( "BeginFrame: replace textures" );
		ApplyReplacements();
		doing.Dispose();
		doing = Enter( "BeginFrame: relocate" );
		RelocateDraining();
		doing.Dispose();
		doing = Enter( "BeginFrame: memory budget" );
		if ( FrameNumber % MemoryBudgetFrames == 0 ) RefreshMemoryBudget();
		doing.Dispose();
	}

	/// <summary>
	/// Protects list registration and frame switching. Acquire inside the queue submit locks because scope pairing may
	/// begin a list under those locks.
	/// </summary>
	readonly object frameSwitch = new();

	/// <summary>Called by <see cref="BeginFrame"/> once the frame switched, before it waits for the slot: for the tests.</summary>
	internal Action FrameSwitchedForTests { get; set; }

	void SwitchFrame()
	{
		var doing = Enter( "BeginFrame: flush" );
		var compute = computeQueue != graphicsQueue ? computeQueue : null;
		Monitor.Enter( graphicsQueue.SubmitLock );
		if ( compute is not null ) Monitor.Enter( compute.SubmitLock );
		Monitor.Enter( frameSwitch );
		try
		{
			CarryRecording();
			RememberEvent( "frame starts:", (long)FrameNumber + 1 );

			FlushLocked( graphicsQueue );
			if ( compute is not null ) FlushLocked( compute );
			frame.Graphics = graphicsQueue.Submitted;
			frame.Compute = computeQueue.Submitted;

			// What was destroyed waits for the carried lists as well: they may use it
			TagDestroyed( carried );

			FrameNumber++;
			frame = frames[FrameSlot];
		}
		finally
		{
			Monitor.Exit( frameSwitch );
			if ( compute is not null ) Monitor.Exit( compute.SubmitLock );
			Monitor.Exit( graphicsQueue.SubmitLock );
		}

		doing.Dispose();
		FrameSwitchedForTests?.Invoke();
		doing = Enter( "BeginFrame: wait for the frame slot" );
		var waitStart = Stopwatch.GetTimestamp();
		WaitForFrameSlot( FrameSlot );
		Interlocked.Add( ref frameSlotWaitTicks, Stopwatch.GetTimestamp() - waitStart );
		doing.Dispose();
		doing = Enter( "BeginFrame: recycle" );

		// Keep lists recorded in the new frame. After a host timeout the GPU may still use lists from the old slot.
		var slotDone = !IsHung || (graphicsQueue.HasReached( frame.Graphics ) && computeQueue.HasReached( frame.Compute ));
		var recycle = recycling;
		lock ( frame.Lists )
		{
			var kept = 0;
			for ( int i = 0; i < frame.Lists.Count; i++ )
			{
				var list = frame.Lists[i];
				if ( list.Frame != FrameNumber && slotDone )
				{
					if ( !list.Submitted.IsValid || IsComplete( list.Submitted ) )
					{
						recycle.Add( list );
						continue;
					}

					// A late submission is outside this slot's wait. Carry it forward until its timeline completes.
					list.Frame = FrameNumber;
				}

				if ( kept != i ) frame.Lists[kept] = list;
				kept++;
			}

			frame.Lists.RemoveRange( kept, frame.Lists.Count - kept );
			frame.Lists.AddRange( carried );
		}
		carried.Clear();

		// Measure spares before the retiring frame returns its resources.
		for ( int q = 0; q < freeLists.Length; q++ )
		{
			freeListsLow[q] = Math.Min( freeListsLow[q], freeLists[q].Count );
			burstListsLow[q] = Math.Min( burstListsLow[q], freeLists[q].Count );
			if ( q > 0 && computeQueue == graphicsQueue ) continue;
			var pools = QueueFor( (QueueType)q ).Pools;
			freePoolsLow[q] = Math.Min( freePoolsLow[q], pools.Free );
			pools.SealFrame();
		}

		freeDescriptorPoolsLow = Math.Min( freeDescriptorPoolsLow, freeDescriptorPools.Count );

		foreach ( var list in recycle )
		{
			list.Recycle( resetOnBegin: true );
			freeLists[(int)list.Queue].Add( list );
			resetting.Enqueue( list );
		}

		if ( recycle.Count > 0 && Interlocked.Exchange( ref resetterQueued, 1 ) == 0 ) ThreadPool.UnsafeQueueUserWorkItem( resetter ??= new Resetter( this ), preferLocal: false );
		recycle.Clear();
		doing.Dispose();
	}

	// A worker resets recycled lists' pools before recording threads need them.
	readonly ConcurrentQueue<CommandList> resetting = new();
	int resetterQueued, resettersRunning, resetsOver;
	Resetter resetter;

	sealed class Resetter( Device device ) : IThreadPoolWorkItem
	{
		public void Execute() => device.ResetQueued();
	}

	internal void ResetQueued()
	{
		Interlocked.Increment( ref resettersRunning );
		try
		{
			// Queued before the device was disposed and only running now: what it would reset is being destroyed
			while ( Volatile.Read( ref resetsOver ) == 0 )
			{
				graphicsQueue.Pools.ResetDone();
				computeQueue.Pools.ResetDone();
				while ( resetting.TryDequeue( out var list ) ) list.ResetAhead();
				Volatile.Write( ref resetterQueued, 0 );

				// Pick up what was queued between the last dequeue and clearing the flag.
				if ( (resetting.IsEmpty && !graphicsQueue.Pools.AnyToReset && !computeQueue.Pools.AnyToReset) || Interlocked.Exchange( ref resetterQueued, 1 ) != 0 ) return;
			}
		}
		finally
		{
			Interlocked.Decrement( ref resettersRunning );
		}
	}

	/// <summary>Whether lists recycled are still waiting for their reset ahead or being reset, for the tests.</summary>
	internal bool ResettingLists => !resetting.IsEmpty || Volatile.Read( ref resettersRunning ) > 0;

	/// <summary>Let the worker resetting recycled lists finish, and one that hasn't started yet do nothing. For disposing and the tests.</summary>
	internal void FinishResets()
	{
		Interlocked.Exchange( ref resetsOver, 1 );
		resetting.Clear();
		var spin = new SpinWait();
		while ( Volatile.Read( ref resettersRunning ) > 0 ) spin.SpinOnce();
	}

	long frameSlotWaitTicks;

	/// <summary>Cumulative <see cref="Stopwatch"/> ticks spent in <see cref="BeginFrame"/> waiting to reuse a frame slot.</summary>
	public long FrameSlotWaitTicks => Interlocked.Read( ref frameSlotWaitTicks );

	readonly List<CommandList> recycling = new();
	readonly List<CommandList> carried = new();

	/// <summary>Lists carried into the frame after the one they began in, for the tests.</summary>
	internal int ListsCarried { get; private set; }

	bool warnedCarried;

	/// <summary>
	/// Move lists still the caller's (recording, or closed and not yet submitted) to the next frame so their command buffers
	/// and upload pages aren't recycled before the GPU has finished the frame in which they are eventually submitted.
	/// </summary>
	void CarryRecording()
	{
		CommandList abandoned = null;
		lock ( frame.Lists )
		{
			var kept = 0;
			for ( int i = 0; i < frame.Lists.Count; i++ )
			{
				var list = frame.Lists[i];
				if ( list.Outstanding )
				{
					if ( list.Frame == FrameNumber ) ListsCarried++;
					else if ( FrameNumber - list.Frame == AbandonedListFrames && ListsAbandoned++ == 0 ) abandoned = list;
					carried.Add( list );
					continue;
				}

				if ( kept != i ) frame.Lists[kept] = list;
				kept++;
			}

			frame.Lists.RemoveRange( kept, frame.Lists.Count - kept );
		}

		if ( carried.Count > 0 && !warnedCarried )
		{
			warnedCarried = true;
			message?.Invoke( new DeviceMessage( MessageSeverity.Warning, "Borealis.Vulkan.ListCarried", $"Frame {FrameNumber} closed while '{carried[0].Name}' was recording; it will go with the frame when it is submitted. Start frames before recording into them." ) );
		}

		if ( abandoned is not null )
		{
			message?.Invoke( new DeviceMessage( MessageSeverity.Warning, "Borealis.Vulkan.ListAbandoned", $"'{abandoned.Name}', begun in frame {abandoned.Frame}, is still recording or unsubmitted {AbandonedListFrames} frames later: nothing destroyed since it began is freed until it is submitted or discarded." ) );
		}
	}

	/// <summary>
	/// Frames a list may stay its caller's (<see cref="CommandList.Outstanding"/>) before it's reported as likely abandoned:
	/// everything destroyed after it began waits for it to be submitted or discarded.
	/// </summary>
	internal const ulong AbandonedListFrames = 300;

	/// <summary>Lists that stayed outstanding <see cref="AbandonedListFrames"/> frames (only the first is reported), for the tests.</summary>
	internal int ListsAbandoned { get; private set; }

	/// <summary>Base target for spare upload pages per size class. Emptying a block can release the last spare.</summary>
	internal const int KeptFreeUploadPages = 1;

	/// <summary>
	/// How many more free pages of a size the trim keeps, at most, after pages it freed had to be made again: a frame that
	/// needs a page or two more every few seconds (a window's text changing) otherwise has one made again after each trim.
	/// </summary>
	internal const int MaxExtraFreeUploadPages = 4;

	/// <summary>
	/// Free pages of each size kept past <see cref="KeptFreeUploadPages"/>, for pages trimmed and made again
	/// (<see cref="MaxExtraFreeUploadPages"/>); one fewer after each <see cref="ExtraFreeUploadPagesQuietTrims"/> trims in a row
	/// that made none of the size.
	/// </summary>
	internal readonly int[] ExtraFreeUploadPages = new int[3];

	/// <summary>Consecutive trims without a new allocation before releasing an extra spare of that size.</summary>
	internal const int ExtraFreeUploadPagesQuietTrims = 4;

	// Pages made of each size when the last trim looked, and trims in a row since that made none
	readonly long[] madeAtTrim = new long[3];
	readonly int[] quietTrims = new int[3];

	/// <summary>Pages of each size made because none was free, from any thread (<see cref="CommandList"/>'s page misses).</summary>
	internal readonly long[] UploadPagesMadeBySize = new long[3];

	/// <summary>Pages of each size lists took, free or made, from any thread.</summary>
	internal readonly long[] UploadPagesTakenBySize = new long[3];

	// Free pages of each size when the last frame started, and pages taken by then
	readonly int[] freeAtFrameStart = new int[3];
	readonly long[] takenAtFrameStart = new long[3];

	// Pages made of each size when the trim last freed some of it (-1: it hasn't since they were looked at)
	readonly long[] madeWhenTrimmed = [-1, -1, -1];

	/// <summary>Frames a free upload page has to go unused before it's freed.</summary>
	internal const ulong UploadPageIdleFrames = 300;

	/// <summary>Spare command lists of each queue kept however few frames use.</summary>
	internal const int KeptFreeCommandLists = 16;

	readonly int[] freePagesLow = [int.MaxValue, int.MaxValue, int.MaxValue];
	readonly List<UploadPage> trimPages = new();
	Comparison<UploadPage> pagesByBlock;

	// Free upload pages, those in the emptiest blocks first
	sealed class PagesByBlock( Device device ) : IComparer<UploadPage>
	{
		public int Compare( UploadPage a, UploadPage b ) => device.Get( a.Buffer ).Memory.Block.Used.CompareTo( device.Get( b.Buffer ).Memory.Block.Used );
	}
	readonly int[] freeListsLow = [int.MaxValue, int.MaxValue];
	readonly int[] freePoolsLow = [int.MaxValue, int.MaxValue];
	int freeDescriptorPoolsLow = int.MaxValue;
	ulong trimFrom;
	long trimFromTicks;

	/// <summary>
	/// Trim upload pages from the emptiest blocks first so whole blocks can be released. Command lists and descriptor
	/// pools use a longer idle window.
	/// </summary>
	void TrimSpares()
	{
		// A load leaves hundreds: more go each frame while many wait
		var destroy = Math.Max( ListsFreedPerFrame, listsToFree.Count / 64 );
		for ( int i = 0; i < destroy && listsToFree.TryDequeue( out var spare ); i++ ) spare.Destroy();
		graphicsQueue.Pools.DestroySome( ListsFreedPerFrame );
		if ( computeQueue != graphicsQueue ) computeQueue.Pools.DestroySome( ListsFreedPerFrame );
		TrimBigPages();
		// Subtract pages taken since the frame began to measure spares outside the frame's own demand.
		for ( int c = 0; c < FreePages.Length; c++ )
		{
			var taken = Volatile.Read( ref UploadPagesTakenBySize[c] );
			var spare = freeAtFrameStart[c] - (int)(taken - takenAtFrameStart[c]);
			takenAtFrameStart[c] = taken;
			freeAtFrameStart[c] = FreePages[c].Count;
			freePagesLow[c] = Math.Min( freePagesLow[c], Math.Min( spare, freeAtFrameStart[c] ) );
		}

		if ( FrameNumber - listTrimFrom >= UploadPageIdleFrames && ListsKeptLongEnough() )
		{
			TrimSpareLists();
			TrimSpareDescriptorPools();
		}
		else TrimBurstLists();

		if ( FrameNumber - trimFrom < UploadPageIdleFrames || !Allocator.KeptLongEnough( trimFromTicks ) ) return;

		for ( int c = 0; c < FreePages.Length; c++ )
		{
			// Keep an extra page if a recent trim forced a new allocation.
			var made = Volatile.Read( ref UploadPagesMadeBySize[c] );
			if ( madeWhenTrimmed[c] >= 0 && made > madeWhenTrimmed[c] )
			{
				ExtraFreeUploadPages[c] = Math.Min( ExtraFreeUploadPages[c] + 1, MaxExtraFreeUploadPages );
				madeWhenTrimmed[c] = -1;
			}

			quietTrims[c] = made == madeAtTrim[c] ? quietTrims[c] + 1 : 0;
			madeAtTrim[c] = made;
			if ( quietTrims[c] >= ExtraFreeUploadPagesQuietTrims && ExtraFreeUploadPages[c] > 0 )
			{
				ExtraFreeUploadPages[c]--;
				quietTrims[c] = 0;
			}

			var excess = freePagesLow[c] - KeptFreeUploadPages - ExtraFreeUploadPages[c];
			freePagesLow[c] = int.MaxValue;
			if ( excess <= 0 ) continue;
			madeWhenTrimmed[c] = made;

			trimPages.Clear();
			while ( FreePages[c].TryTake( out var page ) ) trimPages.Add( page );

			// Cache the comparison delegate to avoid allocating one per sort.
			trimPages.Sort( pagesByBlock ??= new PagesByBlock( this ).Compare );
			for ( int i = 0; i < trimPages.Count; i++ )
			{
				if ( i < excess ) DestroyPage( trimPages[i] );
				else FreePages[c].Add( trimPages[i] );
			}

			trimPages.Clear();
		}

		FreeLonePages();
		trimFrom = FrameNumber;
		trimFromTicks = System.Diagnostics.Stopwatch.GetTimestamp();
	}

	readonly List<UploadPage> lonePages = new();
	readonly Dictionary<Memory.MemoryBlock, (ulong Bytes, ulong Largest)> pagesInBlocks = new();

	/// <summary>Bytes of upload pages, spare or in use, in each shared block that holds any (<see cref="FreeLonePages"/>).</summary>
	readonly System.Collections.Concurrent.ConcurrentDictionary<Memory.MemoryBlock, long> pageBytesInBlocks = new();

	/// <summary>A page of <paramref name="bytes"/> was made in <paramref name="block"/> (negative: destroyed). Any thread.</summary>
	internal void CountPage( Memory.MemoryBlock block, long bytes )
	{
		if ( block is null || block.Dedicated ) return;
		var now = pageBytesInBlocks.AddOrUpdate( block, static ( _, add ) => add, static ( _, held, add ) => held + add, bytes );
		if ( now <= 0 ) pageBytesInBlocks.TryRemove( new KeyValuePair<Memory.MemoryBlock, long>( block, now ) );
	}

	/// <summary>
	/// Release spare pages from the emptiest eligible upload block so later allocations can use space in other blocks.
	/// <see cref="Memory.MemoryAllocator.PagesMayMove"/> checks occupancy and destination capacity.
	/// </summary>
	void FreeLonePages()
	{
		lonePages.Clear();
		pagesInBlocks.Clear();
		for ( int c = 0; c < FreePages.Length; c++ )
		{
			while ( FreePages[c].TryTake( out var page ) ) lonePages.Add( page );
		}

		foreach ( var page in lonePages )
		{
			if ( Get( page.Buffer ).Memory.Block is not { Dedicated: false } block ) continue;
			pagesInBlocks.TryGetValue( block, out var held );
			pagesInBlocks[block] = (held.Bytes + (ulong)page.Size, Math.Max( held.Largest, (ulong)page.Size ));
		}

		Memory.MemoryBlock emptiest = null;
		ulong emptiestUsed = ulong.MaxValue;
		foreach ( var (block, held) in pagesInBlocks )
		{
			if ( !pageBytesInBlocks.TryGetValue( block, out var pages ) ) continue;
			if ( Allocator.PagesMayMove( block, (ulong)pages, held.Bytes, held.Largest ) is { } used && used < emptiestUsed )
			{
				emptiest = block;
				emptiestUsed = used;
			}
		}

		foreach ( var page in lonePages )
		{
			if ( emptiest is null || Get( page.Buffer ).Memory.Block != emptiest )
			{
				FreePages[page.Class].Add( page );
				continue;
			}

			// Made again in the other blocks' room: not pages the trim freed too soon (ExtraFreeUploadPages)
			if ( madeWhenTrimmed[page.Class] >= 0 ) madeWhenTrimmed[page.Class]++;
			DestroyPage( page );
			LonePagesFreed++;
		}

		lonePages.Clear();
		pagesInBlocks.Clear();
	}

	/// <summary>Spare upload pages freed to be made again in fuller blocks (<see cref="FreeLonePages"/>), for tests.</summary>
	internal int LonePagesFreed { get; private set; }

	/// <summary>
	/// Minimum idle seconds before trimming command lists when the allocator uses a time limit. The frame threshold also
	/// applies.
	/// </summary>
	internal double CommandListSpareSeconds { get; set; } = 30;

	/// <summary>Seconds more than <see cref="BurstSpareLists"/> lists may go unused, in place of <see cref="CommandListSpareSeconds"/>.</summary>
	internal double BurstSpareSeconds { get; set; } = 2;

	/// <summary>Unused lists of a queue that only a load records, far past what frames' demand varies by.</summary>
	internal const int BurstSpareLists = 128;

	internal const ulong BurstSpareFrames = 60;

	ulong listTrimFrom;
	long listTrimFromTicks;

	// The fewest spare lists in a shorter window of its own, so what a load leaves is seen soon after it
	readonly int[] burstListsLow = [int.MaxValue, int.MaxValue];
	ulong burstTrimFrom;
	long burstTrimFromTicks;

	/// <summary>
	/// Free the lists a load recorded and the command memory it took soon after it: a card with little video memory needs
	/// that for what the load made.
	/// </summary>
	void TrimBurstLists()
	{
		if ( Allocator.SpareSeconds <= 0 || FrameNumber - burstTrimFrom < BurstSpareFrames ) return;
		if ( System.Diagnostics.Stopwatch.GetElapsedTime( burstTrimFromTicks ).TotalSeconds < BurstSpareSeconds ) return;

		var burst = false;
		for ( int q = 0; q < burstListsLow.Length; q++ ) burst |= burstListsLow[q] != int.MaxValue && burstListsLow[q] > BurstSpareLists;
		if ( burst )
		{
			burstListsLow.CopyTo( freeListsLow, 0 );
			TrimSpareLists();
			return;
		}

		StartBurstWindow();
	}

	void StartBurstWindow()
	{
		Array.Fill( burstListsLow, int.MaxValue );
		burstTrimFrom = FrameNumber;
		burstTrimFromTicks = System.Diagnostics.Stopwatch.GetTimestamp();
	}

	// Spread driver destruction across frames.
	readonly Queue<CommandList> listsToFree = new();
	internal const int ListsFreedPerFrame = 2;

	/// <summary>Spare lists taken out to be freed and not yet destroyed, for tests.</summary>
	internal int ListsWaitingToBeFreed => listsToFree.Count;

	bool ListsKeptLongEnough() => Allocator.SpareSeconds <= 0 || System.Diagnostics.Stopwatch.GetElapsedTime( listTrimFromTicks ).TotalSeconds >= CommandListSpareSeconds;

	/// <summary>Free the spare command lists every frame in the window left unused, past <see cref="KeptFreeCommandLists"/> (<see cref="TrimSpares"/>).</summary>
	void TrimSpareLists()
	{
		// A spare list's frame has finished: its descriptor pool can go at once
		for ( int q = 0; q < freeLists.Length; q++ )
		{
			int freed = 0;
			for ( int i = KeptFreeCommandLists; i < freeListsLow[q] && freeLists[q].TryTake( out var list ); i++ )
			{
				listsToFree.Enqueue( list );
				freed++;
			}

			freeListsLow[q] = int.MaxValue;
			commandListsFreed += freed;
			if ( q > 0 && computeQueue == graphicsQueue ) continue;

			// Release retained command memory after a large drop in demand. Smaller fluctuations would force the pools to grow again during recording.
			if ( freePoolsLow[q] != int.MaxValue ) commandMemoryReleases += QueueFor( (QueueType)q ).Pools.Trim( freePoolsLow[q], release: freed >= KeptFreeCommandLists );
			freePoolsLow[q] = int.MaxValue;
		}

		listTrimFrom = FrameNumber;
		listTrimFromTicks = System.Diagnostics.Stopwatch.GetTimestamp();
		StartBurstWindow();
	}

	void TrimSpareDescriptorPools()
	{
		for ( int i = DescriptorPoolsLow; i < freeDescriptorPoolsLow && freeDescriptorPools.TryTake( out var pool ); i++ )
			Vk.vkDestroyDescriptorPool( Vk.Device, pool, null );
		freeDescriptorPoolsLow = int.MaxValue;
	}

	int commandListsFreed;

	/// <summary>Spare command lists freed for going unused, for tests and reports.</summary>
	public int CommandListsFreed => commandListsFreed;

	int commandMemoryReleases;

	/// <summary>Spare command pools that gave their memory back (<see cref="TrimSpares"/>), for tests.</summary>
	internal int CommandMemoryReleases => commandMemoryReleases;

	/// <summary>Spare command lists of a queue, for tests.</summary>
	internal int FreeCommandLists( QueueType queue ) => freeLists[(int)queue].Count;

	/// <summary>
	/// A command list to record into. Pass it to <see cref="Submit"/> or <see cref="SubmitLater"/> when done, or call
	/// <see cref="CommandList.Discard"/> to give it up. The list is then recycled once its frame has finished on the GPU.
	/// </summary>
	public CommandList BeginCommandList( QueueType queue = QueueType.Graphics, string name = null ) => BeginList( queue, name, gate: true );

	/// <summary>
	/// <see cref="BeginCommandList(QueueType, string)"/>; a list made under a queue's submit lock (scope pairing) doesn't
	/// take the gate (<see cref="EnterGate"/>): a move takes that lock to send everything first, and would wait on it.
	/// </summary>
	CommandList BeginList( QueueType queue, string name, bool gate )
	{
		if ( queue == QueueType.Compute && !Capabilities.AsyncCompute ) queue = QueueType.Graphics;

		if ( !freeLists[(int)queue].TryTake( out var list ) ) list = new CommandList( this, QueueFor( queue ), queue );

		try
		{
			list.Begin( name, gate );
		}
		catch
		{
			list.Destroy();
			throw;
		}

		// Not while another thread switches frames (BeginFrame): in the frame and with the frame number it's recycled by
		lock ( frameSwitch )
		{
			list.Frame = FrameNumber;
			lock ( frame.Lists ) frame.Lists.Add( list );
		}
		return list;
	}

	/// <summary>
	/// Whether an image <see cref="SwapChain.Acquire"/> returned is acquired already, its semaphore signalled: KosmicKrisp's
	/// acquire returns once the layer's drawable is in hand. Elsewhere it may still be in use when acquire returns.
	/// </summary>
	static bool AcquireDoneOnReturn => OperatingSystem.IsMacOS();

	/// <summary>Called with the other queue's timeline semaphore and value each time a submission waits for that queue.</summary>
	internal Action<ulong, ulong> QueueWaitForTests { get; set; }

	/// <summary>
	/// Submit a recorded command list to its queue, after the work in <paramref name="waits"/> (on any queue). With a
	/// swap chain, it also waits for the image <see cref="SwapChain.Acquire"/> returned and lets it be presented. Returns
	/// the point on the queue's timeline that's reached when it's done.
	/// </summary>
	public SyncPoint Submit( CommandList list, ReadOnlySpan<SyncPoint> waits = default, SwapChain swapChain = null )
	{
		var queue = QueueFor( list.Queue );

		// Same-queue barriers order local work. At most one cross-queue timeline wait and one acquire semaphore are needed.
		var waitInfos = stackalloc VkSemaphoreSubmitInfo[2];
		var waitCount = 0u;

		try
		{
			DeviceQueue from = null;
			var latest = 0ul;
			foreach ( var wait in waits )
			{
				if ( !wait.IsValid ) continue;
				var other = QueueFor( wait.Queue );
				if ( other == queue || wait.Value <= latest ) continue;
				from = other;
				latest = wait.Value;
			}

			if ( from is not null )
			{
				// What it waits for has to reach the GPU first
				if ( latest > Volatile.Read( ref from.Flushed ) ) Flush( from );
				waitInfos[waitCount++] = new VkSemaphoreSubmitInfo { sType = VkStructureType.SemaphoreSubmitInfo, semaphore = from.Timeline, value = latest, stageMask = Bindings.Vk.Stage2AllCommands };
				QueueWaitForTests?.Invoke( from.Timeline, latest );
			}
		}
		catch
		{
			list.Discard();
			throw;
		}

		var signals = stackalloc VkSemaphoreSubmitInfo[2];
		var signalCount = 1u;

		// Wait for the drawable before taking queue locks because presentation may need them to return an image.
		if ( swapChain is not null && swapChain.WaitsForImages && swapChain.SubmitsForImage == 0 && !AcquireDoneOnReturn ) swapChain.WaitForAcquired();

		lock ( queue.SubmitLock )
		{
			// Publish queue, swap chain and layout changes only after Vulkan accepts the submission. Release the list's gate on either outcome.
			var value = 0ul;
			var pendingBefore = -1;
			var suspendedBefore = queue.Suspended;
			var accepted = false;
			try
			{
				list.EndForSubmit();
				ThrowIfLost( "vkQueueSubmit2" );

				// Only the first submission for an acquired image may consume its acquire semaphore and signal presentation.
				if ( swapChain is not null && swapChain.SubmitsForImage > 0 )
				{
					swapChain.RepeatedSubmits++;
					RememberEvent( "repeated submission for a swap chain image:", swapChain.SubmitsForImage );
					Warn( "Borealis.Vulkan.RepeatedSwapChainSubmit", "A swap chain image was submitted for twice before it was presented; the second went as an ordinary submission" + (swapChain.RepeatedSubmits == 1 ? " (first time, from:\n" + Environment.StackTrace + ")" : "") );
					swapChain = null;
				}

				// Other queues' work this one waits for, before the swap chain's acquire joins the waits
				var queueWaits = waitCount;
				if ( swapChain is not null )
				{
					if ( !swapChain.HasImage ) throw new InvalidOperationException( "The swap chain has no acquired image to submit for" );
					RememberEvent( "submitting for a swap chain image, list marker slot:", list.MarkerSlot );
					waitInfos[waitCount++] = new VkSemaphoreSubmitInfo { sType = VkStructureType.SemaphoreSubmitInfo, semaphore = swapChain.AcquireSemaphoreHandle, stageMask = Bindings.Vk.Stage2AllCommands };
					signals[signalCount++] = new VkSemaphoreSubmitInfo { sType = VkStructureType.SemaphoreSubmitInfo, semaphore = swapChain.PresentSemaphore, stageMask = Bindings.Vk.Stage2AllCommands };
				}

				// Pending lists go first. If the new list needs a separate wait, submit the pending lists as their own batch in the same call.
				// Keep them pending until Vulkan accepts the submission.
				var heldCount = 0;
				var heldValue = 0ul;
				VkCommandBufferSubmitInfo* held = null;
				if ( queueWaits > 0 || swapChain is not null && !AcquireDoneOnReturn )
				{
					if ( queue.Pending.Count > 0 && !IsLost )
					{
						// A scope the last held list left suspended ends with them
						if ( queue.Suspended is { } open )
						{
							queue.Pending.Add( ScopeList( queue, open.SuspendedTargets, Bindings.Vk.RenderingResuming ).Handle );
							queue.Suspended = null;
							suspendedBefore = null;
						}

						VkCommandBufferSubmitInfo* heldBuffers = stackalloc VkCommandBufferSubmitInfo[queue.Pending.Count];
						held = heldBuffers;
						heldCount = queue.Pending.Count;
						for ( int i = 0; i < heldCount; i++ ) held[i] = new VkCommandBufferSubmitInfo { sType = VkStructureType.CommandBufferSubmitInfo, commandBuffer = queue.Pending[i] };
						heldValue = queue.Submitted;
					}
					else FlushLocked( queue );
				}

				pendingBefore = queue.Pending.Count;
				PairScopes( queue, list );

				value = queue.Next();
				Remember( queue, value, list, queue.Pending.Count - heldCount );
				signals[0] = new VkSemaphoreSubmitInfo { sType = VkStructureType.SemaphoreSubmitInfo, semaphore = queue.Timeline, value = value, stageMask = Bindings.Vk.Stage2AllCommands };

				// A scope it leaves suspended ends in this submission: nothing after it can resume it
				var ending = list.EndsSuspended ? ScopeList( queue, list.SuspendedTargets, Bindings.Vk.RenderingResuming ) : null;
				var before = queue.Pending.Count - heldCount;
				var count = before + (ending is null ? 1 : 2);
				var commandBuffers = stackalloc VkCommandBufferSubmitInfo[count];
				for ( int i = 0; i < before; i++ ) commandBuffers[i] = new VkCommandBufferSubmitInfo { sType = VkStructureType.CommandBufferSubmitInfo, commandBuffer = queue.Pending[heldCount + i] };
				commandBuffers[before] = new VkCommandBufferSubmitInfo { sType = VkStructureType.CommandBufferSubmitInfo, commandBuffer = list.Handle };
				if ( ending is not null ) commandBuffers[count - 1] = new VkCommandBufferSubmitInfo { sType = VkStructureType.CommandBufferSubmitInfo, commandBuffer = ending.Handle };

				var submit = new VkSubmitInfo2
				{
					sType = VkStructureType.SubmitInfo2,
					waitSemaphoreInfoCount = waitCount,
					pWaitSemaphoreInfos = waitInfos,
					commandBufferInfoCount = (uint)count,
					pCommandBufferInfos = commandBuffers,
					signalSemaphoreInfoCount = signalCount,
					pSignalSemaphoreInfos = signals,
				};

				var submits = stackalloc VkSubmitInfo2[2];
				var submitCount = 0u;
				var heldSignal = new VkSemaphoreSubmitInfo { sType = VkStructureType.SemaphoreSubmitInfo, semaphore = queue.Timeline, value = heldValue, stageMask = Bindings.Vk.Stage2AllCommands };
				if ( heldCount > 0 )
				{
					submits[submitCount++] = new VkSubmitInfo2
					{
						sType = VkStructureType.SubmitInfo2,
						commandBufferInfoCount = (uint)heldCount,
						pCommandBufferInfos = held,
						signalSemaphoreInfoCount = 1,
						pSignalSemaphoreInfos = &heldSignal,
					};
				}

				submits[submitCount++] = submit;
				using var submitting = Enter( "vkQueueSubmit2" );
				using ( InCall( "vkQueueSubmit2"u8 ) ) QueueSubmit( queue, submitCount, submits );
				accepted = true;

				// Mark the list submitted immediately after Vulkan accepts it so later failures cannot free in-flight resources.
				var point = new SyncPoint( list.Queue, value );
				list.Submitted = point;
				SetMarkerPoint( list.MarkerSlot, queue.Type, value );
				queue.Pending.Clear();
				Volatile.Write( ref queue.Flushed, value );
				Interlocked.Increment( ref submissions );
				if ( swapChain is not null )
				{
					swapChain.SubmitsForImage++;
					swapChain.AcquireWaited( point );
				}

				using ( Zone( ZoneApplyLayouts ) ) ApplyLayouts( list );
				return point;
			}
			catch when ( !accepted )
			{
				// Restore the timeline value and scope pairing on failure. Held lists remain pending unless the device is lost.
				if ( pendingBefore >= 0 )
				{
					queue.Pending.RemoveRange( pendingBefore, queue.Pending.Count - pendingBefore );
					queue.Suspended = suspendedBefore;
				}

				if ( value != 0 ) queue.GiveBack( value );
				throw;
			}
			finally
			{
				list.LeaveGate();
			}
		}
	}

	/// <summary>
	/// <c>vkQueueSubmit2</c>, or the failure <see cref="FailSubmitsForTests"/> gives in its place.
	/// </summary>
	void QueueSubmit( DeviceQueue queue, uint count, VkSubmitInfo2* submits )
	{
		var result = FailSubmitsForTests;
		if ( result == VkResult.Success )
		{
			lock ( queue.HandleLock )
			{
				// Catch loss reported while we waited for the queue. A watcher can still report loss after this check.
				ThrowIfLost( "vkQueueSubmit2" );
				result = Vk.vkQueueSubmit2( queue.Handle, count, submits, 0 );
			}
		}
		if ( result < 0 )
		{
			if ( result != VkResult.ErrorDeviceLost ) ReportSubmitFailure( queue, result );
			Check( result, "vkQueueSubmit2", queue.Type );
		}
	}

	// A refused batch can be retried many times. Preserve the first caller and the lists before rollback.
	void ReportSubmitFailure( DeviceQueue queue, VkResult result )
	{
		if ( queue.LastRefusalAt == queue.Flushed ) return;
		queue.LastRefusalAt = queue.Flushed;
		try
		{
			var text = new System.Text.StringBuilder();
			text.Append( $"vkQueueSubmit2 {result}, frame {FrameNumber}, {queue.Type}: {queue.Pending.Count} held, submitted {queue.Submitted}, flushed {queue.Flushed}, last completed {queue.CompletedSeen}\n" );
			text.Append( $"Allocator: {Allocator.Used >> 20} MiB used, {Allocator.Reserved >> 20} MiB reserved, {Allocator.SystemFallbackBytes >> 20} MiB fallback\n" );
			lock ( recentSubmissions )
			{
				for ( int i = 1, shown = 0; i <= recentSubmissions.Length && shown < RecentSubmissionsShown; i++ )
				{
					var entry = recentSubmissions[(recentNext + recentSubmissions.Length - i) % recentSubmissions.Length];
					if ( entry.Queue != queue.Type || entry.HeldBefore == -2 ) continue;
					if ( entry.Value <= queue.Flushed ) break;
					text.Append( $"  {entry.Value} {entry.Name}\n" );
					shown++;
				}
			}
			text.Append( new StackTrace( false ) );
			var detail = text.ToString();
			crashReporter?.Breadcrumb( "gpu_submit", detail );
			Warn( "Borealis.Vulkan.SubmitFailed", detail );
		}
		catch ( Exception ) { } // Reporting must not mask the Vulkan error or prevent rollback.
	}

	/// <summary>A result <see cref="Submit"/> takes in place of calling <c>vkQueueSubmit2</c> while it isn't success, for the tests.</summary>
	internal VkResult FailSubmitsForTests { get; set; }

	/// <summary>
	/// Queue a recorded list for the next submission on its queue, preserving order. <see cref="Submit"/>,
	/// <see cref="Flush()"/> or a wait flushes pending lists.
	/// Returns the timeline point that signals completion.
	/// </summary>
	public SyncPoint SubmitLater( CommandList list )
	{
		var queue = QueueFor( list.Queue );
		lock ( queue.SubmitLock )
		{
			list.EndForSubmit();
			PairScopes( queue, list );
			var value = queue.Next();
			Remember( queue, value, list, -1 );
			SetMarkerPoint( list.MarkerSlot, queue.Type, value );
			queue.Pending.Add( list.Handle );
			queue.Suspended = list.EndsSuspended ? list : null;
			using ( Zone( ZoneApplyLayouts ) ) ApplyLayouts( list );
			list.LeaveGate();
			return list.Submitted = new SyncPoint( list.Queue, value );
		}
	}

	/// <summary>
	/// Before <paramref name="list"/> goes after the pending lists (with <see cref="DeviceQueue.SubmitLock"/> held): a
	/// rendering scope the last one left suspended that this one doesn't resume with matching rendering info is ended, and
	/// a scope this one resumes that nothing left suspended is begun, each by a list of its own between them.
	/// </summary>
	void PairScopes( DeviceQueue queue, CommandList list )
	{
		var open = queue.Suspended;
		queue.Suspended = null;
		if ( open is not null && !(list.StartsResumed && open.SuspendedTargets.Matches( list.ResumedTargets )) )
		{
			queue.Pending.Add( ScopeList( queue, open.SuspendedTargets, Bindings.Vk.RenderingResuming ).Handle );
			open = null;
		}

		if ( list.StartsResumed && open is null ) queue.Pending.Add( ScopeList( queue, list.ResumedTargets, Bindings.Vk.RenderingSuspending ).Handle );
	}

	/// <summary>A list holding one empty rendering scope on <paramref name="targets"/>, to pair suspended and resumed scopes.</summary>
	CommandList ScopeList( DeviceQueue queue, RenderingTargets targets, uint flags )
	{
		var list = BeginList( queue.Type, "Rendering scope pairing", gate: false );
		try
		{
			list.RecordScope( targets, flags );
		}
		catch
		{
			list.Discard();
			throw;
		}

		// The queue's from here, not a caller's closed list for the frame switch to carry
		list.EndForSubmit();
		Interlocked.Increment( ref scopePairings );
		lock ( recentSubmissions ) Tally( list );
		return list;
	}

	/// <summary>
	/// Lists added between submitted ones to end a rendering scope left suspended that the next didn't resume, or to begin one
	/// it resumed that nothing left suspended (<see cref="RenderingFlags"/>). For profiling and tests: each costs an empty
	/// render pass on the GPU.
	/// </summary>
	public long ScopePairings => Interlocked.Read( ref scopePairings );

	long scopePairings;

	/// <summary>Submit every list <see cref="SubmitLater"/> is holding, on every queue.</summary>
	public void Flush()
	{
		Flush( graphicsQueue );
		if ( computeQueue != graphicsQueue ) Flush( computeQueue );
	}

	void Flush( DeviceQueue queue )
	{
		lock ( queue.SubmitLock ) FlushLocked( queue );
	}

	void FlushLocked( DeviceQueue queue )
	{
		if ( queue.Pending.Count == 0 ) return;

		// Nothing reaches a lost device: what was held is dropped, its lists recycled with their frame
		if ( IsLost )
		{
			queue.Pending.Clear();
			queue.Suspended = null;
			return;
		}

		// A scope the last list left suspended ends in this submission
		if ( queue.Suspended is { } open )
		{
			queue.Pending.Add( ScopeList( queue, open.SuspendedTargets, Bindings.Vk.RenderingResuming ).Handle );
			queue.Suspended = null;
		}

		// The lists took values up to the queue's last; signalling it reaches all of them
		var value = queue.Submitted;
		var signal = new VkSemaphoreSubmitInfo { sType = VkStructureType.SemaphoreSubmitInfo, semaphore = queue.Timeline, value = value, stageMask = Bindings.Vk.Stage2AllCommands };
		var count = queue.Pending.Count;
		var commandBuffers = stackalloc VkCommandBufferSubmitInfo[count];
		for ( int i = 0; i < count; i++ ) commandBuffers[i] = new VkCommandBufferSubmitInfo { sType = VkStructureType.CommandBufferSubmitInfo, commandBuffer = queue.Pending[i] };

		var submit = new VkSubmitInfo2
		{
			sType = VkStructureType.SubmitInfo2,
			commandBufferInfoCount = (uint)count,
			pCommandBufferInfos = commandBuffers,
			signalSemaphoreInfoCount = 1,
			pSignalSemaphoreInfos = &signal,
		};

		using ( Enter( "vkQueueSubmit2 (held lists)" ) )
		{
			using ( InCall( "vkQueueSubmit2"u8 ) ) QueueSubmit( queue, 1, &submit );
			Interlocked.Increment( ref submissions );
			queue.Pending.Clear();
			Volatile.Write( ref queue.Flushed, value );
		}
	}

	// The last lists submitted, for what was in flight when the device is lost (DescribeRecentSubmissions)
	readonly (QueueType Queue, ulong Value, string Name, int HeldBefore, long Ticks, int Markers)[] recentSubmissions = new (QueueType, ulong, string, int, long, int)[1024];
	int recentNext;

	/// <summary>The latest submissions a loss report lists, after those around the first not finished.</summary>
	const int RecentSubmissionsShown = 48;

	/// <summary>
	/// Note something that isn't a submission among them (an acquire, a present, a frame starting), for loss reports: it's
	/// listed after the submissions made before it. <paramref name="what"/> is a constant, so nothing is made each frame.
	/// </summary>
	internal void RememberEvent( string what, long detail )
	{
		lock ( recentSubmissions )
		{
			recentSubmissions[recentNext] = (QueueType.Graphics, graphicsQueue.Submitted, what, -2, Stopwatch.GetTimestamp(), (int)detail);
			recentNext = (recentNext + 1) % recentSubmissions.Length;
		}
	}

	void Remember( DeviceQueue queue, ulong value, CommandList list, int heldBefore )
	{
		lock ( recentSubmissions )
		{
			recentSubmissions[recentNext] = (queue.Type, value, list.Name, heldBefore, Stopwatch.GetTimestamp(), list.MarkerSlot);
			recentNext = (recentNext + 1) % recentSubmissions.Length;
			list.SubmitOrder = ++submitOrder;
			Tally( list );
		}
	}

	/// <summary>
	/// What the lists submitted so far recorded, added up (<see cref="CommandList.Counts"/>): lists, rendering scopes begun
	/// (resumed ones included), barrier calls, those that wait for every stage, and resumed scopes. For profiling: take the
	/// difference over a run of frames.
	/// </summary>
	public (long Lists, long Scopes, long Barriers, long FullBarriers, long Resumed) Recorded
	{
		get { lock ( recentSubmissions ) return recorded; }
	}

	(long Lists, long Scopes, long Barriers, long FullBarriers, long Resumed) recorded;

	/// <summary>What the barrier calls of the lists submitted so far held, added up (<see cref="CommandList.BarrierDetail"/>).</summary>
	public BarrierCounts RecordedBarriers
	{
		get { lock ( recentSubmissions ) return recordedBarriers; }
	}

	BarrierCounts recordedBarriers;
	long submitOrder;

	void Tally( CommandList list )
	{
		var c = list.Counts;
		recorded = (recorded.Lists + 1, recorded.Scopes + c.Scopes, recorded.Barriers + c.Barriers, recorded.FullBarriers + c.FullBarriers, recorded.Resumed + c.Resumed);
		recordedBarriers.Add( list.BarrierDetail );
		if ( TimesBarriers ) System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault( barriersByList, list.Name ?? "", out _ ).Add( list.BarrierDetail );
	}

	readonly Dictionary<string, BarrierCounts> barriersByList = new();

	/// <summary>
	/// What the barrier calls of the lists submitted while <see cref="TimesBarriers"/> held, added up by list name, and start
	/// again.
	/// </summary>
	public Dictionary<string, BarrierCounts> TakeBarriersByList()
	{
		lock ( recentSubmissions )
		{
			var taken = new Dictionary<string, BarrierCounts>( barriersByList );
			barriersByList.Clear();
			return taken;
		}
	}

	/// <summary>
	/// Whether command lists time their barrier calls (<see cref="BarrierTicks"/>): recording the call and counting it, on
	/// whichever thread records the list.
	/// </summary>
	public bool TimesBarriers { get; set; }

	long barrierTicks;

	/// <summary><see cref="System.Diagnostics.Stopwatch"/> ticks spent in barrier calls while <see cref="TimesBarriers"/>.</summary>
	public long BarrierTicks => Interlocked.Read( ref barrierTicks );

	internal void AddBarrierTicks( long ticks ) => Interlocked.Add( ref barrierTicks, ticks );

	/// <summary>
	/// Report fault data, memory usage, queue timelines and recent submissions in order, with progress markers when enabled.
	/// Use pre-loss timeline readings because the driver may signal all pending work after loss.
	/// </summary>
	public string DescribeRecentSubmissions()
	{
		var text = new System.Text.StringBuilder();
		DescribeFault( text );
		text.Append( $"memory: {DescribeMemory()}; " );
		var seen = new Dictionary<QueueType, ulong>();
		foreach ( var queue in (DeviceQueue[])[graphicsQueue, computeQueue] )
		{
			seen[queue.Type] = queue.CompletedSeen;
			string now;
			try { now = IsLost ? "unknown" : queue.Completed.ToString(); } catch ( GpuException ) { now = "unknown"; }
			text.Append( $"{queue.Type} queue: submitted {queue.Submitted}, flushed {Volatile.Read( ref queue.Flushed )}, completed {seen[queue.Type]} when last read, {now} read now; " );
			if ( computeQueue == graphicsQueue ) break;
		}

		lock ( recentSubmissions )
		{
			// Include submissions around the first unfinished list, any partially executed lists and the most recent submissions.
			var now = Stopwatch.GetTimestamp();
			var skipped = false;
			for ( int i = 0; i < recentSubmissions.Length; i++ )
			{
				var (queue, value, name, held, ticks, markers) = recentSubmissions[(recentNext + i) % recentSubmissions.Length];
				if ( name is null && value == 0 ) continue;
				var completed = seen.GetValueOrDefault( queue );
				// An event's (held -2) last field is its detail, not a marker slot
				if ( i < recentSubmissions.Length - RecentSubmissionsShown && (value + 4 <= completed || value > completed + 16) && (held == -2 || !MarkersPartway( markers )) )
				{
					if ( !skipped ) text.Append( "\n  ..." );
					skipped = true;
					continue;
				}

				skipped = false;
				if ( held == -2 )
				{
					text.Append( $"\n  {name} {markers}, after {queue} {value} ({Stopwatch.GetElapsedTime( ticks, now ).TotalMilliseconds:F0} ms ago)" );
					continue;
				}

				var done = seen.GetValueOrDefault( queue ) >= value ? "done" : "not seen done";
				text.Append( $"\n  {queue} {value} {name} ({(held < 0 ? "held" : $"with {held} held")}, {Stopwatch.GetElapsedTime( ticks, now ).TotalMilliseconds:F0} ms ago) {done}{DescribeMarkers( markers )}" );
			}
		}

		text.Append( '\n' ).Append( DescribeBreadcrumbs() );
		return text.ToString();
	}

	/// <summary>The driver's VK_EXT_device_fault report after the device is lost: its description and the faulting addresses.</summary>
	void DescribeFault( System.Text.StringBuilder text )
	{
		if ( !faultReports || Vk.vkGetDeviceFaultInfoEXT == null )
		{
			text.Append( "no device fault report; " );
			return;
		}

		if ( ReadFault() is not { } fault )
		{
			text.Append( "no device fault report (the driver hasn't said the device is lost); " );
			return;
		}

		if ( fault.Problem is not null )
		{
			text.Append( $"{fault.Problem}; " );
			return;
		}

		ReadOnlySpan<string> kinds = ["none", "read invalid", "write invalid", "execute invalid", "ip unknown frame", "ip invalid frame", "ip fault frame"];
		text.Append( $"device fault: \"{fault.Description}\", {fault.Addresses.Length} addresses, {fault.Vendors.Length} vendor records" );
		foreach ( var (type, address, precisionReported) in fault.Addresses )
		{
			var kind = type >= 0 && type < kinds.Length ? kinds[type] : type.ToString();
			text.Append( $"\n  fault address {kind} 0x{address:X} (precision 0x{precisionReported:X})" );

			// The address is anywhere in its precision's power-of-two block
			var precision = Math.Max( precisionReported, 1UL );
			text.Append( $": {DescribeAddress( address & ~(precision - 1), precision )}" );
		}

		foreach ( var (description, code, data) in fault.Vendors ) text.Append( $"\n  vendor \"{description}\" code 0x{code:X} data 0x{data:X}" );
		text.Append( "\n" );
	}

	/// <summary>Submissions made to the GPU (<c>vkQueueSubmit2</c> calls) so far, on every queue. For profiling and tests.</summary>
	public long Submissions => Interlocked.Read( ref submissions );

	long submissions;

	/// <summary>Wait on the CPU until the GPU reaches <paramref name="point"/>.</summary>
	public void Wait( SyncPoint point ) => WaitFor( point, QueueWaitReason.Caller );

	// As Wait, counted as reason (QueueWaitTicksFor)
	internal void WaitFor( SyncPoint point, QueueWaitReason reason )
	{
		var queue = QueueFor( point.Queue );
		if ( point.Value > Volatile.Read( ref queue.Flushed ) ) Flush( queue );
		Waited( reason, queue.Wait( point.Value ) );
	}

	/// <summary>Whether the GPU has reached <paramref name="point"/>.</summary>
	public bool IsComplete( SyncPoint point ) => QueueFor( point.Queue ).HasReached( point.Value );

	/// <summary>
	/// Whether the GPU has finished frame <paramref name="frameNumber"/> (a <see cref="FrameNumber"/>): it has closed, and each
	/// queue has reached where it had got when it closed. Never waits. For reading what a frame's lists copied to the CPU.
	/// </summary>
	public bool IsFrameComplete( ulong frameNumber )
	{
		lock ( frameSwitch )
		{
			var now = FrameNumber;
			if ( frameNumber >= now ) return false;

			// Its slot keeps where the queues had got until the frame that uses it next closes; one before that began only
			// once the GPU had finished it
			if ( now - frameNumber > (ulong)FramesInFlight ) return true;
			var closed = frames[(int)(frameNumber % (ulong)FramesInFlight)];
			return graphicsQueue.HasReached( closed.Graphics ) && computeQueue.HasReached( closed.Compute );
		}
	}

	/// <summary>The last point sent to the GPU on a queue: lists waiting to go with the next submission aren't in it.</summary>
	public SyncPoint LastFlushed( QueueType queue ) => new( queue, Volatile.Read( ref QueueFor( queue ).Flushed ) );

	/// <summary>
	/// Wait on the CPU until the GPU reaches <paramref name="point"/>, which must have been sent to it (<see cref="LastFlushed"/>),
	/// or until <paramref name="timeout"/> passes: true once it has (or the device is lost), false on the timeout.
	/// A timeout here doesn't mark the device lost.
	/// </summary>
	public bool TryWait( SyncPoint point, TimeSpan timeout )
	{
		var queue = QueueFor( point.Queue );
		if ( WatchReached( point ) ) return true;
		if ( point.Value > Volatile.Read( ref queue.Flushed ) ) throw new InvalidOperationException( $"{queue.Type} {point.Value} hasn't been sent to the GPU" );

		var semaphore = queue.Timeline;
		var value = point.Value;
		var info = new VkSemaphoreWaitInfo { sType = VkStructureType.SemaphoreWaitInfo, semaphoreCount = 1, pSemaphores = &semaphore, pValues = &value };
		return TryWaitDone( Vk.vkWaitSemaphores( Vk.Device, &info, (ulong)Math.Max( 0, timeout.Ticks ) * 100 ), point );
	}

	/// <summary>
	/// A host watcher treats device loss as completion so the frame thread can report it. A timeout leaves the wait
	/// pending.
	/// </summary>
	internal bool TryWaitDone( VkResult result, SyncPoint point )
	{
		if ( result == VkResult.Timeout ) return false;
		if ( DriverSaysLost( result, "vkWaitSemaphores", point.Queue ) ) return true;
		result.Check( "vkWaitSemaphores" );

		// A driver can wake a successful wait by signalling UINT64_MAX. Check it as WaitForTimeline does.
		return WatchReached( point );
	}

	bool WatchReached( SyncPoint point )
	{
		// The counter query itself can report loss before or after the wait.
		try { return IsLost || QueueFor( point.Queue ).HasReached( point.Value ); }
		catch ( GpuException e ) when ( e.Result == (int)VkResult.ErrorDeviceLost ) { return true; }
	}

	/// <summary>The last point submitted to a queue.</summary>
	public SyncPoint LastSubmitted( QueueType queue ) => new( queue, QueueFor( queue ).Submitted );

	internal void Register( SwapChain swapChain )
	{
		lock ( swapChains ) swapChains.Add( swapChain );
	}

	/// <summary>Each swap chain's acquired images not waited for yet, and whether they were given back (<see cref="SwapChain.DescribeAcquires"/>).</summary>
	string DescribeAcquires()
	{
		SwapChain[] chains;
		lock ( swapChains ) chains = swapChains.ToArray();
		var text = "";
		foreach ( var chain in chains ) text += chain.DescribeAcquires();
		return text;
	}

	internal void Unregister( SwapChain swapChain )
	{
		lock ( swapChains ) swapChains.Remove( swapChain );
	}

	//
	// Copies outside any frame, which wait
	//

	// The device and copy list used by this thread's outer upload scope.
	[ThreadStatic] static Device deferringDevice;
	[ThreadStatic] static CommandList deferredList;

	/// <summary>
	/// The outer scope batches this thread's upload copies for its device and queues them with a visibility barrier on disposal.
	/// Mapped-buffer writes happen immediately.
	/// </summary>
	public UploadScope DeferUploads()
	{
		if ( deferringDevice is not null ) return default;
		deferringDevice = this;
		return new UploadScope( this );
	}

	/// <summary>See <see cref="DeferUploads"/>.</summary>
	public readonly struct UploadScope : IDisposable
	{
		readonly Device device;

		internal UploadScope( Device device ) => this.device = device;

		/// <summary>Send what the scope recorded with the next submission.</summary>
		public void Dispose()
		{
			if ( device is null ) return;
			var list = deferredList;
			deferringDevice = null;
			deferredList = null;
			if ( list is null ) return;

			try
			{
				list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead );
			}
			catch
			{
				list.Discard();
				throw;
			}
			device.SubmitLater( list );
		}
	}

	// The list this thread's writes go into while it defers them, or null
	CommandList DeferredUploads()
	{
		if ( deferringDevice != this ) return null;
		if ( deferredList is not null ) return deferredList;

		var list = BeginCommandList( QueueType.Graphics, "Deferred uploads" );
		list.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite );
		return deferredList = list;
	}

	/// <summary>
	/// The list this thread's writes go into in a <see cref="DeferUploads"/> scope (begun on first use), or null outside one:
	/// for other loading work (a new texture's clear) to go with them rather than in a submission of its own. Transfers only:
	/// the scope ends it with a barrier from transfers to everything after.
	/// </summary>
	public CommandList DeferredList => DeferredUploads();

	long deferredBytes;

	/// <summary>Bytes written in <see cref="DeferUploads"/> scopes so far, for capping how much a frame uploads.</summary>
	public long DeferredUploadBytes => Interlocked.Read( ref deferredBytes );

	/// <summary>
	/// Copy <paramref name="data"/> into a buffer at <paramref name="offset"/> now, and wait for it (or, in a
	/// <see cref="DeferUploads"/> scope, with the scope's list). For loading; per-frame data goes through
	/// <see cref="CommandList.UpdateBuffer"/>. The caller must synchronize uses of the destination range on other queues.
	/// Mapped buffers are written directly by the CPU; the caller must ensure no in-flight work on any queue uses that range.
	/// </summary>
	public void WriteBuffer( BufferHandle buffer, ReadOnlySpan<byte> data, long offset = 0 )
	{
		ref var record = ref Get( buffer );
		ArgumentOutOfRangeException.ThrowIfNegative( offset );
		ArgumentOutOfRangeException.ThrowIfGreaterThan( offset, record.Size );
		ArgumentOutOfRangeException.ThrowIfGreaterThan( (long)data.Length, record.Size - offset, nameof( data ) );

		if ( record.Memory.Mapped != 0 )
		{
			data.CopyTo( new Span<byte>( (void*)(record.Memory.Mapped + (nint)offset), data.Length ) );
			return;
		}

		if ( DeferredUploads() is { } deferred )
		{
			deferred.UpdateBuffer( buffer, data, offset );
			Interlocked.Add( ref deferredBytes, data.Length );
			return;
		}

		var list = BeginCommandList( QueueType.Graphics, "WriteBuffer" );
		try
		{
			list.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite );
			list.UpdateBuffer( buffer, data, offset );

			// Waiting for the copy doesn't make it visible to the GPU's later reads: this does, as a deferred scope's end does
			list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead );
		}
		catch
		{
			list.Discard();
			throw;
		}
		SubmitAndRecycle( list );
	}

	/// <summary>
	/// Wait for the submitted copy and recycle its list immediately so uploads before the first frame can reuse memory.
	/// Returns false if completion cannot be confirmed.
	/// </summary>
	bool SubmitAndRecycle( CommandList list, QueueWaitReason reason = QueueWaitReason.Upload )
	{
		var point = Submit( list );
		WaitFor( point, reason );
		var done = SeenToFinish( point );
		TryRecycle( list, point );
		return done;
	}

	/// <summary>
	/// Recycle a completed list before its frame ends. Returns false if the list is still in flight or belongs to an
	/// earlier frame.
	/// </summary>
	public bool TryRecycle( CommandList list, SyncPoint submitted )
	{
		if ( !submitted.IsValid || !IsComplete( submitted ) ) return false;

		// Under the frame switch, and only a list begun in the current frame: never one a switch going on is recycling
		lock ( frameSwitch )
		{
			lock ( frame.Lists )
			{
				if ( list.Submitted != submitted || list.Frame != FrameNumber || !frame.Lists.Remove( list ) ) return false;
			}
		}

		list.Recycle();
		freeLists[(int)list.Queue].Add( list );
		return true;
	}

	/// <summary>
	/// Copy <paramref name="data"/> into a buffer, with the same synchronization requirements as the byte overload.
	/// </summary>
	public void WriteBuffer<T>( BufferHandle buffer, ReadOnlySpan<T> data, long offset = 0 ) where T : unmanaged => WriteBuffer( buffer, MemoryMarshal.AsBytes( data ), offset );

	/// <summary>
	/// Write tightly packed rows to one mip and layer and leave it in <see cref="ImageLayout.ShaderRead"/>.
	/// Wait for the copy unless inside <see cref="DeferUploads"/>. Use <see cref="ImageLayout.Undefined"/> for new contents or to discard prior contents.
	/// </summary>
	public void WriteTexture( TextureHandle texture, ReadOnlySpan<byte> data, int mip = 0, int layer = 0, ImageLayout from = ImageLayout.Undefined )
	{
		var info = InfoOf( texture );
		WriteTextureRows( texture, data, mip, layer, 0, Math.Max( info.Height >> mip, 1 ), from );
	}

	/// <summary>
	/// As <see cref="WriteTexture"/>, only the band of a 2D mip's <paramref name="height"/> texel rows from <paramref name="y"/>
	/// (a multiple of the format's block height): a mip written a band at a time, each band after the first from
	/// <see cref="ImageLayout.ShaderRead"/> so the bands before it stay.
	/// </summary>
	public void WriteTextureRows( TextureHandle texture, ReadOnlySpan<byte> data, int mip, int layer, int y, int height, ImageLayout from )
	{
		var deferred = DeferredUploads();
		var list = deferred ?? BeginCommandList( QueueType.Graphics, "WriteTexture" );
		try
		{
			var info = InfoOf( texture );
			list.Barrier( new TextureBarrier
			{
				Texture = texture,
				OldLayout = from,
				NewLayout = ImageLayout.CopyDestination,
				SourceStage = PipelineStage.AllCommands,
				SourceAccess = MemoryAccess.MemoryWrite,
				DestinationStage = PipelineStage.Transfer,
				DestinationAccess = MemoryAccess.TransferWrite,
				BaseMip = mip,
				MipCount = 1,
				BaseLayer = layer,
				LayerCount = 1,
			} );

			list.UpdateTexture( texture, data, mip, layer, Math.Max( info.Width >> mip, 1 ), height, 0, y );
			list.Barrier( new TextureBarrier
			{
				Texture = texture,
				OldLayout = ImageLayout.CopyDestination,
				NewLayout = ImageLayout.ShaderRead,
				SourceStage = PipelineStage.Transfer,
				SourceAccess = MemoryAccess.TransferWrite,
				DestinationStage = PipelineStage.AllCommands,
				DestinationAccess = MemoryAccess.MemoryRead,
				BaseMip = mip,
				MipCount = 1,
				BaseLayer = layer,
				LayerCount = 1,
			} );
		}
		catch
		{
			if ( deferred is null ) list.Discard();
			throw;
		}

		if ( deferred is null ) SubmitAndRecycle( list );
		else Interlocked.Add( ref deferredBytes, data.Length );
	}

	/// <summary>
	/// Point the bindless table's vertex cache (binding 49) or pipeline texture indices (binding 60) at a storage buffer.
	/// Only while no submitted work reads them.
	/// </summary>
	public void SetBindlessBuffer( int binding, BufferHandle buffer )
	{
		if ( binding != ShaderAbi.BindlessVertexCache && binding != ShaderAbi.BindlessPipelineTextures ) throw new ArgumentException( $"Binding {binding} isn't a bindless buffer" );
		ref var record = ref Get( buffer );
		Bindless.SetBuffer( binding, record.Buffer, (ulong)record.Size );
		if ( binding == ShaderAbi.BindlessVertexCache ) vertexCacheBuffer = buffer;
		else pipelineTexturesBuffer = buffer;
	}

	/// <summary>
	/// A storage buffer's slot in the bindless raw buffer array (<c>g_bindless_VertexBuffers</c>, binding 63), added the
	/// first time it's asked for and freed with the buffer. Ask before recording work that reads it, at any time: the slot
	/// is written while no recorded or submitted work reads it, which every device Borealis.Vulkan admits allows.
	/// </summary>
	public int BindlessIndex( BufferHandle buffer ) => TryBindlessIndex( buffer, out var slot ) ? slot : throw new GpuException( $"The bindless table is out of raw buffer slots ({Bindless.BufferCount})" );

	/// <summary>
	/// <see cref="BindlessIndex(BufferHandle)"/> for a buffer whose slot a shader names in 10 bits (a GPU-driven frame chunk,
	/// which the ids name): from the slots under <see cref="BindlessTable.EncodableBuffers"/> first, which other buffers take
	/// last. Past them only when they're all taken.
	/// </summary>
	public int EncodableBindlessIndex( BufferHandle buffer ) => TryBindlessIndex( buffer, out var slot, 0, encodable: true ) ? slot : throw new GpuException( $"The bindless table is out of raw buffer slots ({Bindless.BufferCount})" );

	/// <summary>
	/// Bumped as a raw buffer slot is written on a device without update-after-bind for storage buffers: a list binds the
	/// bindless set again before its next draw or dispatch once it moves (<see cref="CommandList"/>).
	/// </summary>
	internal int BindlessEpoch;

	/// <summary>How many slots the bindless raw buffer array has.</summary>
	public int RawBufferSlots => Bindless.BufferCount;

	/// <summary>
	/// As <see cref="BindlessIndex(BufferHandle)"/>, or false when no more than <paramref name="reserve"/> slots of the raw
	/// buffer array are left: for buffers that can be read another way without one, leaving the rest to those that can't.
	/// </summary>
	public bool TryBindlessIndex( BufferHandle buffer, out int slot, int reserve = 0, bool encodable = false )
	{
		ref var record = ref Get( buffer );

		// Acquire: a slot seen here was published after its descriptor was written and the epoch moved (below)
		slot = Volatile.Read( ref record.BindlessSlot ) - 1;
		if ( slot >= 0 ) return true;
		if ( (record.Usage & BufferUsage.Storage) == 0 ) throw new ArgumentException( $"{record.Name} isn't a storage buffer" );

		var gated = EnterGate();
		try
		{
			lock ( Bindless )
			{
				slot = record.BindlessSlot - 1;
				if ( slot >= 0 ) return true;
				if ( !Bindless.TryAddBuffer( record.Buffer, 0, (ulong)record.Size, out slot, reserve, encodable ) ) return false;

				// Publish the slot only after writing its descriptor and advancing the epoch. Recording threads that see the slot must also see the need to rebind.
				if ( !Bindless.BuffersUpdateAfterBind ) Interlocked.Increment( ref BindlessEpoch );
				Volatile.Write( ref record.BindlessSlot, slot + 1 );
				return true;
			}
		}
		finally
		{
			if ( gated ) ExitGate();
		}
	}

	void DestroyFrames()
	{
		if ( frames is null ) return;
		FinishResets();

		foreach ( var f in frames )
		{
			foreach ( var list in f.Lists ) list.Destroy();
			f.Lists.Clear();
		}

		foreach ( var bag in freeLists )
		{
			while ( bag.TryTake( out var list ) ) list.Destroy();
		}

		while ( listsToFree.TryDequeue( out var spare ) ) spare.Destroy();
		graphicsQueue.Pools.Destroy();
		if ( computeQueue != graphicsQueue ) computeQueue.Pools.Destroy();

		foreach ( var pages in FreePages )
		{
			while ( pages.TryTake( out var page ) ) DestroyPage( page );
		}

		lock ( freeBigPages )
		{
			foreach ( var page in freeBigPages ) DestroyPage( page );
			freeBigPages.Clear();
			freeBigPageBytes = 0;
		}

		// Pools being made ahead first
		while ( Volatile.Read( ref makingDescriptorPools ) != 0 ) Thread.Sleep( 1 );
		while ( freeDescriptorPools.TryTake( out var pool ) ) Vk.vkDestroyDescriptorPool( Vk.Device, pool, null );
	}
}

/// <summary>
/// A chunk of always-mapped upload memory a command list sub-allocates per-frame data from.
/// </summary>
internal sealed class UploadPage
{
	public BufferHandle Buffer;
	public ulong VkBuffer;
	public nint Mapped;
	public long Size;
	public long Used;

	/// <summary>Its size's index in <see cref="CommandList.PageSizes"/>, or -1 for a page made for one big request.</summary>
	public int Class;

	/// <summary>For a big one kept free (<see cref="Device.ReturnBigPage"/>): the frame it was given back in.</summary>
	public ulong FreeFrame;
}
