using Borealis.Vulkan.Bindings;
using System.Linq;

namespace Borealis.Vulkan;

/// <summary>
/// A pool of GPU timestamps (<see cref="Device.CreateTimestamps"/>): reset them in a command list
/// (<see cref="CommandList.ResetTimestamps"/>), write them as work passes a stage (<see cref="CommandList.WriteTimestamp"/>)
/// and read them back once that work has finished. Ticks are <see cref="DeviceCapabilities.TimestampPeriod"/> nanoseconds.
/// </summary>
public sealed unsafe class TimestampQueries : IDisposable
{
	readonly Device device;
	internal ulong Pool { get; private set; }

	/// <summary>How many timestamps it holds.</summary>
	public int Count { get; }

	internal TimestampQueries( Device device, int count )
	{
		this.device = device;
		Count = count;
		var info = new VkQueryPoolCreateInfo { sType = VkStructureType.QueryPoolCreateInfo, queryType = 2, queryCount = (uint)count };
		ulong pool;
		device.Vk.vkCreateQueryPool( device.Vk.Device, &info, null, &pool ).Check( "vkCreateQueryPool" );
		Pool = pool;
	}

	/// <summary>
	/// Copy timestamps <paramref name="first"/> onwards into <paramref name="ticks"/> if the GPU has written them all; false,
	/// without waiting, if it hasn't yet.
	/// </summary>
	public bool TryRead( int first, Span<ulong> ticks )
	{
		if ( first < 0 || first + ticks.Length > Count ) throw new ArgumentOutOfRangeException( nameof( first ) );
		fixed ( ulong* data = ticks )
		{
			// 64-bit results
			var result = device.Vk.vkGetQueryPoolResults( device.Vk.Device, Pool, (uint)first, (uint)ticks.Length, (nuint)(ticks.Length * 8), data, 8, 1 );
			if ( result == VkResult.NotReady ) return false;
			device.Check( result, "vkGetQueryPoolResults" );
			return true;
		}
	}

	/// <summary>
	/// Reset timestamps <paramref name="first"/> to <paramref name="first"/> + <paramref name="count"/> on the CPU at once,
	/// where <see cref="DeviceCapabilities.HostQueryReset"/> says it can: nothing submitted may still be writing them.
	/// </summary>
	public void ResetOnHost( int first, int count )
	{
		if ( first < 0 || count < 0 || first + count > Count ) throw new ArgumentOutOfRangeException( nameof( first ) );
		if ( !device.Capabilities.HostQueryReset ) throw new InvalidOperationException( "The device can't reset queries on the CPU" );
		device.Vk.vkResetQueryPool( device.Vk.Device, Pool, (uint)first, (uint)count );
	}

	/// <summary>Destroy the pool once the GPU is done with the work recorded so far, as resources are.</summary>
	public void Dispose()
	{
		if ( Pool == 0 ) return;
		device.DestroyQueryPool( this, Pool );
		Pool = 0;
	}
}

public sealed partial class Device
{
	/// <summary>
	/// Make a pool of <paramref name="count"/> timestamps, where <see cref="DeviceCapabilities.Timestamps"/> says the
	/// graphics queue writes them.
	/// </summary>
	public TimestampQueries CreateTimestamps( int count ) => KeepQueries( new TimestampQueries( this, count ) );

	// vkGetCalibratedTimestamps of the device's calibrated timestamps extension, null without one
	unsafe delegate* unmanaged< nint, uint, VkCalibratedTimestampInfoKHR*, ulong*, ulong*, VkResult > calibrate;

	// The bits the device's queues write in a timestamp; above them, it wraps
	int timestampBits;

	/// <summary>Stopwatch's clock: QueryPerformanceCounter on Windows, CLOCK_MONOTONIC on Linux. None elsewhere.</summary>
	static VkTimeDomain? StopwatchTimeDomain => OperatingSystem.IsWindows() ? VkTimeDomain.QueryPerformanceCounter : OperatingSystem.IsLinux() ? VkTimeDomain.ClockMonotonic : null;

	/// <summary>Whether the physical device samples its timestamps together with Stopwatch's clock, through its extension's <paramref name="getDomains"/>.</summary>
	static unsafe bool CanCalibrate( delegate* unmanaged< nint, uint*, VkTimeDomain*, VkResult > getDomains, nint physicalDevice )
	{
		if ( StopwatchTimeDomain is not { } host || getDomains == null ) return false;
		uint count = 0;
		if ( getDomains( physicalDevice, &count, null ) != VkResult.Success || count == 0 ) return false;
		count = Math.Min( count, 16u );
		var domains = stackalloc VkTimeDomain[(int)count];
		if ( getDomains( physicalDevice, &count, domains ) is not (VkResult.Success or VkResult.Incomplete) ) return false;
		bool device = false, hostClock = false;
		for ( int i = 0; i < count; i++ )
		{
			device |= domains[i] == VkTimeDomain.Device;
			hostClock |= domains[i] == host;
		}
		return device && hostClock;
	}

	/// <summary>
	/// A device timestamp and <see cref="System.Diagnostics.Stopwatch.GetTimestamp"/> sampled together, to place
	/// <see cref="TimestampQueries"/> ticks on the host's clock (<see cref="TicksBetween"/>). False where the device can't
	/// sample the host's clock, or the samples were too far apart (<see cref="MaxCalibrationDeviationNs"/>) to place them.
	/// </summary>
	public unsafe bool TryCalibrate( out ulong deviceTicks, out long hostTicks )
	{
		deviceTicks = 0;
		hostTicks = 0;
		if ( calibrate == null ) return false;

		var infos = stackalloc VkCalibratedTimestampInfoKHR[2];
		infos[0] = new VkCalibratedTimestampInfoKHR { sType = VkStructureType.CalibratedTimestampInfoKhr, timeDomain = VkTimeDomain.Device };
		infos[1] = new VkCalibratedTimestampInfoKHR { sType = VkStructureType.CalibratedTimestampInfoKhr, timeDomain = StopwatchTimeDomain.Value };
		var times = stackalloc ulong[2];
		var best = ulong.MaxValue;
		// A preempted sample has a wide deviation; the closest of a few is kept
		for ( int attempt = 0; attempt < 3 && best > MaxCalibrationDeviationNs / 10; attempt++ )
		{
			ulong deviation;
			if ( calibrate( Vk.Device, 2, infos, times, &deviation ) != VkResult.Success ) return false;
			if ( deviation >= best ) continue;
			best = deviation;
			deviceTicks = times[0];
			hostTicks = (long)times[1];
		}
		return best <= MaxCalibrationDeviationNs;
	}

	/// <summary>How far apart, in nanoseconds, <see cref="TryCalibrate"/>'s samples may be.</summary>
	public const ulong MaxCalibrationDeviationNs = 1_000_000;

	/// <summary>Device ticks from timestamp <paramref name="from"/> to <paramref name="to"/>, negative if it came first, across a wrap of the timestamp's valid bits.</summary>
	public long TicksBetween( ulong from, ulong to )
	{
		var shift = 64 - Math.Clamp( timestampBits, 1, 64 );
		return (long)((to - from) << shift) >> shift;
	}

	// Query pools still alive, destroyed with the device if their owners haven't: an owner disposed after the device (a
	// window closed after the renderer shut down) finds its pool gone rather than destroying it on a destroyed device
	readonly HashSet<IDisposable> queryPools = new();

	T KeepQueries<T>( T pool ) where T : class, IDisposable
	{
		lock ( queryPools ) queryPools.Add( pool );

		return pool;
	}

	/// <summary>Destroy a query pool once the GPU is done with the work recorded so far.</summary>
	internal unsafe void DestroyQueryPool( IDisposable owner, ulong pool )
	{
		lock ( queryPools )
		{
			if ( queryPools.Remove( owner ) ) Defer( () => Vk.vkDestroyQueryPool( Vk.Device, pool, null ) );
		}
	}

	void DestroyQueryPools()
	{
		lock ( queryPools )
		{
			foreach ( var pool in queryPools.ToArray() ) pool.Dispose();
		}
	}
}
