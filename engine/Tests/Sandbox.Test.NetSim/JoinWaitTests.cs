using System.Threading;

namespace NetSim;

/// <summary>
/// A game that lets joining players wait, like the queue of a full server.
/// </summary>
[TestClass]
public class JoinWaitTests
{
	[TestInitialize]
	public void Init() => ThreadSafe.MarkMainThread();

	public sealed class Queue : Component, Component.INetworkListener
	{
		public readonly List<(Connection Channel, TaskCompletionSource Turn)> Waiting = new();
		public int GaveUp;
		public bool Refuse;
		public bool Throw;

		async Task INetworkListener.OnConnecting( Connection channel, CancellationToken left )
		{
			if ( Throw ) throw new InvalidOperationException( "a bug in the game" );

			var turn = new TaskCompletionSource();
			var entry = (channel, turn);
			Waiting.Add( entry );
			channel.SetJoinStatus( $"You are number {Waiting.Count} in line", "About 6 minutes" );

			using var _ = left.Register( () => turn.TrySetCanceled() );

			try
			{
				await turn.Task;
			}
			catch ( OperationCanceledException )
			{
				GaveUp++;
				throw;
			}
			finally
			{
				Waiting.Remove( entry );
			}
		}

		bool INetworkListener.AcceptConnection( Connection channel, ref string reason )
		{
			reason = "still full";
			return !Refuse;
		}
	}

	static Queue AddQueue( NetSimulation sim ) => sim.As( sim.Host, () => new GameObject( true, "queue" ).Components.Create<Queue>() );

	static void LetIn( NetSimulation sim, Queue queue ) => sim.As( sim.Host, () => queue.Waiting[0].Turn.SetResult() );

	[TestMethod]
	public void WaitsUntilTheGameLetsThemIn()
	{
		using var sim = new NetSimulation();
		var playing = sim.Join();
		var queue = AddQueue( sim );

		var joiner = sim.AddClient();
		sim.RunSeconds( 1 );

		Assert.AreEqual( 1, queue.Waiting.Count );
		Assert.AreEqual( "You are number 1 in line", LoadingScreen.Title );
		Assert.AreEqual( "About 6 minutes", LoadingScreen.Subtitle );
		Assert.IsTrue( joiner.System.IsHeldByHost );
		Assert.IsTrue( LoadingScreen.IsWaiting );
		Assert.IsFalse( joiner.IsConnected );
		Assert.IsFalse( sim.As( sim.Host, () => Connection.All.Contains( queue.Waiting[0].Channel ) ), "Not a player yet" );

		// Longer than any time limit, and without getting anything of the game
		sim.ResetCounters();
		sim.RunSeconds( 300 );
		Assert.IsFalse( joiner.IsConnected );
		Assert.AreEqual( 1, queue.Waiting.Count );
		Assert.IsTrue( playing.IsConnected );

		sim.As( sim.Host, () => queue.Waiting[0].Channel.SetJoinStatus( "Your turn" ) );
		sim.RunSeconds( 0.5f );
		Assert.AreEqual( "Your turn", LoadingScreen.Title );

		LetIn( sim, queue );
		sim.RunSeconds( 2 );
		Assert.IsTrue( joiner.IsConnected, $"{joiner.Local.State}" );
		Assert.IsFalse( joiner.System.IsHeldByHost );
		Assert.IsFalse( LoadingScreen.IsWaiting );
		Assert.AreEqual( "", LoadingScreen.Subtitle );
	}

	[TestMethod]
	public void SeveralWaitAndComeInOneByOne()
	{
		using var sim = new NetSimulation();
		var queue = AddQueue( sim );
		var a = sim.AddClient();
		sim.RunSeconds( 1 );
		var b = sim.AddClient();
		sim.RunSeconds( 1 );
		Assert.AreEqual( 2, queue.Waiting.Count );

		LetIn( sim, queue );
		sim.RunSeconds( 2 );
		Assert.IsTrue( a.IsConnected );
		Assert.IsFalse( b.IsConnected );

		LetIn( sim, queue );
		sim.RunSeconds( 2 );
		Assert.IsTrue( b.IsConnected );
	}

	[TestMethod]
	public void LeavingWhileWaitingTellsTheGame()
	{
		using var sim = new NetSimulation();
		var queue = AddQueue( sim );
		sim.AddClient();
		sim.RunSeconds( 1 );

		sim.As( sim.Host, () => sim.Host.System.OnDisconnected( queue.Waiting[0].Channel ) );
		sim.RunSeconds( 1 );

		Assert.AreEqual( 1, queue.GaveUp );
		Assert.AreEqual( 0, queue.Waiting.Count );
	}

	[TestMethod]
	public void TheGameCanStillRefuseAfterwards()
	{
		using var sim = new NetSimulation();
		var queue = AddQueue( sim );
		queue.Refuse = true;
		var joiner = sim.AddClient();
		sim.RunSeconds( 1 );

		LetIn( sim, queue );
		sim.RunSeconds( 2 );
		Assert.IsFalse( joiner.IsConnected );
		Assert.IsTrue( sim.GameInstance.Disconnects.Any( x => x.Contains( "still full" ) ) );
	}

	/// <summary>
	/// A full server only turns them away if it's still full when the wait is over.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void FullServerIsCheckedAfterTheWait( bool stillFull )
	{
		using var sim = new NetSimulation();
		var queue = AddQueue( sim );
		var joiner = sim.AddClient();
		var hostSide = joiner.ToHost.Remote;
		hostSide.ServerFull = true;
		sim.RunSeconds( 5 );
		Assert.AreEqual( 1, queue.Waiting.Count );

		hostSide.ServerFull = stillFull;
		LetIn( sim, queue );
		sim.RunSeconds( 2 );
		Assert.AreEqual( !stillFull, joiner.IsConnected );
	}

	[TestMethod]
	public void AnErrorInTheGameDoesNotKeepThemOut()
	{
		using var sim = new NetSimulation();
		AddQueue( sim ).Throw = true;
		sim.Join();
	}

	/// <summary>
	/// Sending the same answer again doesn't get someone a second place.
	/// </summary>
	[TestMethod]
	public void AskingTwiceWaitsOnce()
	{
		using var sim = new NetSimulation();
		var queue = AddQueue( sim );
		var joiner = sim.AddClient();
		sim.RunSeconds( 1 );

		sim.As( joiner, () =>
		{
			var again = UserInfo.Local;
			again.HandshakeId = Connection.Local.HandshakeId;
			joiner.ToHost.SendMessage( again );
		} );
		sim.RunSeconds( 1 );

		Assert.AreEqual( 1, queue.Waiting.Count );
		LetIn( sim, queue );
		sim.RunSeconds( 2 );
		Assert.IsTrue( joiner.IsConnected );
	}

	/// <summary>
	/// Restarting the handshake asks the game again, the old wait is over.
	/// </summary>
	[TestMethod]
	public void StartingOverWaitsAgain()
	{
		using var sim = new NetSimulation();
		var queue = AddQueue( sim );
		var joiner = sim.AddClient();
		sim.RunSeconds( 1 );

		sim.As( joiner, () => joiner.System.RestartHandshake() );
		sim.RunSeconds( 1 );
		Assert.AreEqual( 1, queue.GaveUp );
		Assert.AreEqual( 1, queue.Waiting.Count );

		LetIn( sim, queue );
		sim.RunSeconds( 2 );
		Assert.IsTrue( joiner.IsConnected );
	}

	sealed class DestroyOtherOnConnecting : Component, Component.INetworkListener
	{
		public DestroyOtherOnConnecting Other;
		public int Calls;

		public Task OnConnecting( Connection channel, CancellationToken left )
		{
			Calls++;
			Other.Destroy();
			return Task.CompletedTask;
		}
	}

	/// <summary>
	/// A listener destroyed by an earlier OnConnecting listener is not called afterwards.
	/// </summary>
	[TestMethod]
	public void ListenerDestroyedByEarlierOnConnectingIsNotCalled()
	{
		using var sim = new NetSimulation();
		var (a, b) = sim.As( sim.Host, () =>
		{
			var first = new GameObject( true, "a" ).Components.Create<DestroyOtherOnConnecting>();
			var second = new GameObject( true, "b" ).Components.Create<DestroyOtherOnConnecting>();
			first.Other = second;
			second.Other = first;
			return (first, second);
		} );

		var joiner = sim.Join();
		Assert.IsTrue( joiner.IsConnected );
		Assert.AreEqual( 1, a.Calls + b.Calls );
		Assert.IsTrue( a.IsValid() != b.IsValid() );
	}

	/// <summary>
	/// Leaving a join while waiting clears the held and loading-screen waiting state even if the screen stays up.
	/// </summary>
	[TestMethod]
	public void DisconnectingWhileWaitingClearsWaitingState()
	{
		using var sim = new NetSimulation();
		var queue = AddQueue( sim );
		var joiner = sim.AddClient();
		sim.RunSeconds( 1 );

		Assert.IsTrue( joiner.System.IsHeldByHost );
		Assert.IsTrue( LoadingScreen.IsWaiting );

		sim.As( joiner, () => joiner.System.Disconnect() );
		Assert.IsFalse( joiner.System.IsHeldByHost );
		Assert.IsFalse( LoadingScreen.IsWaiting );
		Assert.AreEqual( "", LoadingScreen.Subtitle );

		LoadingScreen.IsWaiting = true;
		LoadingScreen.EndJoin();
		Assert.IsFalse( LoadingScreen.IsWaiting );
	}
}
