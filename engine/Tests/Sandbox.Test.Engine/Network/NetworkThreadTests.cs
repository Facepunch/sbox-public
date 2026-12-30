using Sandbox.Network;
using System;
using System.Threading;

namespace NetworkTests;

/// <summary>
/// A step of the network thread that throws ended the thread: the session stayed up and listed, and nothing was
/// sent or received again, so nobody could join.
/// </summary>
[TestClass, DoNotParallelize]
public class NetworkThreadTests
{
	private sealed class ThrowingSocket : NetworkSocket
	{
		internal int Steps;

		internal override void ProcessMessagesInThread()
		{
			if ( Interlocked.Increment( ref Steps ) == 1 )
				throw new InvalidOperationException( "The first step fails" );
		}

		internal override void GetIncomingMessages( NetworkSystem.MessageHandler handler ) { }
		internal override void Dispose() { }
	}

	[TestMethod]
	public void NetworkThread_StepThrows_KeepsPumping()
	{
		// Arrange
		var previousSystem = Networking.System;
		var system = new NetworkSystem( "thread-test", SharedTypeLibrary.ScriptingWithSystem );
		var socket = new ThrowingSocket();
		system.AddSocket( socket );

		try
		{
			// Act
			Networking.System = system;
			Networking.StartThread();
			var pumpedAgain = SpinWait.SpinUntil( () => Volatile.Read( ref socket.Steps ) >= 3, TimeSpan.FromSeconds( 5 ) );

			// Assert
			Assert.IsTrue( pumpedAgain, "The thread stopped pumping after a step threw" );
		}
		finally
		{
			Networking.StopThread();
			Networking.System = previousSystem;
		}
	}

	/// <summary>
	/// Each step takes two seconds, all in memory.
	/// </summary>
	private sealed class SlowSocket : NetworkSocket
	{
		internal volatile bool Entered;
		internal volatile bool Finished;

		internal override void ProcessMessagesInThread()
		{
			Entered = true;
			Thread.Sleep( 2000 );
			Finished = true;
		}

		internal override void GetIncomingMessages( NetworkSystem.MessageHandler handler ) { }
		internal override void Dispose() { }
	}

	/// <summary>
	/// Exiting stops the thread, then shuts Steam down. Giving up on a slow step left the thread calling Steam as it went.
	/// </summary>
	[TestMethod]
	public void StopThread_StepStillRunning_WaitsForIt()
	{
		// Arrange
		var previousSystem = Networking.System;
		var system = new NetworkSystem( "thread-stop-test", SharedTypeLibrary.ScriptingWithSystem );
		var slow = new SlowSocket();
		system.AddSocket( slow );

		try
		{
			Networking.System = system;
			Networking.StartThread();
			var entered = SpinWait.SpinUntil( () => slow.Entered, TimeSpan.FromSeconds( 5 ) );
			Assert.IsTrue( entered, "The thread never started a step" );

			// Act
			Networking.StopThread();
			var finished = slow.Finished;

			// Assert
			Assert.IsTrue( finished, "StopThread returned with the thread still inside a step" );
		}
		finally
		{
			Networking.StopThread();

			// If it wasn't waited for, let the step end before another test starts a thread
			SpinWait.SpinUntil( () => slow.Finished, TimeSpan.FromSeconds( 5 ) );
			Networking.System = previousSystem;
		}
	}
}
