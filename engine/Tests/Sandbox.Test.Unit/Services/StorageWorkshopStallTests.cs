using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Sandbox;
using Sandbox.Utility;

namespace ServicesTests;

[TestClass]
[DoNotParallelize]
public class StorageWorkshopStallTests
{
	[TestMethod]
	public void ClientStallsAfter60SecondsWhenDownloadBytesDoNotAdvance()
	{
		var info = new Storage.InstallInfo
		{
			State = Storage.ItemState.Downloading,
			BytesDownloaded = 500,
			BytesTotal = 1000
		};

		var tracker = new Storage.DownloadStallTracker( info, 100.0 );

		Assert.IsFalse( tracker.CheckStalled( info, 160.0, isDedicatedServer: false ) );
		Assert.IsTrue( tracker.CheckStalled( info, 160.1, isDedicatedServer: false ) );
	}

	[TestMethod]
	public void VerifyingDownloadDoesNotFalseStallAt60Seconds()
	{
		var info = new Storage.InstallInfo
		{
			State = Storage.ItemState.Downloading,
			BytesDownloaded = 1000,
			BytesTotal = 1000
		};

		var tracker = new Storage.DownloadStallTracker( info, 100.0 );

		Assert.IsFalse( tracker.CheckStalled( info, 165.0, isDedicatedServer: false ) );
		Assert.IsFalse( tracker.CheckStalled( info, 399.0, isDedicatedServer: false ) );
		Assert.IsFalse( tracker.CheckStalled( info, 399.0, isDedicatedServer: true ) );

		// Even if Steam transiently clears Downloading while committing files, full bytes must not trip StartGrace.
		var committing = new Storage.InstallInfo
		{
			State = Storage.ItemState.None,
			BytesDownloaded = 1000,
			BytesTotal = 1000
		};

		Assert.IsFalse( tracker.CheckStalled( committing, 120.0, isDedicatedServer: false ) );
		Assert.IsTrue( tracker.CheckStalled( committing, 421.0, isDedicatedServer: false ) );
	}

	[TestMethod]
	public void StateTransitionResetsStallTimer()
	{
		var pending = new Storage.InstallInfo
		{
			State = Storage.ItemState.DownloadPending,
			BytesDownloaded = 0,
			BytesTotal = 0
		};

		var tracker = new Storage.DownloadStallTracker( pending, 100.0 );
		Assert.IsFalse( tracker.CheckStalled( pending, 150.0, isDedicatedServer: false ) );

		var downloading = new Storage.InstallInfo
		{
			State = Storage.ItemState.Downloading,
			BytesDownloaded = 0,
			BytesTotal = 1000
		};

		Assert.IsFalse( tracker.CheckStalled( downloading, 155.0, isDedicatedServer: false ) );
		Assert.IsFalse( tracker.CheckStalled( downloading, 210.0, isDedicatedServer: false ) );
		Assert.IsTrue( tracker.CheckStalled( downloading, 215.1, isDedicatedServer: false ) );
	}

	[TestMethod]
	public void DedicatedServerToleratesLongerTransferPauseThanClient()
	{
		var info = new Storage.InstallInfo
		{
			State = Storage.ItemState.Downloading,
			BytesDownloaded = 250,
			BytesTotal = 1000
		};

		var tracker = new Storage.DownloadStallTracker( info, 0.0 );

		Assert.IsFalse( tracker.CheckStalled( info, 90.0, isDedicatedServer: true ) );
		Assert.IsFalse( tracker.CheckStalled( info, 180.0, isDedicatedServer: true ) );
		Assert.IsTrue( tracker.CheckStalled( info, 180.1, isDedicatedServer: true ) );
	}

	[TestMethod]
	public void UnstartedDownloadStillFailsAfterStartGrace()
	{
		var unstarted = new Storage.InstallInfo
		{
			State = Storage.ItemState.None,
			BytesDownloaded = 0,
			BytesTotal = 0
		};

		var tracker = new Storage.DownloadStallTracker( unstarted, 10.0 );

		Assert.IsFalse( tracker.CheckStalled( unstarted, 24.9, isDedicatedServer: true ) );
		Assert.IsTrue( tracker.CheckStalled( unstarted, 25.0, isDedicatedServer: true ) );
	}

	[TestMethod]
	public async Task OnItemInstalledCompletesPendingDownloadAndNotifiesSubscribers()
	{
		const ulong itemId = 9876543210UL;
		var notified = new List<ulong>();
		void Handler( ulong id ) => notified.Add( id );

		Storage.ItemInstalled += Handler;
		try
		{
			Assert.IsTrue( Storage.TryBeginPendingDownload( itemId, out var pending ) );
			Assert.IsFalse( pending.Task.IsCompleted );

			Storage.OnItemInstalled( itemId );

			var failure = await pending.Task.WaitAsync( TimeSpan.FromSeconds( 1 ) );
			Assert.IsNull( failure );
			CollectionAssert.AreEqual( new[] { itemId }, notified );
		}
		finally
		{
			Storage.ItemInstalled -= Handler;
			Storage.CancelDownloads();
		}
	}

	[TestMethod]
	public async Task DedicatedServerRetryWakesImmediatelyWhenItemInstalled()
	{
		var attempts = 0;
		Action<ulong> installedCallback = null;
		var waitStarted = new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );
		var delayCancelled = false;

		var loadTask = GameInstanceDll.RunDedicatedServerLoadWithRetryAsync(
			"facepunch.sandbox",
			_ => Task.FromResult( ++attempts >= 2 ),
			async ( _, token ) =>
			{
				waitStarted.TrySetResult();
				try
				{
					await Task.Delay( Timeout.InfiniteTimeSpan, token );
				}
				catch ( OperationCanceledException )
				{
					delayCancelled = true;
					throw;
				}
			},
			handler =>
			{
				installedCallback = handler;
				return new DisposeAction( () => installedCallback = null );
			},
			CancellationToken.None );

		await waitStarted.Task.WaitAsync( TimeSpan.FromSeconds( 1 ) );
		Assert.IsNotNull( installedCallback );
		installedCallback( 123456UL );

		var succeeded = await loadTask.WaitAsync( TimeSpan.FromSeconds( 1 ) );
		Assert.IsTrue( succeeded );
		Assert.AreEqual( 2, attempts );
		Assert.IsTrue( delayCancelled );
	}

	[TestMethod]
	public async Task DedicatedServerRetryStopsAfterBoundedAttemptsAndRespectsCancellation()
	{
		var attempts = 0;
		var recordedDelays = new List<TimeSpan>();

		var exhausted = await GameInstanceDll.RunDedicatedServerLoadWithRetryAsync(
			"facepunch.missing",
			_ =>
			{
				attempts++;
				return Task.FromResult( false );
			},
			( delay, _ ) =>
			{
				recordedDelays.Add( delay );
				return Task.CompletedTask;
			},
			_ => new DisposeAction( static () => { } ),
			CancellationToken.None );

		Assert.IsFalse( exhausted );
		Assert.AreEqual( 1 + GameInstanceDll.DedicatedServerRetryDelays.Length, attempts );
		CollectionAssert.AreEqual( GameInstanceDll.DedicatedServerRetryDelays, recordedDelays );

		using var cts = new CancellationTokenSource();
		var cancelledAttempts = 0;
		var cancelled = await GameInstanceDll.RunDedicatedServerLoadWithRetryAsync(
			"facepunch.superseded",
			_ =>
			{
				cancelledAttempts++;
				return Task.FromResult( false );
			},
			async ( _, token ) =>
			{
				cts.Cancel();
				await Task.Delay( Timeout.InfiniteTimeSpan, token );
			},
			_ => new DisposeAction( static () => { } ),
			cts.Token );

		Assert.IsFalse( cancelled );
		Assert.AreEqual( 1, cancelledAttempts );
	}
}
