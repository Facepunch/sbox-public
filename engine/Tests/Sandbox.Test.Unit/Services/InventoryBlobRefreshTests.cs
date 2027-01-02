using Sandbox.Services;
using System;
using System.Threading;

namespace ServicesTests;

/// <summary>
/// Freshness checks, coalescing, timeout, and error resilience for <see cref="Inventory.EnsureFreshBlobAsync"/>.
/// </summary>
[TestClass]
[DoNotParallelize]
public class InventoryBlobRefreshTests
{
	[TestInitialize]
	public void Setup()
	{
		Inventory.ResetBlobStateForTests();
	}

	[TestCleanup]
	public void Cleanup()
	{
		Inventory.ResetBlobStateForTests();
	}

	[TestMethod]
	public async Task FreshBlobSkipsRefresh()
	{
		var now = TimeSpan.FromMinutes( 10 );
		Inventory.GetMonotonicTime = () => now;
		Inventory.SetCurrentBlob( [1, 2, 3] );

		int refreshCalls = 0;
		Inventory.RefreshBlobAction = _ =>
		{
			Interlocked.Increment( ref refreshCalls );
			Inventory.SetCurrentBlob( [9, 9, 9] );
			return Task.FromResult( true );
		};

		// Just below the 45-minute freshness window: must skip refresh.
		now += Inventory.BlobMaxAge - TimeSpan.FromSeconds( 1 );
		Assert.IsTrue( await Inventory.EnsureFreshBlobAsync() );
		Assert.AreEqual( 0, refreshCalls );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3 }, Inventory.CurrentBlob );
	}

	[TestMethod]
	public async Task StaleBlobRefreshesAndResetsFreshnessWindow()
	{
		var now = TimeSpan.FromMinutes( 10 );
		Inventory.GetMonotonicTime = () => now;
		Inventory.SetCurrentBlob( [1, 2, 3] );

		int refreshCalls = 0;
		Inventory.RefreshBlobAction = _ =>
		{
			Interlocked.Increment( ref refreshCalls );
			Inventory.SetCurrentBlob( [4, 5, 6] );
			return Task.FromResult( true );
		};

		// Reaching the 45-minute boundary triggers a refresh.
		now += Inventory.BlobMaxAge;
		Assert.IsTrue( await Inventory.EnsureFreshBlobAsync() );
		Assert.AreEqual( 1, refreshCalls );
		CollectionAssert.AreEqual( new byte[] { 4, 5, 6 }, Inventory.CurrentBlob );

		// Subsequent call within the new window skips refresh.
		now += TimeSpan.FromMinutes( 20 );
		Assert.IsTrue( await Inventory.EnsureFreshBlobAsync() );
		Assert.AreEqual( 1, refreshCalls );
	}

	[TestMethod]
	public async Task NeverRefreshedBlobTriggersRefresh()
	{
		var now = TimeSpan.FromMinutes( 1 );
		Inventory.GetMonotonicTime = () => now;

		int refreshCalls = 0;
		Inventory.RefreshBlobAction = _ =>
		{
			Interlocked.Increment( ref refreshCalls );
			Inventory.SetCurrentBlob( [7, 8] );
			return Task.FromResult( true );
		};

		Assert.IsFalse( Inventory.IsBlobFresh( Inventory.BlobMaxAge ) );
		Assert.IsTrue( await Inventory.EnsureFreshBlobAsync() );
		Assert.AreEqual( 1, refreshCalls );
		CollectionAssert.AreEqual( new byte[] { 7, 8 }, Inventory.CurrentBlob );
	}

	[TestMethod]
	public async Task ConcurrentCallersCoalesceIntoSingleInFlightRefresh()
	{
		var now = TimeSpan.FromMinutes( 60 );
		Inventory.GetMonotonicTime = () => now;

		var started = new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );
		var gate = new TaskCompletionSource<bool>( TaskCreationOptions.RunContinuationsAsynchronously );
		int refreshCalls = 0;

		Inventory.RefreshBlobAction = async _ =>
		{
			Interlocked.Increment( ref refreshCalls );
			started.TrySetResult();
			var ok = await gate.Task;
			if ( ok ) Inventory.SetCurrentBlob( [10, 20, 30] );
			return ok;
		};

		var callers = Enumerable.Range( 0, 6 )
			.Select( _ => Inventory.EnsureFreshBlobAsync( timeout: TimeSpan.FromSeconds( 5 ) ) )
			.ToArray();

		await started.Task.WaitAsync( TimeSpan.FromSeconds( 2 ) );
		Assert.AreEqual( 1, Volatile.Read( ref refreshCalls ), "all concurrent callers must share one refresh" );

		gate.SetResult( true );
		var results = await Task.WhenAll( callers );

		Assert.AreEqual( 1, Volatile.Read( ref refreshCalls ) );
		Assert.IsTrue( results.All( x => x ) );
		CollectionAssert.AreEqual( new byte[] { 10, 20, 30 }, Inventory.CurrentBlob );
	}

	[TestMethod]
	public async Task TimeoutPreservesCachedBlobAndAllowsCompletionInBackground()
	{
		var now = TimeSpan.FromMinutes( 5 );
		Inventory.GetMonotonicTime = () => now;
		Inventory.SetCurrentBlob( [1, 2] );

		var gate = new TaskCompletionSource<bool>( TaskCreationOptions.RunContinuationsAsynchronously );
		var finished = new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );

		Inventory.RefreshBlobAction = async _ =>
		{
			try
			{
				var ok = await gate.Task;
				if ( ok ) Inventory.SetCurrentBlob( [3, 4] );
				return ok;
			}
			finally
			{
				finished.TrySetResult();
			}
		};

		try
		{
			now += TimeSpan.FromMinutes( 65 );
			var refreshed = await Inventory.EnsureFreshBlobAsync( timeout: TimeSpan.FromMilliseconds( 40 ) );
			Assert.IsFalse( refreshed );
			CollectionAssert.AreEqual( new byte[] { 1, 2 }, Inventory.CurrentBlob );

			// Letting the in-flight refresh finish populates the fresh blob for later handshakes.
			gate.SetResult( true );
			await finished.Task.WaitAsync( TimeSpan.FromSeconds( 2 ) );
			Assert.IsTrue( await Inventory.EnsureFreshBlobAsync() );
			CollectionAssert.AreEqual( new byte[] { 3, 4 }, Inventory.CurrentBlob );
		}
		finally
		{
			gate.TrySetResult( false );
		}
	}

	[TestMethod]
	public async Task RefreshExceptionFallsBackToCachedBlobAndRecoversOnRetry()
	{
		var now = TimeSpan.FromMinutes( 5 );
		Inventory.GetMonotonicTime = () => now;
		Inventory.SetCurrentBlob( [5, 6] );

		int attempt = 0;
		Inventory.RefreshBlobAction = _ =>
		{
			if ( Interlocked.Increment( ref attempt ) == 1 )
				throw new InvalidOperationException( "Steam inventory unavailable" );

			Inventory.SetCurrentBlob( [7, 8] );
			return Task.FromResult( true );
		};

		now += TimeSpan.FromMinutes( 65 );
		Assert.IsFalse( await Inventory.EnsureFreshBlobAsync() );
		CollectionAssert.AreEqual( new byte[] { 5, 6 }, Inventory.CurrentBlob );

		// Next join attempt retries cleanly and updates CurrentBlob.
		Assert.IsTrue( await Inventory.EnsureFreshBlobAsync() );
		Assert.AreEqual( 2, attempt );
		CollectionAssert.AreEqual( new byte[] { 7, 8 }, Inventory.CurrentBlob );
	}

	[TestMethod]
	public async Task CancelledCallerDoesNotCancelSharedRefreshForOtherCallers()
	{
		var now = TimeSpan.FromMinutes( 60 );
		Inventory.GetMonotonicTime = () => now;

		var started = new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );
		var gate = new TaskCompletionSource<bool>( TaskCreationOptions.RunContinuationsAsynchronously );

		Inventory.RefreshBlobAction = async _ =>
		{
			started.TrySetResult();
			var ok = await gate.Task;
			if ( ok ) Inventory.SetCurrentBlob( [42] );
			return ok;
		};

		using var cts = new CancellationTokenSource();
		var first = Inventory.EnsureFreshBlobAsync( timeout: TimeSpan.FromSeconds( 5 ), token: cts.Token );
		var second = Inventory.EnsureFreshBlobAsync( timeout: TimeSpan.FromSeconds( 5 ) );

		await started.Task.WaitAsync( TimeSpan.FromSeconds( 2 ) );
		cts.Cancel();

		Assert.IsFalse( await first );

		gate.SetResult( true );
		Assert.IsTrue( await second );
		CollectionAssert.AreEqual( new byte[] { 42 }, Inventory.CurrentBlob );
	}

	[TestMethod]
	public async Task UnitTestModeSkipsNativeSteamWhenNoDelegateIsSet()
	{
		Assert.IsTrue( Application.IsUnitTest );
		Assert.IsFalse( await Inventory.EnsureFreshBlobAsync() );
		Assert.AreEqual( 0, Inventory.CurrentBlob.Length );
	}
}
