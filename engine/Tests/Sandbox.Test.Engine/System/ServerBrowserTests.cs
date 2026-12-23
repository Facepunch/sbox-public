using Sandbox.Network;
using System;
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
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, port, _ ) =>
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
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, _, _ ) => Task.FromResult<bool?>( address == 2 ), () => now );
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
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, _, _ ) =>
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
	public async Task MissingBothTagsAndTwoFailuresRequiredForExclusion()
	{
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, _, _ ) => Task.FromResult<bool?>( address != 1 ) );
		var ad = Server( 1, 0 ) with { Data = new() { ["protocol"] = "1134" } };
		var control = Server( 2, 0 ) with { Data = new() { ["revision"] = "" } };
		await checks.CheckAsync( [ad, control] );
		Assert.IsTrue( checks.Excluded( ad ) );
		Assert.IsFalse( checks.Excluded( control ) );
		Assert.IsFalse( checks.Excluded( ad with { QueryPort = 0 } ) );
		Assert.IsFalse( checks.Excluded( ad with { Data = null } ) );
		foreach ( var tag in new[] { "revision", "mapident" } )
		{
			var tagged = ad with { Data = new() { [tag] = "" } };
			Assert.IsTrue( checks.Failed( tagged ) );
			Assert.IsFalse( checks.Excluded( tagged ) );
		}
	}

	[TestMethod]
	public async Task QuickPlayChecksIncompleteServersWithoutOpeningBrowser()
	{
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, _, _ ) => Task.FromResult<bool?>( address != 1 ) );
		var ad = Server( 1, 100 ) with { MaxMembers = 128, Data = new() };
		var control = Server( 2, 4 ) with { Data = new() { ["revision"] = "1" } };
		var answered = Server( 3 ) with { Data = new() };
		var lobby = Server( 4 ) with { Data = new(), QueryPort = 0 };
		var found = new List<ulong>();
		await foreach ( var item in checks.QuickPlayCandidates( [ad, control, lobby, answered] ) )
			found.Add( item.LobbyId );
		CollectionAssert.AreEqual( new ulong[] { 2, 4, 3 }, found );
	}

	[TestMethod]
	public async Task LargeFloodDoesNotCrowdOutControlOrOrdinaryServers()
	{
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, _, _ ) => Task.FromResult<bool?>( address > 65 ) );
		var ads = Enumerable.Range( 1, 65 ).Select( i => Server( (uint)i ) with { Data = new() } ).ToArray();
		var regular = Enumerable.Range( 66, 4 ).Select( i => Server( (uint)i, 1 ) with { Data = new() { ["revision"] = "1" } } );
		var servers = ads.Concat( regular ).ToArray();
		await checks.CheckAsync( servers );
		Assert.IsTrue( ads.All( checks.Excluded ) );

		var found = new List<ulong>();
		await foreach ( var item in checks.QuickPlayCandidates( servers ) )
			found.Add( item.LobbyId );
		CollectionAssert.AreEqual( new ulong[] { 66, 67, 68, 69 }, found );
	}

	[TestMethod]
	public async Task IncompleteChecksHaveAFreshBudgetPerRefresh()
	{
		int calls = 0;
		var checks = new Sandbox.Services.ServerPlayerChecks( ( _, _, _ ) => { calls++; return Task.FromResult<bool?>( true ); } );
		var servers = Enumerable.Range( 1, 300 ).Select( i => Server( (uint)i ) with { Data = new() } ).ToArray();
		await checks.CheckAsync( servers );
		Assert.AreEqual( 128, calls );
		await checks.CheckAsync( servers );
		Assert.AreEqual( 256, calls );
	}

	[TestMethod]
	public async Task QuickPlayCanReachQueuedServersWhileBrowserIsSaturated()
	{
		using var snapshot = new System.Threading.CancellationTokenSource();
		var slow = new TaskCompletionSource<bool?>();
		var queried = new List<uint>();
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, _, _ ) =>
		{
			queried.Add( address );
			return address == 9 ? Task.FromResult<bool?>( true ) : slow.Task;
		} );
		var servers = Enumerable.Range( 1, 200 ).Select( i => Server( (uint)i ) with { Data = new() } ).ToArray();
		var browser = checks.CheckAsync( servers, ct: snapshot.Token );
		try
		{
			Assert.AreEqual( 8, queried.Count );
			await using var candidates = checks.QuickPlayCandidates( [servers[8]] ).GetAsyncEnumerator();
			Assert.IsTrue( await candidates.MoveNextAsync() );
			Assert.AreEqual( 9UL, candidates.Current.LobbyId );
		}
		finally
		{
			snapshot.Cancel();
			slow.SetResult( true );
			await browser;
		}
		Assert.AreEqual( 9, queried.Count );
	}

	[TestMethod]
	public async Task QuickPlayChecksQuietServersEarlyWithoutChangingJoinOrder()
	{
		var slow = new TaskCompletionSource<bool?>();
		bool quietStarted = false;
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, _, _ ) =>
		{
			if ( address != 5 ) return slow.Task;
			quietStarted = true;
			return Task.FromResult<bool?>( true );
		} );
		var servers = Enumerable.Range( 1, 5 ).Select( i => Server( (uint)i, i == 5 ? 2 : 40 ) with { Data = new() } );
		await using var candidates = checks.QuickPlayCandidates( servers ).GetAsyncEnumerator();
		var first = candidates.MoveNextAsync();
		bool checkedBeforeBusyReplies = quietStarted;
		slow.SetResult( true );

		Assert.IsTrue( await first );
		Assert.IsTrue( checkedBeforeBusyReplies );
		var found = new List<ulong> { candidates.Current.LobbyId };
		while ( await candidates.MoveNextAsync() ) found.Add( candidates.Current.LobbyId );
		CollectionAssert.AreEqual( new ulong[] { 1, 2, 3, 4, 5 }, found );
	}

	[TestMethod]
	public async Task LeavingQuickPlayStopsActiveAndQueuedChecks()
	{
		var slow = new TaskCompletionSource<bool?>();
		int calls = 0;
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, _, ct ) =>
		{
			System.Threading.Interlocked.Increment( ref calls );
			return address == 200 ? Task.FromResult<bool?>( true ) : slow.Task.WaitAsync( ct );
		} );
		var servers = Enumerable.Range( 1, 128 ).Select( i => Server( (uint)i ) with { Data = new() } );
		await using ( var first = checks.QuickPlayCandidates( servers.Prepend( Server( 150 ) ) ).GetAsyncEnumerator() )
		{
			Assert.IsTrue( await first.MoveNextAsync() );
			Assert.AreEqual( 150UL, first.Current.LobbyId );
			Assert.AreEqual( 4, calls );
		}

		await using var next = checks.QuickPlayCandidates( [Server( 200 ) with { Data = new() }] ).GetAsyncEnumerator();
		Assert.IsTrue( await next.MoveNextAsync() );
		Assert.AreEqual( 5, calls );
	}

	[TestMethod]
	public async Task BrowserRetriesWhenQuickPlayCancelsSharedQuery()
	{
		var slow = new TaskCompletionSource<bool?>();
		int calls = 0;
		var checks = new Sandbox.Services.ServerPlayerChecks( ( _, _, ct ) =>
			++calls == 1 ? slow.Task.WaitAsync( ct ) : Task.FromResult<bool?>( true ) );
		var server = Server( 1 ) with { Data = new() };
		Task browser;
		await using ( var first = checks.QuickPlayCandidates( [Server( 2 ), server] ).GetAsyncEnumerator() )
		{
			Assert.IsTrue( await first.MoveNextAsync() );
			browser = checks.CheckAsync( [server] );
			Assert.IsFalse( browser.IsCompleted );
			Assert.AreEqual( 1, calls );
		}

		await browser.WaitAsync( TimeSpan.FromSeconds( 5 ) );
		await using var next = checks.QuickPlayCandidates( [server] ).GetAsyncEnumerator();
		Assert.IsTrue( await next.MoveNextAsync() );
		Assert.AreEqual( 2, calls );
	}

	[TestMethod]
	public async Task SlowIncompleteListingsDoNotBlockOtherChecks()
	{
		var slow = new TaskCompletionSource<bool?>();
		bool reachedFourth = false;
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, _, _ ) =>
		{
			if ( address <= 64 ) return slow.Task;
			if ( address == 68 ) reachedFourth = true;
			return Task.FromResult<bool?>( address == 68 );
		} );
		var ads = Enumerable.Range( 1, 64 ).Select( i => Server( (uint)i ) with { Data = new() } );
		var tagged = Enumerable.Range( 65, 4 ).Select( i => Server( (uint)i, 1 ) with { Data = new() { ["revision"] = "1" } } );
		var pending = checks.CheckAsync( ads.Concat( tagged ) );
		Assert.IsTrue( reachedFourth );
		slow.SetResult( true );
		await pending;
		Assert.IsTrue( checks.Failed( Server( 65 ) ) );
	}

	[TestMethod]
	public async Task SlowServerDoesNotBlockLaterGroupsOrControlRechecks()
	{
		long now = 0;
		int controls = 0;
		var slow = new TaskCompletionSource<bool?>();
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, _, _ ) =>
		{
			if ( address == 1 ) return slow.Task;
			if ( address == 17 ) now = 61_000;
			if ( address == 100 ) controls++;
			return Task.FromResult<bool?>( address == 100 ? true : null );
		}, () => now );
		var ads = Enumerable.Range( 1, 33 ).Select( i => Server( (uint)i ) with { Data = new() } );
		var discovery = checks.CheckAsync( ads.Append( Server( 100 ) ) );
		try
		{
			Assert.IsFalse( discovery.IsCompleted );
			Assert.AreEqual( 2, controls );
		}
		finally
		{
			slow.SetResult( true );
			await discovery;
		}
	}

	[TestMethod]
	public async Task RecheckExpiredControlDuringSlowDiscovery()
	{
		long now = 0;
		int replies = 0;
		int attempts = 0;
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, _, _ ) =>
		{
			if ( address == 2 ) replies++;
			else if ( ++attempts == 2 ) now = 61_000;
			return Task.FromResult<bool?>( address == 2 );
		}, () => now );
		var ad = Server( 1 ) with { Data = new() };
		var control = Server( 2 ) with { Data = new() { ["revision"] = "1" } };
		await checks.CheckAsync( [ad, control] );
		Assert.AreEqual( 2, replies );
		Assert.IsTrue( checks.Excluded( ad ) );
	}

	[TestMethod]
	public async Task InconclusivePlayerQueryDoesNotHideOrAutoJoinIncompleteServer()
	{
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, _, _ ) => Task.FromResult<bool?>( address == 2 ? true : null ) );
		var unknown = Server( 1 ) with { Data = new() };
		var control = Server( 2 ) with { Data = new() { ["revision"] = "1" } };
		var found = new List<ulong>();
		await foreach ( var item in checks.QuickPlayCandidates( [unknown, control] ) )
			found.Add( item.LobbyId );
		CollectionAssert.AreEqual( new ulong[] { 2 }, found );
		Assert.IsFalse( checks.Excluded( unknown ) );
	}

	[TestMethod]
	public async Task QuickPlayRetainsPositiveReplyAcrossSlowJoin()
	{
		long now = 0;
		var checks = new Sandbox.Services.ServerPlayerChecks( ( _, _, _ ) => Task.FromResult<bool?>( true ), () => now );
		var answered = Server( 1 ) with { Data = new() };
		var ordinary = Server( 2 ) with { Data = new() { ["revision"] = "1" } };
		await checks.CheckAsync( [answered] );
		await using var candidates = checks.QuickPlayCandidates( [answered, ordinary] ).GetAsyncEnumerator();
		Assert.IsTrue( await candidates.MoveNextAsync() );
		Assert.AreEqual( ordinary.LobbyId, candidates.Current.LobbyId );
		now = 61_000;
		_ = checks.Revision;
		Assert.IsTrue( await candidates.MoveNextAsync() );
		Assert.AreEqual( answered.LobbyId, candidates.Current.LobbyId );
	}

	[TestMethod]
	public async Task QuickPlaySharesPendingBrowserChecksAndTriesOtherServersFirst()
	{
		var response = new TaskCompletionSource<bool?>();
		int calls = 0;
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, _, _ ) =>
		{
			if ( address == 2 ) return Task.FromResult<bool?>( true );
			calls++;
			return response.Task;
		} );
		var ad = Server( 1 ) with { Data = new() };
		var control = Server( 2 ) with { Data = new() { ["mapident"] = "" } };
		var pending = checks.CheckAsync( [ad, control] );
		await using var candidates = checks.QuickPlayCandidates( [ad, control] ).GetAsyncEnumerator();
		Assert.IsTrue( await candidates.MoveNextAsync() );
		Assert.AreEqual( control.LobbyId, candidates.Current.LobbyId );
		var next = candidates.MoveNextAsync();
		Assert.IsFalse( next.IsCompleted );
		response.SetResult( false );
		await pending;
		Assert.IsFalse( await next );
		Assert.AreEqual( 2, calls );
	}

	[TestMethod]
	public async Task NoPenaltyWhenAllPlayerQueriesFail()
	{
		var checks = new Sandbox.Services.ServerPlayerChecks( ( _, _, _ ) => Task.FromResult<bool?>( false ) );
		await checks.CheckAsync( [Server( 1 ), Server( 2 )] );
		Assert.IsFalse( checks.Failed( Server( 1 ) ) );
		Assert.AreEqual( 0, checks.Revision );
	}

	[TestMethod]
	public async Task EmptyServersCanAnswerWithAnEmptyList()
	{
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, _, _ ) => Task.FromResult<bool?>( address == 2 ) );
		var empty = Server( 2, 0 ) with { MaxMembers = 128 };
		var ad = Server( 1, 0 ) with { MaxMembers = 128 };
		await checks.CheckAsync( [ad, empty], includeEmpty: true );
		Assert.IsFalse( checks.Failed( empty ) );
		Assert.IsTrue( checks.Failed( ad ) );
	}

	[TestMethod]
	public async Task RefreshCanReachServersBeyondFirstBatchOfFailures()
	{
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, _, _ ) => Task.FromResult<bool?>( address == 65 ) );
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
		var checks = new Sandbox.Services.ServerPlayerChecks( ( _, _, _ ) => { calls++; return response.Task; } );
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
		var checks = new Sandbox.Services.ServerPlayerChecks( ( address, _, _ ) =>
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
