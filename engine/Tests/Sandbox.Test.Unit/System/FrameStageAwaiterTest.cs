using System;
using System.Collections.Generic;
using Sandbox.Tasks;

namespace SystemTests;

[TestClass]
public class FrameStageAwaiterTest
{
	[TestMethod]
	public void WaitersResumeOnTheNextTriggerInOrder()
	{
		var stage = new SyncContext.FrameStage.FrameStageAwaiter();
		var resumed = new List<int>();

		for ( var i = 0; i < 100; i++ )
		{
			var index = i;
			var awaiter = stage.Await();
			Assert.IsFalse( awaiter.IsCompleted );
			awaiter.OnCompleted( () => resumed.Add( index ) );
		}

		stage.Trigger();
		CollectionAssert.AreEqual( Enumerable.Range( 0, 100 ).ToList(), resumed );

		stage.Trigger();
		Assert.AreEqual( 100, resumed.Count, "a waiter ran twice" );
	}

	[TestMethod]
	public void WaitingAgainFromAContinuationWaitsForTheNextTrigger()
	{
		var stage = new SyncContext.FrameStage.FrameStageAwaiter();
		var runs = 0;

		void Wait()
		{
			stage.Await().OnCompleted( () =>
			{
				runs++;
				Wait();
			} );
		}

		Wait();
		stage.Trigger();
		Assert.AreEqual( 1, runs );
		stage.Trigger();
		Assert.AreEqual( 2, runs );
	}

	/// <summary>
	/// A closed game's scenes stop triggering the stages, so its frame waits would wait (and keep the game alive) until the
	/// next game ticks: once their token is cancelled, ReleaseCancelled resumes them, and leaves the others for the trigger.
	/// </summary>
	[TestMethod]
	public void CancelledWaitsAreReleasedWithoutATrigger()
	{
		var stage = new SyncContext.FrameStage.FrameStageAwaiter();
		using var cancelled = new System.Threading.CancellationTokenSource();
		var resumed = new List<string>();

		stage.Await( cancelled.Token ).OnCompleted( () => resumed.Add( "cancelled" ) );
		stage.Await().OnCompleted( () => resumed.Add( "plain" ) );
		stage.Await( System.Threading.CancellationToken.None ).OnCompleted( () => resumed.Add( "uncancellable" ) );

		stage.ReleaseCancelled();
		SyncContext.MainThread?.ProcessQueue();
		Assert.AreEqual( 0, resumed.Count, "nothing is released before its token is cancelled" );

		cancelled.Cancel();
		Assert.AreEqual( 1, stage.CancelledCount );
		stage.ReleaseCancelled();
		SyncContext.MainThread?.ProcessQueue();
		CollectionAssert.AreEqual( new[] { "cancelled" }, resumed );
		Assert.AreEqual( 0, stage.CancelledCount );

		stage.Trigger();
		CollectionAssert.AreEqual( new[] { "cancelled", "plain", "uncancellable" }, resumed, "the rest wait for the trigger, and the released one doesn't run twice" );
	}

	sealed class Source : IFrameStageSource
	{
		public bool TriggersFrameStages { get; set; } = true;
	}

	/// <summary>
	/// A 3D skybox or scene panel ticks its scene within the game's frame: that isn't the game scene's next frame.
	/// </summary>
	[TestMethod]
	public void WaitsResumeWithTheirOwnSource()
	{
		var stage = new SyncContext.FrameStage.FrameStageAwaiter();
		var game = new Source();
		var preview = new Source();
		var resumed = new List<string>();

		void Wait( string name, Source source ) => stage.Await( default, source ).OnCompleted( () => resumed.Add( name ) );

		Wait( "game 1", game );
		Wait( "preview", preview );
		Wait( "game 2", game );
		Wait( "bare", null );

		stage.Trigger( preview );
		CollectionAssert.AreEqual( new[] { "preview", "bare" }, resumed );

		Wait( "game 3", game );
		stage.Trigger( game );
		CollectionAssert.AreEqual( new[] { "preview", "bare", "game 1", "game 2", "game 3" }, resumed );

		stage.Trigger( game );
		stage.Trigger( preview );
		Assert.AreEqual( 5, resumed.Count, "a waiter ran twice" );
	}

	/// <summary>
	/// Nobody triggers an editor scene's stages, or a destroyed one's, so holding their waits would hang them.
	/// </summary>
	[TestMethod]
	public void WaitsNobodyElseWouldResumeRunOnAnyTrigger()
	{
		var stage = new SyncContext.FrameStage.FrameStageAwaiter();
		var game = new Source();
		var stopped = new Source();
		using var cancelled = new System.Threading.CancellationTokenSource();
		var resumed = new List<string>();

		stage.Await( default, stopped ).OnCompleted( () => resumed.Add( "stopped" ) );
		stage.Await( cancelled.Token, new Source() ).OnCompleted( () => resumed.Add( "cancelled" ) );

		stage.Trigger( game );
		Assert.AreEqual( 0, resumed.Count );

		stopped.TriggersFrameStages = false;
		cancelled.Cancel();
		stage.Trigger( game );
		CollectionAssert.AreEqual( new[] { "stopped", "cancelled" }, resumed );
	}

	/// <summary>
	/// An editor scene's frames aren't the game's: it resumes its own waits, and not those that would take any trigger.
	/// </summary>
	[TestMethod]
	public void OwnOnlyLeavesWaitsWithoutTheirOwnTrigger()
	{
		var stage = new SyncContext.FrameStage.FrameStageAwaiter();
		var editor = new Source();
		var resumed = new List<string>();

		stage.Await( default, editor ).OnCompleted( () => resumed.Add( "editor" ) );
		stage.Await( default, new Source { TriggersFrameStages = false } ).OnCompleted( () => resumed.Add( "stopped" ) );
		stage.Await( default ).OnCompleted( () => resumed.Add( "bare" ) );

		stage.Trigger( editor, ownOnly: true );
		CollectionAssert.AreEqual( new[] { "editor" }, resumed );

		stage.Trigger( editor );
		CollectionAssert.AreEqual( new[] { "editor", "stopped", "bare" }, resumed );
	}

	[TestMethod]
	public void AwaitIsCompletedOnceTriggered()
	{
		var stage = new SyncContext.FrameStage.FrameStageAwaiter();
		var awaiter = stage.Await();
		stage.Trigger();
		Assert.IsTrue( awaiter.IsCompleted );
	}
}
