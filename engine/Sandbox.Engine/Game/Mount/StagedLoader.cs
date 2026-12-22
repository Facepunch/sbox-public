using System.Threading;

namespace Sandbox.Mounting;

/// <summary>
/// Prepares each input on a worker, several at once, and commits the results one at a time and in input order on the
/// thread that calls <see cref="CommitNext()"/> or <see cref="CommitAll"/>. Preparation never waits on the committing
/// thread, so that thread can block on it without deadlocking.
/// </summary>
/// <remarks>
/// A preparation that throws, or returns null, is skipped. A commit that throws is reported and the rest carry on.
/// A result that is never committed, because the loader was cancelled, is handed to the discard callback instead,
/// on whichever thread has it last. <see cref="WhenReady"/> completes once every input is committed or skipped, or the
/// loader is cancelled; it never faults. Commit and cancel from one thread.
/// </remarks>
internal sealed class StagedLoader<TInput, TPrepared> where TPrepared : class
{
	readonly TInput[] inputs;
	readonly Task<TPrepared>[] prepared;
	readonly Action<TInput, TPrepared> commit;
	readonly Action<TInput, Exception> onError;
	readonly Action<TPrepared> discard;
	readonly CancellationTokenSource cancel = new();
	readonly SemaphoreSlim slots;
	readonly TaskCompletionSource ready = new( TaskCreationOptions.RunContinuationsAsynchronously );
	int next;
	volatile bool committing;
	bool cancelled;
	int released;
	ulong? committedFrame;
	Task cancellationCleanup;

	public StagedLoader( IEnumerable<TInput> inputs, Func<TInput, CancellationToken, TPrepared> prepare,
		Action<TInput, TPrepared> commit, Action<TInput, Exception> onError, int maxParallel, Action<TPrepared> discard = null )
	{
		this.inputs = inputs.ToArray();
		this.commit = commit;
		this.onError = onError;
		this.discard = discard;

		slots = new SemaphoreSlim( Math.Max( 1, maxParallel ) );
		var token = cancel.Token;

		// Task.Run, so nothing of this runs on the caller's thread or synchronization context: CommitAll blocks on these
		prepared = this.inputs.Select( input => Task.Run( () => Prepare( input, prepare, token ) ) ).ToArray();
		WhenPrepared = Task.WhenAll( prepared );

		if ( this.inputs.Length == 0 )
		{
			ready.TrySetResult();
			Release();
		}
	}

	async Task<TPrepared> Prepare( TInput input, Func<TInput, CancellationToken, TPrepared> prepare, CancellationToken token )
	{
		try
		{
			await slots.WaitAsync( token ).ConfigureAwait( false );
		}
		catch ( OperationCanceledException )
		{
			return null;
		}

		try
		{
			return prepare( input, token );
		}
		catch ( OperationCanceledException ) when ( token.IsCancellationRequested )
		{
			return null;
		}
		catch ( Exception e )
		{
			Report( input, e );
			return null;
		}
		finally
		{
			slots.Release();
		}
	}

	void Report( TInput input, Exception e )
	{
		try
		{
			onError( input, e );
		}
		catch
		{
			// Reporting mustn't fault a preparation or stop the commits
		}
	}

	/// <summary>
	/// Completes when every preparation has finished, successfully or not. Never faults.
	/// </summary>
	public Task WhenPrepared { get; }

	/// <summary>
	/// Completes when everything is committed or the loader is cancelled. Never faults.
	/// </summary>
	public Task WhenReady => ready.Task;

	public bool IsReady => ready.Task.IsCompleted;

	public bool IsCancelled => cancelled;

	/// <summary>
	/// How many inputs have been committed or skipped.
	/// </summary>
	public int Committed => next;

	public int Count => inputs.Length;

	/// <summary>
	/// The preparation the next commit is waiting for, or a completed task when there's nothing left to wait for.
	/// </summary>
	public Task NextPrepared => IsReady || next >= inputs.Length ? Task.CompletedTask : prepared[next];

	/// <summary>
	/// True while a commit is running. Whatever it calls can't have the rest committed until it returns.
	/// </summary>
	public bool IsCommitting => committing;

	/// <summary>Whether a completed preparation contains a requested source. Call after WhenPrepared completes.</summary>
	public bool ContainsPrepared( Predicate<TPrepared> predicate )
	{
		return prepared.Any( task => task.IsCompletedSuccessfully && task.Result is { } result && predicate( result ) );
	}

	/// <summary>Share a single commit budget between the frame tick and any number of async waiters.</summary>
	public bool CommitNext( ulong frame )
	{
		if ( committedFrame == frame || committing || IsReady || next >= inputs.Length || !prepared[next].IsCompleted ) return false;
		committedFrame = frame;
		return CommitNext();
	}

	/// <summary>
	/// Commit the next input if it's prepared. Never blocks. False if it isn't prepared yet, nothing is left,
	/// or this was called from inside a commit.
	/// </summary>
	public bool CommitNext()
	{
		if ( committing || IsReady || next >= inputs.Length ) return false;
		if ( !prepared[next].IsCompleted ) return false;

		CommitOne();
		return true;
	}

	/// <summary>
	/// Commit everything left, waiting for each preparation in turn. Does nothing from inside a commit.
	/// </summary>
	public void CommitAll()
	{
		if ( committing ) return;

		while ( !IsReady && next < inputs.Length )
		{
			// Never faults, and only needs a worker
			prepared[next].Wait();
			CommitOne();
		}
	}

	void CommitOne()
	{
		var index = next++;
		var result = prepared[index].Result;

		if ( result is not null )
		{
			committing = true;
			try
			{
				commit( inputs[index], result );
			}
			catch ( Exception e )
			{
				Report( inputs[index], e );
			}
			finally
			{
				committing = false;
			}
		}

		// Cancelled from inside that commit: Cancel has finished up
		if ( cancelled ) return;

		if ( next == inputs.Length )
		{
			ready.TrySetResult();

			// Every preparation has finished, or it couldn't have been committed
			Release();
		}
	}

	/// <summary>
	/// Stop: nothing more is committed and <see cref="WhenReady"/> completes. Preparations still running see their token
	/// cancelled, and whatever they or the finished ones made is discarded. Waits up to <paramref name="wait"/> for them
	/// to return; true if they all did.
	/// </summary>
	public bool Cancel( TimeSpan wait )
	{
		if ( cancelled ) return cancellationCleanup?.Wait( wait ) ?? WhenPrepared.IsCompleted;
		if ( IsReady ) return true;

		cancelled = true;
		var uncommitted = next;
		next = inputs.Length;

		cancel.Cancel();
		ready.TrySetResult();

		var cleanup = new List<Task> { WhenPrepared };
		for ( int i = uncommitted; i < prepared.Length; i++ )
		{
			// Inline if it's already finished, or on the worker that finishes it
			cleanup.Add( prepared[i].ContinueWith( t => Discard( t.Result ), CancellationToken.None,
				TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default ) );
		}

		cancellationCleanup = Task.WhenAll( cleanup );
		var finished = cancellationCleanup.Wait( wait );

		if ( finished ) Release();
		else cancellationCleanup.ContinueWith( _ => Release(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default );

		return finished;
	}

	void Discard( TPrepared result )
	{
		if ( result is null || discard is null ) return;

		try
		{
			discard( result );
		}
		catch
		{
			// Nothing to tell: it was never going to be used
		}
	}

	/// <summary>
	/// Once no preparation can use them again.
	/// </summary>
	void Release()
	{
		if ( Interlocked.Exchange( ref released, 1 ) != 0 ) return;

		slots.Dispose();
		cancel.Dispose();
	}
}
