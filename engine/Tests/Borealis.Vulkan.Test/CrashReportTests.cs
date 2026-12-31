using Borealis.Gpu;
using Borealis.Vulkan;
using System.Runtime.InteropServices;

namespace BorealisVulkanTests;

/// <summary>
/// The crash diagnostics a device sends its crash reporter, through a fake one: a lost device's report with native's
/// <c>gpu_crash</c> breadcrumb, tags and fingerprints, the breadcrumbs naming the work in flight in a forced hang, the
/// <c>vk_alloc_*</c> tags of an allocation out of memory, a startup failure's GPUs and what they lacked, and the driver
/// call in a thread's crash context.
/// </summary>
[TestClass]
[DoNotParallelize]
public class CrashReportTests
{
	/// <summary>A crash reporter that keeps what it's given.</summary>
	sealed unsafe class FakeReporter : ICrashReporter, IDisposable
	{
		public readonly Dictionary<string, string> Tags = new();
		public readonly List<(string Category, string Text)> Breadcrumbs = new();
		public readonly List<(string Message, bool Exiting, string[] Fingerprint)> Sent = new();
		public string[] Fingerprint;
		public GpuCrashReport Report;
		public readonly nint Context = (nint)NativeMemory.AllocZeroed( 256 );
		public readonly nint LayoutCount = (nint)NativeMemory.AllocZeroed( 4 );

		public void SetTag( string key, string value )
		{
			lock ( Tags )
			{
				if ( value is null ) Tags.Remove( key );
				else Tags[key] = value;
			}
		}

		public void Breadcrumb( string category, string text )
		{
			lock ( Breadcrumbs ) Breadcrumbs.Add( (category, text) );
		}

		public void SetFingerprint( string part1, string part2 = null, string part3 = null ) => Fingerprint = new[] { part1, part2, part3 }.Where( p => p is not null ).ToArray();

		public void Send( string message, bool exiting = true, GpuCrashReport report = null )
		{
			Report = report;
			lock ( Sent ) Sent.Add( (message, exiting, Fingerprint) );
		}

		public nint ThreadCrashContext() => Context;

		public nint PipelineLayoutCreates() => LayoutCount;

		public string Tag( string key )
		{
			lock ( Tags ) return Tags.GetValueOrDefault( key );
		}

		public string Crumb( string category )
		{
			lock ( Breadcrumbs ) return Breadcrumbs.LastOrDefault( b => b.Category == category ).Text;
		}

		public void Dispose()
		{
			NativeMemory.Free( (void*)Context );
			NativeMemory.Free( (void*)LayoutCount );
		}
	}

	[TestMethod]
	public void OnlyFaultedWarpsIdentifyTheShader()
	{
		var names = new Dictionary<string, ulong>();
		var faulted = Aftermath.ReadShaderInfo( """
			[{"Shader infos":{"Info":{"Shader name":"fragment_01","Shader hash":18446744073709551614}}},
			 {"Faulted Warps":[]},{"Other Warps":[{"Shader GPU PC Address":"fragment_01 @ 0x100"}]}]
			""", names );
		Assert.IsNull( faulted );
		Assert.AreEqual( ulong.MaxValue - 1, names["fragment_01"] );
		faulted = Aftermath.ReadShaderInfo( """[{"Faulted Warps":[{"Shader GPU PC Address":"fragment_01 @ 0x100"}]}]""", names );
		Assert.AreEqual( "fragment_01", faulted );
	}

	[TestMethod]
	[Timeout( 60_000 )]
	public void RefusedFlushReportsOnceAndCanBeRetried()
	{
		WithDevice( ( device, reporter ) =>
		{
			var point = device.SubmitLater( device.BeginCommandList( QueueType.Graphics, "Probe face" ) );
			device.FailSubmitsForTests = Borealis.Vulkan.Bindings.VkResult.ErrorOutOfDeviceMemory;
			try
			{
				for ( int i = 0; i < 2; i++ )
					Assert.ThrowsException<GpuException>( () => device.Flush() );
			}
			finally { device.FailSubmitsForTests = Borealis.Vulkan.Bindings.VkResult.Success; }

			var detail = reporter.Breadcrumbs.Single( b => b.Category == "gpu_submit" ).Text;
			StringAssert.Contains( detail, "Probe face" );
			StringAssert.Contains( detail, "ErrorOutOfDeviceMemory" );
			StringAssert.Contains( detail, "MiB reserved" );
			Assert.IsFalse( device.IsLost );
			device.Flush();
			device.Wait( point );
			Assert.IsTrue( device.IsComplete( point ) );

			var next = device.SubmitLater( device.BeginCommandList( QueueType.Graphics, "Next face" ) );
			device.FailSubmitsForTests = Borealis.Vulkan.Bindings.VkResult.ErrorOutOfHostMemory;
			try { Assert.ThrowsException<GpuException>( () => device.Flush() ); }
			finally { device.FailSubmitsForTests = Borealis.Vulkan.Bindings.VkResult.Success; }
			var reports = reporter.Breadcrumbs.Where( b => b.Category == "gpu_submit" ).ToArray();
			Assert.AreEqual( 2, reports.Length );
			StringAssert.Contains( reports[1].Text, "Next face" );
			StringAssert.Contains( reports[1].Text, "ErrorOutOfHostMemory" );
			device.Flush();
			device.Wait( next );
		} );
	}

	/// <summary>
	/// A device lost in <c>vkQueueSubmit2</c> sends native's report once: one <c>gpu_crash</c> breadcrumb with the report
	/// (its sections and conclusion), the <c>gpu_crash_*</c>, <c>gpu_vram_over_budget</c> and bindless ring tags, and the
	/// fingerprint of the fault type and failing call; the adapter's <c>gpu_vendor</c> is tagged when the device is made.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void LostDeviceSendsNativesTagsAndFingerprint()
	{
		WithDevice( ( device, reporter ) =>
		{
			Assert.AreEqual( Device.VendorTag( device.Adapter.VendorId ), reporter.Tag( "gpu_vendor" ) );

			device.Wait( device.Submit( device.BeginCommandList( QueueType.Graphics, "Finished list" ) ) );
			var completed = device.LastSubmitted( QueueType.Graphics ).Value;
			device.SubmitLater( device.BeginCommandList( QueueType.Graphics, "Held list" ) );
			device.MarkLost( "Lost on purpose", call: "vkQueueSubmit2 (3 lists)", result: "VK_ERROR_DEVICE_LOST", queue: QueueType.Compute );
			var report = device.ReportLoss( shader => "core" );

			Assert.AreSame( report, reporter.Report );
			Assert.AreEqual( device.FrameNumber.ToString(), reporter.Tag( "gpu_crash_frame" ) );
			Assert.AreEqual( "compute", reporter.Tag( "gpu_crash_queue" ) );
			Assert.AreEqual( "0", reporter.Tag( "gpu_graphics_outstanding" ) );
			Assert.AreEqual( "1", reporter.Tag( "gpu_graphics_held" ) );
			Assert.AreEqual( completed.ToString(), reporter.Tag( "gpu_graphics_completed" ) );
			Assert.IsNotNull( reporter.Tag( "gpu_crash_progress" ) );
			Assert.AreEqual( "none", reporter.Tag( "gpu_crash_shader_match" ) );
			Assert.IsNull( reporter.Tag( "gpu_crash_shader_hash" ) );
			StringAssert.Contains( report.Diagnostics, "queue: compute" );
			Assert.AreEqual( "vkQueueSubmit2", report.Summary.FailingCall );
			Assert.AreEqual( "vkQueueSubmit2", reporter.Tag( "gpu_crash_call" ) );
			Assert.AreEqual( "unavailable", reporter.Tag( "gpu_crash_fault" ) );
			Assert.IsNull( reporter.Tag( "gpu_crash_shader" ) );
			Assert.IsNull( reporter.Tag( "gpu_crash_shader_source" ) );
			// Lavapipe's device-local heap is the system's memory, which a busy machine (CI's runner beside three other test
			// processes) can have 95% used: near is a true answer there
			if ( device.Adapter.Software ) CollectionAssert.Contains( new[] { "no", "near" }, reporter.Tag( "gpu_vram_over_budget" ) );
			else Assert.AreEqual( "no", reporter.Tag( "gpu_vram_over_budget" ) );
			Assert.AreEqual( "no", reporter.Tag( "gpu_bindless_ring_lapped" ) );
			Assert.AreEqual( "1", reporter.Tag( "gpu_bindless_ring_depth" ) );
			CollectionAssert.AreEqual( new[] { "gpu_crash", "unavailable", "vkQueueSubmit2" }, reporter.Fingerprint );

			var crumb = reporter.Crumb( "gpu_crash" );
			StringAssert.StartsWith( crumb, "GPU CRASH DIAGNOSTICS:\nFailing call: vkQueueSubmit2 (3 lists) -> VK_ERROR_DEVICE_LOST\n" );
			StringAssert.Contains( crumb, $"Adapter: {device.Adapter.Name} (vendor 0x{device.Adapter.VendorId:X4} device 0x{device.Adapter.DeviceId:X4})" );
			StringAssert.Contains( crumb, "Memory heap 0 (" );
			StringAssert.Contains( crumb, "[device_faults]" );
			StringAssert.Contains( crumb, "[breadcrumbs]" );
			StringAssert.Contains( crumb, "CONCLUSION: " );
			StringAssert.Contains( crumb, "[recent_texture_uploads]" );
			StringAssert.Contains( crumb, "[borealis_vulkan] Lost on purpose" );
			Assert.AreEqual( report.Diagnostics, crumb );

			Assert.AreEqual( 1, reporter.Sent.Count );
			Assert.IsTrue( reporter.Sent[0].Exiting );

			// Asked again (each frame's check, a present that fails), it isn't sent again
			Assert.AreSame( report, device.ReportLoss() );
			Assert.AreEqual( 1, reporter.Sent.Count );
		} );
	}

	/// <summary>
	/// A report asked for the moment the device is marked lost, while the thread that saw the loss is still writing what it
	/// was doing, waits for that: it names the failing call and carries the device's own report, not an empty one.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void AReportAskedForAsTheLossIsMarkedWaitsForWhatItWasDoing()
	{
		WithDevice( ( device, reporter ) =>
		{
			using var marked = new System.Threading.ManualResetEventSlim( false );
			device.LostMarkedForTests = () =>
			{
				marked.Set();
				System.Threading.Thread.Sleep( 300 );
			};

			var writer = new System.Threading.Thread( () => device.MarkLost( "Lost on purpose, slowly", call: "vkQueueSubmit2", result: "VK_ERROR_DEVICE_LOST" ) );
			writer.Start();
			Assert.IsTrue( marked.Wait( TimeSpan.FromSeconds( 30 ) ) );
			Assert.IsTrue( device.IsLost );

			var report = device.ReportLoss();
			Assert.AreEqual( "vkQueueSubmit2", report.Summary.FailingCall );
			StringAssert.Contains( report.Diagnostics, "[borealis_vulkan] Lost on purpose, slowly" );
			Assert.IsNotNull( device.LostReport );
			writer.Join();
		} );
	}

	/// <summary>Video memory over the driver's budget when the device is lost groups as native's did: <c>gpu_crash</c>, <c>vram_over_budget</c>.</summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void LostOverBudgetGroupsAsVramOverBudget()
	{
		WithDevice( ( device, reporter ) =>
		{
			// The artificial budget of 1 MiB: what the device holds already is over it
			device.MemoryBudgetLimit = 1 << 20;
			device.MarkLost( "Lost on purpose", call: "vkWaitSemaphores", result: "VK_ERROR_DEVICE_LOST" );
			var report = device.ReportLoss();

			Assert.IsTrue( report.Summary.VramOverBudget );
			Assert.AreEqual( "yes", reporter.Tag( "gpu_vram_over_budget" ) );
			CollectionAssert.AreEqual( new[] { "gpu_crash", "vram_over_budget" }, reporter.Fingerprint );
		} );
	}

	/// <summary>
	/// A forced hang: a graphics list waits for a compute value nothing signals, so the host's timeout takes the device as
	/// lost. The breadcrumbs list the stalled list as submitted but never started (QUEUED), the one before it as completed,
	/// and the conclusion says the GPU started none of the work it was given; the failing call is the host's timeout.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void ForcedHangNamesTheWorkInFlight()
	{
		WithDevice( ( device, reporter ) =>
		{
			device.Wait( device.Submit( device.BeginCommandList( QueueType.Graphics, "Before the hang" ) ) );
			var buffer = device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage, Name = "Used by the stalled list" } );
			var stalled = DeviceLostTests.Stall( device, buffer );
			if ( stalled is not { } stall )
			{
				Assert.Inconclusive( "No separate compute queue" );
				return;
			}

			try
			{
				device.HangSeconds = 1;
				for ( int i = 0; i < device.FramesInFlight + 1 && !device.IsLost; i++ ) device.BeginFrame();
				Assert.IsTrue( device.IsLost );

				var report = device.ReportLoss();
				Assert.AreEqual( "host_timeout", reporter.Tag( "gpu_crash_call" ) );
				var crumb = reporter.Crumb( "gpu_crash" );
				StringAssert.Matches( crumb, new System.Text.RegularExpressions.Regex( @"\n  \d+  QUEUED    frame \d+  Stalled.*\[graphics\]\n" ) );
				StringAssert.Matches( crumb, new System.Text.RegularExpressions.Regex( @"\n  \d+  completed  Before the hang  \[graphics\]\n" ) );
				StringAssert.Contains( report.Conclusion, "the GPU started none of the work it was given" );
			}
			finally
			{
				DeviceLostTests.SignalStall( device, stall );
			}
		}, markers: true );
	}

	/// <summary>
	/// A list the GPU stopped part way through (its front end reached a marker the work before it never finished) is
	/// REACHED in the breadcrumbs, with the marker it didn't finish and the pipelines it bound, and the conclusion says
	/// that's where it hung.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void ListStoppedPartWayIsWhereItHung()
	{
		WithDevice( ( device, reporter ) =>
		{
			using var stream = typeof( BorealisVulkanSample.SampleScene ).Assembly.GetManifestResourceStream( "pattern.cs.spv" );
			var spirv = new byte[stream.Length];
			stream.ReadExactly( spirv );
			var pipeline = device.CreateComputePipeline( new ComputePipelineInfo { Shader = device.CreateShader( spirv, "pattern" ), Entry = "MainCs", Name = "Pattern pipeline" } );

			var stuck = device.BeginCommandList( QueueType.Graphics, "Stuck list" );
			stuck.Marker( "draw one" );
			stuck.SetPipeline( pipeline );
			stuck.Marker( "draw two" );
			device.Wait( device.Submit( stuck ) );
			device.SetMarkerProgress( stuck.MarkerSlot, 3, 2 );

			device.MarkLost( "Lost on purpose", call: "vkQueueSubmit2", result: "VK_ERROR_DEVICE_LOST" );
			var report = device.ReportLoss();
			var crumb = reporter.Crumb( "gpu_crash" );
			StringAssert.Matches( crumb, new System.Text.RegularExpressions.Regex( @"\n  \d+  REACHED   frame \d+  Stuck list.*first not done 'draw two'.*\[graphics\]\n" ) );
			StringAssert.Contains( report.Conclusion, "the GPU was part way through the work marked REACHED" );

			// Native's recent shaders: the pipelines bound in the lists the GPU hadn't finished
			StringAssert.Contains( crumb, "[recent_shaders]" );
			StringAssert.Contains( crumb, "\n  Stuck list: Pattern pipeline\n" );
		}, markers: true );
	}

	/// <summary>
	/// A list whose markers the GPU all wrote but whose queue wasn't seen to signal it done before the loss is UNCONFIRMED,
	/// not completed (some GPUs write markers past a command that faulted: RDNA1 does), with the pipelines it bound; with
	/// nothing else outstanding the conclusion says it isn't proven complete, rather than that everything finished.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void ListWithEveryMarkerButNoSignalIsUnconfirmed()
	{
		WithDevice( ( device, reporter ) =>
		{
			device.Wait( device.Submit( device.BeginCommandList( QueueType.Graphics, "Before the fault" ) ) );

			// Held back by a compute value nothing signals, so its queue can't signal it done, as on a device lost first
			if ( DeviceLostTests.Never( device ) is not { } never )
			{
				Assert.Inconclusive( "No separate compute queue" );
				return;
			}

			using var stream = typeof( BorealisVulkanSample.SampleScene ).Assembly.GetManifestResourceStream( "pattern.cs.spv" );
			var spirv = new byte[stream.Length];
			stream.ReadExactly( spirv );
			var pipeline = device.CreateComputePipeline( new ComputePipelineInfo { Shader = device.CreateShader( spirv, "pattern" ), Entry = "MainCs", Name = "Pattern pipeline" } );

			var past = device.BeginCommandList( QueueType.Graphics, "Went past the fault" );
			past.SetPipeline( pipeline );
			past.Marker( "Faulting dispatch" );
			var point = device.Submit( past, [new SyncPoint( QueueType.Compute, never )] );
			try
			{
				var markers = (uint)device.MarkerCount( past.MarkerSlot );
				device.SetMarkerProgress( past.MarkerSlot, markers, markers );

				device.MarkLost( "Lost on purpose", call: "vkQueueSubmit2", result: "VK_ERROR_DEVICE_LOST" );
				var report = device.ReportLoss();
				var crumb = reporter.Crumb( "gpu_crash" );
				StringAssert.Matches( crumb, new System.Text.RegularExpressions.Regex( $@"\n  \d+  UNCONFIRMED  frame \d+  Went past the fault \[markers {markers}/{markers}\]  \[graphics\]\n" ) );
				StringAssert.DoesNotMatch( crumb, new System.Text.RegularExpressions.Regex( "completed  Went past the fault" ) );
				StringAssert.Matches( crumb, new System.Text.RegularExpressions.Regex( @"\n  \d+  completed  Before the fault  \[graphics\]\n" ) );
				StringAssert.Contains( crumb, ", 1 with every marker written but not signalled done, " );
				StringAssert.Contains( crumb, "\n  Went past the fault: Pattern pipeline\n" );
				StringAssert.Contains( report.Conclusion, "never signalled the lists marked UNCONFIRMED done" );
				Assert.IsFalse( report.Conclusion.Contains( "everything submitted finished", StringComparison.Ordinal ), report.Conclusion );
			}
			finally
			{
				DeviceLostTests.SignalStall( device, (never, point) );
			}
		}, markers: true );
	}

	[TestMethod]
	[Timeout( 60_000 )]
	public void HeldListsCannotEstablishGpuProgress()
	{
		WithDevice( ( device, reporter ) =>
		{
			// Push the device's startup submissions out of the ring with lists still recording on the CPU.
			device.Wait( device.LastFlushed( QueueType.Graphics ) );
			for ( int i = 0; i < Device.MarkerSlots; i++ ) device.TakeMarkerSlot( "Recording" );
			device.SubmitLater( device.BeginCommandList( QueueType.Graphics, "Held" ) );
			device.MarkLost( "Lost before flush" );
			device.Flush();
			var report = device.ReportLoss();
			Assert.AreEqual( Device.BreadcrumbOutcome.Unknown, report.Progress );
			Assert.AreEqual( "1", reporter.Tag( "gpu_graphics_held" ) );
			Assert.AreEqual( "0", reporter.Tag( "gpu_graphics_outstanding" ) );
			StringAssert.Contains( report.Diagnostics, "no submitted lists retained on graphics" );
			StringAssert.Contains( report.Conclusion, "the retained markers don't establish" );
		}, markers: true );
	}

	/// <summary>
	/// A timeline read past everything submitted (what AMD's driver gives after a loss, UINT64_MAX, before any call returns
	/// VK_ERROR_DEVICE_LOST) is the driver's loss: the report reads its fault report, asking the driver first, rather than
	/// taking it as a host timeout with no fault to read.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public unsafe void TimelinePastSubmittedReadsTheDeviceFault()
	{
		WithDevice( ( device, reporter ) =>
		{
			device.Wait( device.Submit( device.BeginCommandList( QueueType.Graphics, "First" ) ) );

			// A held list takes the next value without reaching the GPU, so the timeline is read again
			var held = device.SubmitLater( device.BeginCommandList( QueueType.Graphics, "Held" ) );
			var queue = device.QueueFor( QueueType.Graphics );
			var info = new Borealis.Vulkan.Bindings.VkSemaphoreSignalInfo { sType = Borealis.Vulkan.Bindings.VkStructureType.SemaphoreSignalInfo, semaphore = queue.Timeline, value = queue.Submitted + 1000 };
			Assert.AreEqual( 0, (int)device.Vk.vkSignalSemaphore( device.Vk.Device, &info ) );
			Assert.IsTrue( device.IsComplete( held ) );
			Assert.IsTrue( device.IsLost );
			Assert.IsFalse( device.IsHung, "the driver's loss, not a host timeout" );

			var report = device.ReportLoss();
			Assert.AreEqual( "vkGetSemaphoreCounterValue", report.Summary.FailingCall );
			StringAssert.Contains( report.Diagnostics, "the driver lost the device" );
			StringAssert.Contains( report.Diagnostics, "[device_faults]" );
			Assert.IsFalse( report.Diagnostics.Contains( "no report: the driver hasn't said the device is lost", StringComparison.Ordinal ), report.Diagnostics );
			if ( report.Diagnostics.Contains( "device_fault=yes", StringComparison.Ordinal ) )
				StringAssert.Contains( report.Diagnostics, "read on the timeline's word, the driver's loss (asked: vkDeviceWaitIdle -> " );
		}, validation: false );
	}

	/// <summary>
	/// A buffer and then a texture that can't have memory (video memory and the system memory retry both refused) set
	/// native's <c>vk_alloc_*</c> tags with their pools and results and a <c>gpu_alloc</c> breadcrumb naming the resource;
	/// the first is sent as a report of its own (the process goes on), later ones only tag.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void AllocationFailureSetsNativesTags()
	{
		WithDevice( ( device, reporter ) =>
		{
			var memory = device.Allocator.MemoryProperties;
			if ( Enumerable.Range( 0, (int)memory.memoryTypeCount ).All( i => (memory.Type( i ).propertyFlags & Borealis.Vulkan.Bindings.Vk.MemoryDeviceLocal) != 0 ) )
				Assert.Inconclusive( "Every memory type is device-local (Lavapipe): there's no system memory retry to refuse" );

			device.Allocator.RefuseAllForTests = true;
			var thrown = Assert.ThrowsException<GpuException>( () => device.CreateBuffer( new BufferInfo { Size = 80 << 20, Usage = BufferUsage.Vertex, Memory = MemoryLocation.Device, Name = "Too big vertices" } ) );
			Assert.AreEqual( (int)Borealis.Vulkan.Bindings.VkResult.ErrorOutOfHostMemory, thrown.Result );

			Assert.AreEqual( "vkAllocateMemory", reporter.Tag( "vk_alloc_call" ) );
			Assert.AreEqual( "vb", reporter.Tag( "vk_alloc_pool" ) );
			Assert.AreEqual( "VK_ERROR_OUT_OF_DEVICE_MEMORY", reporter.Tag( "vk_alloc_result" ) );
			Assert.AreEqual( "VK_ERROR_OUT_OF_HOST_MEMORY", reporter.Tag( "vk_alloc_fallback" ) );
			Assert.AreEqual( "64-256MB", reporter.Tag( "vk_alloc_size" ) );
			Assert.AreEqual( "yes", reporter.Tag( "vk_alloc_dedicated" ) );
			CollectionAssert.Contains( new[] { "ok", "near", "over", "no_budget", "unknown" }, reporter.Tag( "vk_alloc_vram" ) );
			// Windows' commit charge, as native logged it; elsewhere unknown, as native's was
			if ( OperatingSystem.IsWindows() ) CollectionAssert.Contains( new[] { "<1GB", "1-4GB", ">=4GB" }, reporter.Tag( "vk_alloc_commit" ) );
			else Assert.AreEqual( "unknown", reporter.Tag( "vk_alloc_commit" ) );
			Assert.IsNotNull( reporter.Tag( "vk_alloc_frame_age" ) );
			Assert.AreEqual( "<8", reporter.Tag( "vk_alloc_frames_behind" ) );
			Assert.AreEqual( "<256MB", reporter.Tag( "vk_alloc_staging" ) );
			StringAssert.StartsWith( reporter.Crumb( "gpu_alloc" ), "vkAllocateMemory failed for 'Too big vertices' (vb pool): 80.00 MiB" );
			StringAssert.Contains( reporter.Crumb( "gpu_alloc" ), "video memory VK_ERROR_OUT_OF_DEVICE_MEMORY, system memory retry VK_ERROR_OUT_OF_HOST_MEMORY" );
			Assert.AreEqual( 1, reporter.Sent.Count );
			Assert.AreEqual( "vkAllocateMemory failed - out of video and system memory", reporter.Sent[0].Message );
			Assert.IsNull( reporter.Report, "the game goes on, so it isn't a crash" );
			Assert.IsFalse( reporter.Sent[0].Exiting );

			var target = TextureInfo.Texture2D( 64, 64, Format.RGBA8Unorm, name: "Refused target" );
			target.Usage |= TextureUsage.ColorTarget;
			Assert.ThrowsException<GpuException>( () => device.CreateTexture( target ) );
			Assert.AreEqual( "render_target", reporter.Tag( "vk_alloc_pool" ) );
			Assert.AreEqual( "<1MB", reporter.Tag( "vk_alloc_size" ) );
			Assert.AreEqual( "no", reporter.Tag( "vk_alloc_dedicated" ) );
			StringAssert.StartsWith( reporter.Crumb( "gpu_alloc" ), "vkAllocateMemory failed for 'Refused target' (render_target pool)" );
			Assert.AreEqual( 1, reporter.Sent.Count );
			Assert.AreEqual( 2, device.AllocationFailures );
			device.Allocator.RefuseAllForTests = false;
		} );
	}

	/// <summary>
	/// A device that can't be made because no GPU has what it needs says so with each GPU it turned down (name, vendor,
	/// device ID, driver version) and what that one lacked, and its report tags the first and groups by what was missing.
	/// </summary>
	[TestMethod]
	public void StartupFailureNamesEachGpuAndWhatItLacked()
	{
		if ( !Device.IsSupported ) Missing.Gpu( "No Vulkan loader is installed" );
		var thrown = Assert.ThrowsException<GpuException>( () => Device.Create( new DeviceOptions { ApplicationName = "Borealis.Vulkan.Test", Presentation = false, RejectAdaptersForTests = true } ) );
		Assert.AreEqual( "adapter", thrown.Stage );
		if ( thrown.Adapters.Count == 0 ) Missing.Gpu( thrown.Message );

		var first = thrown.Adapters[0];
		Assert.IsFalse( string.IsNullOrEmpty( first.Name ) );
		Assert.AreNotEqual( 0u, first.VendorId );
		Assert.IsFalse( string.IsNullOrEmpty( first.DriverVersion ) );
		Assert.AreEqual( "rejected for a test", first.Missing );

		using var reporter = new FakeReporter();
		Device.ReportStartupFailure( thrown.Stage, thrown.Message, thrown.Adapters, reporter );
		Assert.AreEqual( "adapter", reporter.Tag( "gpu_startup_failure" ) );
		Assert.AreEqual( Device.VendorTag( first.VendorId ), reporter.Tag( "gpu_vendor" ) );
		Assert.AreEqual( $"0x{first.VendorId:X4}:0x{first.DeviceId:X4}", reporter.Tag( "gpu_device_id" ) );
		Assert.AreEqual( first.DriverVersion, reporter.Tag( "gpu_driver" ) );
		CollectionAssert.AreEqual( new[] { "gpu_startup", "adapter", "rejected for a test" }, reporter.Fingerprint );
		StringAssert.Contains( reporter.Crumb( "gpu_startup" ), $"Adapter: {first.Name} (vendor 0x{first.VendorId:X4} device 0x{first.DeviceId:X4}), driver {first.DriverVersion}" );
		Assert.AreEqual( 1, reporter.Sent.Count );
	}

	/// <summary>While the device is in a driver call its thread's crash context names it and the shader it makes, and empties after; pipeline layouts being made are counted.</summary>
	[TestMethod]
	public unsafe void CrashContextNamesTheCall()
	{
		WithDevice( ( device, reporter ) =>
		{
			var context = (Device.GraphicsCrashContext*)reporter.Context;
			using ( device.InCall( "vkCreateGraphicsPipelines"u8, "shaders/test.shader MainVs" ) )
			{
				Assert.AreEqual( "vkCreateGraphicsPipelines", Marshal.PtrToStringUTF8( (nint)context->Call ) );
				Assert.AreEqual( "shaders/test.shader MainVs", Marshal.PtrToStringUTF8( (nint)context->Shader ) );
				using ( device.MakingLayout() ) Assert.AreEqual( 1, *(int*)reporter.LayoutCount );
			}

			Assert.IsTrue( context->Call == null );
			Assert.AreEqual( 0, context->Shader[0] );
			Assert.AreEqual( 0, *(int*)reporter.LayoutCount );
		} );
	}

	/// <summary>A destroyed buffer used again tags <c>render_resource_stale</c> with its kind, as native's stale render resource did, and still throws.</summary>
	[TestMethod]
	public void StaleHandleTagsRenderResourceStale()
	{
		WithDevice( ( device, reporter ) =>
		{
			var buffer = device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage, Memory = MemoryLocation.Upload, Name = "Destroyed" } );
			device.Destroy( buffer );
			device.WaitIdle();
			for ( int i = 0; i <= device.FramesInFlight; i++ ) device.BeginFrame();

			Assert.ThrowsException<ArgumentException>( () => device.WriteBuffer( buffer, new byte[4] ) );
			Assert.AreEqual( "buffer", reporter.Tag( "render_resource_stale" ) );
			StringAssert.StartsWith( reporter.Crumb( "render_resource" ), "buffer " );
		} );
	}

	/// <summary>A command list recorded into after it was submitted tags <c>vk_cmdbuf_corrupt</c>, as native's command buffer canary did, and still throws.</summary>
	[TestMethod]
	public void SubmittedListUsedAgainTagsCmdbufCorrupt()
	{
		WithDevice( ( device, reporter ) =>
		{
			var buffer = device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage, Name = "Filled" } );
			var list = device.BeginCommandList( QueueType.Graphics, "Submitted list" );
			device.Wait( device.Submit( list ) );

			Assert.ThrowsException<InvalidOperationException>( () => list.FillBuffer( buffer, 1 ) );
			Assert.AreEqual( "submitted", reporter.Tag( "vk_cmdbuf_corrupt" ) );
			StringAssert.Contains( reporter.Crumb( "vk_cmdbuf" ), "'Submitted list'" );
		} );
	}

	/// <summary>
	/// No texture slot left sends one report grouped as native's texture manager out of space, naming the largest groups of
	/// textures by folder, and clears the fingerprint after it, as the process goes on.
	/// </summary>
	[TestMethod]
	public void TexturesOutOfSpaceNamesTheLargestGroups()
	{
		WithDevice( ( device, reporter ) =>
		{
			foreach ( var name in (string[])["materials/rock/a.vtex", "materials/rock/b.vtex", "materials/rock/c.vtex", "models/crate/d.vtex"] )
				device.CreateTexture( TextureInfo.Texture2D( 1, 1, Format.RGBA8Unorm, name: name ) );

			var text = device.TexturesOutOfSpace( "out of texture slots for a test" );
			StringAssert.Contains( text, "'materials/rock' 3;" );
			StringAssert.Contains( text, "'models/crate' 1;" );
			Assert.AreEqual( 1, reporter.Sent.Count );
			CollectionAssert.AreEqual( new[] { "texture_manager_out_of_space" }, reporter.Sent[0].Fingerprint );
			Assert.IsNull( reporter.Report, "the game goes on, so it isn't a crash" );
			Assert.IsFalse( reporter.Sent[0].Exiting );
			Assert.AreEqual( 0, reporter.Fingerprint.Length );
			Assert.AreEqual( text, reporter.Crumb( "texture_manager" ) );

			device.TexturesOutOfSpace( "again" );
			Assert.AreEqual( 1, reporter.Sent.Count );
		}, expectedErrors: ["Borealis.Vulkan.TexturesOutOfSpace"] );
	}

	/// <summary>
	/// A real device loss: a dispatch writing through an address nothing is mapped at (<see cref="Device.ForceGpuFault"/>).
	/// The report decodes the driver's fault (a memory fault, the address's range, the resources near it), names the
	/// faulting list among the breadcrumbs and, on NVIDIA, the checkpoints. Only with <c>BOREALIS_VULKAN_REAL_FAULT=1</c>: it
	/// loses the device for real, which can take other processes' devices with it on some drivers.
	/// </summary>
	[TestMethod]
	[Timeout( 300_000 )]
	public void RealFaultIsDecoded()
	{
		if ( Environment.GetEnvironmentVariable( "BOREALIS_VULKAN_REAL_FAULT" ) != "1" ) Assert.Inconclusive( "Loses the device for real: BOREALIS_VULKAN_REAL_FAULT=1 runs it" );
		WithDevice( ( device, reporter ) =>
		{
			device.Wait( device.Submit( device.BeginCommandList( QueueType.Graphics, "Before the fault" ) ) );

			// Long enough for the driver to say the device is lost itself (only then is there a fault report to read)
			device.HangSeconds = double.TryParse( Environment.GetEnvironmentVariable( "BOREALIS_VULKAN_REAL_FAULT_SECONDS" ), out var seconds ) ? seconds : 20;
			var point = device.ForceGpuFault();
			try { device.Wait( point ); }
			catch ( GpuException ) { }

			var start = System.Diagnostics.Stopwatch.GetTimestamp();
			while ( !device.IsLost && System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalSeconds < device.HangSeconds + 10 )
			{
				try { device.BeginFrame(); }
				catch ( GpuException ) { }
			}

			Assert.IsTrue( device.IsLost, "the forced fault didn't stop the GPU" );
			var report = device.ReportLoss();
			Console.WriteLine( report.Diagnostics );

			// The breadcrumbs name the faulting list, never as completed. A GPU that stops at the fault leaves it REACHED, done
			// to the marker before the faulting dispatch and no further: that places the fault. One that goes on past it and
			// writes the list's later markers (RDNA1 does) can't place it: the list is UNCONFIRMED, every marker written but
			// never signalled done, and the conclusion says the markers don't place it
			var diagnostics = report.Diagnostics;
			StringAssert.DoesNotMatch( diagnostics, new System.Text.RegularExpressions.Regex( @"completed  Forced GPU fault" ) );
			if ( System.Text.RegularExpressions.Regex.IsMatch( diagnostics, @"REACHED   frame \d+  Forced GPU fault " ) )
				StringAssert.Matches( diagnostics, new System.Text.RegularExpressions.Regex( @"REACHED   frame \d+  Forced GPU fault .*done to 'Faulting dispatch', first not done " ) );
			else
			{
				StringAssert.Matches( diagnostics, new System.Text.RegularExpressions.Regex( @"UNCONFIRMED  frame \d+  Forced GPU fault \[markers (\d+)/\1\]" ) );
				StringAssert.Contains( report.Conclusion, "UNCONFIRMED" );
			}

			StringAssert.Contains( diagnostics, "Forced GPU fault: borealis_vulkan_forced_fault.cs" );
			Assert.AreEqual( 1, reporter.Sent.Count );

			// A driver that loses the device for it (rather than stalling) says where it faulted, however the host first saw
			// the loss (a call returning VK_ERROR_DEVICE_LOST, or a timeline signalled past what was submitted)
			if ( device.IsHung ) return;
			StringAssert.Contains( diagnostics, "[device_faults]" );
			Assert.AreNotEqual( "unavailable", reporter.Tag( "gpu_crash_fault" ), diagnostics );
			Assert.IsFalse( report.Conclusion.Contains( "everything submitted finished", StringComparison.Ordinal ), report.Conclusion );

			// The vendor's own fault data, when the driver gives it, is written for the vendor to decode
			if ( report.Diagnostics.Contains( "  Vendor binary: " ) ) StringAssert.Contains( report.Diagnostics, "written to " );
		}, markers: true, validation: false, bufferAddresses: true, dumps: true );
	}

	/// <summary>
	/// Each stage a device's startup can fail at, simulated as its call fails there, reaches the crash reporter with the
	/// stage, the call and the reason as tags, the GPU's vendor, device and driver once one was chosen, and a fingerprint of
	/// the three; it's sent as the process exits next.
	/// </summary>
	[TestMethod]
	[DataRow( "loader", "vulkan-1", "No Vulkan loader was found (simulated for a test)" )]
	[DataRow( "instance", "vkCreateInstance", "VK_ERROR_INCOMPATIBLE_DRIVER" )]
	[DataRow( "device", "vkCreateDevice", "VK_ERROR_INITIALIZATION_FAILED" )]
	[DataRow( "setup", "vkAllocateMemory", "VK_ERROR_OUT_OF_DEVICE_MEMORY" )]
	public void StartupFailureAtEachStageIsReported( string stage, string call, string reason )
	{
		if ( stage != "loader" && !Device.IsSupported ) Missing.Gpu( "No Vulkan loader is installed" );
		using var reporter = new FakeReporter();
		var thrown = Assert.ThrowsException<GpuException>( () => Device.Create( new DeviceOptions { ApplicationName = "Borealis.Vulkan.Test", Presentation = false, CrashReporter = reporter, FailStartupForTests = stage } ) );
		Assert.AreEqual( stage, thrown.Stage, thrown.Message );
		Assert.AreEqual( call, thrown.Call );

		Device.ReportStartupFailure( thrown, reporter );
		Assert.AreEqual( stage, reporter.Tag( "gpu_startup_failure" ) );
		Assert.AreEqual( call, reporter.Tag( "gpu_startup_call" ) );
		Assert.AreEqual( reason, reporter.Tag( "gpu_startup_reason" ) );
		StringAssert.Contains( reporter.Crumb( "gpu_startup" ), $"Failing call: {call}, reason: {reason}" );
		Assert.AreEqual( 1, reporter.Sent.Count );
		Assert.IsTrue( reporter.Sent[0].Exiting );
		CollectionAssert.AreEqual( new[] { "gpu_startup", stage, $"{call}: {reason}" }, reporter.Sent[0].Fingerprint );
		Assert.IsNull( reporter.Report, "the game says why and exits, so it isn't a crash" );

		// Once a GPU was chosen it's named: its vendor, device and driver
		if ( stage is "device" or "setup" )
		{
			var gpu = thrown.Adapters.Single();
			Assert.AreEqual( Device.VendorTag( gpu.VendorId ), reporter.Tag( "gpu_vendor" ) );
			Assert.AreEqual( $"0x{gpu.VendorId:X4}:0x{gpu.DeviceId:X4}", reporter.Tag( "gpu_device_id" ) );
			Assert.AreEqual( gpu.DriverVersion, reporter.Tag( "gpu_driver" ) );
		}
		else Assert.AreEqual( 0, thrown.Adapters.Count );
	}

	/// <summary>
	/// A window that can't get a swap chain is reported with its own stage, the call and the reason, and the GPU, but the
	/// process goes on (it retries): the report isn't one that waits for delivery, and its fingerprint is cleared after it.
	/// </summary>
	[TestMethod]
	public void SwapChainFailureIsReportedWithoutEndingTheProcess()
	{
		using var reporter = new FakeReporter();
		var cause = new GpuException( "vkCreateSwapchainKHR", Borealis.Vulkan.Bindings.VkResult.ErrorInitializationFailed );
		var failure = new GpuException( cause.Message, "swap_chain", [new GpuAdapterProblem( "Test GPU", 0x1002, 0x7550, "25.10.1", "1.4.0", cause.Message )], cause );
		Device.ReportStartupFailure( failure, reporter, exiting: false );

		Assert.AreEqual( "swap_chain", reporter.Tag( "gpu_startup_failure" ) );
		Assert.AreEqual( "vkCreateSwapchainKHR", reporter.Tag( "gpu_startup_call" ) );
		Assert.AreEqual( "VK_ERROR_INITIALIZATION_FAILED", reporter.Tag( "gpu_startup_reason" ) );
		Assert.AreEqual( "amd", reporter.Tag( "gpu_vendor" ) );
		Assert.AreEqual( "0x1002:0x7550", reporter.Tag( "gpu_device_id" ) );
		Assert.AreEqual( "25.10.1", reporter.Tag( "gpu_driver" ) );
		Assert.AreEqual( 1, reporter.Sent.Count );
		Assert.IsFalse( reporter.Sent[0].Exiting );
		CollectionAssert.AreEqual( new[] { "gpu_startup", "swap_chain", "vkCreateSwapchainKHR: VK_ERROR_INITIALIZATION_FAILED" }, reporter.Sent[0].Fingerprint );
		Assert.AreEqual( 0, reporter.Fingerprint.Length );
	}

	/// <summary>
	/// A damaged pipeline cache file at startup is reported once as a startup failure of its own (the cache, the call and how
	/// it was damaged) that doesn't end the process, and its tags are cleared after it; the device starts without the cache
	/// and works.
	/// </summary>
	[TestMethod]
	[Timeout( 120_000 )]
	public void DamagedPipelineCacheIsReportedAndTheDeviceGoesOn()
	{
		if ( !Device.IsSupported ) Missing.Gpu( "No Vulkan loader is installed" );
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-vulkan-damaged-cache-{Guid.NewGuid():N}" );
		DeviceOptions Options( ICrashReporter reporter ) => new() { ApplicationName = "Borealis.Vulkan.Test", Presentation = false, PipelineCacheFolder = folder, CrashReporter = reporter };
		try
		{
			string path;
			try
			{
				using var first = Device.Create( Options( null ) );
				path = first.PipelineCachePath;
			}
			catch ( GpuException e )
			{
				Missing.Gpu( e.Message );
				return;
			}

			System.IO.Directory.CreateDirectory( System.IO.Path.GetDirectoryName( path ) );
			System.IO.File.WriteAllBytes( path, "Not a pipeline cache, though long enough for a header"u8.ToArray() );

			using var reporter = new FakeReporter();
			using var device = Device.Create( Options( reporter ) );
			Assert.IsFalse( device.PipelineCacheLoaded );
			Assert.AreEqual( 1, reporter.Sent.Count );
			Assert.IsFalse( reporter.Sent[0].Exiting );
			CollectionAssert.AreEqual( new[] { "gpu_startup", "pipeline_cache", "PipelineCacheFile.Load: not a pipeline cache file" }, reporter.Sent[0].Fingerprint );
			StringAssert.Contains( reporter.Crumb( "gpu_startup" ), "pipeline cache unusable: not a pipeline cache file" );
			Assert.IsNull( reporter.Tag( "gpu_startup_failure" ), "cleared for the reports that follow" );
			Assert.AreEqual( Device.VendorTag( device.Adapter.VendorId ), reporter.Tag( "gpu_vendor" ) );
			Assert.AreEqual( 0, reporter.Fingerprint.Length );

			device.Wait( device.Submit( device.BeginCommandList( QueueType.Graphics, "After the damaged cache" ) ) );
			Assert.AreEqual( 1, reporter.Sent.Count );
		}
		finally
		{
			try { System.IO.Directory.Delete( folder, true ); }
			catch ( System.IO.IOException ) { }
		}
	}

	/// <summary>
	/// Each call a loss can be met in takes the device as lost and names itself in the one report sent: asked for again (each
	/// frame's check, a present that fails), met again in another call, or with the device disposed after, nothing more is sent.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	[DataRow( "vkQueueSubmit2" )]
	[DataRow( "vkQueuePresentKHR" )]
	[DataRow( "vkAcquireNextImageKHR" )]
	[DataRow( "vkWaitSemaphores" )]
	[DataRow( "vkWaitForFences" )]
	[DataRow( "vkGetSemaphoreCounterValue" )]
	[DataRow( "vkGetQueryPoolResults" )]
	[DataRow( "vkCreateSwapchainKHR" )]
	[DataRow( "vkDeviceWaitIdle" )]
	public void EachLossPathSendsOneReport( string call )
	{
		FakeReporter seen = null;
		WithDevice( ( device, reporter ) =>
		{
			seen = reporter;
			var thrown = Assert.ThrowsException<GpuException>( () => device.Check( Borealis.Vulkan.Bindings.VkResult.ErrorDeviceLost, call ) );
			Assert.IsTrue( thrown.IsDeviceLost );
			Assert.IsTrue( device.IsLost );
			Assert.ThrowsException<GpuException>( () => device.Check( Borealis.Vulkan.Bindings.VkResult.ErrorDeviceLost, "vkQueueSubmit2" ) );

			device.ReportLoss();
			Assert.AreEqual( call, reporter.Tag( "gpu_crash_call" ) );
			Assert.AreEqual( "unknown", reporter.Tag( "gpu_crash_queue" ) );
			Assert.AreEqual( 1, reporter.Sent.Count );
			Assert.IsTrue( reporter.Sent[0].Exiting, "sent and flushed: the process exits next" );
			device.ReportLoss();
			Assert.AreEqual( 1, reporter.Sent.Count );

			// The driver hasn't really lost the device, so validation would say its fault report can't be read yet
		}, validation: false );

		Assert.AreEqual( 1, seen.Sent.Count );
	}

	/// <summary>
	/// A loss nothing asked the report of (the process closing on it before its next frame's check) is sent when the device
	/// goes, and waited for: nothing is lost to the exit that follows.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void LossNotYetReportedIsSentWhenTheDeviceGoes()
	{
		FakeReporter seen = null;
		WithDevice( ( device, reporter ) =>
		{
			seen = reporter;
			device.MarkLost( "Lost on purpose", call: "vkQueueSubmit2", result: "VK_ERROR_DEVICE_LOST" );
			Assert.AreEqual( 0, reporter.Sent.Count );
		} );

		Assert.AreEqual( 1, seen.Sent.Count );
		Assert.IsTrue( seen.Sent[0].Exiting );
		Assert.AreEqual( "vkQueueSubmit2", seen.Tag( "gpu_crash_call" ) );
		StringAssert.Contains( seen.Crumb( "gpu_crash" ), "[borealis_vulkan] Lost on purpose" );
	}

	static void WithDevice( Action<Device, FakeReporter> test, bool markers = false, bool validation = true, bool bufferAddresses = false, string[] expectedErrors = null, bool dumps = false )
	{
		if ( !Device.IsSupported ) Missing.Gpu( "No Vulkan loader is installed" );

		using var reporter = new FakeReporter();
		var errors = new List<string>();
		Device device = null;
		try
		{
			try
			{
				device = Device.Create( new DeviceOptions
				{
					ApplicationName = "Borealis.Vulkan.Test",
					Validation = validation,
					Presentation = false,
					ProgressMarkers = markers,
					BufferAddresses = bufferAddresses,
					CrashReporter = reporter,
					CrashDumpFolder = dumps ? System.IO.Path.Combine( System.IO.Path.GetTempPath(), "borealis-vulkan-crash-dumps" ) : null,
					Message = m =>
					{
						if ( m.Severity == MessageSeverity.Error && m.Id != "Borealis.Vulkan.DeviceLost" && !(expectedErrors?.Contains( m.Id ) ?? false) ) lock ( errors ) errors.Add( m.Text );
					},
				} );
			}
			catch ( GpuException e )
			{
				Missing.Gpu( e.Message );
			}

			if ( markers && !device.MarkerWords ) Assert.Inconclusive( "The device has no VK_AMD_buffer_marker" );
			test( device, reporter );
		}
		finally
		{
			device?.Dispose();
		}

		Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
	}
}
