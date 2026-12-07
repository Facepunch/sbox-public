using System;
using System.Collections.Generic;
using System.Threading;

namespace Resources;

[TestClass]
public class ThumbnailRenderQueueTests
{
	[TestMethod]
	public async Task ReadyLoadsRenderOnSeparateFrames()
	{
		var queue = new ThumbnailRenderQueue( frameBudgetMs: 0 );
		var rendered = new List<int>();
		var requests = Enumerable.Range( 0, 8 ).Select( i => queue.RunAsync( () => { rendered.Add( i ); return i; } ) ).ToArray();
		Assert.AreEqual( 0, rendered.Count, "Enqueueing must never render inline." );
		for ( int frame = 0; frame < requests.Length; frame++ )
		{
			queue.Tick();
			Assert.AreEqual( frame + 1, rendered.Count );
			var expected = requests.Length - 1 - frame;
			Assert.AreEqual( expected, await requests[expected] );
		}
	}

	[TestMethod]
	public async Task MostRecentlyQueuedRendersFirst()
	{
		var queue = new ThumbnailRenderQueue( frameBudgetMs: 0 );
		var order = new List<int>();
		var first = queue.RunAsync( () => { order.Add( 1 ); return 1; } );
		var second = queue.RunAsync( () => { order.Add( 2 ); return 2; } );
		var third = queue.RunAsync( () => { order.Add( 3 ); return 3; } );

		queue.Tick();
		Assert.AreEqual( 3, await third );
		Assert.IsFalse( first.IsCompleted );
		Assert.IsFalse( second.IsCompleted );

		queue.Tick();
		Assert.AreEqual( 2, await second );
		queue.Tick();
		Assert.AreEqual( 1, await first );
		CollectionAssert.AreEqual( new[] { 3, 2, 1 }, order );
	}

	[TestMethod]
	public async Task MultipleRendersCanShareAFrame()
	{
		// A scheduling pause on CI must not exhaust the budget and strand requests after the only tick.
		var queue = new ThumbnailRenderQueue( frameBudgetMs: double.PositiveInfinity );
		var requests = Enumerable.Range( 0, 4 ).Select( i => queue.RunAsync( () => i ) ).ToArray();
		queue.Tick();
		var results = await Task.WhenAll( requests ).WaitAsync( TimeSpan.FromSeconds( 5 ) );
		CollectionAssert.AreEqual( new[] { 0, 1, 2, 3 }, results );
	}

	[TestMethod]
	public async Task PendingReadbackDoesNotBlockLaterRenderSubmissions()
	{
		var queue = new ThumbnailRenderQueue( frameBudgetMs: 0 );
		var readback = new TaskCompletionSource<bool>( TaskCreationOptions.RunContinuationsAsynchronously );
		var submitted = queue.RunAsync( () => readback.Task );
		queue.Tick();
		var pending = await submitted.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		Assert.AreSame( readback.Task, pending );
		Assert.IsFalse( pending.IsCompleted );

		var next = queue.RunAsync( () => 42 );
		queue.Tick();
		Assert.AreEqual( 42, await next.WaitAsync( TimeSpan.FromSeconds( 5 ) ) );
		readback.SetResult( true );
		Assert.IsTrue( await pending.WaitAsync( TimeSpan.FromSeconds( 5 ) ) );
	}

	[TestMethod]
	public async Task CancelledRequestsDoNotRenderOrDelayTheNextPreview()
	{
		var queue = new ThumbnailRenderQueue( frameBudgetMs: 0 );
		using var cancellation = new CancellationTokenSource();
		var next = queue.RunAsync( () => 42 );
		var cancelled = queue.RunAsync<int>( () => throw new AssertFailedException( "Cancelled render ran" ), cancellation.Token );
		cancellation.Cancel();
		await Assert.ThrowsExceptionAsync<TaskCanceledException>( async () => await cancelled );
		queue.Tick();
		Assert.AreEqual( 42, await next );
	}

	[TestMethod]
	public void CancellationReleasesCapturedObjectsWithoutAnotherFrame()
	{
		var queue = new ThumbnailRenderQueue();
		var captured = QueueAndCancel( queue );

		// GetResult can return while the cancellation continuation still holds the render on its stack.
		for ( int attempt = 0; attempt < 5 && (captured.Render.IsAlive || captured.Context.IsAlive); attempt++ )
		{
			if ( attempt > 0 )
				Thread.Sleep( 1 );

			GC.Collect();
			GC.WaitForPendingFinalizers();
			GC.Collect();
		}

		Assert.IsFalse( captured.Render.IsAlive, "The queue must release the cancelled render closure." );
		Assert.IsFalse( captured.Context.IsAlive, "The queue must release the cancelled execution context." );
		GC.KeepAlive( queue );
	}

	[System.Runtime.CompilerServices.MethodImpl( System.Runtime.CompilerServices.MethodImplOptions.NoInlining )]
	static (WeakReference Render, WeakReference Context) QueueAndCancel( ThumbnailRenderQueue queue )
	{
		using var cancellation = new CancellationTokenSource();
		var payload = new object();
		var context = new AsyncLocal<object> { Value = new object() };
		var captured = (new WeakReference( payload ), new WeakReference( context.Value ));
		var pending = queue.RunAsync( () => payload, cancellation.Token );
		context.Value = null;
		cancellation.Cancel();
		try { pending.GetAwaiter().GetResult(); }
		catch ( OperationCanceledException ) { }
		Assert.IsTrue( pending.IsCanceled );
		return captured;
	}

	[TestMethod]
	public async Task RenderUsesTheRequestContextAndRestoresThePumpContext()
	{
		var queue = new ThumbnailRenderQueue();
		var context = new AsyncLocal<string> { Value = "request" };
		var pending = queue.RunAsync( () => context.Value );
		context.Value = "frame pump";
		queue.Tick();
		Assert.AreEqual( "frame pump", context.Value );
		Assert.AreEqual( "request", await pending );
	}

	[TestMethod]
	public async Task FailureDoesNotStrandFollowingRequests()
	{
		var queue = new ThumbnailRenderQueue( frameBudgetMs: 0 );
		var next = queue.RunAsync( () => 42 );
		var failed = queue.RunAsync<int>( () => throw new InvalidOperationException() );
		queue.Tick();
		await Assert.ThrowsExceptionAsync<InvalidOperationException>( async () => await failed );
		Assert.IsFalse( next.IsCompleted );
		queue.Tick();
		Assert.AreEqual( 42, await next );
	}

	[TestMethod]
	public async Task ShutdownCancelsPendingWorkWithoutNeedingAnotherFrame()
	{
		var queue = new ThumbnailRenderQueue();
		var pending = queue.RunAsync<int>( () => throw new AssertFailedException( "Shutdown render ran" ) );
		queue.Clear();
		await Assert.ThrowsExceptionAsync<TaskCanceledException>( async () => await pending );
		queue.Tick();
	}

	[TestMethod]
	public async Task CancellationDuringRenderingStillDeliversTheOwnedResult()
	{
		var queue = new ThumbnailRenderQueue();
		using var cancellation = new CancellationTokenSource();
		var result = new object();
		var pending = queue.RunAsync( () => { cancellation.Cancel(); return result; }, cancellation.Token );
		queue.Tick();
		Assert.AreSame( result, await pending, "A rendered bitmap must reach its owner so it can be disposed." );
	}
}
