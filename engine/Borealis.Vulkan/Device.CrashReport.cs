using Borealis.Vulkan.Bindings;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Borealis.Vulkan;

/// <summary>
/// What a lost device's report found, the parts worth a crash tag: the call that saw the loss (<c>vkQueueSubmit2</c>), the
/// driver's fault type (<c>WRITE_INVALID</c>; <c>none</c> when it reported no address, <c>unavailable</c> without
/// VK_EXT_device_fault), the shader Aftermath blamed (empty without one), and whether video memory was over or within 5% of
/// the driver's budget. As native's <c>GpuCrashSummary_t</c>.
/// </summary>
public readonly record struct GpuCrashSummary( string FailingCall, string FaultType, string Shader, bool VramOverBudget, bool VramNearBudget );

/// <summary>
/// A lost device's report (<see cref="Device.ReportLoss"/>): the one-line verdict first (<see cref="Conclusion"/>, the part
/// worth reading first and most likely to be lost to a truncating log), the whole report (<see cref="Diagnostics"/>, the
/// conclusion included), and what it found for the crash tags (<see cref="Summary"/>).
/// </summary>
public sealed class GpuCrashReport
{
	internal Device.BreadcrumbOutcome Progress { get; init; }
	internal ulong? FaultedShaderHash { get; init; }

	/// <summary>The whole report, the conclusion included, as native logged it and sent it in its <c>gpu_crash</c> breadcrumb.</summary>
	public string Diagnostics { get; init; }

	/// <summary>Vendor binary returned by VK_EXT_device_fault, if written.</summary>
	public string DeviceFaultPath { get; init; }

	/// <summary>NVIDIA Aftermath dump written for this loss, if available.</summary>
	public string AftermathPath { get; init; }

	/// <summary>Decoded JSON paired with <see cref="AftermathPath"/>, if written.</summary>
	public string AftermathJsonPath { get; init; }

	/// <summary>The verdict: what the evidence adds up to.</summary>
	public string Conclusion { get; init; }

	/// <summary>What the report found, for the crash tags and fingerprint.</summary>
	public GpuCrashSummary Summary { get; init; }
}

/// <summary>
/// The device-loss report native's Vulkan renderer sent (BuildGpuCrashReport and DumpGpuCrashDiagnostics), from what
/// Borealis.Vulkan keeps: the failing call, adapter, driver and video memory, the driver's fault report with the resources the
/// fault addresses lay in, how far the GPU got in the lists it was given (the progress markers), NVIDIA's checkpoints,
/// the shaders Aftermath blamed, a conclusion, and the last texture uploads; then Borealis.Vulkan's own record of the
/// submissions. Sent to the crash reporter as one <c>gpu_crash</c> breadcrumb with native's tags and fingerprints.
/// </summary>
public sealed unsafe partial class Device
{
	readonly ICrashReporter crashReporter;
	readonly string crashDumpFolder;

	/// <summary>Where the device's crash diagnostics go (<see cref="DeviceOptions.CrashReporter"/>), or null.</summary>
	public ICrashReporter CrashReporter => crashReporter;

	// The call that saw the loss and what it returned, and the queue it was on, for the report's first lines and its tags
	string lostCall;
	string lostResult;
	QueueType? lostQueue;
	string LostQueueName => lostQueue switch { QueueType.Compute => "compute", QueueType.Graphics => "graphics", _ => "unknown" };
	ulong lostFrame;
	int lossReported;
	GpuCrashReport lossReport;

	/// <summary>A lost device's report is in the crash reports at most once, however many times it's asked for.</summary>
	public bool LossReported => Volatile.Read( ref lossReported ) != 0;

	/// <summary>
	/// The breadcrumbs listed outstanding at most: a hang usually has a handful, and a full ring means the completion marker
	/// never landed, worth knowing but not worth thousands of lines. As native's.
	/// </summary>
	const int ReportedBreadcrumbs = 24;

	/// <summary>Completions listed per queue leading up to the loss: a corrupting operation can kill the GPU well after it ran.</summary>
	const int ReportedCompletions = 5;

	/// <summary>
	/// Lists listed whose markers were all written but whose queue wasn't seen to finish them, the newest: a host that hadn't
	/// read the timeline for a frame or two has dozens.
	/// </summary>
	const int ReportedUnconfirmed = 8;

	/// <summary>Matches listed per range kind (bound, taken back) for a fault address, as native's.</summary>
	const int ReportedAddressMatches = 4;

	/// <summary>What the breadcrumbs say happened, for the report's conclusion: native's <c>Outcome_t</c>.</summary>
	internal enum BreadcrumbOutcome
	{
		/// <summary>The retained markers don't establish queue progress.</summary>
		Unknown,

		/// <summary>All flushed work was seen to complete before the loss.</summary>
		AllWorkDone,

		/// <summary>
		/// The GPU wrote every marker of the work it was given, but the queues weren't seen to signal some of it done: it went
		/// past every command, which on some GPUs it does past one that faulted, so the work isn't proven complete.
		/// </summary>
		NotSignalled,

		/// <summary>Work was submitted but the GPU started none of it.</summary>
		StoppedDead,

		/// <summary>The GPU was part way through the work listed.</summary>
		StalledInWork,
	}

	/// <summary>
	/// Build the device-loss report once the device is lost and, the first time, send it to the crash reporter as native did:
	/// one <c>gpu_crash</c> breadcrumb, the tags <c>gpu_crash_call</c>, <c>gpu_crash_fault</c>, <c>gpu_crash_shader</c>,
	/// <c>gpu_crash_shader_source</c>, <c>gpu_vram_over_budget</c>, <c>gpu_bindless_ring_lapped</c> and
	/// <c>gpu_bindless_ring_depth</c>, and the fingerprint (<c>gpu_crash</c> with <c>vram_over_budget</c>, the fault type
	/// and shader, or the fault type and failing call), then the report itself. <paramref name="shaderSource"/> says where
	/// the blamed shader was loaded from (<c>core</c> or <c>game</c>, null when it can't tell); without it the tag is left
	/// out. Null while the device isn't lost.
	/// </summary>
	public GpuCrashReport ReportLoss( Func<string, string> shaderSource = null )
	{
		if ( !IsLost ) return null;

		// The thread that saw the loss marks it first, then writes what it was doing: built before that, the report would
		// say nothing of the failing call
		WaitForLostReport();
		lock ( lostLock )
		{
			lossReport ??= BuildCrashReport();
			if ( Interlocked.Exchange( ref lossReported, 1 ) == 0 ) SendCrashReport( lossReport, shaderSource );
			return lossReport;
		}
	}

	readonly object lostLock = new();

	void SendCrashReport( GpuCrashReport report, Func<string, string> shaderSource )
	{
		if ( crashReporter is not { } reporter ) return;
		var summary = report.Summary;

		reporter.Breadcrumb( "gpu_crash", report.Diagnostics );

		// Every device loss otherwise lands in one issue, so group by what the diagnostics actually found
		var fault = string.IsNullOrEmpty( summary.FaultType ) ? "unavailable" : summary.FaultType;
		var shader = string.IsNullOrEmpty( summary.Shader ) ? null : summary.Shader;
		reporter.SetTag( "gpu_crash_call", summary.FailingCall );
		reporter.SetTag( "gpu_crash_frame", lostFrame.ToString( System.Globalization.CultureInfo.InvariantCulture ) );
		reporter.SetTag( "gpu_crash_queue", LostQueueName );
		reporter.SetTag( "gpu_crash_progress", report.Progress.ToString() );
		ReportQueueProgress( reporter, graphicsQueue );
		if ( computeQueue != graphicsQueue ) ReportQueueProgress( reporter, computeQueue );
		reporter.SetTag( "gpu_crash_fault", fault );
		reporter.SetTag( "gpu_crash_shader", shader );
		reporter.SetTag( "gpu_crash_shader_match", report.FaultedShaderHash.HasValue ? "faulted_warp" : shader is null ? "none" : "candidate" );
		reporter.SetTag( "gpu_crash_shader_hash", report.FaultedShaderHash?.ToString( "x16" ) );
		if ( shader is not null ) reporter.SetTag( "gpu_crash_shader_source", shaderSource?.Invoke( shader ) );
		reporter.SetTag( "gpu_vram_over_budget", summary.VramOverBudget ? "yes" : summary.VramNearBudget ? "near" : "no" );

		// One update-after-bind set that's never copied, so it can't lap the GPU as native's ring of copies could
		reporter.SetTag( "gpu_bindless_ring_lapped", "no" );
		reporter.SetTag( "gpu_bindless_ring_depth", "1" );

		if ( summary.VramOverBudget ) reporter.SetFingerprint( "gpu_crash", "vram_over_budget" );
		else if ( shader is not null ) reporter.SetFingerprint( "gpu_crash", fault, shader );
		else reporter.SetFingerprint( "gpu_crash", fault, summary.FailingCall );

		reporter.Send( $"GPU crash: {summary.FailingCall} -> {lostResult ?? "unknown"} ({fault})", report: report );
	}

	// Never query the driver after loss. Its timeline may have jumped to UINT64_MAX.
	static void ReportQueueProgress( ICrashReporter reporter, DeviceQueue queue )
	{
		var prefix = queue.Type == QueueType.Compute ? "gpu_compute" : "gpu_graphics";
		var completed = queue.CompletedSeen;
		var flushed = Volatile.Read( ref queue.Flushed );
		var submitted = queue.Submitted;
		reporter.SetTag( $"{prefix}_completed", completed.ToString( System.Globalization.CultureInfo.InvariantCulture ) );
		reporter.SetTag( $"{prefix}_outstanding", (flushed - Math.Min( flushed, completed )).ToString( System.Globalization.CultureInfo.InvariantCulture ) );
		reporter.SetTag( $"{prefix}_held", (submitted - Math.Min( submitted, flushed )).ToString( System.Globalization.CultureInfo.InvariantCulture ) );
	}

	/// <summary>Everything the device knows about its loss, in native's report's order. Reads only host memory and instance-level queries.</summary>
	GpuCrashReport BuildCrashReport()
	{
		var text = new StringBuilder();
		var hadFaultAddress = false;
		var memoryFault = false;

		text.Append( "GPU CRASH DIAGNOSTICS:\n" );

		// The recorded call carries its argument list, the tag only wants the function name
		var call = lostCall ?? "unknown";
		var cut = call.IndexOfAny( ['(', ' '] );
		var failingCall = cut > 0 ? call[..cut] : call;
		text.Append( $"Failing call: {(lostCall ?? "(unknown)")} -> {lostResult ?? "(unknown)"}\n" );
		text.Append( $"Frame: {lostFrame}, queue: {LostQueueName}\n" );

		var (over, near) = AppendDeviceContext( text );
		text.Append( $"Diagnostics: device_fault={YesNo( faultReports )} breadcrumbs={YesNo( MarkerWords )} address_binding={YesNo( AddressReports || bufferAddresses )} nv_checkpoints={YesNo( Checkpoints )} aftermath={YesNo( aftermath is not null )}\n" );

		var faultType = AppendDeviceFaults( text, ref hadFaultAddress, ref memoryFault, out var faultPath );
		var outcome = AppendBreadcrumbs( text );
		AppendRecentShaders( text );
		AppendCheckpoints( text );

		// Aftermath's dump comes on a driver thread some time after the loss is seen, so the report waits for it or it never names a shader
		string shader = null;
		ulong? faultedHash = null;
		string dumpPath = null, jsonPath = null;
		if ( aftermath is { } nv )
		{
			nv.WaitForCrashDump();
			var blamed = nv.CrashShaderNames( out faultedHash, out var faultedName );
			if ( faultedHash is { } hash )
			{
				shader = faultedName;
				text.Append( $"Faulted warp: {shader ?? "unknown shader"}, Aftermath hash 0x{hash:x16}\n" );
			}
			else if ( blamed.Count > 0 ) shader = blamed[0];
			if ( blamed.Count > 0 )
			{
				text.Append( "Potentially faulting shaders:\n" );
				for ( int i = 0; i < blamed.Count; i++ ) text.Append( $"  [{i}] {blamed[i]}\n" );
			}

			var files = nv.WrittenDumps();
			dumpPath = files.LastOrDefault( p => p.EndsWith( ".nv-gpudmp", StringComparison.Ordinal ) );
			if ( dumpPath is not null && files.Contains( dumpPath + ".json" ) ) jsonPath = dumpPath + ".json";
			foreach ( var written in files ) text.Append( $"Aftermath GPU crash dump: {written}\n" );
		}

		// State what the evidence adds up to. An empty fault section plus an empty breadcrumb section is a real finding,
		// not a failure to collect data
		var conclusion = new StringBuilder( "CONCLUSION: " );
		if ( memoryFault )
		{
			conclusion.Append( "the GPU faulted on a memory address (see above). If no resource is named for it,\n"
				+ "relaunch with -borealisvulkan-bufferaddresses so buffers' address ranges are kept too.\n" );
			if ( lastUnconfirmed > 0 && outcome != BreadcrumbOutcome.StalledInWork )
			{
				conclusion.Append( "The markers don't place it: the GPU wrote every marker in the lists marked UNCONFIRMED, as some\n"
					+ "GPUs do past a faulting command, but the queue never signalled them done. Look at those first.\n" );
			}
		}
		else if ( hadFaultAddress )
		{
			conclusion.Append( "the driver reported execution/unknown address information, not an invalid memory access.\n"
				+ "Recent-use lists may include the faulting shader/resources; inclusion alone does not establish a cause.\n" );
		}
		else if ( outcome == BreadcrumbOutcome.StoppedDead )
		{
			conclusion.Append( "the GPU started none of the work it was given, so it died between the newest\n"
				+ "completion and the first QUEUED entry. Look at the recent completions (and any UNCONFIRMED\n"
				+ "lists) rather than the QUEUED list - a corrupting operation can take the GPU down some time after it ran.\n" );
		}
		else if ( outcome == BreadcrumbOutcome.StalledInWork )
		{
			conclusion.Append( "no memory fault, but the GPU was part way through the work marked REACHED\n"
				+ "and never finished it - that is where it hung.\n" );
		}
		else if ( outcome == BreadcrumbOutcome.NotSignalled )
		{
			conclusion.Append( "no memory fault reported. The GPU wrote every marker of the work it was given, but the queue\n"
				+ "never signalled the lists marked UNCONFIRMED done. Some GPUs write markers past a command that faulted\n"
				+ "or hung, so those lists aren't proven complete: look at them first, then at the presentation path or an\n"
				+ "external GPU reset/TDR.\n" );
		}
		else if ( outcome == BreadcrumbOutcome.AllWorkDone )
		{
			conclusion.Append( "no memory fault reported. Both queues signalled all flushed work complete before the loss.\n" );
		}
		else if ( MarkerWords )
		{
			conclusion.Append( "the retained markers don't establish where the GPU stopped. Check the last observed queue values.\n" );
		}
		else
		{
			conclusion.Append( "not enough was instrumented to localize this. Relaunch without -borealisvulkan-nomarkers for\n"
				+ "breadcrumbs, or with -gpu_diagnostics for Aftermath's per-command detail on NVIDIA.\n" );
		}

		if ( diagnosticsConfigured )
		{
			conclusion.Append( "NOTE: Aftermath's instrumentation (-gpu_diagnostics) checkpoints every command and costs a large amount of\n"
				+ "performance. If frame times collapsed before this, the diagnostics may have caused the loss.\n" );
		}

		text.Append( conclusion );

		// After the localisation above so a long list can't push it out of a truncated report
		AppendRecentTextureUploads( text );

		// Borealis.Vulkan's own record: the reason, its fault description, memory, each queue's timeline and the last submissions
		text.Append( $"[borealis_vulkan] {LostReport}\n" );

		return new GpuCrashReport
		{
			Diagnostics = text.ToString(),
			Progress = outcome,
			FaultedShaderHash = faultedHash,
			DeviceFaultPath = faultPath,
			AftermathPath = dumpPath,
			AftermathJsonPath = jsonPath,
			Conclusion = conclusion.ToString(),
			Summary = new GpuCrashSummary( failingCall, faultType, shader, over, near ),
		};
	}

	static string YesNo( bool value ) => value ? "yes" : "no";

	/// <summary>
	/// Adapter, driver and video memory state: without the memory numbers a device that simply ran out of video memory looks
	/// identical to a driver bug. Whether a device-local heap's usage is over its budget, or within 5% of it.
	/// </summary>
	(bool Over, bool Near) AppendDeviceContext( StringBuilder text )
	{
		var driver = new VkPhysicalDeviceDriverProperties { sType = VkStructureType.PhysicalDeviceDriverProperties };
		var properties = new VkPhysicalDeviceProperties2 { sType = VkStructureType.PhysicalDeviceProperties2, pNext = &driver };
		Instance.vkGetPhysicalDeviceProperties2( PhysicalDevice, &properties );
		text.Append( $"Adapter: {Adapter.Name} (vendor 0x{Adapter.VendorId:X4} device 0x{Adapter.DeviceId:X4})\n" );
		text.Append( $"Driver: {Utf8( driver.driverName, 256 )} {Utf8( driver.driverInfo, 256 )} (raw 0x{properties.properties.driverVersion:X8}), Vulkan {Adapter.ApiVersion}\n" );

		RefreshMemoryBudget();
		Span<MemoryHeapBudget> heaps = stackalloc MemoryHeapBudget[16];
		var count = Allocator.GetHeaps( heaps );
		bool over = false, near = false;
		foreach ( var heap in heaps[..count] )
		{
			var kind = heap.DeviceLocal ? "device local" : "host";
			if ( !memoryBudget )
			{
				text.Append( $"Memory heap {heap.Index} ({kind}): {heap.Size / 1048576.0:F0} MiB heap size (no VK_EXT_memory_budget)\n" );
				continue;
			}

			if ( heap.DeviceLocal && heap.Usage > heap.Budget ) over = true;
			else if ( heap.DeviceLocal && heap.Usage * 20 >= heap.Budget * 19 ) near = true;
			text.Append( $"Memory heap {heap.Index} ({kind}): {heap.Usage / 1048576.0:F0} MiB used of {heap.Budget / 1048576.0:F0} MiB budget, {heap.Size / 1048576.0:F0} MiB heap size\n" );
		}

		return (over, near);
	}

	/// <summary>
	/// The driver's VK_EXT_device_fault report in native's layout: its description, each fault address's range with the
	/// resources bound there now or lately, the vendor's records, and the vendor's binary written to disk for the vendor to
	/// decode. The fault type for the tag: the first address's (<c>WRITE_INVALID</c>), <c>none</c> with no address,
	/// <c>unavailable</c> without the report.
	/// </summary>
	string AppendDeviceFaults( StringBuilder text, ref bool hadAddress, ref bool memoryFault, out string path )
	{
		path = null;
		if ( !faultReports )
		{
			text.Append( "[device_faults] VK_EXT_device_fault not enabled - no fault address available\n" );
			return "unavailable";
		}

		if ( ReadFault() is not { } fault )
		{
			text.Append( "[device_faults] no report: the driver hasn't said the device is lost (a host timeout)\n" );
			return "unavailable";
		}

		if ( fault.Problem is not null )
		{
			text.Append( $"[device_faults] {fault.Problem}\n" );
			if ( fault.Asked is not null ) text.Append( $"  {fault.Asked}\n" );
			return "unavailable";
		}

		hadAddress = fault.Addresses.Length > 0;
		text.Append( $"[device_faults] {fault.Description} ({fault.Addresses.Length} addresses, {fault.Vendors.Length} vendor infos)\n" );
		if ( fault.Asked is not null ) text.Append( $"  {fault.Asked}\n" );
		var faultType = "none";
		for ( int i = 0; i < fault.Addresses.Length; i++ )
		{
			var (type, reported, precisionReported) = fault.Addresses[i];
			memoryFault |= type is 1 or 2 or 3;
			var name = FaultAddressTypeName( type );
			if ( i == 0 ) faultType = name.Replace( "VK_DEVICE_FAULT_ADDRESS_TYPE_", "" ).Replace( "_EXT", "" );

			// The reported address is only accurate to its precision, so report the range rather than implying an exact address
			var precision = Math.Max( precisionReported, 1UL );
			var lower = reported & ~(precision - 1);
			text.Append( $"  Address: 0x{reported:X16} (range 0x{lower:X16} - 0x{lower + precision - 1:X16}, precision 0x{precision:X}) : {name}\n" );
			AppendAddressMatches( text, lower, precision );
		}

		foreach ( var (description, code, data) in fault.Vendors ) text.Append( $"  Vendor: {description} (code:0x{code:X16} data:0x{data:X16})\n" );

		if ( fault.Binary is { Length: > 0 } binary )
		{
			path = WriteDump( "gpu_crash_dumps", "device_fault", ".bin", binary );
			text.Append( path is not null ? $"  Vendor binary: {binary.Length} bytes written to {path}\n" : $"  Vendor binary: {binary.Length} bytes (failed to write to disk)\n" );
		}

		return faultType;
	}

	static string FaultAddressTypeName( int type ) => type switch
	{
		0 => "VK_DEVICE_FAULT_ADDRESS_TYPE_NONE_EXT",
		1 => "VK_DEVICE_FAULT_ADDRESS_TYPE_READ_INVALID_EXT",
		2 => "VK_DEVICE_FAULT_ADDRESS_TYPE_WRITE_INVALID_EXT",
		3 => "VK_DEVICE_FAULT_ADDRESS_TYPE_EXECUTE_INVALID_EXT",
		4 => "VK_DEVICE_FAULT_ADDRESS_TYPE_INSTRUCTION_POINTER_UNKNOWN_EXT",
		5 => "VK_DEVICE_FAULT_ADDRESS_TYPE_INSTRUCTION_POINTER_INVALID_EXT",
		6 => "VK_DEVICE_FAULT_ADDRESS_TYPE_INSTRUCTION_POINTER_FAULT_EXT",
		_ => $"VK_DEVICE_FAULT_ADDRESS_TYPE_{type}",
	};

	/// <summary>What the driver's fault report held, read once after it said the device is lost.</summary>
	sealed class FaultReport
	{
		public string Problem;
		public string Description = "";
		public (int Type, ulong Address, ulong Precision)[] Addresses = [];
		public (string Description, ulong Code, ulong Data)[] Vendors = [];
		public byte[] Binary;

		// Read on the timeline's word (it jumped past what was submitted): what the driver said when asked, else null
		public string Asked;
	}

	FaultReport faultReport;

	/// <summary>
	/// The driver's fault report, read the first time it's there: once a call has returned VK_ERROR_DEVICE_LOST, or a
	/// timeline was read past what was submitted (<see cref="TimelinePastSubmitted"/>, the driver's loss). Null while the
	/// driver hasn't lost the device (a host timeout). Kept, so the loss report and Borealis.Vulkan's own description read it once.
	/// </summary>
	FaultReport ReadFault()
	{
		if ( faultReport is { } read ) return read;

		// One that signalled everything pending has lost the device without a call saying so yet: ask it, so the report
		// follows a loss it has said where it can
		var asked = timelinePast && !lostReturned ? AskDriverIfLost() : null;
		if ( !lostReturned && !timelinePast ) return null;

		var report = new FaultReport { Asked = asked };
		var counts = new VkDeviceFaultCountsEXT { sType = VkStructureType.DeviceFaultCountsExt };
		var result = Vk.vkGetDeviceFaultInfoEXT( Vk.Device, &counts, null );
		if ( result < 0 )
		{
			report.Problem = $"vkGetDeviceFaultInfoEXT (counts) failed: {VkName( result.ToString() )}";
			return faultReport = report;
		}

		var addresses = new VkDeviceFaultAddressInfoEXT[Math.Max( counts.addressInfoCount, 1u )];
		var vendors = new VkDeviceFaultVendorInfoEXT[Math.Max( counts.vendorInfoCount, 1u )];
		if ( !faultVendorBinary ) counts.vendorBinarySize = 0;
		var binary = new byte[Math.Max( counts.vendorBinarySize, 1ul )];
		var info = new VkDeviceFaultInfoEXT { sType = VkStructureType.DeviceFaultInfoExt };
		fixed ( VkDeviceFaultAddressInfoEXT* a = addresses )
		fixed ( VkDeviceFaultVendorInfoEXT* v = vendors )
		fixed ( byte* b = binary )
		{
			info.pAddressInfos = a;
			info.pVendorInfos = v;
			info.pVendorBinaryData = counts.vendorBinarySize > 0 ? b : null;
			result = Vk.vkGetDeviceFaultInfoEXT( Vk.Device, &counts, &info );
		}

		if ( result < 0 )
		{
			report.Problem = $"vkGetDeviceFaultInfoEXT failed: {VkName( result.ToString() )}";
			return faultReport = report;
		}

		report.Description = Marshal.PtrToStringUTF8( (nint)info.description ) ?? "";
		report.Addresses = new (int, ulong, ulong)[counts.addressInfoCount];
		for ( int i = 0; i < counts.addressInfoCount; i++ ) report.Addresses[i] = (addresses[i].addressType, addresses[i].reportedAddress, addresses[i].addressPrecision);
		report.Vendors = new (string, ulong, ulong)[counts.vendorInfoCount];
		for ( int i = 0; i < counts.vendorInfoCount; i++ )
		{
			fixed ( VkDeviceFaultVendorInfoEXT* v = &vendors[i] )
				report.Vendors[i] = (Marshal.PtrToStringUTF8( (nint)v->description ) ?? "", v->vendorFaultCode, v->vendorFaultData);
		}

		if ( counts.vendorBinarySize > 0 ) report.Binary = binary.AsSpan( 0, (int)counts.vendorBinarySize ).ToArray();
		return faultReport = report;
	}

	/// <summary>
	/// After a timeline read past what was submitted, ask the driver whether the device is lost, as Vulkan wants its fault
	/// report read after a call said so: a wait for the device, then a submission of nothing on the graphics queue (AMD's
	/// wait succeeds at once on the timelines it signalled; a submission goes to the kernel, which knows). Each queue's
	/// handle is held for the calls, which Vulkan wants externally synchronised; one held elsewhere for long isn't waited
	/// for. What each call returned, for the report: the report is read whatever they say, the jump was the driver's loss.
	/// </summary>
	string AskDriverIfLost()
	{
		var queues = computeQueue == graphicsQueue ? new[] { graphicsQueue } : new[] { graphicsQueue, computeQueue };
		var held = 0;
		try
		{
			foreach ( var queue in queues )
			{
				if ( !Monitor.TryEnter( queue.HandleLock, 250 ) ) return $"read on the timeline's word, the driver's loss (not asked: the {queue.Type} queue was busy)";
				held++;
			}

			var said = new StringBuilder( "read on the timeline's word, the driver's loss (asked: vkDeviceWaitIdle -> " );
			var result = Vk.vkDeviceWaitIdle( Vk.Device );
			said.Append( VkName( result.ToString() ) );
			if ( result != VkResult.ErrorDeviceLost )
			{
				var submit = new VkSubmitInfo2 { sType = VkStructureType.SubmitInfo2 };
				result = Vk.vkQueueSubmit2( graphicsQueue.Handle, 1, &submit, 0 );
				said.Append( $", vkQueueSubmit2 of nothing -> {VkName( result.ToString() )}" );
			}

			if ( result == VkResult.ErrorDeviceLost ) lostReturned = true;
			return said.Append( ')' ).ToString();
		}
		finally
		{
			for ( int i = 0; i < held; i++ ) Monitor.Exit( queues[i].HandleLock );
		}
	}

	/// <summary>
	/// The ranges overlapping [<paramref name="address"/>, + <paramref name="range"/>) in native's layout: those bound there
	/// now, then those taken back from there lately, newest first, at most <see cref="ReportedAddressMatches"/> of each.
	/// </summary>
	void AppendAddressMatches( StringBuilder text, ulong address, ulong range )
	{
		if ( !AddressReports && !bufferAddresses )
		{
			text.Append( "    no address attribution: VK_EXT_device_address_binding_report not enabled\n" );
			return;
		}

		var end = address + range;
		var matches = 0;
		lock ( addressLock )
		{
			var bound = new List<AddressRange>();
			foreach ( var r in boundRanges.Values )
			{
				if ( r.Base < end && address < r.Base + r.Size ) bound.Add( r );
			}

			foreach ( var r in bound.OrderByDescending( r => r.Ticks ).Take( ReportedAddressMatches ) )
			{
				text.Append( $"    was bound: {ObjectTypeName( r.Type )} '{r.Name ?? "unnamed"}'{(r.Internal ? " (driver internal)" : "")} at 0x{r.Base:X16} + {r.Size} bytes (frame {r.Frame})\n" );
				matches++;
			}

			var unbound = 0;
			for ( int i = 0; i < unboundCount && unbound < ReportedAddressMatches; i++ )
			{
				var r = unboundRanges[(unboundNext - 1 - i + unboundRanges.Length) % unboundRanges.Length];
				if ( !(r.Base < end && address < r.Base + r.Size) ) continue;
				text.Append( $"    was UNBOUND: {ObjectTypeName( r.Type )} '{r.Name ?? "unnamed"}'{(r.Internal ? " (driver internal)" : "")} at 0x{r.Base:X16} + {r.Size} bytes (frame {r.Frame})\n" );
				unbound++;
			}

			matches += unbound;
			if ( matches == 0 ) text.Append( $"    no tracked address range covers this address ({boundRanges.Count} bound and {unboundCount} unbinds kept{(bufferAddresses ? ", buffers included" : ", buffers not reported: -borealisvulkan-bufferaddresses notes them")})\n" );
		}

		if ( matches == 0 && Nearest( address, end ) is { Length: > 0 } nearest ) text.Append( $"    {nearest.TrimStart( ';', ' ' )}\n" );
	}

	/// <summary>A Vulkan object type as native's report wrote it: <c>VK_OBJECT_TYPE_IMAGE</c>.</summary>
	static string ObjectTypeName( VkObjectType type ) => VkName( "ObjectType" + type );

	/// <summary>A Vulkan enum's C# name in Vulkan's own spelling: <c>ErrorDeviceLost</c> as <c>VK_ERROR_DEVICE_LOST</c>.</summary>
	internal static string VkName( string pascal )
	{
		var name = new StringBuilder( "VK_" );
		for ( int i = 0; i < pascal.Length; i++ )
		{
			var c = pascal[i];
			if ( i > 0 && char.IsUpper( c ) && !char.IsUpper( pascal[i - 1] ) ) name.Append( '_' );
			name.Append( char.ToUpperInvariant( c ) );
		}

		return name.ToString();
	}

	/// <summary>
	/// The progress markers as native's breadcrumbs: each list is a breadcrumb that tracks completion, on its queue's lane.
	/// The newest completions per queue (every marker written and the queue seen to signal the list done before the loss),
	/// then, oldest first, the lists not proven complete: UNCONFIRMED where the GPU wrote every marker but the queue never
	/// signalled the list done (some GPUs write markers past a command that faulted), REACHED where it started the list and
	/// didn't finish it, QUEUED where it didn't start it. Lists still being recorded, never handed to the GPU, are counted, not
	/// listed. Each list's slot holds its own two words, so a queue finishing work can't look like it retired another's.
	/// </summary>
	internal BreadcrumbOutcome AppendBreadcrumbs( StringBuilder text )
	{
		if ( !MarkerWords )
		{
			text.Append( ProgressMarkers
				? "[breadcrumbs] none: the device has no VK_AMD_buffer_marker (see the checkpoints)\n"
				: "[breadcrumbs] none: progress markers are off (-borealisvulkan-nomarkers, or neither AMD buffer markers (AMD devices with VK_AMD_buffer_marker only) nor NVIDIA's checkpoints are available)\n" );
			return BreadcrumbOutcome.Unknown;
		}

		var highest = MarkerLists;
		if ( highest == 0 )
		{
			text.Append( "[breadcrumbs] none recorded\n" );
			return BreadcrumbOutcome.Unknown;
		}

		var oldest = Math.Max( highest - MarkerSlots + 1, 1 );
		var completed = new List<(long Id, string Name)>[2] { new(), new() };
		var submittedOn = new bool[2];
		var unconfirmedOn = new bool[2];
		int reachedCount = 0, stalledCount = 0, neverSubmitted = 0;
		var incomplete = new List<(long Id, int Slot, string Label)>();
		var unconfirmed = new List<(long Id, int Slot, string Label)>();

		// Where each queue's timeline was last read before the loss (a read after it can't be trusted: the driver may signal
		// everything pending, and those reads aren't kept)
		Span<ulong> seen = [graphicsQueue.CompletedSeen, computeQueue.CompletedSeen];
		Span<ulong> flushed = [Volatile.Read( ref graphicsQueue.Flushed ), Volatile.Read( ref computeQueue.Flushed )];

		for ( var id = oldest; id <= highest; id++ )
		{
			var slot = (int)(id % MarkerSlots);
			var trail = markerTrails[slot];
			if ( Volatile.Read( ref trail.Id ) != id ) continue;
			var value = Volatile.Read( ref trail.Value );
			var lane = trail.Queue == QueueType.Compute ? 1 : 0;
			if ( value == 0 || value > flushed[lane] )
			{
				// Recording or held on the CPU. Reserving a timeline value doesn't submit the list.
				neverSubmitted++;
				continue;
			}

			submittedOn[lane] = true;
			var count = Volatile.Read( ref trail.Count );
			var done = Volatile.Read( ref markerWords[slot * 2 + 1] );
			var reached = Volatile.Read( ref markerWords[slot * 2] );
			if ( count > 0 && done >= count )
			{
				// Every marker written proves the list complete only with its queue's signal: on a lost device the markers
				// alone say the GPU went past its commands, not that they finished
				if ( seen[lane] >= value ) completed[lane].Add( (id, trail.List) );
				else
				{
					unconfirmedOn[lane] = true;
					unconfirmed.Add( (id, slot, "UNCONFIRMED") );
				}

				continue;
			}

			if ( reached > 0 ) reachedCount++;
			else stalledCount++;
			incomplete.Add( (id, slot, reached > 0 ? "REACHED " : "QUEUED  ") );
		}

		var total = reachedCount + stalledCount;
		text.Append( $"[breadcrumbs] {highest} recorded, {total} submitted and incomplete ({reachedCount} reached by the GPU), {unconfirmed.Count} with every marker written but not signalled done, {neverSubmitted} never submitted\n" );
		for ( int lane = 0; lane < 2; lane++ )
		{
			var name = lane == 1 ? "compute" : "graphics";
			if ( completed[lane].Count > 0 )
			{
				for ( int i = completed[lane].Count - 1; i >= Math.Max( completed[lane].Count - ReportedCompletions, 0 ); i-- )
					text.Append( $"  {completed[lane][i].Id}  completed  {completed[lane][i].Name ?? "(unnamed)"}  [{name}]\n" );
			}
			else if ( !submittedOn[lane] ) text.Append( $"  no submitted lists retained on {name}\n" );
			else if ( unconfirmedOn[lane] ) text.Append( $"  nothing on {name} was seen signalled done before the loss\n" );
			else text.Append( $"  nothing completed on {name} despite work being submitted\n" );
		}

		if ( unconfirmed.Count > 0 )
		{
			text.Append( "  UNCONFIRMED: the GPU wrote every marker in the list, but its queue wasn't seen to signal it done before the loss.\n"
				+ "  Some GPUs write markers past a command that faulted (RDNA1 does), so it isn't proven complete: the fault can be in it\n" );
		}

		// The newest lists not signalled done (the GPU went through them last) and the oldest incomplete (where it stopped),
		// in the order they were begun: a host that hadn't read the timeline for a while can't crowd out where the GPU stopped
		var shownUnconfirmed = unconfirmed.Skip( Math.Max( unconfirmed.Count - ReportedUnconfirmed, 0 ) ).ToList();
		var shownIncomplete = incomplete.Take( ReportedBreadcrumbs ).ToList();
		if ( unconfirmed.Count > shownUnconfirmed.Count ) text.Append( $"  ... {unconfirmed.Count - shownUnconfirmed.Count} older UNCONFIRMED, not shown\n" );
		var shown = shownUnconfirmed.Concat( shownIncomplete ).OrderBy( e => e.Id ).ToList();
		foreach ( var (id, slot, label) in shown )
		{
			var trail = markerTrails[slot];
			text.Append( $"  {id}  {label}  frame {trail.Frame}  {trail.List ?? "(unnamed)"}{DescribeMarkers( slot )}  [{(trail.Queue == QueueType.Compute ? "compute" : "graphics")}]\n" );
		}

		lastOutstanding = shown.Select( e => e.Slot ).ToList();
		lastUnconfirmed = unconfirmed.Count;
		if ( total > ReportedBreadcrumbs ) text.Append( $"  ... {total - ReportedBreadcrumbs} more, newer than these, not shown\n" );
		if ( reachedCount > 0 ) return BreadcrumbOutcome.StalledInWork;
		if ( total > 0 ) return BreadcrumbOutcome.StoppedDead;

		if ( unconfirmed.Count > 0 ) return BreadcrumbOutcome.NotSignalled;

		// The ring can wrap with only unsubmitted lists left. Check both timelines before claiming completion.
		if ( !submittedOn[0] && !submittedOn[1] || seen[0] < flushed[0] || seen[1] < flushed[1] )
			return BreadcrumbOutcome.Unknown;
		return BreadcrumbOutcome.AllWorkDone;
	}

	// The slots of the lists the breadcrumbs listed as not proven complete, oldest first, for the pipelines bound in them
	List<int> lastOutstanding;

	// How many lists the breadcrumbs found with every marker written but not signalled done (UNCONFIRMED)
	int lastUnconfirmed;

	/// <summary>
	/// Native's <c>[recent_shaders]</c>: the pipelines bound in the lists the GPU hadn't finished or wasn't seen to finish
	/// (UNCONFIRMED), the last few of each list,
	/// where native listed every pipeline used in the last frames. They may include the faulting shader; inclusion alone
	/// doesn't make it the cause.
	/// </summary>
	void AppendRecentShaders( StringBuilder text )
	{
		if ( lastOutstanding is not { Count: > 0 } slots ) return;
		text.Append( "[recent_shaders] pipelines bound in the lists the GPU hadn't finished or wasn't seen to finish, oldest list first; may include the faulting shader, but inclusion does not confirm it caused the crash\n" );
		foreach ( var slot in slots )
		{
			if ( DescribePipelines( slot ) is { } bound ) text.Append( $"  {markerTrails[slot].List ?? "(unnamed)"}: {bound}\n" );
		}
	}

	/// <summary>NVIDIA's checkpoints after a loss: for each queue, the last marker each stage of the GPU reached, by name.</summary>
	void AppendCheckpoints( StringBuilder text )
	{
		if ( !Checkpoints ) return;

		// The driver keeps them for a device it says is lost. A GPU stopped on a fault it never reports (NVIDIA's vGPU stalls
		// on an MMU fault rather than losing the device) is a host timeout, and that's when they say most: read then too,
		// except under validation, which holds the call to a lost device
		var hung = !lostReturned && !timelinePast;
		if ( hung && ValidationEnabled )
		{
			text.Append( "Checkpoints: not read, the driver hasn't said the device is lost (a host timeout, under validation)\n" );
			return;
		}

		foreach ( var queue in (DeviceQueue[])[graphicsQueue, computeQueue] )
		{
			uint count = 0;
			Vk.vkGetQueueCheckpointDataNV( queue.Handle, &count, null );
			if ( count > 0 )
			{
				var data = new VkCheckpointDataNV[count];
				for ( int i = 0; i < count; i++ ) data[i].sType = VkStructureType.CheckpointDataNv;
				fixed ( VkCheckpointDataNV* p = data ) Vk.vkGetQueueCheckpointDataNV( queue.Handle, &count, p );

				text.Append( $"Checkpoints ({(queue.Type == QueueType.Compute ? "compute" : "graphics")}{(hung ? ", read on a device the driver hasn't said is lost" : "")}):\n" );
				for ( int i = 0; i < count; i++ ) text.Append( $"  [{i}] {CheckpointStage( data[i].stage )} - {DescribeCheckpoint( (ulong)data[i].pCheckpointMarker )}\n" );
			}

			if ( computeQueue == graphicsQueue ) break;
		}
	}

	static string CheckpointStage( uint stage )
	{
		if ( (stage & 0x1) != 0 ) return "TOP_OF_PIPE (started)";
		if ( (stage & 0x2000) != 0 ) return "BOTTOM_OF_PIPE (completed)";
		if ( (stage & 0x800) != 0 ) return "COMPUTE_SHADER (in-flight)";
		if ( (stage & 0x80) != 0 ) return "FRAGMENT_SHADER (in-flight)";
		if ( (stage & 0x8) != 0 ) return "VERTEX_SHADER (in-flight)";
		return $"UNKNOWN (0x{stage:X})";
	}

	/// <summary>A checkpoint's data (its list's slot and the marker's number, <see cref="WriteMarker"/>) as the list and marker it names.</summary>
	string DescribeCheckpoint( ulong data )
	{
		if ( data == 0 ) return "(null)";
		var slot = (int)(data >> 32);
		var number = (uint)data;
		if ( slot < 0 || slot >= MarkerSlots || markerTrails[slot] is not { } trail ) return $"(0x{data:X})";
		return $"'{(number >= 1 && number <= trail.Count ? MarkerName( slot, number ) : "(unnamed)")}' (marker {number}) in {trail.List ?? "(unnamed)"}, frame {trail.Frame}";
	}

	/// <summary>
	/// Write a crash dump under <see cref="DeviceOptions.CrashDumpFolder"/>'s <paramref name="folder"/>, numbered past those
	/// there (<c>device_fault_0.bin</c>): its full path, or null when there's no folder or it couldn't be written.
	/// </summary>
	internal string WriteDump( string folder, string name, string extension, ReadOnlySpan<byte> data )
	{
		if ( crashDumpFolder is null ) return null;
		try
		{
			var directory = System.IO.Path.Combine( crashDumpFolder, folder );
			System.IO.Directory.CreateDirectory( directory );
			for ( int i = 0; i < 1000; i++ )
			{
				var path = System.IO.Path.Combine( directory, $"{name}_{i}{extension}" );
				if ( System.IO.File.Exists( path ) ) continue;
				using var file = new System.IO.FileStream( path, System.IO.FileMode.CreateNew );
				file.Write( data );
				return path;
			}
		}
		catch ( Exception e ) when ( e is System.IO.IOException or UnauthorizedAccessException )
		{
		}

		return null;
	}

	//
	// Texture uploads: NVIDIA's copy engine faults land at the copy, so the report names the last textures written
	//

	/// <summary>One texture upload, for the report.</summary>
	struct TextureUploadRecord
	{
		public string Name;
		public ulong Image;
		public bool HasMemory, Dedicated;
		public int ImageMips, ImageLayers;
		public int Width, Height, Depth, Mips, Layers, Mip;
		public Format Format;
		public long Bytes;
		public ulong Frame;
	}

	const int TextureUploadRecords = 16;
	readonly TextureUploadRecord[] textureUploads = new TextureUploadRecord[TextureUploadRecords];
	long textureUploadCount;

	/// <summary>Note a texture upload for the loss report. Records can tear when two threads upload at once: it's crash context, not state.</summary>
	internal void RecordTextureUpload( string name, ulong image, bool hasMemory, bool dedicated, int imageMips, int imageLayers, int width, int height, int depth, int mips, int layers, int mip, Format format, long bytes )
	{
		var slot = (int)((ulong)(Interlocked.Increment( ref textureUploadCount ) - 1) % TextureUploadRecords);
		textureUploads[slot] = new TextureUploadRecord
		{
			Name = name,
			Image = image,
			HasMemory = hasMemory,
			Dedicated = dedicated,
			ImageMips = imageMips,
			ImageLayers = imageLayers,
			Width = width,
			Height = height,
			Depth = depth,
			Mips = mips,
			Layers = layers,
			Mip = mip,
			Format = format,
			Bytes = bytes,
			Frame = FrameNumber,
		};
	}

	void AppendRecentTextureUploads( StringBuilder text )
	{
		var count = Interlocked.Read( ref textureUploadCount );
		var shown = Math.Min( count, TextureUploadRecords );
		text.Append( $"[recent_texture_uploads] last {shown} of {count} CPU recorded texture uploads, newest first\n" );
		for ( long i = 0; i < shown; i++ )
		{
			var r = textureUploads[(int)((count - 1 - i) % TextureUploadRecords)];
			text.Append( $"  '{r.Name ?? ""}' frame {r.Frame}: {r.Width}x{r.Height}x{r.Depth} x{r.Layers} slices, mips {r.Mips} (mip {r.Mip}), format {r.Format}, {r.Bytes} bytes -> image 0x{r.Image:X} {r.ImageMips} mips {r.ImageLayers} slices, allocation={(r.HasMemory ? "yes" : "NONE")}{(r.Dedicated ? " dedicated" : "")}\n" );
		}
	}
}
