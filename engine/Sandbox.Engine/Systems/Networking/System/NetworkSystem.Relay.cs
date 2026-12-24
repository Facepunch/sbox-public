using Sandbox.Engine;
using System.Buffers.Binary;

namespace Sandbox.Network;

/// <summary>
/// Peers behind the host reach each other through it. Reliable messages it passes on at once, encoded once for everyone
/// they're for. Unreliable ones, which are most of them on a full server and tiny, go to each peer a packet's worth at a
/// time once all that came in is read.
/// </summary>
internal partial class NetworkSystem
{
	/// <summary>
	/// What other peers sent to one of ours, on its way there: an <see cref="InternalMessageType.MulticastParts"/>.
	/// </summary>
	sealed class RelayBundle
	{
		public byte[] Data = [];
		public int Length;
	}

	// The message type and flags, then a sender and a length for each part
	const int BundleHeader = 2;
	const int PartHeader = 16 + sizeof( int );

	readonly Dictionary<(Connection Target, NetFlags Flags), RelayBundle> _relayBundles = new();
	readonly Stack<RelayBundle> _spareBundles = new();
	readonly HashSet<Guid> _multicastTargets = new();

	/// <summary>
	/// A message for several peers. The host passes it on to the others it's for.
	/// </summary>
	void OnMulticastMessage( ByteStream data, Connection source, int depth )
	{
		var senderId = data.Read<Guid>();
		var flags = (NetFlags)data.Read<byte>();
		var targets = data.ReadArraySpan<Guid>( 4096 );
		var message = data.GetRemainingBytes();

		// Only trusted from the host or if the sender is saying he's the sender
		if ( senderId != source.Id && !source.IsHost )
		{
			Log.Warning( $"Connection {source.Id} tried to send a Multicast with invalid SenderId {senderId}" );
			source.Kick( "Invalid Multicast sender" );

			return;
		}

		if ( IsHost )
		{
			var bundled = CanBundle( flags );
			var relayed = false;
			NetPacket encoded = null;
			byte[][] packets = null;
			_multicastTargets.Clear();

			foreach ( var id in targets )
			{
				// Each peer once, however often the sender listed it
				if ( id == Connection.Local.Id || id == senderId || !_multicastTargets.Add( id ) )
					continue;

				var target = FindConnection( id );
				if ( target is null )
					continue;

				if ( !relayed && !source.TakeRelayed( message.Length, flags ) )
					return;

				relayed = true;

				if ( bundled )
				{
					Bundle( target, senderId, flags, message );
					continue;
				}

				// Passed on without the targets, the host only sends it to who it's for
				encoded ??= EncodeMulticast( senderId, flags, [], message );
				target.Send( encoded, flags, ref packets );
			}

			encoded?.Release();

			if ( relayed )
				Profiler.RecordNetwork( Profiler.NetworkKind.Message, MessageName( InternalMessageType.Multicast ), message.Length, true );
		}

		var forUs = targets.IndexOf( Connection.Local.Id ) >= 0 || (targets.Length == 0 && source.IsHost);

		// What's for us is counted once unwrapped
		if ( !forUs )
			Profiler.RecordNetwork( Profiler.NetworkKind.Message, MessageName( InternalMessageType.Multicast ), message.Length, false );

		if ( forUs )
			DispatchRelayed( senderId, message, source, depth );
	}

	/// <summary>
	/// Several messages in one. The host gets one for each of several peers and hands them out. A client gets what
	/// several peers sent it.
	/// </summary>
	void OnMulticastPartsMessage( ByteStream data, Connection source, int depth )
	{
		var flags = (NetFlags)data.Read<byte>();

		if ( !IsHost )
		{
			// Only the host says who something is from
			while ( source.IsHost && data.ReadRemaining > 0 )
			{
				var sender = data.Read<Guid>();
				DispatchRelayed( sender, data.ReadArraySpan<byte>(), source, depth );
			}

			return;
		}

		if ( !source.TakeRelayed( data.ReadRemaining, flags ) )
			return;

		var bundled = CanBundle( flags );
		_multicastTargets.Clear();

		while ( data.ReadRemaining > 0 )
		{
			var id = data.Read<Guid>();
			var message = data.ReadArraySpan<byte>();

			// Each peer once, like a multicast
			if ( id == Connection.Local.Id || id == source.Id || !_multicastTargets.Add( id ) || FindConnection( id ) is not { } target )
				continue;

			if ( bundled ) Bundle( target, source.Id, flags, message );
			else SendRelayed( target, source.Id, flags, message );

			Profiler.RecordNetwork( Profiler.NetworkKind.Message, MessageName( InternalMessageType.Multicast ), message.Length, true );
		}
	}

	void DispatchRelayed( Guid senderId, ReadOnlySpan<byte> message, Connection source, int depth )
	{
		// Never as whoever passed it on: that's the host, and an unknown sender isn't
		if ( (senderId == source.Id ? source : Connection.Find( senderId )) is { } sender )
			DispatchNested( message, sender, depth );
	}

	static void SendRelayed( Connection target, Guid senderId, NetFlags flags, ReadOnlySpan<byte> message )
	{
		var encoded = EncodeMulticast( senderId, flags, [], message );
		target.Send( encoded, flags );
		encoded.Release();
	}

	/// <summary>
	/// Whether a message can wait for the others that came in with it. Not a reliable one, it has to stay in order with
	/// what we send. And if we took over hosting from an older version, our peers can still be on it.
	/// </summary>
	bool CanBundle( NetFlags flags ) => (flags & NetFlags.Reliable) == 0 && ServerProtocol >= Protocol.RelayLimits && _incomingDepth > 0;

	/// <summary>
	/// Add a message to what's going to this peer. A full packet of it goes first: losing any packet of a message loses
	/// all of it.
	/// </summary>
	void Bundle( Connection target, Guid senderId, NetFlags flags, ReadOnlySpan<byte> message )
	{
		// One byte says how it's encoded
		var room = DeltaSnapshotCluster.MaxSize - 1;
		var needed = PartHeader + message.Length;
		var key = (target, flags);
		var open = _relayBundles.TryGetValue( key, out var bundle );

		if ( open && bundle.Length + needed > room )
		{
			SendBundle( target, flags, bundle );
			_relayBundles.Remove( key );
			_spareBundles.Push( bundle );
			open = false;
		}

		if ( BundleHeader + needed > room )
		{
			SendRelayed( target, senderId, flags, message );
			return;
		}

		if ( !open )
		{
			bundle = _spareBundles.TryPop( out var spare ) ? spare : new RelayBundle();
			if ( bundle.Data.Length < room ) bundle.Data = new byte[room];

			bundle.Data[0] = (byte)InternalMessageType.MulticastParts;
			bundle.Data[1] = (byte)flags;
			bundle.Length = BundleHeader;
			_relayBundles.Add( key, bundle );
		}

		var part = bundle.Data.AsSpan( bundle.Length, needed );
		senderId.TryWriteBytes( part );
		BinaryPrimitives.WriteInt32LittleEndian( part[16..], message.Length );
		message.CopyTo( part[PartHeader..] );
		bundle.Length += needed;
	}

	/// <summary>
	/// Send what we've put together for each peer from the messages that came in.
	/// </summary>
	void SendBundles()
	{
		try
		{
			foreach ( var ((target, flags), bundle) in _relayBundles )
			{
				// They could have left since
				if ( FindConnection( target.Id ) == target ) SendBundle( target, flags, bundle );
				_spareBundles.Push( bundle );
			}
		}
		finally
		{
			_relayBundles.Clear();
		}
	}

	static void SendBundle( Connection target, NetFlags flags, RelayBundle bundle )
	{
		// Its parts were counted as they were added
		var encoded = Connection.EncodePacket( bundle.Data.AsSpan( 0, bundle.Length ), count: false );
		target.Send( encoded, flags );
		encoded.Release();
	}

	internal static NetPacket EncodeMulticast( Guid senderId, NetFlags flags, ReadOnlySpan<Guid> targets, ReadOnlySpan<byte> message )
	{
		var bs = ByteStream.Create( message.Length + 32 + targets.Length * 16 );
		bs.Write( InternalMessageType.Multicast );
		bs.Write( senderId );
		bs.Write( (byte)flags );
		bs.WriteArray( targets );
		bs.Write( message );

		var encoded = Connection.EncodePacket( bs );
		bs.Dispose();

		// Named by what it carries
		if ( encoded.WireName is not null && message.Length > 0 ) encoded.WireName = Connection.SendingName ?? Networking.GetMessageCategory( message );
		return encoded;
	}
}
