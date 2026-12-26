using Sandbox.Network;

namespace NetworkTests;

[TestClass]
public class SteamSendRateRefreshTests
{
	[TestMethod]
	public void SendRateRefreshRunsPeriodicallyAndOnSdrConVarChange()
	{
		const int direct = 5120 * 1024;
		const int sdr = 1024 * 1024;
		var prevDirect = 0;
		var prevSdr = 0;
		var nextRefresh = 0.0;

		// Initial force runs immediately (InitHandle).
		Assert.IsTrue( SteamNetwork.Connection.ShouldRefreshSendRate( 10.0, direct, sdr, ref prevDirect, ref prevSdr, ref nextRefresh, force: true ) );

		// Within the refresh interval with unchanged rates, skip redundant native calls.
		Assert.IsFalse( SteamNetwork.Connection.ShouldRefreshSendRate( 10.2, direct, sdr, ref prevDirect, ref prevSdr, ref nextRefresh, force: false ) );

		// SDR ConVar change takes effect immediately even within the refresh window.
		Assert.IsTrue( SteamNetwork.Connection.ShouldRefreshSendRate( 10.25, direct, 512 * 1024, ref prevDirect, ref prevSdr, ref nextRefresh, force: false ) );
		Assert.IsFalse( SteamNetwork.Connection.ShouldRefreshSendRate( 10.5, direct, 512 * 1024, ref prevDirect, ref prevSdr, ref nextRefresh, force: false ) );

		// Once the interval elapses, periodic Tick refreshes even when ConVars are unchanged (catches SDR route changes).
		Assert.IsTrue( SteamNetwork.Connection.ShouldRefreshSendRate( 10.75, direct, 512 * 1024, ref prevDirect, ref prevSdr, ref nextRefresh, force: false ) );
	}

	[TestMethod]
	public void SendRateRefreshTriggersImmediatelyOnDirectConVarChange()
	{
		const int sdr = 1024 * 1024;
		var prevDirect = 0;
		var prevSdr = 0;
		var nextRefresh = 0.0;

		Assert.IsTrue( SteamNetwork.Connection.ShouldRefreshSendRate( 1.0, 5120 * 1024, sdr, ref prevDirect, ref prevSdr, ref nextRefresh, force: true ) );
		Assert.IsFalse( SteamNetwork.Connection.ShouldRefreshSendRate( 1.1, 5120 * 1024, sdr, ref prevDirect, ref prevSdr, ref nextRefresh, force: false ) );

		// Direct send rate ConVar change bypasses the throttle window immediately.
		Assert.IsTrue( SteamNetwork.Connection.ShouldRefreshSendRate( 1.2, 2048 * 1024, sdr, ref prevDirect, ref prevSdr, ref nextRefresh, force: false ) );
		Assert.AreEqual( 2048 * 1024, prevDirect );
		Assert.AreEqual( 1.2 + SteamNetwork.Connection.SendRateRefreshInterval, nextRefresh, 1e-6 );
	}

	[TestMethod]
	public void SendRateRefreshForceBypassesCooldownWindow()
	{
		const int direct = 5120 * 1024;
		const int sdr = 1024 * 1024;
		var prevDirect = 0;
		var prevSdr = 0;
		var nextRefresh = 0.0;

		Assert.IsTrue( SteamNetwork.Connection.ShouldRefreshSendRate( 5.0, direct, sdr, ref prevDirect, ref prevSdr, ref nextRefresh, force: true ) );
		Assert.IsFalse( SteamNetwork.Connection.ShouldRefreshSendRate( 5.1, direct, sdr, ref prevDirect, ref prevSdr, ref nextRefresh, force: false ) );

		// Explicit force (e.g. handle re-initialization) refreshes even within the cooldown window.
		Assert.IsTrue( SteamNetwork.Connection.ShouldRefreshSendRate( 5.2, direct, sdr, ref prevDirect, ref prevSdr, ref nextRefresh, force: true ) );
		Assert.AreEqual( 5.2 + SteamNetwork.Connection.SendRateRefreshInterval, nextRefresh, 1e-6 );
	}
}
