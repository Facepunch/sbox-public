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
	[DataRow( 1, -2 )]
	[DataRow( -1, 1 )]
	[DataRow( 0, 1 )]
	public void LobbyCompatibilityUsesOnlyNetworkProtocol( int apiOffset, int protocolOffset )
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

	[TestMethod]
	[DataRow( "1132" )]
	[DataRow( "1134" )]
	public void ReleasedServerIsJoinableAcrossApiVersions( string protocol )
	{
		var lobby = new LobbyInformation { Data = new() { ["api"] = "39", ["protocol"] = protocol } };
		Assert.IsFalse( lobby.IsOutdated );
		Assert.IsFalse( lobby.IsNewerVersion );
	}

	[TestMethod]
	public void UnknownProtocolDefersToHandshakeEvenWithNewerApi()
	{
		var lobby = new LobbyInformation { Data = new() { ["api"] = (Protocol.Api + 1).ToString() } };
		Assert.IsFalse( lobby.IsOutdated );
		Assert.IsFalse( lobby.IsNewerVersion );

		lobby.Data["protocol"] = "unknown";
		Assert.IsFalse( lobby.IsOutdated );
		Assert.IsFalse( lobby.IsNewerVersion );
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
