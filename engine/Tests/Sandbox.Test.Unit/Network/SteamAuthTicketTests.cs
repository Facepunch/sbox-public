using Sandbox.Network;
using System;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace NetworkTests;

[TestClass]
public class SteamAuthTicketTests
{
	const ulong DialedServer = 90071992547409920;

	[TestMethod]
	public void TicketIsRequestedForTheSteamIdWeDialed()
	{
		var connection = Dialed<SteamNetwork.IdConnection>( "ConnectedSteamId", DialedServer );

		Assert.AreEqual( DialedServer, connection.AuthTicketTarget );
	}

	static T Dialed<T>( string property, object value ) where T : SteamNetwork.AuthenticatedConnection
	{
		// Skip the constructor so no transport is started
		var connection = (T)RuntimeHelpers.GetUninitializedObject( typeof( T ) );
		GC.SuppressFinalize( connection );

		typeof( T ).GetProperty( property, BindingFlags.Instance | BindingFlags.NonPublic ).SetValue( connection, value );
		return connection;
	}
}
