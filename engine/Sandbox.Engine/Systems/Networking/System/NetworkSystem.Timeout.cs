using Sandbox.SteamApi;

namespace Sandbox.Network;

internal partial class NetworkSystem
{
	bool _timedOut;

	/// <summary>
	/// Time since the host last sent us anything, while we're a client in the game.
	/// </summary>
	internal RealTimeSince? LastRecievedFromHost
	{
		get
		{
			if ( IsHost || IsDisconnected || HostConnection is null || Connection.Local.IsConnecting )
				return null;

			if ( _migrationPhase != MigrationPhase.None || _hostLost || _pendingHostId != Guid.Empty )
				return null;

			return HostConnection.LastPacketReceived;
		}
	}

	/// <summary>
	/// Seconds until the connection to the host times out, or null when we're not timing out.
	/// </summary>
	internal double? TimeoutCountdown => LastRecievedFromHost is { } since
		? Math.Max( 0, Networking.HostTimeout - (double)since )
		: null;

	[ConVar( "net_join_timeout", ConVarFlags.Protected, Min = 0, Help = "How long someone who's loading in can go without answering before they lose their place, in seconds. 0 = forever." )]
	internal static int JoinTimeout { get; set; } = 300;

	readonly List<Connection> _stalled = new();

	/// <summary>
	/// Someone loading in has a player's place, and their game answers our heartbeats however long that takes. One that
	/// stops has frozen, or never meant to play. Once a second, so a freeze of ours counts as one second of silence.
	/// </summary>
	internal void DropStalledJoins()
	{
		if ( !IsHost ) return;

		foreach ( var c in _connections )
		{
			var waiting = !c.HeardFrom && c.State is >= Connection.ChannelState.Welcome and < Connection.ChannelState.Connected;
			c.SilentSeconds = waiting ? c.SilentSeconds + 1 : 0;
			c.HeardFrom = false;

			if ( JoinTimeout > 0 && c.SilentSeconds >= JoinTimeout )
				_stalled.Add( c );
		}

		foreach ( var c in _stalled )
			c.Refuse( $"No answer for {c.SilentSeconds} seconds while joining" );

		_stalled.Clear();
	}

	void TickHostTimeout()
	{
		if ( _timedOut || TimeoutCountdown is not <= 0 )
			return;

		_timedOut = true;
		OnServerDisconnection( (int)NetConnectionEnd.Misc_Timeout, "Lost connection to server" );
	}
}
