using System.Diagnostics;
using System.Threading;

namespace ResourceTests;

/// <summary>
/// How much of a frame the resource loader takes before yielding, and what time counts against it.
/// </summary>
[TestClass]
public class ResourceLoaderSliceTests
{
	[TestMethod]
	public void OutsideALoadingScreenFrameKeepsTheDefaultSlice()
	{
		Assert.AreEqual( ResourceLoader.DefaultSliceMs, ResourceLoader.SliceBudgetMs( false, 30 ) );
		Assert.AreEqual( ResourceLoader.DefaultSliceMs, ResourceLoader.SliceBudgetMs( false, 60 ) );
	}

	[TestMethod]
	public void UncappedOrInvalidRatesKeepTheDefaultSlice()
	{
		Assert.AreEqual( ResourceLoader.DefaultSliceMs, ResourceLoader.SliceBudgetMs( true, -1 ) );
		Assert.AreEqual( ResourceLoader.DefaultSliceMs, ResourceLoader.SliceBudgetMs( true, 0 ) );
		Assert.AreEqual( ResourceLoader.DefaultSliceMs, ResourceLoader.SliceBudgetMs( true, double.NaN ) );
		Assert.AreEqual( ResourceLoader.DefaultSliceMs, ResourceLoader.SliceBudgetMs( true, double.PositiveInfinity ) );
	}

	[TestMethod]
	public void HighRefreshRatesNeverGoBelowTheDefaultSlice()
	{
		// 12.5 ms - 4 = 8.5, 11.9 ms - 4 < 8
		Assert.AreEqual( 8, ResourceLoader.SliceBudgetMs( true, 80 ) );
		Assert.AreEqual( 8, ResourceLoader.SliceBudgetMs( true, 84 ) );
		Assert.AreEqual( 8, ResourceLoader.SliceBudgetMs( true, 144 ) );
		Assert.AreEqual( 8, ResourceLoader.SliceBudgetMs( true, 1000 ) );
	}

	[TestMethod]
	public void CappedLoadingScreenFramesUseThePeriodLessHeadroom()
	{
		Assert.AreEqual( 12, ResourceLoader.SliceBudgetMs( true, 60 ) );
		Assert.AreEqual( 16, ResourceLoader.SliceBudgetMs( true, 50 ) );
		Assert.AreEqual( 21, ResourceLoader.SliceBudgetMs( true, 40 ) );
	}

	[TestMethod]
	public void LowCapsStopAtTheMaximumSlice()
	{
		Assert.AreEqual( ResourceLoader.MaxLoadingSliceMs, ResourceLoader.SliceBudgetMs( true, 32 ) );
		Assert.AreEqual( ResourceLoader.MaxLoadingSliceMs, ResourceLoader.SliceBudgetMs( true, 30 ) );
		Assert.AreEqual( ResourceLoader.MaxLoadingSliceMs, ResourceLoader.SliceBudgetMs( true, 1 ) );
	}

	[TestMethod]
	public async Task ACompletedAwaitKeepsTheSliceRunning()
	{
		var sw = Stopwatch.StartNew();
		Thread.Sleep( 5 );
		var before = sw.Elapsed;

		Assert.AreEqual( 3, await ResourceLoader.AwaitOutsideSlice( Task.FromResult( 3 ), sw ) );

		Assert.IsTrue( sw.IsRunning );
		Assert.IsTrue( sw.Elapsed >= before, "A completed await must not start a fresh slice" );
	}

	[TestMethod]
	public async Task WaitingOnAWorkerIsNotCountedInTheSameFrame()
	{
		var sw = Stopwatch.StartNew();
		var listing = new TaskCompletionSource<int>( TaskCreationOptions.RunContinuationsAsynchronously );

		var awaiting = ResourceLoader.AwaitOutsideSlice( listing.Task, sw );
		Assert.IsFalse( sw.IsRunning );
		var paused = sw.Elapsed;
		Thread.Sleep( 20 );
		Assert.AreEqual( paused, sw.Elapsed );

		listing.SetResult( 7 );
		Assert.AreEqual( 7, await awaiting );

		Assert.IsTrue( sw.IsRunning );
		Assert.IsTrue( sw.Elapsed >= paused, "Resuming in the same frame continues the slice" );
	}

	[TestMethod]
	public async Task ACancelledWaitStillResumesTheSlice()
	{
		var sw = Stopwatch.StartNew();
		var listing = new TaskCompletionSource<int>( TaskCreationOptions.RunContinuationsAsynchronously );

		var awaiting = ResourceLoader.AwaitOutsideSlice( listing.Task, sw );
		Assert.IsFalse( sw.IsRunning );

		listing.SetCanceled();
		await Assert.ThrowsExceptionAsync<TaskCanceledException>( () => awaiting );
		Assert.IsTrue( sw.IsRunning );
	}

	[TestMethod, DoNotParallelize]
	public async Task ResumingInALaterFrameStartsAFreshSlice()
	{
		var sw = Stopwatch.StartNew();
		Thread.Sleep( 30 );
		var listing = new TaskCompletionSource<int>( TaskCreationOptions.RunContinuationsAsynchronously );

		var awaiting = ResourceLoader.AwaitOutsideSlice( listing.Task, sw );
		var before = sw.Elapsed;

		var frame = Application.FrameCount;
		try
		{
			Application.FrameCount = frame + 1;
			listing.SetResult( 1 );
			await awaiting;

			Assert.IsTrue( sw.IsRunning );
			Assert.IsTrue( sw.Elapsed < before, "A new frame's slice starts from zero" );
		}
		finally
		{
			Application.FrameCount = frame;
		}
	}
}
