using Sandbox;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace SboxServerTests;

[TestClass]
public class ShutdownSignalHandlerTests
{
	[TestMethod]
	public void FirstSignalCancelsAndInvokesCallback()
	{
		var received = new List<PosixSignal>();
		using var handler = new ShutdownSignalHandler( received.Add, registerNativeSignals: false );

		Assert.IsFalse( handler.ShutdownRequested );
		Assert.IsTrue( handler.TryHandleSignal( PosixSignal.SIGTERM ) );
		Assert.IsTrue( handler.ShutdownRequested );
		CollectionAssert.AreEqual( new[] { PosixSignal.SIGTERM }, received );
	}

	[TestMethod]
	public void SecondSignalIsLeftUncancelledForImmediateTermination()
	{
		var received = new List<PosixSignal>();
		using var handler = new ShutdownSignalHandler( received.Add, registerNativeSignals: false );

		Assert.IsTrue( handler.TryHandleSignal( PosixSignal.SIGTERM ) );
		Assert.IsFalse( handler.TryHandleSignal( PosixSignal.SIGTERM ) );
		Assert.IsFalse( handler.TryHandleSignal( PosixSignal.SIGINT ) );
		CollectionAssert.AreEqual( new[] { PosixSignal.SIGTERM }, received );
	}

	[TestMethod]
	public void DisposedHandlerDoesNotCancelSignalsAndIsIdempotent()
	{
		var count = 0;
		var handler = new ShutdownSignalHandler( _ => count++, registerNativeSignals: false );

		handler.Dispose();
		handler.Dispose();

		Assert.IsFalse( handler.TryHandleSignal( PosixSignal.SIGINT ) );
		Assert.AreEqual( 0, count );
	}

	[TestMethod]
	public void NativeSignalRegistrationCreatesAndDisposesCleanly()
	{
		using var handler = new ShutdownSignalHandler( _ => { }, registerNativeSignals: true );

		Assert.IsTrue( handler.HasActiveRegistrations );

		handler.Dispose();

		Assert.IsFalse( handler.HasActiveRegistrations );
	}

	[TestMethod]
	public void ConcurrentSignalsTriggerShutdownCallbackExactlyOnce()
	{
		var callbackCount = 0;
		var handledCount = 0;
		using var handler = new ShutdownSignalHandler( _ => Interlocked.Increment( ref callbackCount ), registerNativeSignals: false );
		using var start = new ManualResetEventSlim( false );

		var tasks = new Task[8];
		for ( int i = 0; i < tasks.Length; i++ )
		{
			var signal = (i & 1) == 0 ? PosixSignal.SIGTERM : PosixSignal.SIGINT;
			tasks[i] = Task.Run( () =>
			{
				start.Wait();
				if ( handler.TryHandleSignal( signal ) )
					Interlocked.Increment( ref handledCount );
			} );
		}

		start.Set();
		Task.WaitAll( tasks );

		Assert.AreEqual( 1, handledCount );
		Assert.AreEqual( 1, callbackCount );
	}
}
