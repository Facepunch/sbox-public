using Sandbox.Network;
using System.Collections.Generic;

namespace NetworkTests;

[TestClass, DoNotParallelize]
public class PendingConnectionsTests
{
	const string Player = "steamid:76561197960265770";

	static HSteamNetConnection Connection( uint id ) => new() { Id = id };

	[TestMethod]
	public void TryingAgainReplacesTheLastAttempt()
	{
		var pending = new PendingConnections();

		Assert.IsNull( pending.Add( Connection( 1 ), Player ) );
		Assert.IsNull( pending.Add( Connection( 2 ), "steamid:76561197960265771" ) );
		Assert.AreEqual( 1u, pending.Add( Connection( 3 ), Player )?.Id );
		Assert.AreEqual( 3u, pending.Add( Connection( 4 ), Player )?.Id );
		Assert.AreEqual( 2, pending.Count );

		Assert.IsFalse( pending.Connected( Connection( 1 ) ), "It was replaced" );
		Assert.IsTrue( pending.Connected( Connection( 4 ) ) );
	}

	[TestMethod]
	public void ReplacedAttemptEndingLateLeavesTheNewOneAlone()
	{
		var pending = new PendingConnections();
		pending.Add( Connection( 1 ), Player );
		pending.Add( Connection( 2 ), Player );

		pending.Failed( Connection( 1 ), "timed out" );

		Assert.AreEqual( 2u, pending.Add( Connection( 3 ), Player )?.Id );
	}

	[TestMethod]
	public void AConnectedPlayerIsNotReplaced()
	{
		var pending = new PendingConnections();
		pending.Add( Connection( 1 ), Player );
		Assert.IsTrue( pending.Connected( Connection( 1 ) ) );

		Assert.IsNull( pending.Add( Connection( 2 ), Player ) );
	}

	[TestMethod]
	[DataRow( "203.0.113.5" )]
	[DataRow( "2001:db8::1" )]
	[DataRow( "" )]
	[DataRow( null )]
	public void PlayersWhoShareAnAddressAreKept( string address )
	{
		var pending = new PendingConnections();

		Assert.IsNull( pending.Add( Connection( 1 ), address ) );
		Assert.IsNull( pending.Add( Connection( 2 ), address ) );
		Assert.IsTrue( pending.Connected( Connection( 1 ) ) );
		Assert.IsTrue( pending.Connected( Connection( 2 ) ) );
		Assert.AreEqual( 0, pending.Count );
	}

	[TestMethod]
	public void ManyFailuresAreOneWarning()
	{
		var warnings = new List<string>();
		void OnEmitted( LogEvent e )
		{
			if ( e.Message.Contains( "didn't finish connecting" ) ) warnings.Add( e.Message );
		}

		var wasEnabled = Sandbox.Diagnostics.Logging.Enabled;
		Sandbox.Diagnostics.Logging.Enabled = true;
		Sandbox.Diagnostics.Logging.OnEmitted += OnEmitted;
		try
		{
			var pending = new PendingConnections();
			for ( uint i = 1; i <= 10; i++ )
			{
				pending.Add( Connection( i ), "203.0.113.5" );
				pending.Failed( Connection( i ), "timed out" );
			}
		}
		finally
		{
			Sandbox.Diagnostics.Logging.OnEmitted -= OnEmitted;
			Sandbox.Diagnostics.Logging.Enabled = wasEnabled;
		}

		Assert.AreEqual( 1, warnings.Count );
		StringAssert.Contains( warnings[0], "203.0.113.5" );
		StringAssert.Contains( warnings[0], "timed out" );
	}

	[TestMethod]
	public void RetriesSpreadOutAndSlowDown()
	{
		for ( var i = 0; i < 100; i++ )
		{
			Assert.IsTrue( Networking.RetryDelay( 1 ) is >= 0.5 and < 1.5 );
			Assert.IsTrue( Networking.RetryDelay( 3 ) is >= 2 and < 6 );
			Assert.IsTrue( Networking.RetryDelay( 30 ) is >= 4 and < 12 );
		}

		Assert.IsTrue( Enumerable.Range( 0, 100 ).Select( _ => Networking.RetryDelay( 1 ) ).Distinct().Count() > 1 );
	}
}
