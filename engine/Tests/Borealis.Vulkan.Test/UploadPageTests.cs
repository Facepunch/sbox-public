using Borealis.Gpu;
using Borealis.Vulkan;

namespace BorealisVulkanTests;

/// <summary>
/// Upload pages a burst of uploads took (a map's load) are freed once they've gone unused for a while, down to a spare
/// kept for later lists, rather than held mapped for good.
/// </summary>
[TestClass]
public class UploadPageTests : GpuTest
{
	[TestMethod]
	public void IdlePagesAreFreed()
	{
		for ( ulong i = 0; i <= 2 * Device.UploadPageIdleFrames; i++ ) Device.BeginFrame();
		var reserved = Device.MemoryUsage.Reserved;
		var list = Device.BeginCommandList( QueueType.Graphics, "Burst" );
		for ( int i = 0; i < 24; i++ ) list.AllocateUpload( 3 << 20 );
		Device.Wait( Device.Submit( list ) );

		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();

		// Pages the burst's misses had made ahead are among the free ones once made
		var clock = System.Diagnostics.Stopwatch.StartNew();
		while ( Device.MakingUploadPagesAhead && clock.Elapsed.TotalSeconds < 10 ) System.Threading.Thread.Sleep( 5 );
		Assert.IsTrue( Device.FreePages[2].Count >= 24, $"the burst's pages are free for reuse ({Device.FreePages[2].Count})" );
		Assert.IsTrue( Device.FreePages[2].TryPeek( out var page ) && Device.Get( page.Buffer ).Memory.Block.Dedicated, "each page is its own allocation" );

		// Idle for a whole window of frames: up to two windows after the burst
		for ( ulong i = 0; i <= 2 * Device.UploadPageIdleFrames; i++ ) Device.BeginFrame();
		Assert.AreEqual( Device.KeptFreeUploadPages + Device.ExtraFreeUploadPages[2], Device.FreePages[2].Count );

		// The pages freed were those in the emptiest blocks, so the burst's blocks went back (once the allocator stops keeping
		// an empty one) but for the spare's
		for ( ulong i = 0; i <= Borealis.Vulkan.Memory.MemoryAllocator.SpareFrames; i++ ) Device.BeginFrame();
		Assert.IsTrue( Device.MemoryUsage.Reserved - reserved <= (long)Device.Allocator.BlockSize, $"{(Device.MemoryUsage.Reserved - reserved) >> 20} MiB more reserved than before the burst" );
	}

	/// <summary>
	/// A request bigger than the biggest page (a streamed texture's large mip) takes a page of its own, kept when its list is
	/// done for the next big request rather than freed, until it's gone unused for a while: each was an allocation from the
	/// driver on the thread writing it, and its free later.
	/// </summary>
	[TestMethod]
	public void BigPagesAreKeptForTheNextBigRequests()
	{
		for ( ulong i = 0; i <= 2 * Device.UploadPageIdleFrames; i++ ) Device.BeginFrame();
		Assert.AreEqual( 0, Device.FreeBigPageCount, "none kept before" );
		var made = Device.BigPagesMade;
		var reused = Device.BigPagesReused;

		var list = Device.BeginCommandList( QueueType.Graphics, "Big mip" );
		list.AllocateUpload( 9 << 20 );
		Device.Wait( Device.Submit( list ) );
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
		Assert.AreEqual( 1, Device.FreeBigPageCount, "kept once its list is done" );
		Assert.AreEqual( made + 1, Device.BigPagesMade );

		// A smaller big request takes it again; one bigger than it makes another
		list = Device.BeginCommandList( QueueType.Graphics, "Big mips" );
		list.AllocateUpload( 12 << 20 );
		list.AllocateUpload( 20 << 20 );
		Device.Wait( Device.Submit( list ) );
		Assert.AreEqual( reused + 1, Device.BigPagesReused, "the 16 MiB page held the 12 MiB request" );
		Assert.AreEqual( made + 2, Device.BigPagesMade, "a 32 MiB page made for the 20 MiB one" );

		// Unused for a window of frames: freed, one a frame
		for ( ulong i = 0; i <= Device.UploadPageIdleFrames + 8; i++ ) Device.BeginFrame();
		Assert.AreEqual( 0, Device.FreeBigPageCount, "freed once idle" );
	}

	/// <summary>
	/// Pages each frame takes aren't trimmed: the free count at a frame's start overstated the spare by what the frame then
	/// took, so every window freed small pages the next frame made again (Construct's steady frames made a few each time).
	/// </summary>
	[TestMethod]
	public void PagesFramesTakeAreKept()
	{
		for ( ulong i = 0; i <= 2 * Device.UploadPageIdleFrames; i++ ) Device.BeginFrame();
		var made = Device.UploadPagesMadeBySize[0];

		// Six lists a frame, a small page each
		var frames = 3 * Device.UploadPageIdleFrames;
		for ( ulong i = 0; i <= frames; i++ )
		{
			for ( int l = 0; l < 6; l++ )
			{
				var list = Device.BeginCommandList( QueueType.Graphics, "Small" );
				list.AllocateUpload( 1024 );
				Device.Submit( list );
			}

			Device.BeginFrame();
		}

		var madeSince = Device.UploadPagesMadeBySize[0] - made;
		Assert.IsTrue( madeSince <= 6 * (Device.FramesInFlight + 2), $"{madeSince} small pages made over {frames} frames that take six each" );
	}

	/// <summary>
	/// A size whose trimmed pages had to be made again keeps one more free from then on, up to
	/// <see cref="Device.MaxExtraFreeUploadPages"/>: a frame that needs more every few seconds doesn't make them after every trim.
	/// </summary>
	[TestMethod]
	public void SizesMadeAgainAfterATrimKeepMore()
	{
		for ( ulong i = 0; i <= 2 * Device.UploadPageIdleFrames; i++ ) Device.BeginFrame();
		var extra = Device.ExtraFreeUploadPages[2];

		for ( int round = 0; round < 2; round++ )
		{
			// A burst, then idle until it's trimmed, then the burst again
			var list = Device.BeginCommandList( QueueType.Graphics, "Burst" );
			for ( int i = 0; i < 4; i++ ) list.AllocateUpload( 3 << 20 );
			Device.Wait( Device.Submit( list ) );

			// The next frame makes pages ahead for the burst's misses on a worker: wait for them, so they're free before the
			// window the trim looks at rather than landing after it (a starved thread pool under parallel suites made them late)
			Device.BeginFrame();
			var clock = System.Diagnostics.Stopwatch.StartNew();
			while ( Device.MakingUploadPagesAhead && clock.Elapsed.TotalSeconds < 30 ) System.Threading.Thread.Sleep( 5 );
			Assert.IsFalse( Device.MakingUploadPagesAhead, "the pages made ahead were made" );
			for ( ulong i = 1; i <= 2 * Device.UploadPageIdleFrames; i++ ) Device.BeginFrame();
		}

		Assert.IsTrue( Device.ExtraFreeUploadPages[2] > extra || Device.ExtraFreeUploadPages[2] == Device.MaxExtraFreeUploadPages, $"kept {Device.ExtraFreeUploadPages[2]} more (was {extra})" );
		Assert.AreEqual( Device.KeptFreeUploadPages + Device.ExtraFreeUploadPages[2], Device.FreePages[2].Count );
	}

	/// <summary>
	/// The extra free pages a size keeps for pages made again after a trim go once it's made none for
	/// <see cref="Device.ExtraFreeUploadPagesQuietTrims"/> trims in a row: each map load made again the pages the menu's trims
	/// freed, so every load kept one more of each size for good.
	/// </summary>
	[TestMethod]
	public void ExtraPagesGoOnceTheSizeGoesUnmade()
	{
		for ( ulong i = 0; i <= 2 * Device.UploadPageIdleFrames; i++ ) Device.BeginFrame();

		// Bursts, each trimmed and made again: a load after the menu, a few times
		for ( int round = 0; round < 3; round++ )
		{
			var list = Device.BeginCommandList( QueueType.Graphics, "Burst" );
			for ( int i = 0; i < 4; i++ ) list.AllocateUpload( 3 << 20 );
			Device.Wait( Device.Submit( list ) );
			Device.BeginFrame();
			var clock = System.Diagnostics.Stopwatch.StartNew();
			while ( Device.MakingUploadPagesAhead && clock.Elapsed.TotalSeconds < 30 ) System.Threading.Thread.Sleep( 5 );
			for ( ulong i = 1; i <= 2 * Device.UploadPageIdleFrames; i++ ) Device.BeginFrame();
		}

		Assert.IsTrue( Device.ExtraFreeUploadPages[2] > 0, "bursts made again after trims keep more" );

		// Idle: no page of the size made, trim after trim
		for ( ulong i = 0; i <= (ulong)(Device.MaxExtraFreeUploadPages + 1) * Device.ExtraFreeUploadPagesQuietTrims * Device.UploadPageIdleFrames; i++ ) Device.BeginFrame();
		Assert.AreEqual( 0, Device.ExtraFreeUploadPages[2], "the extra kept goes once the size goes unmade" );
		Assert.AreEqual( Device.KeptFreeUploadPages, Device.FreePages[2].Count, "down to the one spare" );
	}

	/// <summary>
	/// Upload pages don't share blocks with long-lived upload buffers: a small table made among a load's pages kept a 16 MiB
	/// block each once the pages around it had gone (Construct's meshlet runs, 29 MiB at the menu).
	/// </summary>
	[TestMethod]
	public void PagesAreKeptApartFromLongLivedBuffers()
	{
		var list = Device.BeginCommandList( QueueType.Graphics, "Pages" );
		list.AllocateUpload( 1024 );
		Device.Wait( Device.Submit( list ) );
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
		Assert.IsTrue( Device.FreePages[0].TryPeek( out var page ), "a small page is free" );

		var table = Device.CreateBuffer( new BufferInfo { Size = 64 << 10, Usage = BufferUsage.Storage, Memory = MemoryLocation.Upload, Name = "Long-lived table" } );
		try
		{
			var pageBlock = Device.Get( page.Buffer ).Memory.Block;
			var tableBlock = Device.Get( table ).Memory.Block;
			Assert.AreNotSame( pageBlock, tableBlock );
			Assert.IsTrue( pageBlock.Content && !tableBlock.Content, "pages in blocks of their own kind" );
		}
		finally
		{
			Device.Destroy( table );
		}
	}

	/// <summary>
	/// With <see cref="CommandList.SharedPages"/>, a burst's biggest pages share large blocks rather than each being a driver
	/// allocation of its own, and still go back once idle.
	/// </summary>
	[TestMethod]
	public void SharedPagesTakeFewDriverAllocations()
	{
		var shared = CommandList.SharedPages;
		CommandList.SharedPages = true;
		try
		{
			for ( ulong i = 0; i <= 2 * Device.UploadPageIdleFrames; i++ ) Device.BeginFrame();
			var reserved = Device.MemoryUsage.Reserved;
			var allocations = Device.Allocator.DriverAllocations;
			var list = Device.BeginCommandList( QueueType.Graphics, "Burst" );
			for ( int i = 0; i < 24; i++ ) list.AllocateUpload( 3 << 20 );
			Device.Wait( Device.Submit( list ) );
			for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
			var clock = System.Diagnostics.Stopwatch.StartNew();
			while ( Device.MakingUploadPagesAhead && clock.Elapsed.TotalSeconds < 10 ) System.Threading.Thread.Sleep( 5 );

			var made = Device.Allocator.DriverAllocations - allocations;
			Assert.IsTrue( Device.FreePages[2].Count >= 24, $"the burst's pages are free for reuse ({Device.FreePages[2].Count})" );
			Assert.IsTrue( made <= 4, $"{made} driver allocations for {Device.FreePages[2].Count} pages" );
			Assert.IsTrue( Device.FreePages[2].TryPeek( out var page ) && !Device.Get( page.Buffer ).Memory.Block.Dedicated, "pages share blocks" );

			// Idle: the pages go but for the spare, and their blocks with them
			for ( ulong i = 0; i <= 2 * Device.UploadPageIdleFrames; i++ ) Device.BeginFrame();
			Assert.AreEqual( Device.KeptFreeUploadPages + Device.ExtraFreeUploadPages[2], Device.FreePages[2].Count );
			for ( ulong i = 0; i <= Borealis.Vulkan.Memory.MemoryAllocator.SpareFrames; i++ ) Device.BeginFrame();
			Assert.IsTrue( Device.MemoryUsage.Reserved - reserved <= (long)Borealis.Vulkan.Memory.MemoryAllocator.LargeBlockSize, $"{(Device.MemoryUsage.Reserved - reserved) >> 20} MiB more reserved than before the burst" );
		}
		finally
		{
			CommandList.SharedPages = shared;
		}
	}

	/// <summary>
	/// A frame whose lists had to make pages of the biggest size (none free) has twice as many made on a worker when the next
	/// frame starts, so a burst's next frames find them free instead of each list waiting for the driver.
	/// </summary>
	[TestMethod]
	public void MissedPagesAreMadeAheadForTheNextFrame()
	{
		// Two windows first, so free pages other tests left are trimmed to the spare
		for ( ulong i = 0; i <= 2 * Device.UploadPageIdleFrames; i++ ) Device.BeginFrame();
		var ahead = Device.UploadPagesAhead;
		var list = Device.BeginCommandList( QueueType.Graphics, "Burst" );
		for ( int i = 0; i < 6; i++ ) list.AllocateUpload( 3 << 20 );
		Device.Wait( Device.Submit( list ) );

		// The frame that saw the misses starts: the pages are made ahead, then waited for here
		Device.BeginFrame();
		var clock = System.Diagnostics.Stopwatch.StartNew();
		while ( Device.UploadPagesAhead - ahead < 10 && clock.Elapsed.TotalSeconds < 10 ) System.Threading.Thread.Sleep( 5 );
		Assert.IsTrue( Device.UploadPagesAhead - ahead >= 10, $"twice the five missed pages made ahead ({Device.UploadPagesAhead - ahead})" );

		// The same burst again takes free pages: no list makes one
		Device.UploadPageMisses = 0;
		var again = Device.BeginCommandList( QueueType.Graphics, "Burst again" );
		for ( int i = 0; i < 6; i++ ) again.AllocateUpload( 3 << 20 );
		Device.Wait( Device.Submit( again ) );
		Assert.AreEqual( 0, Device.UploadPageMisses, "the burst's pages were free" );
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
	}

	/// <summary>
	/// Command lists a busy stretch took (a map's frames) are freed once they've gone unused for a while, down to a few kept,
	/// rather than kept with the command memory their pools grew to.
	/// </summary>
	[TestMethod]
	public void IdleCommandListsAreFreed()
	{
		var freedBefore = Device.CommandListsFreed;
		var releasedBefore = Device.CommandMemoryReleases;
		var lists = new CommandList[48];
		for ( int i = 0; i < lists.Length; i++ ) lists[i] = Device.BeginCommandList( QueueType.Graphics, "Burst" );
		SyncPoint done = default;
		foreach ( var list in lists ) done = Device.Submit( list );
		Device.Wait( done );

		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
		Assert.IsTrue( Device.FreeCommandLists( QueueType.Graphics ) >= lists.Length, $"the burst's lists are spare ({Device.FreeCommandLists( QueueType.Graphics )})" );

		for ( ulong i = 0; i <= 2 * Device.UploadPageIdleFrames; i++ ) Device.BeginFrame();
		Assert.AreEqual( Device.KeptFreeCommandLists, Device.FreeCommandLists( QueueType.Graphics ) );
		Assert.IsTrue( Device.CommandListsFreed - freedBefore >= lists.Length - Device.KeptFreeCommandLists );
		var pools = Device.QueueFor( QueueType.Graphics ).Pools;

		// One the worker reset late was only spare for some of those frames, and goes after the next ones
		for ( ulong i = 0; pools.Count > CommandPools.Kept + 1 && i <= 4 * Device.UploadPageIdleFrames; i++ )
		{
			Device.BeginFrame();
			if ( Device.ResettingLists ) System.Threading.Thread.Sleep( 1 );
		}

		Assert.IsTrue( pools.Count <= CommandPools.Kept + 1, $"so are its command pools ({pools.Count} left, {pools.Free} of them spare)" );
		Assert.IsTrue( Device.CommandMemoryReleases > releasedBefore, "those kept gave back what the burst grew them to" );

		// The lists kept still record
		var again = Device.BeginCommandList( QueueType.Graphics, "Again" );
		Device.Wait( Device.Submit( again ) );
	}

	/// <summary>
	/// The frame switch has a worker reset the pools of the lists it recycles, so the recorders that take them next don't pay
	/// the driver's reset in <see cref="CommandList"/>'s begin; a list reset that way records and submits again.
	/// </summary>
	[TestMethod]
	public void RecycledListsAreResetAhead()
	{
		var lists = new CommandList[16];
		for ( int i = 0; i < lists.Length; i++ )
		{
			lists[i] = Device.BeginCommandList( QueueType.Graphics, "Recycled" );
			lists[i].AllocateUpload( 4096 );
		}

		SyncPoint done = default;
		foreach ( var list in lists ) done = Device.Submit( list );
		Device.Wait( done );
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();

		var clock = System.Diagnostics.Stopwatch.StartNew();
		while ( Device.ResettingLists && clock.Elapsed.TotalSeconds < 10 ) System.Threading.Thread.Sleep( 1 );
		foreach ( var list in lists ) Assert.IsFalse( list.ResetPendingForTests, "reset before a recorder took it" );
		Assert.IsFalse( Device.QueueFor( QueueType.Graphics ).Pools.AnyToReset, "and their command pools" );

		var again = Device.BeginCommandList( QueueType.Graphics, "Again" );
		again.AllocateUpload( 4096 );
		Device.Wait( Device.Submit( again ) );
	}

	/// <summary>
	/// A driver takes megabytes for a command pool however little is recorded, so lists recorded one after another share one
	/// (a map's probe captures record 600 in a frame), from any thread, and it's reset only once all of them are done. Lists
	/// recording at once have one each.
	/// </summary>
	[TestMethod]
	public void ListsRecordedInTurnShareACommandPool()
	{
		var pools = Device.QueueFor( QueueType.Graphics ).Pools;
		var buffer = Device.CreateBuffer( new BufferInfo { Size = 4 * 400, Memory = MemoryLocation.Readback, Name = "In turn" } );

		// Once to make what a frame needs, then again with nothing new
		for ( uint round = 1; round <= 6; round++ )
		{
			var before = pools.Count;
			for ( int i = 0; i < 400; i++ )
			{
				var at = i;
				void Record()
				{
					var list = Device.BeginCommandList( QueueType.Graphics, "In turn" );
					list.FillBuffer( buffer, round * 1000 + (uint)at, at * 4, 4 );
					Device.SubmitLater( list );
				}

				if ( i % 50 == 0 ) System.Threading.Tasks.Task.Run( Record ).Wait();
				else Record();
			}

			Device.BeginFrame();
			Assert.IsTrue( pools.Count - before <= 400 / CommandPool.MaxLists + 1, $"{pools.Count - before} pools made for 400 lists" );
			if ( round > 4 ) Assert.AreEqual( before, pools.Count, "the frames before it left enough" );
			Device.WaitIdle();
			var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( Device.Map( buffer ) );
			for ( int i = 0; i < 400; i++ ) Assert.AreEqual( round * 1000 + (uint)i, words[i], $"list {i} of round {round} ran" );

			// One being reset right when a list needs it isn't spare yet, and another is made
			while ( Device.ResettingLists ) System.Threading.Thread.Sleep( 1 );
		}

		var a = Device.BeginCommandList( QueueType.Graphics, "At once" );
		var b = Device.BeginCommandList( QueueType.Graphics, "At once" );
		Assert.AreNotSame( a.PoolForTests, b.PoolForTests, "one recording list a pool" );
		a.Close();
		var c = Device.BeginCommandList( QueueType.Graphics, "After" );
		Assert.AreSame( a.PoolForTests, c.PoolForTests, "the closed list's pool is free for the next" );
		foreach ( var list in new[] { a, b, c } ) Device.SubmitLater( list );
		Device.WaitIdle();
		Device.Destroy( buffer );
	}

	/// <summary>A pool with a list still waiting to be submitted isn't reset under it when its frame is recycled.</summary>
	[TestMethod]
	public void AListHeldPastItsFrameKeepsItsPool()
	{
		var buffer = Device.CreateBuffer( new BufferInfo { Size = 4, Memory = MemoryLocation.Readback, Name = "Held" } );
		var held = Device.BeginCommandList( QueueType.Graphics, "Held" );
		held.FillBuffer( buffer, 7 );
		held.Close();
		var beside = Device.BeginCommandList( QueueType.Graphics, "Beside" );
		Assert.AreSame( held.PoolForTests, beside.PoolForTests );
		Device.Submit( beside );
		Device.BeginFrame();
		for ( int i = 0; i < 8; i++ ) Device.Submit( Device.BeginCommandList( QueueType.Graphics, "Next frame" ) );
		Device.Wait( Device.Submit( held ) );
		Assert.AreEqual( 7u, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( Device.Map( buffer ) )[0] );
		Device.Destroy( buffer );
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
	}

	/// <summary>
	/// A reset worker queued before the device was disposed, which the thread pool only starts while the pools are being
	/// destroyed, leaves them alone.
	/// </summary>
	[TestMethod]
	public void AResetWorkerStartingLateLeavesPoolsAlone()
	{
		Device.FinishResets();
		Device.Wait( Device.Submit( Device.BeginCommandList( QueueType.Graphics, "Last" ) ) );
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
		var pools = Device.QueueFor( QueueType.Graphics ).Pools;
		Assert.IsTrue( pools.AnyToReset );

		Device.ResetQueued();
		Assert.IsTrue( pools.AnyToReset, "nothing reset after the last reset" );
	}

	/// <summary>
	/// Nothing goes into a list that's done: another may record into its pool, or the pool be gone. Labels, which the engine
	/// puts on whatever list a context had last, are left out; anything else is an error.
	/// </summary>
	[TestMethod]
	public void AFinishedListTakesNothingMore()
	{
		var done = Device.BeginCommandList( QueueType.Graphics, "Done" );
		Device.Wait( Device.Submit( done ) );
		for ( ulong i = 0; i <= 2 * Device.UploadPageIdleFrames; i++ ) Device.BeginFrame();

		done.BeginLabel( "Late" );
		done.EndLabel();
		Assert.ThrowsException<InvalidOperationException>( () => done.SetViewport( 0, 0, 8, 8 ) );
		Assert.ThrowsException<InvalidOperationException>( () => done.SetScissor( 0, 0, 8, 8 ) );
		Assert.ThrowsException<InvalidOperationException>( () => done.SetStencilReference( 1 ) );
	}

	/// <summary>
	/// Spare lists a window frees are destroyed a few a frame, not all in the frame the window ends: a load's sixty-odd took
	/// 33 ms of one frame.
	/// </summary>
	[TestMethod]
	public void SpareListsAreFreedAFewAFrame()
	{
		for ( ulong i = 0; i <= 2 * Device.UploadPageIdleFrames; i++ ) Device.BeginFrame();
		var lists = new CommandList[48];
		for ( int i = 0; i < lists.Length; i++ ) lists[i] = Device.BeginCommandList( QueueType.Graphics, "Burst" );
		SyncPoint done = default;
		foreach ( var list in lists ) done = Device.Submit( list );
		Device.Wait( done );

		// Up to the frame whose window frees the burst's lists
		var freedBefore = Device.CommandListsFreed;
		for ( ulong i = 0; i <= 3 * Device.UploadPageIdleFrames && Device.CommandListsFreed == freedBefore; i++ ) Device.BeginFrame();
		var freed = Device.CommandListsFreed - freedBefore;
		Assert.IsTrue( freed > Device.ListsFreedPerFrame, $"{freed} lists freed" );
		Assert.AreEqual( freed, Device.ListsWaitingToBeFreed, "none destroyed in the frame the window ended" );

		Device.BeginFrame();
		Assert.AreEqual( freed - Device.ListsFreedPerFrame, Device.ListsWaitingToBeFreed );
		for ( int i = 0; i < freed; i++ ) Device.BeginFrame();
		Assert.AreEqual( 0, Device.ListsWaitingToBeFreed );
	}

	/// <summary>Frames that each take many lists keep them: none are freed and made again every window.</summary>
	[TestMethod]
	public void BusyFramesKeepTheirCommandLists()
	{
		var lists = new CommandList[40];
		void Frame()
		{
			for ( int i = 0; i < lists.Length; i++ ) lists[i] = Device.BeginCommandList( QueueType.Graphics, "Busy" );
			foreach ( var list in lists ) Device.Submit( list );
			Device.BeginFrame();
		}

		// Two windows first, so spares other tests left are trimmed already
		for ( ulong i = 0; i <= 2 * Device.UploadPageIdleFrames; i++ ) Frame();
		var freedBefore = Device.CommandListsFreed;
		for ( ulong i = 0; i <= 2 * Device.UploadPageIdleFrames; i++ ) Frame();
		Assert.AreEqual( freedBefore, Device.CommandListsFreed, "lists the frames use aren't freed and made again" );
	}

	/// <summary>
	/// Going by time, spare command lists wait <see cref="Device.CommandListSpareSeconds"/> before they're freed, longer than
	/// upload pages: a view that comes back every few seconds finds its lists still there.
	/// </summary>
	[TestMethod]
	public void SpareListsWaitTheirOwnSeconds()
	{
		var spareSeconds = Device.Allocator.SpareSeconds;
		var listSeconds = Device.CommandListSpareSeconds;
		try
		{
			// Two windows by frames first, so spares other tests left are trimmed already
			for ( ulong i = 0; i <= 2 * Device.UploadPageIdleFrames; i++ ) Device.BeginFrame();
			Device.Allocator.SpareSeconds = 0.01;
			Device.CommandListSpareSeconds = 600;

			var lists = new CommandList[48];
			for ( int i = 0; i < lists.Length; i++ ) lists[i] = Device.BeginCommandList( QueueType.Graphics, "Burst" );
			SyncPoint done = default;
			foreach ( var list in lists ) done = Device.Submit( list );
			Device.Wait( done );

			// Three windows of frames and of the allocator's seconds (two whole ones after the burst), in well under the lists'
			// seconds: kept
			for ( int window = 0; window < 3; window++ )
			{
				System.Threading.Thread.Sleep( 20 );
				for ( ulong i = 0; i <= Device.UploadPageIdleFrames; i++ ) Device.BeginFrame();
			}

			Assert.IsTrue( Device.FreeCommandLists( QueueType.Graphics ) >= lists.Length, $"the burst's lists are kept ({Device.FreeCommandLists( QueueType.Graphics )})" );

			// Past the lists' seconds, for three windows: freed down to those kept
			Device.CommandListSpareSeconds = 0.01;
			for ( int window = 0; window < 3; window++ )
			{
				System.Threading.Thread.Sleep( 20 );
				for ( ulong i = 0; i <= Device.UploadPageIdleFrames; i++ ) Device.BeginFrame();
			}

			Assert.AreEqual( Device.KeptFreeCommandLists, Device.FreeCommandLists( QueueType.Graphics ) );
		}
		finally
		{
			Device.Allocator.SpareSeconds = spareSeconds;
			Device.CommandListSpareSeconds = listSeconds;
		}
	}

	/// <summary>
	/// What a load leaves, hundreds of lists nothing uses, is freed after <see cref="Device.BurstSpareSeconds"/> rather than
	/// the lists' own seconds, over many frames. A smaller number waits as before
	/// (<see cref="SpareListsWaitTheirOwnSeconds"/>).
	/// </summary>
	[TestMethod]
	public void ALoadsSpareListsAreFreedSoonAfterIt()
	{
		var spareSeconds = Device.Allocator.SpareSeconds;
		var listSeconds = Device.CommandListSpareSeconds;
		var burstSeconds = Device.BurstSpareSeconds;
		try
		{
			for ( ulong i = 0; i <= 2 * Device.UploadPageIdleFrames; i++ ) Device.BeginFrame();
			Device.Allocator.SpareSeconds = 0.01;
			Device.CommandListSpareSeconds = 600;
			Device.BurstSpareSeconds = 600;

			var lists = new CommandList[Device.BurstSpareLists + 100];
			for ( int i = 0; i < lists.Length; i++ ) lists[i] = Device.BeginCommandList( QueueType.Graphics, "Load" );
			SyncPoint done = default;
			foreach ( var list in lists ) done = Device.Submit( list );
			Device.Wait( done );
			for ( ulong i = 0; i <= 2 * Device.BurstSpareFrames; i++ ) Device.BeginFrame();
			Assert.IsTrue( Device.FreeCommandLists( QueueType.Graphics ) >= lists.Length, "kept until the burst's seconds are over" );

			Device.BurstSpareSeconds = 0.01;
			var most = 0;
			var waiting = 0;
			for ( ulong i = 0; i <= 3 * Device.BurstSpareFrames; i++ )
			{
				// Three windows, the first of which began before the burst
				if ( i % Device.BurstSpareFrames == 0 ) System.Threading.Thread.Sleep( 20 );
				Device.BeginFrame();
				most = Math.Max( most, waiting - Device.ListsWaitingToBeFreed );
				waiting = Device.ListsWaitingToBeFreed;
			}

			Assert.AreEqual( Device.KeptFreeCommandLists, Device.FreeCommandLists( QueueType.Graphics ) );
			Assert.IsTrue( most <= Device.ListsFreedPerFrame + lists.Length / 64, $"{most} destroyed in one frame" );
			for ( ulong i = 0; i < 2 * Device.BurstSpareFrames; i++ ) Device.BeginFrame();
			Assert.AreEqual( 0, Device.ListsWaitingToBeFreed );
		}
		finally
		{
			Device.Allocator.SpareSeconds = spareSeconds;
			Device.CommandListSpareSeconds = listSeconds;
			Device.BurstSpareSeconds = burstSeconds;
		}
	}

	/// <summary>
	/// Frames that take a few lists fewer than before (a child view that comes and goes) free the lists they no longer use, but
	/// the spares kept keep their command memory: the next frames record into them, and each would grow its pool again.
	/// </summary>
	[TestMethod]
	public void SmallDropKeepsTheSparesCommandMemory()
	{
		var lists = new CommandList[40];
		void Frame( int count )
		{
			for ( int i = 0; i < count; i++ ) lists[i] = Device.BeginCommandList( QueueType.Graphics, "Steady" );
			for ( int i = 0; i < count; i++ ) Device.Submit( lists[i] );
			Device.BeginFrame();
		}

		// Two windows first, so spares other tests left are trimmed already
		for ( ulong i = 0; i <= 2 * Device.UploadPageIdleFrames; i++ ) Frame( 40 );
		var freedBefore = Device.CommandListsFreed;
		var releasedBefore = Device.CommandMemoryReleases;

		// Ten fewer a frame: the frames in flight leave 10 each spare, over the kept ones but by fewer than are kept
		for ( ulong i = 0; i <= 2 * Device.UploadPageIdleFrames; i++ ) Frame( 30 );
		var freed = Device.CommandListsFreed - freedBefore;
		Assert.IsTrue( freed > 0 && freed < Device.KeptFreeCommandLists, $"{freed} lists freed" );
		Assert.AreEqual( releasedBefore, Device.CommandMemoryReleases, "the spares kept keep their command memory" );
	}

	/// <summary>
	/// A recording list's big page request fails as out of memory until the memory of a big page another list retired (no
	/// list or GPU work holds it) is freed in the driver: that one request then succeeds, with no second request from the
	/// list, and the recording list's own page keeps what was written to it.
	/// </summary>
	[TestMethod]
	public void OutOfMemoryPageRequestSucceedsOnceIdlePageMemoryIsFreed()
	{
		for ( ulong i = 0; i <= 2 * Device.UploadPageIdleFrames; i++ ) Device.BeginFrame();

		var recording = Device.BeginCommandList( QueueType.Graphics, "Recording owner" );
		var owned = recording.AllocateUpload( 1024 );
		owned.Data.Fill( 0x5A );
		var (ownedBuffer, ownedOffset) = (owned.Buffer, (int)owned.Offset);

		var done = Device.BeginCommandList( QueueType.Graphics, "Retired" );
		var retired = done.AllocateUpload( 5 << 20 ).Buffer;
		Device.Wait( Device.Submit( done ) );
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
		var clock = System.Diagnostics.Stopwatch.StartNew();
		while ( Device.MakingUploadPagesAhead && clock.Elapsed.TotalSeconds < 10 ) System.Threading.Thread.Sleep( 5 );
		Assert.AreEqual( 1, Device.FreeBigPageCount, "the retired big page is kept" );

		// The retired page's memory is a block of its own, in use by it alone
		var retiredBlock = Device.Get( retired ).Memory.Block;
		Assert.IsTrue( retiredBlock.Dedicated && retiredBlock.Used > 0 && !retiredBlock.Spare, "the retired page has its own block" );
		var heap = (int)Device.Allocator.MemoryProperties.Type( retiredBlock.TypeIndex ).heapIndex;

		// Driver frees happen on this thread only, with nothing let go before waiting for one; small free pages kept out
		var heldPages = new System.Collections.Generic.List<UploadPage>();
		Device.Allocator.HoldReleasesForTests = true;
		var profiler = (RefuseUntilBlockFreed)null;
		var length = 0;
		long onWorker = 0;
		try
		{
			foreach ( var pages in Device.FreePages )
			{
				while ( pages.TryTake( out var page ) ) heldPages.Add( page );
			}

			Device.Allocator.FinishReleases();
			Assert.AreEqual( 0, Device.Allocator.PacedFreesWaiting, "no paced free waits" );
			Assert.AreEqual( 0, Device.Allocator.FreeingBytes( heap ), "no block waits for the driver's free" );
			onWorker = Device.Allocator.DriverFreesOnWorker;
			profiler = new RefuseUntilBlockFreed( Device.Allocator, retiredBlock, Device.Allocator.DriverFrees, Environment.CurrentManagedThreadId );
			Device.Profiler = profiler;
			Device.Allocator.RefuseAllForTests = true;

			// Bigger than the kept big page: a page of its own
			length = recording.AllocateUpload( 9 << 20 ).Data.Length;
		}
		catch ( GpuException )
		{
		}
		finally
		{
			Device.Profiler = null;
			Device.Allocator.RefuseAllForTests = false;
			foreach ( var page in heldPages ) Device.FreePages[page.Class].Add( page );
			Device.Allocator.ReleaseHeldForTests();
		}

		Assert.IsTrue( profiler.Ended, "the retired page's block was freed in the driver before the retry" );
		Assert.AreEqual( onWorker, Device.Allocator.DriverFreesOnWorker, "no driver free was made on the worker" );
		Assert.AreEqual( 9 << 20, length, "the request that ran out of memory succeeded" );
		Assert.IsFalse( Device.IsAlive( retired ), "the retired big page was freed" );
		Assert.AreEqual( 0, Device.FreeBigPageCount );
		Assert.IsTrue( Device.IsAlive( ownedBuffer ), "the recording list's page was kept" );
		Assert.AreEqual( -1, Device.Map( ownedBuffer ).Slice( ownedOffset, 1024 ).IndexOfAnyExcept( (byte)0x5A ), "and holds what was written" );
		Device.Wait( Device.Submit( recording ) );
	}

	/// <summary>
	/// A texture, or a buffer in video memory, that neither video nor system memory has room for succeeds once the memory of an
	/// idle upload page is freed in the driver, as an upload request does, with nothing reported.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void OutOfMemoryDeviceRequestSucceedsOnceIdlePageMemoryIsFreed( bool image ) => SucceedsOnceIdlePageMemoryIsFreed( () => image
		? Device.IsAlive( Device.CreateTexture( TextureInfo.Texture2D( 2048, 1024, Format.RGBA8Unorm, name: "Needed" ) ) )
		: Device.IsAlive( Device.CreateBuffer( new BufferInfo { Size = 8 << 20, Usage = BufferUsage.Storage, Memory = MemoryLocation.Device, Name = "Needed" } ) ) );

	/// <summary>
	/// As <see cref="OutOfMemoryDeviceRequestSucceedsOnceIdlePageMemoryIsFreed"/>, for a texture whose allocations the driver
	/// refuses as out of device memory both times, in video memory and in the system memory it's tried in next.
	/// </summary>
	[TestMethod]
	public void TextureOutOfDeviceMemoryInBothHeapsSucceedsOnceIdlePageMemoryIsFreed()
	{
		var memory = Device.Allocator.MemoryProperties;
		if ( Enumerable.Range( 0, (int)memory.memoryTypeCount ).All( i => (memory.Type( i ).propertyFlags & Borealis.Vulkan.Bindings.Vk.MemoryDeviceLocal) != 0 ) )
			Assert.Inconclusive( "Every memory type is device-local (Lavapipe): there's no system memory retry to refuse" );

		// As one read from a file is made: content, which at this size has an allocation of its own
		var info = TextureInfo.Texture2D( 2048, 1024, Format.RGBA8Unorm, name: "Needed" );
		info.Content = true;
		var refused = SucceedsOnceIdlePageMemoryIsFreed( () => Device.IsAlive( Device.CreateTexture( info ) ), refusesDriver: true );

		Assert.IsNotNull( refused, "it failed in every memory before the page was freed" );
		Assert.AreEqual( Borealis.Vulkan.Bindings.VkResult.ErrorOutOfDeviceMemory, refused.Value.DeviceResult );
		Assert.IsNotNull( refused.Value.FallbackResult, "system memory was tried" );
		Assert.AreEqual( Borealis.Vulkan.Bindings.VkResult.ErrorOutOfDeviceMemory, refused.Value.FallbackResult.Value );
	}

	// Makes something while there's no memory until an idle upload page's block is freed in the driver: it succeeds, with
	// nothing reported. What its first try had failed with; refusesDriver is RefuseUntilBlockFreed's
	Borealis.Vulkan.Memory.MemoryAllocator.AllocationFailure? SucceedsOnceIdlePageMemoryIsFreed( Func<bool> make, bool refusesDriver = false )
	{
		// A big page, a block of its own, that its list and the GPU are done with
		var done = Device.BeginCommandList( QueueType.Graphics, "Load" );
		var idle = done.AllocateUpload( 9 << 20 ).Buffer;
		Device.Wait( Device.Submit( done ) );
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
		var block = Device.Get( idle ).Memory.Block;
		Assert.IsTrue( Device.FreeBigPageCount > 0 && block.Dedicated && block.Used > 0 && !block.Spare, "the idle page keeps its own block" );

		// Out of memory everywhere until the driver has the page's block back, with driver frees on this thread only
		var allocator = Device.Allocator;
		var failures = Device.AllocationFailures;
		RefuseUntilBlockFreed freed = null;
		GpuException failure = null;
		var made = false;
		allocator.HoldReleasesForTests = true;
		try
		{
			allocator.FinishReleases();
			Borealis.Vulkan.Memory.MemoryAllocator.LastFailure = null;
			freed = new RefuseUntilBlockFreed( allocator, block, allocator.DriverFrees, Environment.CurrentManagedThreadId ) { RefusesDriver = refusesDriver };
			Device.Profiler = freed;
			allocator.RefuseAllForTests = !refusesDriver;
			made = make();
		}
		catch ( GpuException e )
		{
			failure = e;
		}
		finally
		{
			Device.Profiler = null;
			allocator.RefuseAllForTests = false;
			allocator.ReleaseHeldForTests();
		}

		Assert.IsNull( failure, $"it failed while an idle upload page held {block.Size >> 20} MiB: {failure?.Message}" );
		Assert.IsTrue( made );
		Assert.IsTrue( freed.Ended, "the page's block went back to the driver before the retry" );
		Assert.IsFalse( Device.IsAlive( idle ), "the idle page was freed" );
		Assert.AreEqual( failures, Device.AllocationFailures, "nothing is reported" );
		Assert.IsNull( Borealis.Vulkan.Memory.MemoryAllocator.LastFailure, "nor left for a later failure's report" );
		return freed.Refused;
	}

	/// <summary>
	/// Ends the allocator's refusal once <paramref name="block"/> has been let go and every block let go since
	/// <paramref name="letGoBefore"/> (<see cref="Borealis.Vulkan.Memory.MemoryAllocator.DriverFrees"/>), it among them, has
	/// had its <c>vkFreeMemory</c> return on the given thread: with none waiting for a free before and none freed elsewhere,
	/// that includes the block's own.
	/// </summary>
	internal sealed class RefuseUntilBlockFreed( Borealis.Vulkan.Memory.MemoryAllocator allocator, Borealis.Vulkan.Memory.MemoryBlock block, long letGoBefore, int thread ) : IDeviceProfiler
	{
		readonly System.Collections.Generic.Stack<bool> zones = new();
		public int Completed;
		public bool Ended;

		/// <summary>Until then, also refuse the thread's driver allocations themselves, in video and system memory alike, as out of device memory.</summary>
		public bool RefusesDriver;

		/// <summary>The allocation that had failed for good on the thread when the refusal ended, before its retry.</summary>
		public Borealis.Vulkan.Memory.MemoryAllocator.AllocationFailure? Refused;

		public void BeginZone( nint name, uint color )
		{
			if ( Environment.CurrentManagedThreadId != thread ) return;

			// The colour of the zone around vkAllocateMemory, which pipelines and shaders share but making a texture has no other
			// of. Thrown before it's pushed: a zone that didn't begin isn't ended
			if ( RefusesDriver && !Ended && color == 0xFF8040FF ) throw new GpuException( "vkAllocateMemory (refused for a test)", Borealis.Vulkan.Bindings.VkResult.ErrorOutOfDeviceMemory );
			zones.Push( System.Runtime.InteropServices.Marshal.PtrToStringUTF8( name ) == "Borealis.Vulkan vkFreeMemory" );
		}

		public void EndZone()
		{
			if ( Environment.CurrentManagedThreadId != thread || zones.Count == 0 || !zones.Pop() ) return;
			Completed++;
			if ( Ended || block.Used != 0 || block.Spare || Completed != allocator.DriverFrees - letGoBefore ) return;
			Ended = true;
			Refused = Borealis.Vulkan.Memory.MemoryAllocator.LastFailure;
			allocator.RefuseAllForTests = false;
		}
	}

	/// <summary>
	/// A list starts with a small upload page and takes the next size up each time it fills one, so lists that upload a
	/// little don't each hold 4 MiB.
	/// </summary>
	[TestMethod]
	public void PagesGrowWithWhatAListUploads()
	{
		var bytes = Device.UploadPageBytes;
		var list = Device.BeginCommandList( QueueType.Graphics, "Little" );
		var first = list.AllocateUpload( 1024 );
		Assert.AreEqual( CommandList.PageSizes[0], Device.SizeOf( first.Buffer ), "a small page first" );

		// Past the first page: the next size, then the biggest
		var second = list.AllocateUpload( (int)CommandList.PageSizes[0] );
		Assert.AreEqual( CommandList.PageSizes[1], Device.SizeOf( second.Buffer ) );
		var third = list.AllocateUpload( (int)CommandList.PageSizes[1] );
		Assert.AreEqual( CommandList.PageSizes[2], Device.SizeOf( third.Buffer ) );
		var fourth = list.AllocateUpload( (int)CommandList.PageSizes[2] );
		Assert.AreEqual( CommandList.PageSizes[2], Device.SizeOf( fourth.Buffer ), "and stays there" );
		Device.Wait( Device.Submit( list ) );
		Assert.IsTrue( Device.UploadPageBytes >= bytes );
	}
}
