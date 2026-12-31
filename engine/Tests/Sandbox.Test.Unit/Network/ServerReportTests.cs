using System.Text.Json;

namespace NetworkTests;

[TestClass]
public class ServerReportTests
{
	// One of each kind of Steam ID, by its account type
	const ulong WithToken = 85568392937134436;
	const ulong NoToken = 90300423135554577;
	const ulong Lobby = 109775240917155882;
	const ulong Player = 76561197960265770;

	static JsonElement? Report( ulong steamId, string address, string name )
	{
		var server = Analytics.DescribeServer( steamId, address, name );
		return server is null ? null : JsonSerializer.SerializeToElement( server );
	}

	[DataTestMethod]
	[DataRow( WithToken )]
	[DataRow( NoToken )]
	public void ReportsTheServerJoinedBySteamId( ulong steamId )
	{
		var server = Report( steamId, null, "A server" ).Value;

		// A string, as the ID is too big for a double
		Assert.AreEqual( steamId.ToString(), server.GetProperty( "id" ).GetString() );
		Assert.AreEqual( "A server", server.GetProperty( "name" ).GetString() );
		Assert.AreEqual( JsonValueKind.Null, server.GetProperty( "address" ).ValueKind );
	}

	[TestMethod]
	public void ReportsTheAddressWhenJoinedByIt()
	{
		var server = Report( WithToken, "192.0.2.1:27015", "A server" ).Value;

		Assert.AreEqual( WithToken.ToString(), server.GetProperty( "id" ).GetString() );
		Assert.AreEqual( "192.0.2.1:27015", server.GetProperty( "address" ).GetString() );
	}

	[TestMethod]
	[DataRow( "127.0.0.1:27015" )]
	[DataRow( "192.168.1.20:27015" )]
	[DataRow( "[::1]:27015" )]
	public void DoesNotReportAServerOnTheirOwnNetwork( string address )
	{
		Assert.IsNull( Report( WithToken, address, "A server" ) );
	}

	[TestMethod]
	public void NeverReportsAPlayerAsTheServer()
	{
		Assert.IsNull( Report( Player, null, "Someone's game" ) );
		Assert.IsNull( Report( Lobby, null, "Someone's game" ) );

		// A server can claim any ID when it's joined by address
		var server = Report( Player, "192.0.2.1:27015", "A server" ).Value;
		Assert.AreEqual( JsonValueKind.Null, server.GetProperty( "id" ).ValueKind );
		Assert.AreEqual( "192.0.2.1:27015", server.GetProperty( "address" ).GetString() );
	}

	[TestMethod]
	public void CutsLongServerNames()
	{
		Assert.AreEqual( 64, Report( WithToken, null, new string( 'a', 100_000 ) ).Value.GetProperty( "name" ).GetString().Length );
		Assert.AreEqual( JsonValueKind.Null, Report( WithToken, null, null ).Value.GetProperty( "name" ).ValueKind );
	}
}
