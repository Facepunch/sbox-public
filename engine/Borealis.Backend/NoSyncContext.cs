using System.Threading;

namespace Borealis.Backend;

/// <summary>
/// The game thread's synchronization context allocates a handle array on blocking waits, including contended render locks.
/// Suspend it only for device work. Game callbacks and continuations require their original context.
/// </summary>
internal readonly struct NoSyncContext : IDisposable
{
	readonly SynchronizationContext previous;

	NoSyncContext( SynchronizationContext previous ) => this.previous = previous;

	public static NoSyncContext Enter()
	{
		var current = SynchronizationContext.Current;
		if ( current is not null ) SynchronizationContext.SetSynchronizationContext( null );
		return new NoSyncContext( current );
	}

	public void Dispose()
	{
		if ( previous is not null ) SynchronizationContext.SetSynchronizationContext( previous );
	}
}
