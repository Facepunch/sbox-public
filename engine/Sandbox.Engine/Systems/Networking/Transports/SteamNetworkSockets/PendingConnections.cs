namespace Sandbox.Network;

/// <summary>
/// Connections a socket has accepted that Steam is still finding a route for. We answer each one until it connects or
/// times out, whether or not anyone's still there.
/// </summary>
internal class PendingConnections
{
	readonly Dictionary<HSteamNetConnection, (string Address, double Started)> connections = new();
	readonly Dictionary<string, HSteamNetConnection> newest = new();

	RealTimeUntil nextWarning;
	int unreported;

	internal int Count => connections.Count;

	/// <summary>
	/// Returns the connection this one replaces, for the caller to close. Someone who tries again has given up on their
	/// last attempt. Only a Steam identity is one player, any number of them can share an IP.
	/// </summary>
	internal HSteamNetConnection? Add( HSteamNetConnection connection, string address )
	{
		connections[connection] = (address, RealTime.NowDouble);

		if ( address?.StartsWith( "steamid:", StringComparison.Ordinal ) != true )
			return null;

		var replaces = newest.TryGetValue( address, out var previous );
		if ( replaces ) Failed( previous, "they tried again" );

		newest[address] = connection;
		return replaces ? previous : null;
	}

	/// <summary>
	/// False if it isn't one of ours, or has been replaced.
	/// </summary>
	internal bool Connected( HSteamNetConnection connection ) => Remove( connection, out _ );

	/// <summary>
	/// It's over and never connected. Says so, though not for each one when there are a lot.
	/// </summary>
	internal void Failed( HSteamNetConnection connection, string why )
	{
		if ( !Remove( connection, out var attempt ) ) return;

		if ( !nextWarning )
		{
			unreported++;
			return;
		}

		var more = unreported > 0 ? $" ({unreported} more since the last warning)" : "";
		Log.Warning( $"{attempt.Address} didn't finish connecting after {RealTime.NowDouble - attempt.Started:0.0}s: {why}{more}" );

		nextWarning = 5;
		unreported = 0;
	}

	bool Remove( HSteamNetConnection connection, out (string Address, double Started) attempt )
	{
		if ( !connections.Remove( connection, out attempt ) ) return false;

		if ( attempt.Address is not null && newest.TryGetValue( attempt.Address, out var current ) && current.Id == connection.Id )
			newest.Remove( attempt.Address );

		return true;
	}
}
