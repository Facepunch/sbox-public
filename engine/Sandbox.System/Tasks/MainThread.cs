using System.Threading;
using System.Threading.Channels;
using Sandbox.Tasks;
using Sandbox.Diagnostics;
using System.Threading.Tasks;

namespace Sandbox;

/// <summary>
/// Utility functions that revolve around the main thread
/// </summary>
public static class MainThread
{
	static readonly ProfileScope CpuDisposals = new( "Tasks.DisposeQueuedObjects" );
	static readonly ProfileScope CpuActions = new( "Tasks.RunQueuedActions" );

	static Channel<IDisposable> Disposables = Channel.CreateUnbounded<IDisposable>();
	static Channel<(Action Method, object Context)> Actions = Channel.CreateUnbounded<(Action, object)>();

	/// <summary>
	/// Wait to execute on the main thread
	/// </summary>
	public static SyncTask Wait()
	{
		return new SyncTask( SyncContext.MainThread, allowSynchronous: true );
	}


	internal static void QueueDispose( IDisposable disposable )
	{
		if ( disposable is null )
			return;

		if ( ThreadSafe.IsMainThread )
		{
			disposable.Dispose();
			return;
		}

		Disposables.Writer.TryWrite( disposable );
	}

	/// <summary>
	/// Run a function on the main thread and wait for the result.
	/// </summary>
	internal static T Run<T>( int millisecondsTimeout, Func<T> func )
	{
		if ( ThreadSafe.IsMainThread )
			return func();

		T r = default;
		using var reset = new ManualResetEvent( false );

		Queue( () =>
		{
			try
			{
				r = func();
			}
			finally
			{
				reset.Set();
			}
		} );

		if ( !reset.WaitOne( millisecondsTimeout ) )
		{
			return default;
		}
		return r;
	}

	internal static void RunQueues()
	{
		ThreadSafe.AssertIsMainThread();

		using ( CpuDisposals.Start() )
		{
			while ( Disposables.Reader.TryRead( out var disposable ) )
			{
				disposable.Dispose();
			}
		}

		RunMainThreadQueues();
	}

	/// <summary>
	/// When running in another thread you can queue a method to run in the main thread.
	/// Queued methods retain the originating game or menu context.
	/// If you are on the main thread we will execute the method immediately and return.
	/// </summary>
	public static void Queue( Action method )
	{
		// The render thread counts as the main thread for rendering code, but what's queued here is the main thread's
		if ( ThreadSafe.IsMainThread && !ThreadSafe.IsRenderThread )
		{
			method();
			return;
		}

		Actions.Writer.TryWrite( (method, TaskServices.Current()) );
	}

	/// <summary>
	/// Run queued actions on the main thread
	/// </summary>
	internal static void RunMainThreadQueues()
	{
		using var cpu = CpuActions.Start();
		ThreadSafe.AssertIsMainThread();

		var profiling = ProfileServices.ScopesActive();
		while ( Actions.Reader.TryRead( out var action ) )
		{
			try
			{
				using var scope = new TaskContextScope( action.Context );
				using var callback = profiling ? ProfileCallbackScopes.ForMethod( action.Method.Method ).Start() : default;
				action.Method();
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, e.Message );
			}
		}
	}
}
