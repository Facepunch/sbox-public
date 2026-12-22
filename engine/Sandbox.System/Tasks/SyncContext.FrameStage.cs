using Sandbox.Tasks;
using Sandbox.Diagnostics;
using System.Threading.Tasks;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Sandbox.Tasks;

internal static partial class SyncContext
{
	public static class FrameStage
	{
		public static FrameStageAwaiter Update = new FrameStageAwaiter();
		public static FrameStageAwaiter FixedUpdate = new FrameStageAwaiter();
		public static FrameStageAwaiter PreRender = new FrameStageAwaiter();

		/// <summary>
		/// Take every wait on <see cref="Update"/>, <see cref="FixedUpdate"/> and <see cref="PreRender"/> whose token has been
		/// cancelled out of its queue and resume it on <see cref="MainThread"/>, where it finds itself cancelled
		/// (<see cref="TaskSource.CancelIfInvalid"/>) and ends. A closed game's scenes stop ticking, so nothing triggers these
		/// stages until the next game does: without this its waits, and through them the game and its whole scene, stay
		/// alive until then.
		/// </summary>
		public static void ReleaseCancelled()
		{
			Update.ReleaseCancelled();
			FixedUpdate.ReleaseCancelled();
			PreRender.ReleaseCancelled();
		}

		public class FrameStageAwaiter
		{
			public ulong Value { get; private set; }

			// Swapped out before running, so waiting again from a continuation lands in the next trigger. Each wait keeps the
			// token of the task source it came from (none for a bare wait), for ReleaseCancelled
			List<(Action Continuation, CancellationToken Token)> _queue = new();
			List<(Action Continuation, CancellationToken Token)> _spare;

			public void Trigger()
			{
				Value++;

				List<(Action Continuation, CancellationToken Token)> running;
				lock ( this )
				{
					running = _queue;
					_queue = _spare ?? new();
					_spare = null;
				}

				try
				{
					foreach ( var (continuation, _) in running )
					{
						continuation();
					}
				}
				finally
				{
					running.Clear();
					_spare = running;
				}
			}

			internal void Enqueue( Action continuation, CancellationToken token = default )
			{
				lock ( this )
				{
					_queue.Add( (continuation, token) );
				}
			}

			internal void Remove( Action continuation )
			{
				lock ( this )
				{
					var index = _queue.FindIndex( q => q.Continuation == continuation );
					if ( index >= 0 ) _queue.RemoveAt( index );
				}
			}

			/// <summary>Waits queued now whose token is cancelled, for tests.</summary>
			internal int CancelledCount
			{
				get
				{
					lock ( this ) return _queue.Count( q => q.Token.IsCancellationRequested );
				}
			}

			/// <summary>
			/// Take the waits whose token is cancelled out of the queue and resume them on <see cref="MainThread"/> (inline
			/// when there's none), in the order they waited. The rest stay for the next <see cref="Trigger"/>.
			/// </summary>
			internal void ReleaseCancelled()
			{
				List<Action> released = null;
				lock ( this )
				{
					for ( int i = 0; i < _queue.Count; i++ )
					{
						if ( !_queue[i].Token.IsCancellationRequested ) continue;
						(released ??= new()).Add( _queue[i].Continuation );
					}

					if ( released is null ) return;
					_queue.RemoveAll( q => q.Token.IsCancellationRequested );
				}

				foreach ( var continuation in released )
				{
					if ( MainThread is { } context ) context.Post( static c => ((Action)c)(), continuation );
					else continuation();
				}
			}

			internal UpdateAwaiter Await() => new UpdateAwaiter( this, Value, default );

			/// <summary>Wait for the next trigger, or for <see cref="ReleaseCancelled"/> once <paramref name="token"/> is cancelled.</summary>
			internal UpdateAwaiter Await( CancellationToken token ) => new UpdateAwaiter( this, Value, token );
		}

		internal struct UpdateAwaiter : INotifyCompletion
		{
			ulong startValue;
			FrameStageAwaiter source;
			CancellationToken token;

			internal UpdateAwaiter( FrameStageAwaiter source, ulong startValue, CancellationToken token )
			{
				this.source = source;
				this.startValue = startValue;
				this.token = token;
			}

			public void OnCompleted( Action continuation )
			{
				source.Enqueue( continuation, token );
			}

			public bool IsCompleted => startValue != source.Value;
			public UpdateAwaiter GetAwaiter() => this;
			public void GetResult() { }
		}

	}
}
