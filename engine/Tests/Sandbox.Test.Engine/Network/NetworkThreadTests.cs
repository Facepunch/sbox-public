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
}
