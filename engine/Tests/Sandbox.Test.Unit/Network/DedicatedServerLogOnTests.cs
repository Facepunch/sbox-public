using Sandbox.Network;
using System;

namespace NetworkTests;

[TestClass]
public class DedicatedServerLogOnTests
{
	[TestMethod]
	public async Task LogOnSucceedsImmediatelyWhenAlreadyLoggedOn()
	{
		var completion = new TaskCompletionSource<bool>( TaskCreationOptions.RunContinuationsAsynchronously );
		var pumps = 0;
		var waits = 0;

		var result = await DedicatedServer.WaitForLogOnAsync(
			completion,
			runCallbacks: () => pumps++,
			isLoggedOn: () => true,
			getTimeSeconds: () => 10.0,
			waitForNextStep: _ =>
			{
				waits++;
				return Task.CompletedTask;
			},
			DedicatedServer.LogOnTimeout,
			DedicatedServer.LogOnMaxFrameStep,
			DedicatedServer.LogOnMaxWallTime );

		Assert.IsTrue( result.Connected );
		Assert.IsFalse( result.TimedOut );
		Assert.IsTrue( completion.Task.IsCompletedSuccessfully && completion.Task.Result );
		Assert.AreEqual( 1, pumps );
		Assert.AreEqual( 0, waits );
	}

	[TestMethod]
	public async Task MainThreadStallExceedingTimeoutDoesNotFailWhenLogOnCompletedDuringStall()
	{
		var completion = new TaskCompletionSource<bool>( TaskCreationOptions.RunContinuationsAsynchronously );
		var now = 100.0;
		var pumps = 0;

		var result = await DedicatedServer.WaitForLogOnAsync(
			completion,
			runCallbacks: () =>
			{
				pumps++;
				// Steam finished logging on while the main thread was stalled; callback is delivered on the first pump after waking.
				if ( pumps == 2 )
					completion.TrySetResult( true );
			},
			isLoggedOn: () => false,
			getTimeSeconds: () => now,
			waitForNextStep: _ =>
			{
				// Simulate a 180s main-thread stall (> 120s LogOnTimeout).
				now += 180.0;
				return Task.CompletedTask;
			},
			DedicatedServer.LogOnTimeout,
			DedicatedServer.LogOnMaxFrameStep,
			DedicatedServer.LogOnMaxWallTime );

		Assert.IsTrue( result.Connected );
		Assert.IsFalse( result.TimedOut );
		Assert.AreEqual( 2, pumps );
		Assert.AreEqual( 180.0, result.WallSeconds, 1e-6 );
	}

	[TestMethod]
	public async Task MainThreadStallOnlyCreditsMaxFrameStepAndContinuesWaiting()
	{
		var completion = new TaskCompletionSource<bool>( TaskCreationOptions.RunContinuationsAsynchronously );
		var now = 100.0;
		var step = 0;

		var result = await DedicatedServer.WaitForLogOnAsync(
			completion,
			runCallbacks: () =>
			{
				// Connect 30s after the 180s stall ends (total 210s wall time, ~30.25s pumped time).
				if ( now >= 310.0 )
					completion.TrySetResult( true );
			},
			isLoggedOn: () => false,
			getTimeSeconds: () => now,
			waitForNextStep: _ =>
			{
				step++;
				now += step == 1 ? 180.0 : 0.05;
				return Task.CompletedTask;
			},
			DedicatedServer.LogOnTimeout,
			DedicatedServer.LogOnMaxFrameStep,
			DedicatedServer.LogOnMaxWallTime );

		Assert.IsTrue( result.Connected );
		Assert.IsFalse( result.TimedOut );
		Assert.IsTrue( result.PumpedSeconds < DedicatedServer.LogOnTimeout.TotalSeconds );
		Assert.AreEqual( 30.25, result.PumpedSeconds, 0.1 );
		Assert.AreEqual( 210.0, result.WallSeconds, 0.1 );
	}

	[TestMethod]
	public async Task UnreachableSteamTimesOutAtPumpedDeadlineWithoutStalls()
	{
		var completion = new TaskCompletionSource<bool>( TaskCreationOptions.RunContinuationsAsynchronously );
		var now = 50.0;

		var result = await DedicatedServer.WaitForLogOnAsync(
			completion,
			runCallbacks: () => { },
			isLoggedOn: () => false,
			getTimeSeconds: () => now,
			waitForNextStep: _ =>
			{
				now += 0.05;
				return Task.CompletedTask;
			},
			DedicatedServer.LogOnTimeout,
			DedicatedServer.LogOnMaxFrameStep,
			DedicatedServer.LogOnMaxWallTime );

		Assert.IsFalse( result.Connected );
		Assert.IsTrue( result.TimedOut );
		Assert.AreEqual( DedicatedServer.LogOnTimeout.TotalSeconds, result.PumpedSeconds, 0.06 );
		Assert.AreEqual( DedicatedServer.LogOnTimeout.TotalSeconds, result.WallSeconds, 0.06 );
	}

	[TestMethod]
	public async Task RepeatedStallsStillRespectHardWallTimeUpperCap()
	{
		var completion = new TaskCompletionSource<bool>( TaskCreationOptions.RunContinuationsAsynchronously );
		var now = 0.0;
		var pumps = 0;

		var result = await DedicatedServer.WaitForLogOnAsync(
			completion,
			runCallbacks: () => pumps++,
			isLoggedOn: () => false,
			getTimeSeconds: () => now,
			waitForNextStep: _ =>
			{
				now += 100.0;
				return Task.CompletedTask;
			},
			DedicatedServer.LogOnTimeout,
			DedicatedServer.LogOnMaxFrameStep,
			DedicatedServer.LogOnMaxWallTime );

		Assert.IsFalse( result.Connected );
		Assert.IsTrue( result.TimedOut );
		Assert.AreEqual( 7, pumps );
		Assert.AreEqual( 1.5, result.PumpedSeconds, 1e-6 );
		Assert.AreEqual( DedicatedServer.LogOnMaxWallTime.TotalSeconds, result.WallSeconds, 1e-6 );
	}

	[TestMethod]
	public async Task ExplicitConnectionFailureReturnsFalseWithoutTimeout()
	{
		var completion = new TaskCompletionSource<bool>( TaskCreationOptions.RunContinuationsAsynchronously );
		var now = 0.0;
		var pumps = 0;

		var result = await DedicatedServer.WaitForLogOnAsync(
			completion,
			runCallbacks: () =>
			{
				pumps++;
				if ( pumps == 2 )
					completion.TrySetResult( false );
			},
			isLoggedOn: () => false,
			getTimeSeconds: () => now,
			waitForNextStep: _ =>
			{
				now += 0.05;
				return Task.CompletedTask;
			},
			DedicatedServer.LogOnTimeout,
			DedicatedServer.LogOnMaxFrameStep,
			DedicatedServer.LogOnMaxWallTime );

		Assert.IsFalse( result.Connected );
		Assert.IsFalse( result.TimedOut );
		Assert.AreEqual( 2, pumps );
	}
}
