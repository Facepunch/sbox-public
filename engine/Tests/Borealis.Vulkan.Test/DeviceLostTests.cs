using Borealis.Gpu;
using Borealis.Vulkan;

namespace BorealisVulkanTests;

/// <summary>
/// A device that's lost, or a wait for something the GPU will never reach, doesn't hold the CPU: waits return or throw,
/// submissions say the device is lost, and the device still disposes. A binding that would put an empty view in front of
/// the GPU throws instead.
/// </summary>
[TestClass]
[DoNotParallelize]
public class DeviceLostTests : GpuTest
{
	/// <summary>Waiting for a point nothing has submitted throws rather than waiting forever.</summary>
	[TestMethod]
	[Timeout( 30_000 )]
	public void WaitingForAPointNeverSubmittedThrows()
	{
		var list = Device.BeginCommandList( QueueType.Graphics, "First" );
		var point = Device.Submit( list );
		Device.Wait( point );

		Assert.ThrowsException<InvalidOperationException>( () => Device.Wait( new SyncPoint( QueueType.Graphics, point.Value + 5 ) ) );
	}

	/// <summary>
	/// Binding a texture as storage when it has no storage view throws, rather than writing an empty descriptor the GPU would
	/// read or write through (undefined without the null descriptor feature; a write can fault and lose the device).
	/// </summary>
	[TestMethod]
	public void StorageBindingOfASampledOnlyTextureThrows()
	{
		var texture = Device.CreateTexture( TextureInfo.Texture2D( 4, 4, Format.RGBA8Unorm, name: "Sampled only" ) );
		var layout = Device.CreateBindingLayout( [new BindingSlot( 0, BindingType.StorageTexture, ShaderStages.Compute )] );
		var list = Device.BeginCommandList( QueueType.Graphics, "Storage binding" );

		var thrown = Assert.ThrowsException<ArgumentException>( () => list.SetBindings( 0, layout, [Binding.StorageTexture( 0, texture )] ) );
		StringAssert.Contains( thrown.Message, "Sampled only" );
		Device.Wait( Device.Submit( list ) );
	}

	/// <summary>
	/// A loss report lists the breadcrumbs of the seconds before it, the process's own and the allocator's (the block made for
	/// a big buffer), with their threads: the submissions only reach back a fraction of a second at a menu's frame rate.
	/// </summary>
	[TestMethod]
	[Timeout( 30_000 )]
	public void ALossReportListsTheBreadcrumbs()
	{
		var noted = Device.BreadcrumbsNoted;
		Device.Breadcrumb( "a game closed on purpose:", 7 );
		var big = Device.CreateBuffer( new BufferInfo { Size = 300L << 20, Usage = BufferUsage.Storage, Name = "Big" } );
		Device.Destroy( big );
		for ( int i = 0; i < 3; i++ ) Device.BeginFrame();
		Device.WaitIdle();
		Assert.IsTrue( Device.BreadcrumbsNoted >= noted + 2, $"{Device.BreadcrumbsNoted - noted} breadcrumbs" );

		Device.MarkLost( "Lost on purpose" );
		StringAssert.Contains( Device.LostReport, "breadcrumbs of the last" );
		StringAssert.Contains( Device.LostReport, "a game closed on purpose: 7" );
		StringAssert.Contains( Device.LostReport, "vkAllocateMemory, KiB:" );
		StringAssert.Contains( Device.LostReport, $"thread {Environment.CurrentManagedThreadId}" );
		TakeValidationErrors();
	}

	/// <summary>
	/// Once the device is lost, it says why and what it was doing, waits and frames don't block, a submission throws a
	/// device-lost error, and it still disposes.
	/// </summary>
	[TestMethod]
	[Timeout( 30_000 )]
	public void LostDeviceStopsWaiting()
	{
		var list = Device.BeginCommandList( QueueType.Graphics, "Before the loss" );
		var point = Device.Submit( list );
		Device.Wait( point );

		Assert.IsFalse( Device.IsLost );
		Device.MarkLost( "Lost on purpose" );
		Assert.IsTrue( Device.IsLost );
		StringAssert.Contains( Device.LostReport, "Lost on purpose" );
		StringAssert.Contains( Device.LostReport, "Before the loss" );

		Device.Wait( point );
		Assert.IsTrue( Device.IsComplete( Device.LastSubmitted( QueueType.Graphics ) ) );
		Device.BeginFrame();
		Device.WaitIdle();

		var after = Device.BeginCommandList( QueueType.Graphics, "After the loss" );
		var thrown = Assert.ThrowsException<GpuException>( () => Device.Submit( after ) );
		Assert.IsTrue( thrown.IsDeviceLost, thrown.Message );

		// The loss is said once, as an error
		var errors = TakeValidationErrors();
		CollectionAssert.AreEqual( new[] { "Borealis.Vulkan.DeviceLost" }, errors, string.Join( ", ", errors ) );
	}

	/// <summary>
	/// A wait that runs past <see cref="Device.HangSeconds"/> while the driver only says it timed out takes the device as
	/// lost, but what was submitted may still be running: its command lists aren't recycled and what was destroyed isn't freed
	/// until the GPU is seen to finish it. Here a graphics submission waits for a compute value nothing has signalled yet; once
	/// the host signals it, the GPU finishes and the next frames free what it used.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public unsafe void AHostTimeoutKeepsWhatIsInFlight()
	{
		var compute = Device.QueueFor( QueueType.Compute );
		if ( compute == Device.QueueFor( QueueType.Graphics ) ) Assert.Inconclusive( "No separate compute queue" );

		// A compute value taken as sent, which only the host will signal
		ulong never;
		lock ( compute.SubmitLock )
		{
			never = compute.Next();
			System.Threading.Volatile.Write( ref compute.Flushed, never );
		}

		Device.HangSeconds = 1;
		var buffer = Device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage, Name = "Used by the stalled list" } );
		var list = Device.BeginCommandList( QueueType.Graphics, "Stalled" );
		list.FillBuffer( buffer, 1 );
		var stalled = Device.Submit( list, [new SyncPoint( QueueType.Compute, never )] );
		var freed = false;
		Device.Destroy( buffer );
		Device.Defer( () => freed = true );

		// Round to the stalled list's slot: its wait times out
		for ( int i = 0; i < Device.FramesInFlight; i++ ) Device.BeginFrame();
		Assert.IsTrue( Device.IsLost );
		Assert.IsTrue( Device.IsHung );
		Assert.IsFalse( Device.IsComplete( stalled ) );
		Assert.IsFalse( Device.IsComplete( Device.LastSubmitted( QueueType.Graphics ) ) );
		for ( int i = 0; i < Device.FramesInFlight * 2; i++ ) Device.BeginFrame();
		Assert.IsFalse( freed, "what the stalled list uses is kept while it may still run" );

		// The GPU gets there after all
		var info = new Borealis.Vulkan.Bindings.VkSemaphoreSignalInfo { sType = Borealis.Vulkan.Bindings.VkStructureType.SemaphoreSignalInfo, semaphore = compute.Timeline, value = never };
		Assert.AreEqual( 0, (int)Device.Vk.vkSignalSemaphore( Device.Vk.Device, &info ) );
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		while ( !Device.IsComplete( stalled ) && System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalSeconds < 10 ) System.Threading.Thread.Sleep( 10 );
		Assert.IsTrue( Device.IsComplete( stalled ) );

		for ( int i = 0; i < Device.FramesInFlight; i++ ) Device.BeginFrame();
		Assert.IsTrue( freed, "freed once the GPU is seen to finish" );
		Assert.IsTrue( Device.IsHung );

		// Recycling a pending list or freeing a buffer in use would be reported by validation
		var errors = TakeValidationErrors();
		CollectionAssert.AreEqual( new[] { "Borealis.Vulkan.DeviceLost" }, errors, string.Join( ", ", errors ) );
	}

	/// <summary>
	/// A device taken as lost on a host timeout alone and disposed while the GPU is still running what was submitted waits for
	/// it (up to <see cref="Device.HangSeconds"/>) before destroying what it uses: validation finds nothing in use at teardown.
	/// On Lavapipe, whose queue is threads of the test process, destroying the device under the running work ended the process.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public unsafe void DisposingAfterAHostTimeoutWaitsForWhatIsStillRunning()
	{
		var errors = new List<string>();
		var device = Device.Create( new DeviceOptions
		{
			ApplicationName = "Borealis.Vulkan.Test",
			Validation = true,
			Presentation = false,
			Message = m =>
			{
				if ( m.Severity == MessageSeverity.Error ) lock ( errors ) errors.Add( m.Id );
			},
		} );

		var buffer = device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage, Name = "Used by the stalled list" } );
		device.HangSeconds = 1;
		if ( Stall( device, buffer ) is not { } stall )
		{
			device.Dispose();
			Assert.Inconclusive( "No separate compute queue" );
			return;
		}

		for ( int i = 0; i < device.FramesInFlight; i++ ) device.BeginFrame();
		Assert.IsTrue( device.IsHung );

		// The GPU gets there a second into the teardown; a teardown that didn't wait is over by then, and nothing is signalled
		device.HangSeconds = 20;
		var disposed = false;
		var signal = System.Threading.Tasks.Task.Run( () =>
		{
			System.Threading.Thread.Sleep( 1000 );
			if ( System.Threading.Volatile.Read( ref disposed ) ) return false;
			var info = new Borealis.Vulkan.Bindings.VkSemaphoreSignalInfo { sType = Borealis.Vulkan.Bindings.VkStructureType.SemaphoreSignalInfo, semaphore = device.QueueFor( QueueType.Compute ).Timeline, value = stall.Never };
			return device.Vk.vkSignalSemaphore( device.Vk.Device, &info ) == 0;
		} );

		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		device.Dispose();
		System.Threading.Volatile.Write( ref disposed, true );
		var seconds = System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalSeconds;

		Assert.IsTrue( signal.Result, $"the stalled list was signalled during the teardown (it took {seconds:F1} s)" );
		lock ( errors ) CollectionAssert.AreEqual( new[] { "Borealis.Vulkan.DeviceLost" }, errors, string.Join( ", ", errors ) );
	}

	/// <summary>
	/// A device taken as lost on a host timeout whose teardown wait times out too (the GPU still hasn't finished what was
	/// submitted) frees nothing under the running work: the dispose returns, and the teardown finishes on its own once the GPU
	/// gets there, destroying each object once with validation finding nothing in use. It freed everything after the second
	/// timeout before.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void DisposingThroughASecondHostTimeoutFinishesOnceTheGpuDoes()
	{
		var errors = new List<string>();
		var device = Device.Create( new DeviceOptions
		{
			ApplicationName = "Borealis.Vulkan.Test",
			Validation = true,
			Presentation = false,
			Message = m =>
			{
				if ( m.Severity == MessageSeverity.Error ) lock ( errors ) errors.Add( $"{m.Id}: {m.Text}" );
			},
		} );

		var buffer = device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage, Name = "Used by the stalled list" } );
		device.HangSeconds = 1;
		if ( Stall( device, buffer ) is not { } stall )
		{
			device.Dispose();
			Assert.Inconclusive( "No separate compute queue" );
			return;
		}

		var finished = false;
		try
		{
			for ( int i = 0; i < device.FramesInFlight; i++ ) device.BeginFrame();
			Assert.IsTrue( device.IsHung );

			// The teardown's own wait times out as well
			device.Dispose();
			Assert.IsFalse( device.IsTornDown, "nothing is freed while the stalled list may still run" );
		}
		finally
		{
			// Before the fix the device is gone by now: nothing to signal on
			if ( !device.IsTornDown ) finished = SignalStall( device, stall );
		}

		Assert.IsTrue( finished, "the stalled list finished once signalled" );
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		while ( !device.IsTornDown && System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalSeconds < 20 ) System.Threading.Thread.Sleep( 10 );
		Assert.IsTrue( device.IsTornDown, "torn down once the GPU finished" );
		lock ( errors ) Assert.IsTrue( errors.All( e => e.StartsWith( "Borealis.Vulkan.DeviceLost:" ) ) && errors.Count == 1, string.Join( "\n", errors ) );
	}

	/// <summary>
	/// A compute value taken as sent that only the host signals (<see cref="SignalStall"/>), and a graphics list waiting for
	/// it that fills <paramref name="buffer"/>: work the GPU doesn't finish until then. Null without a separate compute queue.
	/// </summary>
	internal static (ulong Never, SyncPoint Stalled)? Stall( Device device, BufferHandle buffer )
	{
		if ( Never( device ) is not { } never ) return null;
		var list = device.BeginCommandList( QueueType.Graphics, "Stalled" );
		list.FillBuffer( buffer, 1 );
		return (never, device.Submit( list, [new SyncPoint( QueueType.Compute, never )] ));
	}

	/// <summary>A compute value taken as sent, which only the host signals (<see cref="Signal"/>); null without a separate compute queue.</summary>
	internal static ulong? Never( Device device )
	{
		var compute = device.QueueFor( QueueType.Compute );
		if ( compute == device.QueueFor( QueueType.Graphics ) ) return null;

		lock ( compute.SubmitLock )
		{
			var never = compute.Next();
			System.Threading.Volatile.Write( ref compute.Flushed, never );
			return never;
		}
	}

	/// <summary>
	/// Signal from the host what <see cref="Never"/> took, and wait up to 10 s for <paramref name="waiting"/> (what was held
	/// back by it) to finish: whether it did. Called in a finally, so a failed assertion doesn't leave the GPU stalled when
	/// the device goes; it asserts nothing itself.
	/// </summary>
	internal static unsafe bool Signal( Device device, ulong never, SyncPoint waiting )
	{
		var info = new Borealis.Vulkan.Bindings.VkSemaphoreSignalInfo { sType = Borealis.Vulkan.Bindings.VkStructureType.SemaphoreSignalInfo, semaphore = device.QueueFor( QueueType.Compute ).Timeline, value = never };
		if ( device.Vk.vkSignalSemaphore( device.Vk.Device, &info ) != 0 ) return false;
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		while ( !device.IsComplete( waiting ) && System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalSeconds < 10 ) System.Threading.Thread.Sleep( 10 );
		return device.IsComplete( waiting );
	}

	/// <summary>Signal what <see cref="Stall"/> took (<see cref="Signal"/>): whether the stalled list finished.</summary>
	internal static bool SignalStall( Device device, (ulong Never, SyncPoint Stalled) stall ) => Signal( device, stall.Never, stall.Stalled );

	/// <summary>
	/// A replacement (<see cref="Device.Replace"/>) due while the GPU stops getting anywhere: the wait before the swap runs
	/// into the host timeout, so nothing is swapped and no binding written. The texture keeps its image, the new image stays
	/// waiting, and both are kept while the stalled work may still sample the old one.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void APendingReplacementWaitsThroughAHostTimeout()
	{
		var live = Device.CreateTexture( TextureInfo.Texture2D( 1, 1, Format.RGBA8Unorm, name: "Replaced" ) );
		Device.WriteTexture( live, [255, 0, 0, 255] );
		var image = Device.CreateTexture( TextureInfo.Texture2D( 2, 2, Format.RGBA8Unorm, name: "New" ) );
		Device.WriteTexture( image, new byte[16] );
		var oldImage = Device.Get( live ).Image;
		var buffer = Device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage, Name = "Used by the stalled list" } );

		Device.HangSeconds = 1;
		Device.ReplaceAfterFrames = 0;
		var stall = Stall( Device, buffer );
		if ( stall is null ) Assert.Inconclusive( "No separate compute queue" );
		var finished = false;
		try
		{
			Device.Replace( live, image );

			// The replacement is due: its wait for the GPU times out
			Device.BeginFrame();
			Assert.IsTrue( Device.IsHung );
			Assert.AreEqual( 0, Device.ReplacementWaits, "the wait didn't see the GPU finish" );
			Assert.AreEqual( 0, Device.TexturesReplaced );
			Assert.IsTrue( Device.IsReplacing( live ), "the replacement is still waiting" );
			Assert.AreEqual( oldImage, Device.Get( live ).Image, "the texture keeps its image" );
			Assert.AreEqual( 1, Device.InfoOf( live ).Width );
			Assert.IsTrue( Device.IsAlive( image ), "the new image is kept" );
		}
		finally
		{
			finished = SignalStall( Device, stall.Value );
		}

		Assert.IsTrue( finished, "the stalled list finished once signalled" );
		for ( int i = 0; i < Device.FramesInFlight; i++ ) Device.BeginFrame();
		Assert.AreEqual( oldImage, Device.Get( live ).Image, "nothing is swapped on a lost device" );

		var errors = TakeValidationErrors();
		CollectionAssert.AreEqual( new[] { "Borealis.Vulkan.DeviceLost" }, errors, string.Join( ", ", errors ) );
	}

	/// <summary>
	/// A completion check (<see cref="Device.SeenToFinish"/>) whose read of the timeline finds it past what was submitted
	/// takes the device as lost and says the work isn't seen to finish, though the queue now gives it as reached: what
	/// changes live state on its word (a replacement, a move) mustn't go ahead on a device it just found lost.
	/// </summary>
	[TestMethod]
	[Timeout( 30_000 )]
	public unsafe void ACompletionCheckThatFindsTheDeviceLostSaysNotFinished()
	{
		Device.Wait( Device.Submit( Device.BeginCommandList( QueueType.Graphics, "First" ) ) );

		// A held list takes the next value without reaching the GPU, so the check reads the timeline
		var held = Device.SubmitLater( Device.BeginCommandList( QueueType.Graphics, "Held" ) );
		var queue = Device.QueueFor( QueueType.Graphics );
		var info = new Borealis.Vulkan.Bindings.VkSemaphoreSignalInfo { sType = Borealis.Vulkan.Bindings.VkStructureType.SemaphoreSignalInfo, semaphore = queue.Timeline, value = queue.Submitted + 1000 };
		Assert.AreEqual( 0, (int)Device.Vk.vkSignalSemaphore( Device.Vk.Device, &info ) );

		Assert.IsFalse( Device.IsLost );
		Assert.IsFalse( Device.SeenToFinish( held ), "not seen to finish on a device the check found lost" );
		Assert.IsTrue( Device.IsLost );
		Assert.IsTrue( Device.IsComplete( held ), "though the queue gives it as reached" );
		CollectionAssert.Contains( TakeValidationErrors(), "Borealis.Vulkan.DeviceLost" );
	}

	/// <summary>
	/// A submission Vulkan refuses leaves the queue as it was: the timeline value it took is given back, the lists held to go
	/// with it are still held and go with the next submission, and the list's gate is let go so moves aren't wedged. A
	/// submission thrown out because the device is lost lets its gate go as well.
	/// </summary>
	[TestMethod]
	[Timeout( 30_000 )]
	public unsafe void AFailedSubmitLeavesTheQueueAsItWas()
	{
		var compute = Device.QueueFor( QueueType.Compute );
		if ( compute == Device.QueueFor( QueueType.Graphics ) ) Assert.Inconclusive( "No separate compute queue" );

		// A compute value to wait for, so the held lists go as a submission of their own in the same call
		ulong computeValue;
		lock ( compute.SubmitLock )
		{
			computeValue = compute.Next();
			System.Threading.Volatile.Write( ref compute.Flushed, computeValue );
		}

		var readback = Device.CreateBuffer( new BufferInfo { Size = 256, Memory = MemoryLocation.Readback, Name = "Written by the held list" } );
		var held = Device.BeginCommandList( QueueType.Graphics, "Held" );
		held.FillBuffer( readback, 7 );
		held.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
		var heldPoint = Device.SubmitLater( held );
		var gate = Device.GateUsers;

		Device.FailSubmitsForTests = Borealis.Vulkan.Bindings.VkResult.ErrorOutOfDeviceMemory;
		var failing = Device.BeginCommandList( QueueType.Graphics, "Refused" );
		Assert.AreEqual( gate + 1, Device.GateUsers );
		Assert.ThrowsException<GpuException>( () => Device.Submit( failing, [new SyncPoint( QueueType.Compute, computeValue )] ) );
		Assert.AreEqual( gate, Device.GateUsers, "the refused list let its gate go" );
		Assert.AreEqual( heldPoint, Device.LastSubmitted( QueueType.Graphics ), "the refused list's value was given back" );
		Assert.IsFalse( Device.IsLost );

		Device.FailSubmitsForTests = Borealis.Vulkan.Bindings.VkResult.Success;
		var info = new Borealis.Vulkan.Bindings.VkSemaphoreSignalInfo { sType = Borealis.Vulkan.Bindings.VkStructureType.SemaphoreSignalInfo, semaphore = compute.Timeline, value = computeValue };
		Assert.AreEqual( 0, (int)Device.Vk.vkSignalSemaphore( Device.Vk.Device, &info ) );
		Device.Wait( Device.Submit( Device.BeginCommandList( QueueType.Graphics, "After" ) ) );
		Assert.IsTrue( Device.IsComplete( heldPoint ) );
		Assert.AreEqual( 7u, System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( Device.Map( readback ) )[0], "the held list ran" );

		// Thrown out on a lost device: the gate goes too
		Device.MarkLost( "Lost on purpose" );
		var lost = Device.BeginCommandList( QueueType.Graphics, "After the loss" );
		Assert.ThrowsException<GpuException>( () => Device.Submit( lost ) );
		Assert.AreEqual( gate, Device.GateUsers, "the list thrown out let its gate go" );
		CollectionAssert.AreEqual( new[] { "Borealis.Vulkan.DeviceLost" }, TakeValidationErrors() );
	}

	/// <summary>
	/// A watching wait (<see cref="Device.TryWait"/>) that the driver says the device is lost to returns as done, with the
	/// device taken as lost, rather than throwing on the watcher's own thread and ending the process before the frame's loss
	/// handling runs.
	/// </summary>
	[TestMethod]
	[Timeout( 30_000 )]
	public void AWatchingWaitTakesALossAsDone()
	{
		var point = new SyncPoint( QueueType.Compute, 1 );
		Assert.IsFalse( Device.TryWaitDone( Borealis.Vulkan.Bindings.VkResult.Timeout, point ) );
		Assert.IsFalse( Device.IsLost );

		Assert.IsTrue( Device.TryWaitDone( Borealis.Vulkan.Bindings.VkResult.ErrorDeviceLost, point ) );
		Assert.IsTrue( Device.IsLost );
		StringAssert.Contains( Device.LostReport, "vkWaitSemaphores returned VK_ERROR_DEVICE_LOST" );

		// The loss is made up, so the device isn't really lost: on a driver with VK_EXT_device_fault the report's fault query
		// then breaks the rule that it follows a real loss, which a real one doesn't
		var errors = TakeValidationErrors().Where( e => !e.StartsWith( "VUID-vkGetDeviceFaultInfoEXT-device-", StringComparison.Ordinal ) ).ToArray();
		CollectionAssert.AreEqual( new[] { "Borealis.Vulkan.DeviceLost" }, errors, string.Join( ", ", errors ) );
	}

	/// <summary>
	/// The hang time counts from the first Vulkan wait, not from before the wait's profiler zone opens: a thread held in the
	/// profiler for longer than <see cref="Device.HangSeconds"/> still gives the GPU all of it. The first slice to time out
	/// after the hold took the device as lost before.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void AWaitHeldPastTheHangTimeGoesOnWaiting()
	{
		// A value taken as sent, which only the host signals
		var queue = Device.QueueFor( QueueType.Compute );
		ulong never;
		lock ( queue.SubmitLock )
		{
			never = queue.Next();
			System.Threading.Volatile.Write( ref queue.Flushed, never );
		}

		var point = new SyncPoint( QueueType.Compute, never );
		Device.HangSeconds = 4;
		var hold = new HoldsNextZone( TimeSpan.FromSeconds( 4.5 ) );

		// Signalled a few slices after the thread runs again: long after the hold passed the hang time, well before the wait
		// has had that long itself
		var signal = System.Threading.Tasks.Task.Run( () =>
		{
			hold.Over.Wait( 20_000 );
			System.Threading.Thread.Sleep( 1500 );
			return Signal( Device, never, point );
		} );

		try
		{
			Device.Profiler = hold;
			Device.Wait( point );

			// Before the signalling task is joined, which would hide a wait that returned early
			Assert.IsTrue( hold.Over.IsSet, "the wait was held" );
			Assert.IsFalse( Device.IsLost, Device.LostReport );
			Assert.IsTrue( Device.IsComplete( point ), "the wait returned before the timeline got there" );
		}
		finally
		{
			Device.Profiler = null;
			signal.Wait();
		}

		Assert.IsTrue( signal.Result );
	}

	/// <summary>
	/// A wait for a value nothing signals still takes the device as lost once <see cref="Device.HangSeconds"/> has passed, no
	/// earlier and not much later, and the report gives the host's timeout as the failing call.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void AWaitNothingSignalsTimesOutAtTheHangTime()
	{
		var queue = Device.QueueFor( QueueType.Compute );
		ulong never;
		lock ( queue.SubmitLock )
		{
			never = queue.Next();
			System.Threading.Volatile.Write( ref queue.Flushed, never );
		}

		var point = new SyncPoint( QueueType.Compute, never );
		Device.HangSeconds = 2;
		try
		{
			var start = System.Diagnostics.Stopwatch.GetTimestamp();
			Device.Wait( point );
			var seconds = System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalSeconds;

			Assert.IsTrue( Device.IsHung, "taken as lost by the host, not the driver" );
			Assert.IsFalse( Device.IsComplete( point ) );
			Assert.IsTrue( seconds >= 2 && seconds < 5, $"timed out after {seconds:F2} s" );

			var report = Device.ReportLoss();
			Assert.AreEqual( "host_timeout", report.Summary.FailingCall );
			StringAssert.Contains( report.Diagnostics, $"The GPU didn't reach {queue.Type} {never} in " );
		}
		finally
		{
			Signal( Device, never, point );
		}

		var errors = TakeValidationErrors();
		CollectionAssert.AreEqual( new[] { "Borealis.Vulkan.DeviceLost" }, errors, string.Join( ", ", errors ) );
	}

	/// <summary>
	/// A wait longer than <see cref="Device.HangSeconds"/> on a queue that goes on finishing submissions isn't a hang. The
	/// device was taken as lost for "no progress" while the timeline was advancing.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void AWaitOnAQueueThatKeepsFinishingWorkIsNotAHang()
	{
		// Values taken as sent, which only the host signals: one submission finishing after another
		const ulong Count = 6;
		var queue = Device.QueueFor( QueueType.Compute );
		ulong last = 0;
		lock ( queue.SubmitLock )
		{
			for ( ulong i = 0; i < Count; i++ ) last = queue.Next();
			System.Threading.Volatile.Write( ref queue.Flushed, last );
		}

		var point = new SyncPoint( QueueType.Compute, last );
		Device.HangSeconds = 3;
		var signal = System.Threading.Tasks.Task.Run( () =>
		{
			var signalled = true;
			for ( var value = last - Count + 1; value <= last; value++ )
			{
				System.Threading.Thread.Sleep( 1000 );

				// Waiting for nothing here leaves the progress for the wait under test to read
				signalled &= Signal( Device, value, default );
			}

			return signalled;
		} );

		try
		{
			var start = System.Diagnostics.Stopwatch.GetTimestamp();
			Device.Wait( point );
			var seconds = System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalSeconds;

			Assert.IsFalse( Device.IsLost, Device.LostReport );
			Assert.IsTrue( Device.IsComplete( point ), "the wait returned before the timeline got there" );
			Assert.IsTrue( seconds > Device.HangSeconds, $"the wait has to outlast the hang time, it took {seconds:F2} s" );
		}
		finally
		{
			signal.Wait();
		}

		Assert.IsTrue( signal.Result );
	}

	/// <summary>
	/// A queue that finishes something and then stops is still taken as lost, once all of <see cref="Device.HangSeconds"/> has
	/// passed since what it finished rather than since the wait began.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void AQueueThatStopsAfterFinishingWorkIsStillAHang()
	{
		var queue = Device.QueueFor( QueueType.Compute );
		ulong first, never;
		lock ( queue.SubmitLock )
		{
			first = queue.Next();
			never = queue.Next();
			System.Threading.Volatile.Write( ref queue.Flushed, never );
		}

		var point = new SyncPoint( QueueType.Compute, never );
		Device.HangSeconds = 2;
		long progressed = 0;
		var signal = System.Threading.Tasks.Task.Run( () =>
		{
			System.Threading.Thread.Sleep( 1000 );
			progressed = System.Diagnostics.Stopwatch.GetTimestamp();
			return Signal( Device, first, default );
		} );

		try
		{
			var start = System.Diagnostics.Stopwatch.GetTimestamp();
			Device.Wait( point );
			var end = System.Diagnostics.Stopwatch.GetTimestamp();

			// Joined before its time is read, after the wait's end is taken
			Assert.IsTrue( signal.Result );
			var seconds = System.Diagnostics.Stopwatch.GetElapsedTime( start, end ).TotalSeconds;
			var stalled = System.Diagnostics.Stopwatch.GetElapsedTime( progressed, end ).TotalSeconds;

			Assert.IsTrue( Device.IsHung, "taken as lost by the host, not the driver" );
			Assert.IsFalse( Device.IsComplete( point ) );
			Assert.IsTrue( stalled >= Device.HangSeconds, $"taken as lost {stalled:F2} s after the queue last finished something" );
			Assert.IsTrue( seconds < 7, $"timed out after {seconds:F2} s" );
		}
		finally
		{
			signal.Wait();
			Signal( Device, never, point );
		}

		var errors = TakeValidationErrors();
		CollectionAssert.AreEqual( new[] { "Borealis.Vulkan.DeviceLost" }, errors, string.Join( ", ", errors ) );
	}

	/// <summary>Holds the thread that made it once, as its next zone begins.</summary>
	sealed class HoldsNextZone( TimeSpan time ) : IDeviceProfiler
	{
		readonly System.Threading.Thread thread = System.Threading.Thread.CurrentThread;
		public readonly System.Threading.ManualResetEventSlim Over = new();

		public void BeginZone( nint name, uint color )
		{
			if ( Over.IsSet || System.Threading.Thread.CurrentThread != thread ) return;
			System.Threading.Thread.Sleep( time );
			Over.Set();
		}

		public void EndZone()
		{
		}
	}

	[TestMethod]
	[Timeout( 30_000 )]
	public void DroppedWorkDoesNotCompleteAFrameAfterTimeout()
	{
		var frame = Device.FrameNumber;
		var before = Device.LastFlushed( QueueType.Graphics );
		Device.SubmitLater( Device.BeginCommandList( QueueType.Graphics, "Held" ) );
		Device.MarkLost( "Host timeout" );
		Device.BeginFrame();

		Assert.AreEqual( before, Device.LastFlushed( QueueType.Graphics ) );
		Assert.IsFalse( Device.IsFrameComplete( frame ) );
		CollectionAssert.AreEqual( new[] { "Borealis.Vulkan.DeviceLost" }, TakeValidationErrors() );
	}

	[TestMethod]
	[Timeout( 30_000 )]
	public void TimelineLossWhileWaitingForTheQueueRejectsTheBatch()
	{
		var queue = Device.QueueFor( QueueType.Graphics );
		var before = Device.LastFlushed( QueueType.Graphics );
		var held = Device.SubmitLater( Device.BeginCommandList( QueueType.Graphics, "Held" ) );
		var list = Device.BeginCommandList( QueueType.Graphics, "Direct" );
		System.Threading.Tasks.Task<SyncPoint> submit;
		lock ( queue.HandleLock )
		{
			submit = System.Threading.Tasks.Task.Run( () => Device.Submit( list ) );
			// The submitter passed its initial loss check and reserved a signal, but can't enter Vulkan yet.
			Assert.IsTrue( System.Threading.SpinWait.SpinUntil( () => queue.Submitted > held.Value, 5000 ) );
			Device.TimelinePastSubmitted( queue.Type, ulong.MaxValue, queue.Submitted );
		}

		Assert.ThrowsException<GpuException>( () => submit.GetAwaiter().GetResult() );
		Assert.AreEqual( held, Device.LastSubmitted( queue.Type ) );
		Device.Flush();
		Assert.AreEqual( before, Device.LastFlushed( queue.Type ) );
		StringAssert.Contains( Device.LostReport, "UINT64_MAX" );
		CollectionAssert.Contains( TakeValidationErrors(), "Borealis.Vulkan.DeviceLost" );
	}

	/// <summary>
	/// A timeline past everything submitted (what a driver signals once the device is lost, before any call says so) takes the
	/// device as lost, so nothing is submitted after it: a signal below the timeline's value is invalid.
	/// </summary>
	[TestMethod]
	[Timeout( 30_000 )]
	public unsafe void TimelinePastSubmittedMeansLost()
	{
		Device.Wait( Device.Submit( Device.BeginCommandList( QueueType.Graphics, "First" ) ) );

		// A held list takes the next value without reaching the GPU, so the timeline is read again
		var held = Device.SubmitLater( Device.BeginCommandList( QueueType.Graphics, "Held" ) );
		var queue = Device.QueueFor( QueueType.Graphics );
		var info = new Borealis.Vulkan.Bindings.VkSemaphoreSignalInfo { sType = Borealis.Vulkan.Bindings.VkStructureType.SemaphoreSignalInfo, semaphore = queue.Timeline, value = queue.Submitted + 1000 };
		Assert.AreEqual( 0, (int)Device.Vk.vkSignalSemaphore( Device.Vk.Device, &info ) );

		Assert.IsTrue( Device.TryWaitDone( Borealis.Vulkan.Bindings.VkResult.Success, held ) );
		Assert.IsTrue( Device.IsLost );
		Assert.IsTrue( Device.IsComplete( held ) );
		Assert.IsTrue( queue.CompletedSeen < held.Value );
		StringAssert.Contains( Device.LostReport, "jumped" );
		Assert.ThrowsException<GpuException>( () => Device.Submit( Device.BeginCommandList( QueueType.Graphics, "After" ) ) );

		// The fault report is read as after a real loss, which validation reports here, where the device isn't
		CollectionAssert.Contains( TakeValidationErrors(), "Borealis.Vulkan.DeviceLost" );
	}
}
