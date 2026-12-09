using System.Threading;

namespace Borealis.Vulkan;

/// <summary>
/// Worker leases keep the device alive during background work. If disposal times out, the last worker to release its
/// lease tears down the device.
/// </summary>
public sealed partial class Device
{
	readonly object leaseLock = new();
	int leases;
	bool leasesClosed, teardownDeferred;
	volatile bool tornDown;

	/// <summary>
	/// Milliseconds <see cref="Dispose"/> waits before handing teardown to the last worker holding a lease. Defaults to
	/// 10 seconds.
	/// </summary>
	public int WorkerWaitMilliseconds { get; set; } = 10_000;

	/// <summary>Number of outstanding worker leases.</summary>
	public int Leases
	{
		get
		{
			lock ( leaseLock ) return leases;
		}
	}

	/// <summary>Whether the device and its instance have been destroyed: by <see cref="Dispose"/>, or later by the last <see cref="EndLease"/>.</summary>
	public bool IsTornDown => tornDown;

	/// <summary>
	/// Acquire a worker lease that keeps the device alive until <see cref="EndLease"/>. If disposal has closed the
	/// device, return false and the worker must skip device calls.
	/// </summary>
	public bool TryLease()
	{
		lock ( leaseLock )
		{
			if ( leasesClosed ) return false;
			leases++;
			return true;
		}
	}

	/// <summary>Release a worker lease. If disposal timed out, the last worker tears down the device on its own thread.</summary>
	public void EndLease()
	{
		lock ( leaseLock )
		{
			if ( leases <= 0 ) throw new InvalidOperationException( "Device.EndLease without a lease" );
			if ( --leases > 0 ) return;
			Monitor.PulseAll( leaseLock );
			if ( !teardownDeferred ) return;
			teardownDeferred = false;
		}

		Teardown();
	}

	/// <summary>Close admission and wait for outstanding leases. Return false if the last worker must perform teardown.</summary>
	bool CloseLeases()
	{
		lock ( leaseLock )
		{
			leasesClosed = true;
			var until = Environment.TickCount64 + Math.Max( WorkerWaitMilliseconds, 0 );
			while ( leases > 0 && Environment.TickCount64 < until ) Monitor.Wait( leaseLock, (int)Math.Clamp( until - Environment.TickCount64, 1, 100 ) );
			if ( leases == 0 ) return true;
			teardownDeferred = true;
		}

		Warn( "Borealis.Vulkan.WorkersHeld", $"Workers still hold the device {WorkerWaitMilliseconds} ms after Dispose: it is torn down when the last lets go" );
		return false;
	}
}
