using Borealis.Vulkan;

namespace Sandbox.Diagnostics;

/// <summary>
/// The latest device-local snapshot and sampled peaks for one activity interval. The performance lock serializes
/// sampling on the frame thread with reporting on the activity worker. Only the frame thread touches the device.
/// </summary>
internal sealed class GpuMemorySamples
{
	readonly long[] categories = new long[(int)MemoryCategory.Count];
	double nextSample;
	int samples, overBudget;
	long peakUsed, fallback;
	double? peakPercent;
	MemoryHeapBudget latest;
	bool driverReported, integrated;
	ulong mapId;

	internal void Update( double now, bool allowed, ulong currentMap )
	{
		if ( mapId != currentMap )
		{
			Clear();
			mapId = currentMap;
		}

		if ( !allowed )
		{
			Clear();
			return;
		}

		if ( now < nextSample ) return;
		nextSample = now + 1;
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend backend )
		{
			Clear();
			return;
		}

		var device = backend.Device;
		Span<long> bytes = stackalloc long[(int)MemoryCategory.Count];
		var heap = device.GetDeviceLocalUsage( bytes, out var fallbackBytes );
		if ( !heap.DeviceLocal )
		{
			Clear();
			return;
		}

		Add( heap, bytes, fallbackBytes, device.HasMemoryBudget, device.Adapter.Integrated );
	}

	internal void Add( in MemoryHeapBudget heap, ReadOnlySpan<long> bytes, long fallbackBytes, bool driver, bool shared )
	{
		bytes.CopyTo( categories );
		latest = heap;
		driverReported = driver;
		integrated = shared;
		fallback = fallbackBytes;
		samples++;
		peakUsed = Math.Max( peakUsed, heap.Usage );
		if ( heap.Budget <= 0 ) return;
		peakPercent = Math.Max( peakPercent ?? 0, 100.0 * heap.Usage / heap.Budget );
		if ( heap.Usage > heap.Budget ) overBudget++;
	}

	internal void Clear()
	{
		samples = overBudget = 0;
		peakUsed = 0;
		nextSample = 0;
		peakPercent = null;
	}

	internal object Flip( bool allowed, ulong? reportedMap = null )
	{
		if ( !allowed || samples == 0 || (reportedMap.HasValue && reportedMap != mapId) )
		{
			Clear();
			return null;
		}

		static double MiB( long bytes ) => Math.Round( bytes / 1048576.0, 2 );
		var breakdown = new Dictionary<string, double>();
		for ( int i = 0; i < categories.Length; i++ )
		{
			if ( categories[i] > 0 ) breakdown.Add( ((MemoryCategory)i).ToString(), MiB( categories[i] ) );
		}

		var report = new
		{
			Samples = samples,
			DriverReported = driverReported,
			Integrated = integrated,
			UsedMiB = MiB( latest.Usage ),
			BudgetMiB = MiB( latest.Budget ),
			PeakUsedMiB = MiB( peakUsed ),
			BudgetPercent = latest.Budget > 0 ? Math.Round( 100.0 * latest.Usage / latest.Budget, 2 ) : (double?)null,
			PeakBudgetPercent = peakPercent.HasValue ? Math.Round( peakPercent.Value, 2 ) : (double?)null,
			OverBudgetSamples = overBudget,
			ReservedMiB = MiB( latest.Reserved ),
			AllocatedMiB = MiB( latest.Used ),
			CachedEmptyMiB = MiB( latest.CachedEmpty ),
			LiveSlackMiB = MiB( latest.LiveSlack ),
			SystemFallbackMiB = MiB( fallback ),
			ByCategoryMiB = breakdown
		};
		Clear();
		return report;
	}
}
