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
	readonly List<(Func<bool> Render, Action Cancel)> pending = new();
	readonly double frameBudgetMs;

	internal ThumbnailRenderQueue( double frameBudgetMs = DefaultFrameBudgetMs )
	{
		this.frameBudgetMs = frameBudgetMs;
	}

	internal async Task<T> RunAsync<T>( Func<T> render, CancellationToken cancellation = default )
	{
		cancellation.ThrowIfCancellationRequested();
		var completion = new TaskCompletionSource<T>( TaskCreationOptions.RunContinuationsAsynchronously );
		var context = ExecutionContext.Capture();
		int state = 0; // Queued = 0, rendering = 1, cancelled = 2.
		(Func<bool> Render, Action Cancel) request = default;
		void Cancel()
		{
			// Once rendering starts, let the caller receive and dispose its result.
			if ( Interlocked.CompareExchange( ref state, 2, 0 ) != 0 ) return;
			lock ( gate ) pending.Remove( request );
			completion.TrySetCanceled( cancellation );
		}
		request = (() =>
		{
			if ( Interlocked.CompareExchange( ref state, 1, 0 ) != 0 ) return false;
			try
			{
				// Rendering uses the requesting game's scene/resource context, not the frame pump's.
				if ( context is null ) completion.TrySetResult( render() );
				else ExecutionContext.Run( context, _ => completion.TrySetResult( render() ), null );
			}
			catch ( Exception e ) { completion.TrySetException( e ); }
			return true;
		}, Cancel);
		using var registration = cancellation.Register( Cancel );
		lock ( gate )
		{
			if ( Volatile.Read( ref state ) == 0 ) pending.Add( request );
		}
		return await completion.Task.ConfigureAwait( false );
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

	bool TryPop( out (Func<bool> Render, Action Cancel) request )
	{
		lock ( gate )
		{
			if ( pending.Count == 0 )
			{
				request = default;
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
		List<(Func<bool> Render, Action Cancel)> toCancel;
		lock ( gate )
		{
			if ( pending.Count == 0 ) return;
			toCancel = new( pending );
			pending.Clear();
		}

		foreach ( var request in toCancel ) request.Cancel();
	}
}
