using Sandbox.Network;
using System.Collections.Generic;

namespace SystemTests;

[TestClass]
public class ServerBrowserTests
{
	[TestMethod]
	[DataRow( 32, 64, 0, 32, 64 )]
	[DataRow( 32, 64, 28, 4, 36 )]
	[DataRow( 32, 64, 32, 0, 32 )]
	[DataRow( 4, 64, 8, 0, 60 )]
	public void SteamCountsExcludeDeclaredBots( int players, int slots, int bots, int humans, int availableSlots )
	{
		var json = $$"""{"Players":{{players}},"MaxPlayers":{{slots}},"BotPlayers":{{bots}},"Tags":[]}""";
		var entry = Sandbox.Services.ServerList.ParseResponse( json, out _ );
		Assert.AreEqual( humans, entry.Players );
		Assert.AreEqual( availableSlots, entry.MaxPlayers );
	}

	static LobbyInformation Server( uint id, int players = 40 ) => new()
	{
		LobbyId = id,
		QueryAddress = id,
		QueryPort = 27015,
		Members = players,
		MaxMembers = 64
	};

	[TestMethod]
	[DataRow( true, true, false, 1 )]
	[DataRow( null, false, false, 1 )]
	[DataRow( false, true, false, 2 )]
	[DataRow( false, null, false, 2 )]
	[DataRow( false, false, true, 2 )]
	public async Task OnlyTwoExplicitFailuresLowerRank( bool? first, bool? second, bool failed, int calls )
	{
		int attempts = 0;
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, port ) =>
			Task.FromResult<bool?>( address == 2 ? true : ++attempts == 1 ? first : second ) );
		var server = Server( 1 );
		var control = Server( 2, 4 );
		await checks.CheckAsync( [server, control, server] );
		Assert.AreEqual( calls, attempts );
		Assert.AreEqual( failed, checks.Failed( server ) );
		Assert.AreEqual( failed ? 1 : 0, checks.Revision );
		Assert.IsFalse( checks.Failed( control ) );
		Assert.IsFalse( checks.Failed( server with { LobbyId = 3 } ) );
		Assert.IsFalse( checks.Failed( server with { QueryPort = 27016 } ) );
	}

	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public async Task RankingExpiresWithoutAnotherRefresh( bool controlFirst )
	{
		long now = 0;
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, _ ) => Task.FromResult<bool?>( address == 2 ), () => now );
		var server = Server( 1 );
		var control = Server( 2 );
		await checks.CheckAsync( [controlFirst ? control : server] );
		Assert.AreEqual( 0, checks.Revision );
		now = 5_000;
		await checks.CheckAsync( [controlFirst ? server : control] );
		now = 59_999;
		Assert.IsTrue( checks.Failed( server ) );
		Assert.AreEqual( 1, checks.Revision );

		now = 60_000;
		Assert.AreEqual( 2, checks.Revision );
		Assert.IsFalse( checks.Failed( server ) );
		now = 65_000;
		Assert.AreEqual( 2, checks.Revision );
	}

	[TestMethod]
	public async Task SlowServerDoesNotDelayCompletedChecks()
	{
		var slow = new TaskCompletionSource<bool?>();
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, _ ) =>
			address == 3 ? slow.Task : Task.FromResult<bool?>( address == 2 ) );
		await checks.CheckAsync( [Server( 1 )] );
		Assert.IsFalse( checks.Failed( Server( 1 ) ) );

		var pending = checks.CheckAsync( [Server( 2 ), Server( 3 )] );
		try
		{
			Assert.IsFalse( pending.IsCompleted );
			Assert.IsTrue( checks.Failed( Server( 1 ) ) );
			Assert.AreEqual( 1, checks.Revision );
		}
		finally
		{
			slow.SetResult( true );
			await pending;
		}
	}

	[TestMethod]
	public async Task NoPenaltyWhenAllPlayerQueriesFail()
	{
		var checks = new Sandbox.Services.ServerPlayerChecks( ( _, _ ) => Task.FromResult<bool?>( false ) );
		await checks.CheckAsync( [Server( 1 ), Server( 2 )] );
		Assert.IsFalse( checks.Failed( Server( 1 ) ) );
		Assert.AreEqual( 0, checks.Revision );
	}

	[TestMethod]
	public async Task EmptyServersCanAnswerWithAnEmptyList()
	{
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, _ ) => Task.FromResult<bool?>( address == 2 ) );
		var empty = Server( 2, 0 ) with { MaxMembers = 128 };
		var ad = Server( 1, 0 ) with { MaxMembers = 128 };
		await checks.CheckAsync( [ad, empty], includeEmpty: true );
		Assert.IsFalse( checks.Failed( empty ) );
		Assert.IsTrue( checks.Failed( ad ) );
	}

	[TestMethod]
	public async Task RefreshCanReachServersBeyondFirstBatchOfFailures()
	{
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, _ ) => Task.FromResult<bool?>( address == 65 ) );
		var servers = Enumerable.Range( 1, 65 ).Select( i => Server( (uint)i ) );
		await checks.CheckAsync( servers );
		Assert.IsFalse( checks.Failed( Server( 1 ) ) );
		await checks.CheckAsync( servers );
		Assert.IsTrue( checks.Failed( Server( 1 ) ) );
		Assert.IsFalse( checks.Failed( Server( 65 ) ) );
	}

	[TestMethod]
	public async Task SkipEmptyServersLobbiesAndPendingOrCachedQueries()
	{
		int calls = 0;
		var response = new TaskCompletionSource<bool?>();
		var checks = new Sandbox.Services.ServerPlayerChecks( ( _, _ ) => { calls++; return response.Task; } );
		LobbyInformation[] servers = [Server( 1 ), Server( 2, 0 ), Server( 3 ) with { QueryPort = 0 }, Server( 0 )];
		var pending = checks.CheckAsync( servers );
		await checks.CheckAsync( servers );
		Assert.AreEqual( 1, calls );
		response.SetResult( true );
		await pending;
		await checks.CheckAsync( servers );
		Assert.AreEqual( 1, calls );
	}

	[TestMethod]
	public async Task LimitWorkAndCheckBusiestServersFirst()
	{
		var queried = new List<uint>();
		var response = new TaskCompletionSource<bool?>();
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, _ ) =>
		{
			lock ( queried ) queried.Add( address );
			return response.Task;
		} );
		var servers = Enumerable.Range( 1, 100 ).Select( i => Server( (uint)i, i ) );
		var pending = checks.CheckAsync( servers );
		Assert.AreEqual( 8, queried.Count );
		Assert.AreEqual( 100u, queried[0] );
		response.SetResult( true );
		await pending;
		Assert.AreEqual( 64, queried.Count );
		Assert.AreEqual( 37u, queried.Min() );
	}
}
