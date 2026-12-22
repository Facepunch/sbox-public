using NativeEngine;
using System.Threading;

namespace Sandbox.Network;

/// <summary>
/// A direct connection to a peer in a lobby.
/// </summary>
internal unsafe class SteamLobbyConnection : Connection, IValid
{
	private readonly SteamLobbySocket Lobby;
	internal Sandbox.SteamApi.Result? LastSendError { get; set; }
	internal SteamSessionStatus? SessionFailure { get; set; }
	internal volatile bool ClosedWithLobby;
	volatile bool _disposed;
	public Friend Friend { get; private set; }
	public bool IsValid => !_disposed;

	public SteamLobbyConnection( SteamLobbySocket lobby, Friend steamId )
	{
		Lobby = lobby;
		Friend = steamId;
		CloseDirectRoute();
	}

	public void Dispose()
	{
		Close( 0, "Left lobby" );
		State = ChannelState.Unconnected;
	}

	private RealTimeUntil timeUntilFetchStats;
	private ConnectionStats cachedStats;
	private volatile bool statsWanted;

	public override ConnectionStats Stats
	{
		get
		{
			statsWanted = true;

			if ( !timeUntilFetchStats )
				return cachedStats;

			lock ( sessionLock ) cachedStats = sessionStats.ForConnection( DisplayName );

			timeUntilFetchStats = 0.5f;
			return cachedStats;
		}
	}

	internal override string RelayRoute => DescribeRelayRoute( SteamNative.NetworkingMessages.GetRelayPOP( Friend.Id, out var remote ), remote );

	internal override void InternalSend( NetPacket packet, NetFlags flags )
	{
		Lobby.SendMessage( this, packet, flags );
	}

	internal override void InternalRecv( NetworkSystem.MessageHandler handler )
	{
	}

	internal override void InternalClose( int closeCode, string closeReason )
	{
		if ( _disposed ) return;
		_disposed = true;
		Lobby.CloseChannel( this );
	}

	internal void UpdateFromInfo( ConnectionInfo info )
	{
		Id = info.ConnectionId;
	}

	readonly Lock sessionLock = new();
	SteamSessionStatus sessionStatus;
	SteamConnectionStats sessionStats;
	int sessionVersion;

	internal SteamSessionStatus SessionStatus
	{
		get { lock ( sessionLock ) return sessionStatus; }
	}

	internal void PollSession( bool readStatus )
	{
		if ( _disposed ) return;

		if ( statsWanted )
		{
			statsWanted = false;
			var stats = SteamNative.NetworkingMessages.GetConnectionStats( Friend.Id );
			lock ( sessionLock ) sessionStats = stats;
		}

		if ( !readStatus ) return;

		int version;
		lock ( sessionLock ) version = sessionVersion;

		var status = SteamSessionStatus.Read( Friend.Id );
		lock ( sessionLock )
		{
			if ( version == sessionVersion ) sessionStatus = status;
		}
	}

	/// <summary>
	/// Steam couldn't keep or set up a session with this peer, which happens between some pairs of peers.
	/// </summary>
	internal void OnSessionFailed( SteamSessionStatus failure )
	{
		SessionFailure = failure;
		lock ( sessionLock )
		{
			sessionStatus = failure;
			sessionVersion++;
		}
		CloseDirectRoute();
		if ( !IsHost && System is { IsHost: false } )
			BackOffDirectProbe( RealTime.GlobalNow );
	}

	internal bool HasHostFallback => RoutesThroughHost && System.HostConnection is { IsActive: true };

	const int DirectProbeInterval = 5;
	int probeDelay;
	double nextProbe;

	internal void BackOffDirectProbe( double now )
	{
		probeDelay = Math.Clamp( probeDelay * 2, DirectProbeInterval, 60 );
		nextProbe = now + probeDelay;
	}

	internal bool TryStartDirectProbe( double now )
	{
		// A peer promoted to host shouldn't inherit its old retry delay.
		if ( IsHost && probeDelay > 0 )
		{
			probeDelay = 0;
			nextProbe = 0;
		}

		if ( now < nextProbe )
			return false;

		nextProbe = now + DirectProbeInterval;
		return true;
	}

	/// <summary>
	/// Clients only talk to each other directly once Steam has a session up. Until then Steam would queue everything
	/// as reliable, and drop it all if the session fails, so it goes through the host instead.
	/// </summary>
	internal override void Tick( NetworkSystem parent )
	{
		if ( _disposed || parent.IsHost )
			return;

		var state = SessionStatus.State;

		if ( state == Sandbox.SteamApi.ConnectionState.Connected )
		{
			probeDelay = 0;
			nextProbe = 0;
			OpenDirectRoute();
			return;
		}

		CloseDirectRoute();

		if ( state is Sandbox.SteamApi.ConnectionState.Connecting or Sandbox.SteamApi.ConnectionState.FindingRoute )
			return;

		if ( !TryStartDirectProbe( RealTime.GlobalNow ) )
			return;

		// Empty, so receivers drop it. It only gets Steam to set up a session.
		var probe = NetPacket.Rent( 0 );
		InternalSend( probe, NetFlags.Unreliable );
		probe.Release();
	}
}
