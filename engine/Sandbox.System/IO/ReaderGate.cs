using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sandbox.Internal;

// One reader at a time, re-entrant on the thread that holds it, so a locked read calling another through base doesn't wait on itself.
// Async callers wait for it without blocking and run the read on a pool thread that holds it.
internal sealed class ReaderGate
{
	private readonly SemaphoreSlim _semaphore = new( 1, 1 );
	private int _owner;
	private int _depth;

	public void Enter()
	{
		var thread = Environment.CurrentManagedThreadId;
		if ( Volatile.Read( ref _owner ) == thread )
		{
			_depth++;
			return;
		}

		_semaphore.Wait();
		Volatile.Write( ref _owner, thread );
	}

	public void Exit()
	{
		if ( _depth > 0 )
		{
			_depth--;
			return;
		}

		Volatile.Write( ref _owner, 0 );
		_semaphore.Release();
	}

	public async Task<T> RunAsync<T>( Func<T> read, CancellationToken cancellationToken )
	{
		await _semaphore.WaitAsync( cancellationToken ).ConfigureAwait( false );
		try
		{
			return await Task.Run( () =>
			{
				Volatile.Write( ref _owner, Environment.CurrentManagedThreadId );
				try
				{
					return read();
				}
				finally
				{
					Volatile.Write( ref _owner, 0 );
				}
			}, cancellationToken ).ConfigureAwait( false );
		}
		finally
		{
			_semaphore.Release();
		}
	}
}
