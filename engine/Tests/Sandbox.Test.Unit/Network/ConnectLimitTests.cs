using Sandbox.Network;

namespace NetworkTests;

[TestClass, DoNotParallelize]
public class ConnectLimitTests
{
	[TestInitialize]
	public void StopTheClock() => RealTime.SimulatedNow = 1000 + System.Threading.Interlocked.Add( ref _started, 1000 );

	[TestCleanup]
	public void RestoreTheClock() => RealTime.SimulatedNow = null;

	// The tries of an earlier test have run out by the next
	static int _started;

	static int Accepted( string address, int tries ) => Enumerable.Range( 0, tries ).Count( _ => ConnectLimit.Take( address ) );

	[TestMethod]
	[DataRow( "203.0.113.5" )]
	[DataRow( "steamid:76561197960265770" )]
	public void OneAddressCanOnlyTrySoOften( string address )
	{
		Assert.AreEqual( 30, Accepted( address, 100 ) );
		Assert.AreEqual( 1, Accepted( "203.0.113.6", 1 ) );

		RealTime.SimulatedNow += 3;
		Assert.AreEqual( 6, Accepted( address, 100 ) );
	}

	[TestMethod]
	[DataRow( null )]
	[DataRow( "" )]
	[DataRow( "127.0.0.1" )]
	[DataRow( "192.168.1.20" )]
	[DataRow( "172.17.0.1" )]
	[DataRow( "::1" )]
	public void EveryoneCanComeThroughAProxyOnOurOwnNetwork( string address )
	{
		Assert.AreEqual( 100, Accepted( address, 100 ) );
	}

	[TestMethod]
	public void AddressesOfOneCustomerCountTogether()
	{
		Assert.AreEqual( 30, Enumerable.Range( 1, 100 ).Count( x => ConnectLimit.Take( $"2001:db8:0:1::{x:x}" ) ) );
		Assert.AreEqual( 1, Accepted( "2001:db8:0:2::1", 1 ) );
	}

	[TestMethod]
	public void CanBeTurnedOff()
	{
		var rate = ConnectLimit.PerSecond;
		try
		{
			ConnectLimit.PerSecond = 0;
			Assert.AreEqual( 100, Accepted( "203.0.113.7", 100 ) );
		}
		finally { ConnectLimit.PerSecond = rate; }
	}
}
