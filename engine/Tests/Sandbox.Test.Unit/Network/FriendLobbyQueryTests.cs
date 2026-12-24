using Sandbox.Engine;
using Sandbox.Network;
using System.Collections.Generic;

namespace NetworkTests;

[TestClass]
public class FriendLobbyQueryTests
{
	const ulong LobbyId = 109775240917155882;
	const ulong Host = 76561197960265770;
	const string PrivateGroup = "a91ab70c5d1945dc903197ecc1284675";

	[TestMethod]
	public void OnlyRequestLobbiesOutsideThePublicList()
	{
		var connect = $"+connect {LobbyId}";
		Assert.IsTrue( Networking.TryGetFriendLobbyId( connect, PrivateGroup, out var id ) );
		Assert.AreEqual( LobbyId, id );
		Assert.IsFalse( Networking.TryGetFriendLobbyId( connect, LobbyId.ToString(), out _ ) );
	}

	[DataTestMethod]
	[DataRow( null )]
	[DataRow( "109775240917155882" )]
	[DataRow( "+connect 109775240917155882 extra" )]
	[DataRow( "+connect 127.0.0.1:27015" )]
	[DataRow( "+connect 85568397215006762" )] // Dedicated server
	public void RejectInvalidOrNonLobbyPresence( string connect )
	{
		Assert.IsFalse( Networking.TryGetFriendLobbyId( connect, PrivateGroup, out _ ) );
	}

	static LobbyInformation Lobby() => new()
	{
		LobbyId = LobbyId,
		OwnerId = Host,
		Members = 1,
		MaxMembers = 4,
		Data = new()
		{
			["lobby_type"] = "scene",
			["access_level"] = "FriendsOnly",
			["protocol"] = Protocol.Network.ToString(),
			["hdn"] = "0",
			["game"] = "test.game",
			["mode"] = "teams"
		}
	};

	static List<LobbyInformation> Find( LobbyInformation lobby, Dictionary<string, string> filters = null, bool includeOutdated = false )
	{
		List<LobbyInformation> found = new();
		Networking.AddLobbyResult( found, Networking.CreateLobbyQuery( filters ?? new() ), lobby, includeOutdated, Host );
		return found;
	}

	[TestMethod]
	public void FriendsOnlyLobbyCanBeTheOnlyResult()
	{
		var lobby = Lobby();
		lobby.Data["name"] = "Friends";
		lobby.Data["map"] = "test.map";
		var found = Find( lobby, new() { ["game"] = "test.game", ["map"] = "test.map", ["mode"] = "TEAMS" } );

		Assert.AreEqual( 1, found.Count );
		Assert.AreEqual( LobbyId, found[0].LobbyId );
		Assert.AreEqual( Host, found[0].OwnerId );
		Assert.AreEqual( "Friends", found[0].Name );
		Assert.AreEqual( "test.game", found[0].Game );
		Assert.AreEqual( "test.map", found[0].Map );
		Assert.AreEqual( "teams", found[0].Get( "mode" ) );
	}

	[TestMethod]
	public void RequireOpenGameHostedByTheAdvertisingFriend()
	{
		var lobby = Lobby();
		lobby.OwnerId++;
		Assert.AreEqual( 0, Find( lobby ).Count );

		lobby = Lobby();
		lobby.Members = lobby.MaxMembers;
		Assert.AreEqual( 0, Find( lobby ).Count );

		lobby = Lobby();
		lobby.Data["lobby_type"] = "party";
		Assert.AreEqual( 0, Find( lobby ).Count );
	}

	[DataTestMethod]
	[DataRow( "Public" )]
	[DataRow( "Private" )]
	[DataRow( null )]
	public void RequireExplicitFriendsOnlyAccess( string access )
	{
		var lobby = Lobby();
		if ( access is null ) lobby.Data.Remove( "access_level" );
		else lobby.Data["access_level"] = access;

		Assert.AreEqual( 0, Find( lobby ).Count );
	}

	[TestMethod]
	public void ApplyGameAndCustomFiltersAndIgnoreNullValues()
	{
		Assert.AreEqual( 0, Find( Lobby(), new() { ["game"] = "other.game" } ).Count );
		Assert.AreEqual( 0, Find( Lobby(), new() { ["mode"] = "solo" } ).Count );
		Assert.AreEqual( 0, Find( Lobby(), new() { ["map"] = "test.map" } ).Count );
		Assert.AreEqual( 1, Find( Lobby(), new() { ["map"] = null } ).Count );
	}

	[TestMethod]
	public void HiddenLobbiesRequireOptIn()
	{
		var lobby = Lobby();
		lobby.Data["hdn"] = "1";
		Assert.AreEqual( 0, Find( lobby ).Count );
		Assert.AreEqual( 1, Find( lobby, new() { ["hidden"] = "true" } ).Count );
	}

	[TestMethod]
	public void UnsupportedProtocolsRequireOptIn()
	{
		var lobby = Lobby();
		lobby.Data["protocol"] = (Protocol.Network + 1).ToString();
		Assert.AreEqual( 0, Find( lobby ).Count );
		Assert.IsTrue( Find( lobby, includeOutdated: true )[0].IsOutdated );
	}
}
