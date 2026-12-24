using Microsoft.VisualStudio.TestTools.UnitTesting;
using Sandbox;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopTests;

[TestClass]
[SuppressMessage( "Reliability", "CA2000", Justification = "Callback fixtures own no resources; the application's disposal queue invokes them." )]
public class FrameDisposalTests
{
	sealed class Callback( Action action ) : IDisposable
	{
		public void Dispose() => action();
	}

	[TestMethod]
	public void DisposalCanQueueMoreWork()
	{
		var app = new DesktopApplication();
		var calls = 0;
		app.DisposeAtFrameEnd( new Callback( () =>
		{
			calls++;
			app.DisposeAtFrameEnd( new Callback( () => calls++ ) );
		} ) );

		app.DrainDisposals();
		Assert.AreEqual( 2, calls );
		app.DrainDisposals();
		Assert.AreEqual( 2, calls, "Drained callbacks must not run again." );
	}

	[TestMethod]
	public void WorkersCanQueueDuringDisposal()
	{
		var app = new DesktopApplication();
		var calls = new int[512];
		var drainThread = Environment.CurrentManagedThreadId;
		app.DisposeAtFrameEnd( new Callback( () => Parallel.For( 0, calls.Length, i =>
		{
			app.DisposeAtFrameEnd( new Callback( () =>
			{
				Assert.AreEqual( drainThread, Environment.CurrentManagedThreadId );
				Interlocked.Increment( ref calls[i] );
			} ) );
		} ) ) );

		app.DrainDisposals();
		app.DrainDisposals();
		foreach ( var count in calls ) Assert.AreEqual( 1, count );
	}

	[TestMethod]
	public void FailedDisposalDoesNotReplayCompletedWorkOrLosePendingWork()
	{
		var app = new DesktopApplication();
		var calls = 0;
		app.DisposeAtFrameEnd( new Callback( () => calls++ ) );
		app.DisposeAtFrameEnd( new Callback( () => throw new InvalidOperationException( "fixture" ) ) );
		app.DisposeAtFrameEnd( new Callback( () => calls++ ) );

		Assert.ThrowsException<InvalidOperationException>( app.DrainDisposals );
		Assert.AreEqual( 1, calls );
		app.DrainDisposals();
		Assert.AreEqual( 2, calls );
	}
}
