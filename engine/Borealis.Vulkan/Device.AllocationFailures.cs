using Borealis.Vulkan.Memory;
using Borealis.Vulkan.Bindings;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Borealis.Vulkan;

/// <summary>
/// Reports allocation failures with driver budgets, allocator usage and frame backlog. The first failure also sends a
/// crash report.
/// </summary>
public sealed unsafe partial class Device
{
	int allocationFailures;

	/// <summary>Out-of-memory allocation failures reported so far.</summary>
	public int AllocationFailures => Volatile.Read( ref allocationFailures );

	/// <summary>Consume the allocator's last failure and return its diagnostic text, or null if no failure is pending.</summary>
	internal string ReportAllocationFailure( string name, in VkMemoryRequirements requirements, bool image, bool target, BufferUsage usage, MemoryLocation location )
	{
		if ( MemoryAllocator.LastFailure is not { } failure ) return null;
		MemoryAllocator.LastFailure = null;
		var count = Interlocked.Increment( ref allocationFailures );

		var pool = image ? (target ? "render_target" : "texture")
			: location != MemoryLocation.Device ? "staging"
			: (usage & BufferUsage.Vertex) != 0 ? "vb"
			: (usage & BufferUsage.Index) != 0 ? "ib"
			: (usage & BufferUsage.Uniform) != 0 ? "cb"
			: (usage & BufferUsage.Storage) != 0 ? "storage"
			: "none";
		var deviceResult = VkName( failure.DeviceResult.ToString() );
		var fallbackResult = failure.FallbackResult is { } retried ? VkName( retried.ToString() ) : "not_tried";

		// The driver also accounts for allocations outside this allocator, including swap chains.
		RefreshMemoryBudget();
		Span<MemoryHeapBudget> heaps = stackalloc MemoryHeapBudget[16];
		var heapCount = Allocator.GetHeaps( heaps );
		var vram = memoryBudget ? "ok" : "unknown";
		var text = new StringBuilder();
		foreach ( var heap in heaps[..heapCount] )
		{
			// An over-budget heap takes precedence over a heap with an unknown budget.
			if ( memoryBudget && heap.DeviceLocal && heap.Budget > 0 && heap.Usage > heap.Budget ) vram = "over";
			else if ( memoryBudget && heap.DeviceLocal && heap.Budget == 0 ) { if ( vram != "over" ) vram = "no_budget"; }
			else if ( memoryBudget && heap.DeviceLocal && heap.Usage * 20 >= heap.Budget * 19 && vram == "ok" ) vram = "near";

			text.Append( $"  heap {heap.Index} ({(heap.DeviceLocal ? "device local" : "host")}): driver {heap.Usage / 1048576.0:F0} MiB used of {heap.Budget / 1048576.0:F0} MiB budget, {heap.Size / 1048576.0:F0} MiB heap; Borealis.Vulkan {heap.Reserved / 1048576.0:F0} MiB reserved holding {heap.Used / 1048576.0:F0} MiB\n" );
		}

		text.Append( $"  allocator: {Allocator.DriverAllocations} driver allocations, {Allocator.DriverFrees} frees, {Allocator.LiveDriverAllocations} alive (peak {Allocator.PeakDriverAllocations}) of {Limits.maxMemoryAllocationCount} allowed, {Allocator.SystemFallbackBytes >> 20} MiB in system memory after video memory ran out, upload pages {Interlocked.Read( ref UploadPageBytes ) >> 20} MiB\n" );

		var behind = 0;
		for ( var frame = FrameNumber; frame > 0 && behind < 64 && !IsFrameComplete( frame - 1 ); frame-- ) behind++;
		var began = FrameStarts[(int)(FrameNumber & (FrameHistory - 1))];
		var age = began == 0 ? -1 : Stopwatch.GetElapsedTime( began ).TotalSeconds;
		text.Append( $"  frames: {behind} submitted but not completed, last frame began {age:F1}s ago\n" );

		var commit = "unknown";
		if ( OperatingSystem.IsWindows() && SystemCommit( out var available, out var limit, out var physicalAvailable, out var physical ) )
		{
			text.Append( $"  system: commit available to process {available >> 20} MiB of {limit >> 20} MiB limit, physical available {physicalAvailable >> 20} MiB of {physical >> 20} MiB" );
			commit = (available >> 20) < 1024 ? "<1GB" : (available >> 20) < 4096 ? "1-4GB" : ">=4GB";
			using var process = Process.GetCurrentProcess();
			text.Append( $", process commit {process.PrivateMemorySize64 >> 20} MiB, working set {process.WorkingSet64 >> 20} MiB\n" );
		}

		var staging = Interlocked.Read( ref UploadPageBytes ) >> 20;
		var report = $"vkAllocateMemory failed for '{name ?? "unnamed"}' ({pool} pool): {requirements.size / 1048576.0:F2} MiB, alignment {requirements.alignment}, memoryTypeBits 0x{requirements.memoryTypeBits:x}, dedicated {YesNo( failure.Dedicated )}; video memory {deviceResult}, system memory retry {fallbackResult}\n{text}";

		// Limit breadcrumbs so repeated allocation failures leave room for other events.
		if ( crashReporter is { } reporter )
		{
			reporter.SetTag( "vk_alloc_commit", commit );
			reporter.SetTag( "vk_alloc_staging", staging < 256 ? "<256MB" : staging < 1024 ? "256MB-1GB" : ">=1GB" );
			reporter.SetTag( "vk_alloc_frame_age", age < 0 ? "never" : age < 1 ? "<1s" : age < 10 ? "1-10s" : ">=10s" );
			reporter.SetTag( "vk_alloc_frames_behind", behind < 8 ? "<8" : behind < 64 ? "8-64" : ">=64" );
			reporter.SetTag( "vk_alloc_call", "vkAllocateMemory" );
			reporter.SetTag( "vk_alloc_pool", pool );
			reporter.SetTag( "vk_alloc_result", deviceResult );
			reporter.SetTag( "vk_alloc_fallback", fallbackResult );
			reporter.SetTag( "vk_alloc_size", SizeBucket( requirements.size ) );
			reporter.SetTag( "vk_alloc_vram", vram );
			reporter.SetTag( "vk_alloc_dedicated", YesNo( failure.Dedicated ) );
			if ( count <= 8 ) reporter.Breadcrumb( "gpu_alloc", report );

			if ( count == 1 ) reporter.Send( failure.FallbackResult is null && location == MemoryLocation.Device ? "vkAllocateMemory failed - out of video memory" : "vkAllocateMemory failed - out of video and system memory", exiting: false );
		}

		message?.Invoke( new DeviceMessage( MessageSeverity.Warning, "Borealis.Vulkan.AllocationFailed", report ) );
		return report;
	}

	static string SizeBucket( ulong size )
	{
		var mebibytes = size >> 20;
		return mebibytes < 1 ? "<1MB" : mebibytes < 16 ? "1-16MB" : mebibytes < 64 ? "16-64MB" : mebibytes < 256 ? "64-256MB" : ">=256MB";
	}

	[StructLayout( LayoutKind.Sequential )]
	struct MemoryStatusEx
	{
		public uint Length;
		public uint MemoryLoad;
		public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
	}

	[DllImport( "kernel32.dll", EntryPoint = "GlobalMemoryStatusEx" )]
	static extern int GlobalMemoryStatusEx( MemoryStatusEx* status );

	/// <summary>Available commit and commit limit for this process, plus available and total system RAM, in bytes.</summary>
	static bool SystemCommit( out ulong available, out ulong limit, out ulong physicalAvailable, out ulong physical )
	{
		var status = new MemoryStatusEx { Length = (uint)sizeof( MemoryStatusEx ) };
		var ok = GlobalMemoryStatusEx( &status ) != 0;
		(available, limit, physicalAvailable, physical) = (status.AvailPageFile, status.TotalPageFile, status.AvailPhys, status.TotalPhys);
		return ok;
	}
}
