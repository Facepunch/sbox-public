using Borealis.Gpu;
using Borealis.Vulkan;
using System.Threading;

namespace Borealis.Backend;

/// <summary>Each admitted worker holds a device lease until <see cref="End"/>, even if <see cref="Close"/> times out.</summary>
internal sealed class WorkerLifetime( Device gpu, string what )
{
	readonly object gate = new();
	readonly CancellationTokenSource cancel = new();
	int queued, running;
	volatile bool closed;

	/// <summary>Maximum time to wait for queued and running workers during shutdown, in milliseconds.</summary>
	public int WaitMilliseconds { get; set; } = 10_000;

	/// <summary>Test hook called after admission with the device lease held.</summary>
	public Action Started { get; set; }

	/// <summary>Cancelled at shutdown so pending builds can be skipped.</summary>
	public CancellationToken Cancellation => cancel.Token;

	/// <summary>Whether shutdown has begun.</summary>
	public bool IsClosed => closed;

	/// <summary>Number of admitted workers that have yet to finish.</summary>
	public int Running
	{
		get
		{
			lock ( gate ) return running;
		}
	}

	/// <summary>
	/// Count a scheduled item before it can start so shutdown waits for it. Pass <c>queued: true</c> to
	/// <see cref="Start"/>.
	/// </summary>
	public void Queue()
	{
		lock ( gate ) queued++;
	}

	/// <summary>Try to acquire a device lease for the worker. Pair every call with <see cref="End"/>, passing the admission result.</summary>
	public bool Start( bool queued = false )
	{
		lock ( gate )
		{
			if ( queued ) this.queued--;
			if ( closed || !gpu.TryLease() )
			{
				if ( queued ) Monitor.PulseAll( gate );
				return false;
			}

			running++;
		}

		Started?.Invoke();
		return true;
	}

	/// <summary>Release the worker's lease if <see cref="Start"/> admitted it.</summary>
	public void End( bool started )
	{
		if ( !started ) return;
		lock ( gate )
		{
			if ( --running == 0 && queued == 0 ) Monitor.PulseAll( gate );
		}

		gpu.EndLease();
	}

	/// <summary>
	/// Stop admitting workers, cancel pending builds and wait for counted workers. On timeout, return false so the caller
	/// preserves resources the remaining workers may use.
	/// </summary>
	public bool Close()
	{
		int left;
		lock ( gate ) closed = true;
		cancel.Cancel();
		lock ( gate )
		{
			var until = Environment.TickCount64 + Math.Max( WaitMilliseconds, 0 );
			while ( running + queued > 0 && Environment.TickCount64 < until ) Monitor.Wait( gate, (int)Math.Clamp( until - Environment.TickCount64, 1, 100 ) );
			left = running + queued;
		}

		if ( left == 0 ) return true;
		Console.Error.WriteLine( $"Borealis: {left} {what} worker(s) still running {WaitMilliseconds} ms after shutdown began; the device stays alive until they finish" );
		return false;
	}
}
