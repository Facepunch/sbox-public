using System;
using System.Threading.Tasks;
using Sandbox;
using Sandbox.Engine;
using Sandbox.Network;

namespace NetworkTests;

[TestClass]
public class GameNetworkSystemCompatibilityTest
{
	[DataTestMethod]
	[DataRow( -1, 0 )]
	[DataRow( 1, 0 )]
	[DataRow( 1, -1 )]
	[DataRow( -1, 1 )]
	[DataRow( 0, 1 )]
	public void RetailLobbyCompatibilityUsesOnlyNetworkProtocol( int apiOffset, int protocolOffset )
	{
		var lobby = new LobbyInformation
		{
			Data = new()
			{
				["api"] = (Protocol.Api + apiOffset).ToString(),
				["protocol"] = (Protocol.Network + protocolOffset).ToString()
			}
		};

		Assert.AreEqual( Protocol.Api + apiOffset, lobby.ApiVersion );
		Assert.AreEqual( protocolOffset != 0, lobby.IsOutdated );
		Assert.AreEqual( protocolOffset > 0, lobby.IsNewerVersion );
	}

	[DataTestMethod]
	[DataRow( 0, 0, false, false )]
	[DataRow( -1, 0, true, false )]
	[DataRow( 1, 0, true, true )]
	[DataRow( 0, -1, true, false )]
	[DataRow( 0, 1, true, true )]
	public void DeveloperLobbyCompatibilityChecksApiAndNetworkProtocol( int apiOffset, int protocolOffset, bool expectedOutdated, bool expectedNewer )
	{
		var lobby = new LobbyInformation
		{
			Data = new()
			{
				["dev"] = "1",
				["api"] = (Protocol.Api + apiOffset).ToString(),
				["protocol"] = (Protocol.Network + protocolOffset).ToString()
			}
		};

		Assert.AreEqual( expectedOutdated, lobby.IsOutdated );
		Assert.AreEqual( expectedNewer, lobby.IsNewerVersion );
	}

	[TestMethod]
	public void UnknownProtocolDefersToHandshakeForRetailButChecksDevApi()
	{
		var retail = new LobbyInformation { Data = new() { ["api"] = (Protocol.Api + 1).ToString() } };
		Assert.IsFalse( retail.IsOutdated );
		Assert.IsFalse( retail.IsNewerVersion );

		retail.Data["protocol"] = "unknown";
		Assert.IsFalse( retail.IsOutdated );
		Assert.IsFalse( retail.IsNewerVersion );

		var dev = new LobbyInformation { Data = new() { ["dev"] = "1", ["api"] = (Protocol.Api + 1).ToString() } };
		Assert.IsTrue( dev.IsOutdated );
		Assert.IsTrue( dev.IsNewerVersion );
	}

	[TestMethod]
	public async Task SnapshotCallbacksDispatchToLegacyOverrides()
	{
		using var system = new LegacyNetworkSystem();
		var previousHost = new MockConnection( Guid.NewGuid() );
		var newHost = new MockConnection( Guid.NewGuid() );

		await system.BecomeHostAsync( previousHost, SnapshotMsg.Create() );
		Assert.AreEqual( 1, system.BecameHostCalls );
		Assert.AreSame( previousHost, system.PreviousHost );

		await system.ResyncFromHostAsync( previousHost, newHost, SnapshotMsg.Create() );
		Assert.AreEqual( 1, system.HostChangedCalls );
		Assert.AreSame( previousHost, system.PreviousHost );
		Assert.AreSame( newHost, system.NewHost );
	}

	sealed class LegacyNetworkSystem : GameNetworkSystem
	{
		public int BecameHostCalls;
		public int HostChangedCalls;
		public Connection PreviousHost;
		public Connection NewHost;

		public override void OnBecameHost( Connection previousHost )
		{
			BecameHostCalls++;
			PreviousHost = previousHost;
		}

		public override void OnHostChanged( Connection previousHost, Connection newHost )
		{
			HostChangedCalls++;
			PreviousHost = previousHost;
			NewHost = newHost;
		}
	}
}
