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

	[TestMethod]
	public void AwaitIsCompletedOnceTriggered()
	{
		var stage = new SyncContext.FrameStage.FrameStageAwaiter();
		var awaiter = stage.Await();
		stage.Trigger();
		Assert.IsTrue( awaiter.IsCompleted );
	}
}
