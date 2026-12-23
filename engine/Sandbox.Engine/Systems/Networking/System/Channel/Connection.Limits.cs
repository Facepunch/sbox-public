using Sandbox.Network;

namespace Sandbox;

/// <summary>
/// What a peer that isn't the host can send us. It's all charged by the size a packet claims, before anything is
/// allocated or unpacked for it. The host sends the whole game, so it only has the limits of the wire format.
/// </summary>
public abstract partial class Connection
{
	[ConVar( "net_client_message_size", ConVarFlags.Protected, Min = 0, Help = "The largest message a client can send, before compression, in KiB. 0 = unlimited." )]
	internal static int ClientMessageKiB { get; set; } = 32 * 1024;

	[ConVar( "net_client_data_rate", ConVarFlags.Protected, Min = 0, Help = "How much a client can send, before compression, in KiB/s. It can send five seconds of it at once. 0 = unlimited." )]
	internal static int ClientDataKiB { get; set; } = 16 * 1024;

	[ConVar( "net_client_message_rate", ConVarFlags.Protected, Min = 0, Help = "How many messages a client can send a second. It can send five seconds of them at once. 0 = unlimited." )]
	internal static int ClientMessageRate { get; set; } = 4000;

	// What the host passes on, it sends to as many as are on the server, and each of them has 64 MB of room and about a
	// megabyte a second to get it over. Replicated so a client can keep to it, see PaceRelayed.
	[ConVar( "net_client_relay_size", ConVarFlags.Replicated | ConVarFlags.Protected, Min = 0, Help = "The largest message a client can send to other players through the host, before compression, in KiB. 0 = unlimited." )]
	internal static int RelayMessageKiB { get; set; } = 4 * 1024;

	[ConVar( "net_client_relay_rate", ConVarFlags.Replicated | ConVarFlags.Protected, Min = 0, Help = "How much a client can send to other players through the host, before compression, in KiB/s. A message counts once however many it's for. 0 = unlimited." )]
	internal static int RelayDataKiB { get; set; } = 512;

	// Until the host lets them in they only have a handshake to send. The biggest part of it is their inventory
	const int JoiningMessageKiB = 4 * 1024;
	const int JoiningDataKiB = 1024;
	const int JoiningMessageRate = 200;

	const double BurstSeconds = 5;

	// Rejoining can leave us a few broken packets. Any more is deliberate, and each one is an exception and a log line
	const int MalformedBurst = 20;
	const double MalformedPerSecond = 0.1;

	// Kept once they've been in: a handshake that starts over still has what they sent before it on the way
	bool _letIn;
	bool _cutOff;
	RateLimit _messageLimit;
	RateLimit _dataLimit;
	RateLimit _relayLimit;
	RateLimit _malformedLimit;
	RealTimeUntil _nextRefusalWarning;
	RealTimeUntil _nextFailureWarning;
	int _unloggedFailures;

	// When the packet we're handling arrived. After a freeze of ours, all they sent during it is handled at once, and
	// they didn't send it any faster for that
	double _arrived;

	/// <summary>
	/// The largest message we take from them, before compression.
	/// </summary>
	int MaxReceivedBytes
	{
		get
		{
			if ( IsHost ) return MaxDecompressedByteSize;

			var kib = _letIn ? ClientMessageKiB : JoiningMessageKiB;
			return kib <= 0 ? MaxDecompressedByteSize : (int)Math.Min( kib * 1024L, MaxDecompressedByteSize );
		}
	}

	/// <summary>
	/// The most chunks that takes. One that doesn't compress is sent as it is, with a flag in front.
	/// </summary>
	int MaxReceivedChunks => Math.Min( MaxChunks, MaxReceivedBytes / MaxChunkSize + 1 );

	/// <summary>
	/// Whether to look at another packet from them.
	/// </summary>
	bool TakeMessage()
	{
		if ( _cutOff ) return false;
		if ( IsHost ) return true;

		_letIn = _letIn || State >= ChannelState.Welcome;

		var rate = _letIn ? ClientMessageRate : JoiningMessageRate;
		if ( rate <= 0 || _messageLimit.TryTake( 1, rate, rate * BurstSeconds, _arrived ) ) return true;

		Refuse( "Too many messages" );
		return false;
	}

	/// <summary>
	/// Whether to unpack a message that says it's this big.
	/// </summary>
	bool TakeData( int bytes )
	{
		if ( IsHost ) return true;

		var max = MaxReceivedBytes;
		if ( bytes > max )
		{
			RefuseSize( bytes );
			return false;
		}

		var rate = (_letIn ? ClientDataKiB : JoiningDataKiB) * 1024.0;
		if ( rate <= 0 || _dataLimit.TryTake( bytes, rate, Math.Max( rate * BurstSeconds, max ), _arrived ) ) return true;

		Refuse( "Too much data" );
		return false;
	}

	/// <summary>
	/// The largest message the host passes on from a client to other players, before compression.
	/// </summary>
	internal static int MaxRelayedBytes => RelayMessageKiB <= 0 ? MaxDecompressedByteSize : (int)Math.Min( RelayMessageKiB * 1024L, MaxDecompressedByteSize );

	/// <summary>
	/// Whether to pass a message from them on to other players. It counts once however many it's for. Unreliable ones,
	/// like where everything they own is, only get half the room and are dropped past it, as if lost on the way: owning
	/// a lot that moves doesn't get anyone disconnected. There's more room than a client uses, for what a bad connection
	/// held up and delivers at once.
	/// </summary>
	internal bool TakeRelayed( int bytes, NetFlags flags )
	{
		if ( System is { LimitsRelays: false } ) return true;

		var max = MaxRelayedBytes;
		if ( bytes > max )
		{
			Refuse( $"Message for other players too big, {bytes.FormatBytes()} and the limit is {max.FormatBytes()}" );
			return false;
		}

		var reliable = (flags & NetFlags.Reliable) != 0;
		var rate = RelayDataKiB * 1024.0;
		var burst = RelayBurst + rate * BurstSeconds;
		if ( rate <= 0 || _relayLimit.TryTake( bytes, rate, reliable ? burst : burst / 2, _arrived ) ) return true;

		const string why = "Too much data for other players";
		if ( reliable ) Refuse( why );
		else WarnDropped( why );

		return false;
	}

	/// <summary>
	/// How much a client sends to other players at once.
	/// </summary>
	static double RelayBurst => Math.Max( RelayDataKiB * 1024.0 * BurstSeconds, MaxRelayedBytes );

	RateLimit _relaySent;
	readonly Queue<(int Bytes, TaskCompletionSource<byte[][]> Release)> _relayHolds = new();
	long _relayHeldBytes;

	/// <summary>
	/// We're about to have the host, which this is, pass a message on to other players. It closes our connection when
	/// that's too much, see <see cref="TakeRelayed"/>. So a reliable one waits until there's room, along with everything
	/// reliable for the host after it to keep their order. Returns false for an unreliable one to drop.
	/// </summary>
	internal bool PaceRelayed( int bytes, NetFlags flags )
	{
		if ( System is not { LimitsRelays: true } ) return true;

		// Nothing goes ahead of what's waiting, or a big one might never get its room
		var reliable = (flags & NetFlags.Reliable) != 0;
		if ( _relayHolds.Count == 0 && TakeRelaySent( bytes, reliable ? RelayBurst : RelayBurst / 2 ) ) return true;
		if ( !reliable ) return false;

		var hold = new TaskCompletionSource<byte[][]>();
		_relayHolds.Enqueue( (bytes, hold) );
		_relayHeldBytes += bytes;
		QueueSend( hold.Task, flags );

		var rate = RelayDataKiB * 1024L;
		if ( _relayHeldBytes > rate * BurstSeconds && _nextRefusalWarning )
		{
			_nextRefusalWarning = 1;
			Log.Warning( $"{_relayHeldBytes.FormatBytes()} for other players is waiting to be sent: this server takes {rate.FormatBytes()} a second" );
		}

		return true;
	}

	bool TakeRelaySent( int bytes, double burst )
	{
		var rate = RelayDataKiB * 1024.0;
		return rate <= 0 || _relaySent.TryTake( Math.Min( bytes, burst ), rate, burst, RealTime.NowDouble );
	}

	/// <summary>
	/// Room is only taken as each one goes, so what was waiting while we were frozen doesn't all go at once.
	/// </summary>
	void ReleaseRelayHolds()
	{
		while ( _relayHolds.TryPeek( out var hold ) && TakeRelaySent( hold.Bytes, RelayBurst ) )
		{
			_relayHolds.Dequeue();
			_relayHeldBytes -= hold.Bytes;
			hold.Release.TrySetResult( [] );
		}
	}

	void RefuseSize( long bytes ) => Refuse( $"Message too big, {bytes.FormatBytes()} and the limit is {MaxReceivedBytes.FormatBytes()}" );

	void RefuseMalformed( Exception e, int length )
	{
		if ( IsHost || _malformedLimit.TryTake( 1, MalformedPerSecond, MalformedBurst, _arrived ) )
		{
			Log.Warning( e, $"Dropping malformed packet ({length}b) from {this}" );
			return;
		}

		Refuse( "Too many malformed packets" );
	}

	/// <summary>
	/// They went over a limit. The host closes their connection, since they'd be missing what we don't take. A client
	/// can't do that to another client, so it only drops the message.
	/// </summary>
	internal void Refuse( string why )
	{
		if ( System is not { IsHost: true } system )
		{
			WarnDropped( why );
			return;
		}

		// A lobby member can go on sending after their channel is closed
		_cutOff = true;
		_chunkBuffer = null;
		EndReason ??= $"closed by us, {why}";

		Log.Warning( $"Closing the connection to {Name} [{SteamId}]: {why}" );
		Close( (int)SteamApi.NetConnectionEnd.App_Generic, why );
		system.OnDisconnected( this );
	}

	/// <summary>
	/// Handling a message from them threw. Logged once a second at most, a client can send thousands that do.
	/// </summary>
	internal void WarnFailed( Exception e )
	{
		if ( !IsHost && !_nextFailureWarning )
		{
			_unloggedFailures++;
			return;
		}

		var more = _unloggedFailures > 0 ? $", and {_unloggedFailures} more since the last" : "";
		_nextFailureWarning = 1;
		_unloggedFailures = 0;

		Log.Warning( e, $"Error processing network message from {this}{more}" );
	}

	internal void WarnDropped( string why )
	{
		if ( !_nextRefusalWarning ) return;
		_nextRefusalWarning = 1;

		Log.Warning( $"Dropping what {this} sends: {why}" );
	}
}
