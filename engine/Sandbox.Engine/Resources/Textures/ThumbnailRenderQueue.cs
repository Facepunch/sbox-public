using System.Diagnostics;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Shares a main-thread frame budget for thumbnail renders across async preview loaders,
/// prioritizing the most recently requested (in-view) previews first. Queue the render
/// after loading its resources, so async completions cannot bypass the frame limit.
/// </summary>
internal sealed class ThumbnailRenderQueue
{
	internal const double DefaultFrameBudgetMs = 2.5;

	internal static ThumbnailRenderQueue Shared { get; } = new();

	readonly object gate = new();
	readonly List<IRequest> pending = new();
	readonly double frameBudgetMs;

	interface IRequest
	{
		bool Render();
		void Cancel();
	}

	sealed class Request<T> : IRequest
	{
		readonly ThumbnailRenderQueue queue;
		readonly CancellationToken cancellation;
		readonly TaskCompletionSource<T> completion = new( TaskCreationOptions.RunContinuationsAsynchronously );
		Func<T> render;
		ExecutionContext context;
		CancellationTokenRegistration registration;
		int state; // Queued = 0, rendering = 1, cancelled = 2.

		public Task<T> Task => completion.Task;

		public Request( ThumbnailRenderQueue queue, Func<T> render, ExecutionContext context, CancellationToken cancellation )
		{
			this.queue = queue;
			this.render = render;
			this.context = context;
			this.cancellation = cancellation;
		}

		public void Enqueue()
		{
			CancellationTokenRegistration reg = default;
			if ( cancellation.CanBeCanceled )
				reg = cancellation.Register( static state => ((Request<T>)state).Cancel(), this, useSynchronizationContext: false );

			bool dispose;
			lock ( queue.gate )
			{
				if ( Volatile.Read( ref state ) == 0 )
				{
					registration = reg;
					queue.pending.Add( this );
					dispose = false;
				}
				else
				{
					dispose = true;
				}
			}

			if ( dispose ) reg.Unregister();
		}

		public bool Render()
		{
			if ( Interlocked.CompareExchange( ref state, 1, 0 ) != 0 ) return false;

			var callback = render;
			var executionContext = context;
			render = null;
			context = null;

			CancellationTokenRegistration reg;
			lock ( queue.gate )
			{
				reg = registration;
				registration = default;
			}
			reg.Unregister();

			try
			{
				// Rendering uses the requesting game's scene/resource context, not the frame pump's.
				if ( executionContext is null ) completion.TrySetResult( callback() );
				else ExecutionContext.Run( executionContext, static state =>
				{
					var (tcs, fn) = ((TaskCompletionSource<T>, Func<T>))state;
					tcs.TrySetResult( fn() );
				}, (completion, callback) );
			}
			catch ( Exception e ) { completion.TrySetException( e ); }
			return true;
		}

		public void Cancel()
		{
			// Once rendering starts, let the caller receive and dispose its result.
			if ( Interlocked.CompareExchange( ref state, 2, 0 ) != 0 ) return;

			CancellationTokenRegistration reg;
			lock ( queue.gate )
			{
				queue.pending.Remove( this );
				reg = registration;
				registration = default;
			}

			render = null;
			context = null;
			reg.Unregister();
			completion.TrySetCanceled( cancellation );
		}
	}

	internal ThumbnailRenderQueue( double frameBudgetMs = DefaultFrameBudgetMs )
	{
		this.frameBudgetMs = frameBudgetMs;
	}

	internal Task<T> RunAsync<T>( Func<T> render, CancellationToken cancellation = default )
	{
		if ( cancellation.IsCancellationRequested )
			return Task.FromCanceled<T>( cancellation );

		var request = new Request<T>( this, render, ExecutionContext.Capture(), cancellation );
		request.Enqueue();
		return request.Task;
	}

	/// <summary>
	/// Called once per engine frame. Always renders at least one live request, and continues
	/// newest-first while frame budget remains. Cancelled requests do not consume the budget.
	/// </summary>
	internal void Tick()
	{
		var started = Stopwatch.GetTimestamp();
		while ( TryPop( out var request ) )
		{
			if ( !request.Render() ) continue;
			if ( frameBudgetMs <= 0 || Stopwatch.GetElapsedTime( started ).TotalMilliseconds >= frameBudgetMs )
				break;
		}
	}

	bool TryPop( out IRequest request )
	{
		lock ( gate )
		{
			if ( pending.Count == 0 )
			{
				request = null;
				return false;
			}

			var last = pending.Count - 1;
			request = pending[last];
			pending.RemoveAt( last );
			return true;
		}
	}

	internal void Clear()
	{
		List<IRequest> toCancel;
		lock ( gate )
		{
			if ( pending.Count == 0 ) return;
			toCancel = new( pending );
			pending.Clear();
		}

		foreach ( var request in toCancel ) request.Cancel();
	}
}
