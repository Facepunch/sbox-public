using Sandbox.Tasks;
using Sandbox.Diagnostics;
using System.Threading.Tasks;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Sandbox.Tasks;

/// <summary>
/// Something with frames of its own for tasks to wait on, such as a scene.
/// </summary>
internal interface IFrameStageSource
{
	/// <summary>
	/// Whether this triggers the frame stages itself. If not, its waits resume with anyone's trigger.
	/// </summary>
	bool TriggersFrameStages { get; }
}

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
			// token of the task source it came from (none for a bare wait), for ReleaseCancelled, and whose frames it waits on
			List<Wait> _queue = new();
			List<Wait> _spare;

			record struct Wait( Action Continuation, CancellationToken Token, IFrameStageSource Source )
			{
				public readonly bool ResumesWith( IFrameStageSource triggeredBy ) => Source is null
					|| triggeredBy is null
					|| Source == triggeredBy
					|| Token.IsCancellationRequested
					|| !Source.TriggersFrameStages;
			}

			/// <summary>
			/// Resume what's waiting on this stage. Scenes tick inside each other's frames (a 3D skybox, a scene panel), so
			/// waits on another source's frames stay queued for that source to trigger. With <paramref name="ownOnly"/> so do
			/// waits that nobody triggers, for frames that aren't the game's.
			/// </summary>
			public void Trigger( IFrameStageSource source = null, bool ownOnly = false )
			{
				Value++;

				List<Wait> running;
				lock ( this )
				{
					running = _queue;
					_queue = _spare ?? new();
					_spare = null;

					var count = 0;
					for ( int i = 0; i < running.Count; i++ )
					{
						if ( ownOnly ? running[i].Source == source : running[i].ResumesWith( source ) ) running[count++] = running[i];
						else _queue.Add( running[i] );
					}

					running.RemoveRange( count, running.Count - count );
				}

				try
				{
					foreach ( var wait in running )
					{
						wait.Continuation();
					}
				}
				finally
				{
					running.Clear();
					_spare = running;
				}
			}

			internal void Enqueue( Action continuation, CancellationToken token = default, IFrameStageSource source = null )
			{
				lock ( this )
				{
					_queue.Add( new Wait( continuation, token, source ) );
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

			internal UpdateAwaiter Await() => new UpdateAwaiter( this, Value, default, null );

			/// <summary>
			/// Wait for the next trigger (by <paramref name="source"/>, if given), or for <see cref="ReleaseCancelled"/> once
			/// <paramref name="token"/> is cancelled.
			/// </summary>
			internal UpdateAwaiter Await( CancellationToken token, IFrameStageSource source = null ) => new UpdateAwaiter( this, Value, token, source );
		}

		internal struct UpdateAwaiter : INotifyCompletion
		{
			ulong startValue;
			FrameStageAwaiter source;
			CancellationToken token;
			IFrameStageSource frames;

			internal UpdateAwaiter( FrameStageAwaiter source, ulong startValue, CancellationToken token, IFrameStageSource frames )
			{
				this.source = source;
				this.startValue = startValue;
				this.token = token;
				this.frames = frames;
			}

			public void OnCompleted( Action continuation )
			{
				source.Enqueue( continuation, token, frames );
			}

			public bool IsCompleted => startValue != source.Value;
			public UpdateAwaiter GetAwaiter() => this;
			public void GetResult() { }
		}

	}
}
