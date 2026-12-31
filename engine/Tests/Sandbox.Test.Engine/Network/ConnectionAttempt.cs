using Sandbox.Engine;
using Sandbox.Internal;
using Sandbox.Network;
using System;
using System.Reflection;
using System.Threading;

namespace NetworkTests;

[TestClass]
[DoNotParallelize]
public class ConnectionAttemptTest
{
	public class GameCloseRecorder : DispatchProxy
	{
		public int CloseCalls { get; private set; }

		protected override object Invoke( MethodInfo method, object[] args )
		{
			Assert.AreEqual( nameof( IGameInstanceDll.CloseGame ), method.Name );
			CloseCalls++;
			IGameInstance.Current = null;
			return null;
		}
	}

	[DataTestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void LeavingForAConnectionPreservesOnlyStandalonePackages( bool standalone )
	{
		var previousStandalone = Application.IsStandalone;
		var previousInstance = IGameInstance.Current;
		var previousDll = IGameInstanceDll.Current;
		var previousSystem = Networking.System;
		var previousLocal = Connection.Local;
		try
		{
			Application.IsStandalone = standalone;
			var instance = new GameInstance( "test.game", GameLoadingFlags.Host );
			IGameInstance.Current = instance;
			var dll = DispatchProxy.Create<IGameInstanceDll, GameCloseRecorder>();
			IGameInstanceDll.Current = dll;
			var session = new NetworkSystem( "previous-session", new TypeLibrary() );
			Networking.System = session;
			Connection.Local = new LocalConnection( Guid.NewGuid() );

			var method = typeof( Networking ).GetMethod( "LeaveCurrentGame", BindingFlags.NonPublic | BindingFlags.Static );
			method.Invoke( null, null );

			Assert.IsTrue( session.IsDisconnected, "Both kinds of game must leave the previous session" );
			Assert.IsNull( Networking.System );
			Assert.AreEqual( standalone ? 0 : 1, ((GameCloseRecorder)dll).CloseCalls );
			Assert.AreSame( standalone ? instance : null, IGameInstance.Current );
		}
		finally
		{
			Application.IsStandalone = previousStandalone;
			IGameInstance.Current = previousInstance;
			IGameInstanceDll.Current = previousDll;
			Networking.System = previousSystem;
			Connection.Local = previousLocal;
		}
	}

	public class DisconnectRecorder : DispatchProxy
	{
		public Action<string> OnDisconnect { get; set; }

		protected override object Invoke( MethodInfo method, object[] args )
		{
			Assert.AreEqual( nameof( IGameInstanceDll.Disconnect ), method.Name );
			OnDisconnect( (string)args[0] );
			return null;
		}
	}

	[DataTestMethod]
	[DataRow( null )]
	[DataRow( "Kicked from server.\n\nReason: Removed by host" )]
	[DataRow( "Connection timed out" )]
	public void SocketCloseWhileUnconnectedPreservesFailureWithoutAnotherDisconnect( string previousFailure )
	{
		var previousLocal = Connection.Local;
		var previousGame = IGameInstanceDll.Current;
		try
		{
			Connection.Local = new LocalConnection( Guid.NewGuid() ) { State = Connection.ChannelState.Unconnected };
			// A second Disconnect would dereference this and fail the test.
			IGameInstanceDll.Current = null;
			var system = new NetworkSystem( "closed-attempt", new TypeLibrary() ) { FailureReason = previousFailure };

			system.OnServerDisconnection( 5003, "Connection closed" );
			system.OnServerDisconnection( 5004, "Late callback" );

			Assert.AreEqual( previousFailure ?? "The server connection closed.\nReason: Connection closed (code 5003).", system.FailureReason );
		}
		finally { Connection.Local = previousLocal; IGameInstanceDll.Current = previousGame; }
	}

	static Task<bool> WaitForConnection( CancellationToken token )
	{
		var method = typeof( Networking ).GetMethod( "AwaitSuccessfulConnection", BindingFlags.NonPublic | BindingFlags.Static );
		return (Task<bool>)method.Invoke( null, [token, 1d] );
	}

	[TestMethod]
	public async Task TeardownCancellationPreservesTheReportedFailure()
	{
		var previous = Networking.System;
		try
		{
			var system = new NetworkSystem( "failure-test", new TypeLibrary() ) { FailureReason = "Steam reason 5003" };
			Networking.System = system;
			using var cancellation = new CancellationTokenSource();
			cancellation.Cancel();
			Assert.IsFalse( await WaitForConnection( cancellation.Token ) );
			Assert.AreEqual( "Steam reason 5003", system.FailureReason );
		}
		finally { Networking.System = previous; }
	}

	static async Task WithoutASession( Func<Task> test )
	{
		var previousSystem = Networking.System;
		var previousLocal = Connection.Local;
		try
		{
			Networking.System = null;
			Connection.Local = new LocalConnection( Guid.NewGuid() );
			await test();
		}
		finally { Connection.Local = previousLocal; Networking.System = previousSystem; }
	}

	static void StartFailedAttempt() => Networking.System = new NetworkSystem( "failed-attempt", new TypeLibrary() ) { FailureReason = "Steam gave up" };

	[TestMethod]
	public Task FailedAttemptIsRetriedAfterAWait() => WithoutASession( async () =>
	{
		var attempts = 0;
		var timer = System.Diagnostics.Stopwatch.StartNew();
		var result = await Networking.ConnectWithRetries( "Failed", "Connecting", 5, 5, true, () =>
		{
			StartFailedAttempt();
			if ( ++attempts < 2 ) return;

			Networking.System.FailureReason = null;
			Connection.Local = new LocalConnection( Guid.NewGuid() ) { State = Connection.ChannelState.LoadingServerInformation };
		}, default );

		Assert.IsTrue( result.Success );
		Assert.AreEqual( 2, attempts );
		Assert.IsTrue( timer.Elapsed.TotalSeconds >= 0.5, "It didn't wait before trying again" );
	} );

	[TestMethod]
	public Task LastFailureIsReported() => WithoutASession( async () =>
	{
		var result = await Networking.ConnectWithRetries( "Failed", "Connecting", 2, 5, false, StartFailedAttempt, default );

		Assert.AreEqual( "Failed after 2 attempts. Steam gave up", result.Error );
		Assert.IsNull( Networking.System );
	} );

	[DataTestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public Task LeavingBetweenAttemptsStopsRetrying( bool cancel ) => WithoutASession( async () =>
	{
		var attempts = 0;
		using var cancellation = new CancellationTokenSource();
		var connecting = Networking.ConnectWithRetries( "Failed", "Connecting", 5, 5, true, () =>
		{
			attempts++;
			StartFailedAttempt();
		}, cancellation.Token );

		// The attempt is seen to fail after 0.1s, and the next is at least 0.5s after that
		await Task.Delay( 300 );
		if ( cancel )
		{
			cancellation.Cancel();
			await Assert.ThrowsExceptionAsync<TaskCanceledException>( () => connecting );
		}
		else
		{
			Networking.Disconnect();
			Assert.AreEqual( Networking.ConnectStatus.Interrupted, (await connecting).Status );
		}

		Assert.AreEqual( 1, attempts );
		Assert.IsNull( Networking.System );
	} );

	[TestMethod]
	public async Task OldAttemptDoesNotAcceptANewConnectionsHandshake()
	{
		var previousSystem = Networking.System;
		var previousLocal = Connection.Local;
		try
		{
			Networking.System = new NetworkSystem( "old-attempt", new TypeLibrary() );
			Connection.Local = new LocalConnection( Guid.NewGuid() );
			var waiting = WaitForConnection( default );
			var replacement = new NetworkSystem( "new-attempt", new TypeLibrary() );
			Networking.System = replacement;
			Connection.Local = new LocalConnection( Guid.NewGuid() ) { State = Connection.ChannelState.LoadingServerInformation };
			Assert.IsFalse( await waiting );
			Assert.AreSame( replacement, Networking.System );
		}
		finally { Connection.Local = previousLocal; Networking.System = previousSystem; }
	}
}
