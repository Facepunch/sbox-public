namespace Sandbox.Network;

/// <summary>
/// A joiner's snapshot is taken once every other peer has seen them joining. Peers only send to the joiner once they
/// have, and through the host until it's in, so the host passes on what they send in the order it handles it: before
/// the snapshot what's in it, after it the rest. Unless a peer doesn't answer in time, see <see cref="JoinBarrierTimeout"/>.
/// </summary>
internal partial class NetworkSystem
{
	sealed class JoinBarrier
	{
		public Connection Joiner;
		public Guid HandshakeId;
		public ulong SceneBaseline;
		public ushort Attempt;
		public readonly HashSet<Guid> Waiting = new();
		public RealTimeSince Started;
	}

	readonly Dictionary<Guid, JoinBarrier> _joinBarriers = new();

	/// <summary>
	/// A peer that doesn't answer, one that's stalled or gone quiet, doesn't hold joins up for longer than this,
	/// or <see cref="LoadingPeerTimeout"/> while it loads.
	/// </summary>
	const float JoinBarrierTimeout = 2;

	/// <summary>
	/// A peer loading its own snapshot can stall for longer, and what it creates once its frame ends must not reach the
	/// host after the joiner's snapshot without going to the joiner.
	/// </summary>
	const float LoadingPeerTimeout = 10;

	bool WaitsForLoadingPeer( JoinBarrier barrier )
	{
		foreach ( var id in barrier.Waiting )
		{
			if ( FindConnection( id ) is { State: < Connection.ChannelState.Connected } )
				return true;
		}

		return false;
	}

	/// <summary>
	/// Send the joiner their snapshot once the other peers have seen them joining.
	/// </summary>
	void SendSnapshotWhenSeen( Connection joiner, ulong sceneBaseline )
	{
		var barrier = new JoinBarrier { Joiner = joiner, HandshakeId = joiner.HandshakeId, SceneBaseline = sceneBaseline, Attempt = joiner.NextJoinAttempt(), Started = 0 };

		foreach ( var c in _connections )
		{
			// Peers still loading send too
			if ( c != joiner && c.State >= Connection.ChannelState.Snapshot )
				barrier.Waiting.Add( c.Id );
		}

		_joinBarriers[joiner.Id] = barrier;

		if ( barrier.Waiting.Count == 0 )
		{
			TryFinishJoinBarrier( barrier );
			return;
		}

		// Tell them now rather than at the end of the frame
		SendTableUpdates();
	}

	/// <summary>
	/// A scene still loading isn't all there yet, its snapshot would miss what the load goes on to make.
	/// </summary>
	bool IsSceneLoading => GameSystem is not null && Game.ActiveScene is { IsLoading: true };

	/// <summary>
	/// Send the joiner their snapshot if nobody is left to see them join and the scene isn't loading.
	/// </summary>
	/// <param name="barrier">The joiner's barrier.</param>
	/// <param name="shared">A capture taken for another joiner let in by the same pass, see <see cref="FinishJoinBarrier"/>.</param>
	/// <returns>The capture to share with the next joiner let in by the same pass.</returns>
	SnapshotCapture TryFinishJoinBarrier( JoinBarrier barrier, SnapshotCapture shared = null )
	{
		if ( barrier.Waiting.Count == 0 && !IsSceneLoading )
			return FinishJoinBarrier( barrier, shared );

		return shared;
	}

	SnapshotCapture SendJoinSnapshot( Connection joiner, Guid handshakeId, ulong sceneBaseline, SnapshotCapture shared )
	{
		// Also taken outside message handling, which is where the scene's clock is current
		using var sceneScope = (GameSystem as SceneNetworkSystem)?.PushScope() ?? default;

		if ( GameSystem is not null )
		{
			// What to mount goes right before it, so it's what the snapshot was taken with
			var vpks = new MountedVPKsResponse { HandshakeId = handshakeId };
			GameSystem.GetMountedVPKs( joiner, ref vpks );
			joiner.SendMessage( vpks );

			// A scene or its source can change while waiting for the other peers.
			return GameSystem.SendSnapshot( joiner, snapshot => new InitialSnapshotResponse { HandshakeId = handshakeId, Snapshot = snapshot },
				shared: shared, readBaseline: SnapshotBaseline.Reader( Game.ActiveScene?.Source as SceneFile, sceneBaseline ) ) ?? shared;
		}

		joiner.SendMessage( new InitialSnapshotResponse { HandshakeId = handshakeId, Snapshot = SnapshotMsg.Create() } );
		return shared;
	}

	/// <summary>
	/// Send the joiner their snapshot. Joiners let in together when a peer they all wait for leaves share the scene and
	/// its systems' state, captured once with nothing in between, like a resync. Each still gets its own visible objects.
	/// </summary>
	SnapshotCapture FinishJoinBarrier( JoinBarrier barrier, SnapshotCapture shared = null )
	{
		_joinBarriers.Remove( barrier.Joiner.Id );

		var joiner = barrier.Joiner;
		if ( !_connections.Contains( joiner ) || joiner.HandshakeId != barrier.HandshakeId || joiner.State != Connection.ChannelState.Snapshot )
			return shared;

		return SendJoinSnapshot( joiner, barrier.HandshakeId, barrier.SceneBaseline, shared );
	}

	void On_JoinSeen( JoinSeenMsg msg, Connection source, Guid msgId )
	{
		if ( !IsHost )
			return;

		// A deferred resync waits for it too, see TickDeferredResyncs
		if ( _deferredResyncs.TryGetValue( msg.ConnectionId, out var deferred ) && deferred.Attempt == msg.Attempt )
			deferred.Waiting.Remove( source.Id );

		if ( !_joinBarriers.TryGetValue( msg.ConnectionId, out var barrier ) || barrier.Attempt != msg.Attempt )
			return;

		// Right away: what it sends from here reaches the joiner through us, and the joiner drops any before its snapshot
		if ( barrier.Waiting.Remove( source.Id ) )
			TryFinishJoinBarrier( barrier );
	}

	/// <summary>
	/// A peer left or is joining over: joins stop waiting for it, and its own join isn't waited for.
	/// </summary>
	void RemoveFromJoinBarriers( Connection peer )
	{
		foreach ( var deferred in _deferredResyncs.Values )
			deferred.Waiting.Remove( peer.Id );

		if ( _joinBarriers.Count == 0 )
			return;

		_joinBarriers.Remove( peer.Id );

		SnapshotCapture shared = null;
		foreach ( var barrier in _joinBarriers.Values.ToArray() )
		{
			if ( barrier.Waiting.Remove( peer.Id ) )
				shared = TryFinishJoinBarrier( barrier, shared );
		}
	}

	void TickJoinBarriers()
	{
		if ( _joinBarriers.Count == 0 )
			return;

		foreach ( var barrier in _joinBarriers.Values.ToArray() )
		{
			if ( IsSceneLoading )
				continue;

			if ( barrier.Waiting.Count == 0 )
			{
				FinishJoinBarrier( barrier );
				continue;
			}

			if ( barrier.Started < JoinBarrierTimeout || (barrier.Started < LoadingPeerTimeout && WaitsForLoadingPeer( barrier )) )
				continue;

			Log.Warning( $"Sending {barrier.Joiner.Name} their snapshot without {barrier.Waiting.Count} peer(s) seeing them join" );
			FinishJoinBarrier( barrier );
		}
	}

	/// <summary>
	/// We saw another peer start joining. Tell the host, after everything we sent before.
	/// </summary>
	internal void OnPeerJoinSeen( Guid connectionId, ushort attempt )
	{
		if ( IsHost || connectionId == Connection.Local?.Id )
			return;

		// Before we send them anything, which goes with the host's copy from here on
		FindConnection( connectionId )?.UpdateJoinRoute();

		HostConnection?.SendMessage( new JoinSeenMsg { ConnectionId = connectionId, Attempt = attempt } );
	}
}
