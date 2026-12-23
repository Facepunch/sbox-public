using Sandbox.Engine;
using Sandbox.Internal;
using System.IO;

namespace Sandbox.Network;

/// <summary>
/// Thrown from a message handler when we can't carry on in this session. We disconnect, with this as the reason.
/// </summary>
internal sealed class DisconnectException( string reason ) : Exception( reason );

/// <summary>
/// A network system is a bunch of connections that people can send messages 
/// over. Right now it can be a dedicated server, a listen server, a pure client,
/// or a p2p system.
/// </summary>
internal partial class NetworkSystem
{
	internal delegate void MessageHandler( NetworkMessage msg );
	internal delegate void TypedMessageHandler( InternalMessageType type, NetworkMessage msg );
	internal delegate void TypdMessageHandler( object t, Connection msg, Guid guid, int depth );
	internal delegate void TypedMessageHandler<T>( T message, Connection msg, Guid guid );
	internal delegate Task TypedMessageHandlerAsync<T>( T message, Connection source, Guid guid );

	public ref struct NetworkMessage
	{
		public Connection Source;
		public ByteStream Data;

		// How many times this was unwrapped out of another message. Zero off the wire.
		public int Depth;
	}

	// BytePack's depth counter unwinds before a handler runs, so nesting needs its own limit.
	const int MaxNestedDispatch = 128;

	// Always nest through here - taking the parent depth is what keeps the recursion bounded.
	internal void DispatchNested( ReadOnlySpan<byte> data, Connection source, int parentDepth )
	{
		var msg = new NetworkMessage
		{
			Source = source,
			Data = ByteStream.CreateReader( data ),
			Depth = parentDepth + 1,
		};

		try
		{
			HandleIncomingMessage( msg );
		}
		finally
		{
			msg.Data.Dispose();
		}
	}

	static bool CanDispatchAtDepth( int depth, Connection source )
	{
		if ( depth <= MaxNestedDispatch ) return true;

		Log.Warning( $"Dropping message from {source}: nested {depth} deep, limit is {MaxNestedDispatch} - possible malicious payload" );
		return false;
	}

	readonly Dictionary<InternalMessageType, TypedMessageHandler> messageHandlers = new();
	readonly Dictionary<Type, TypdMessageHandler> typeMessageHandlers = new();

	internal void AddHandler( InternalMessageType message, TypedMessageHandler handler )
	{
		messageHandlers[message] = handler;
	}

	internal void AddHandler<T>( Action<T, Connection, Guid> handler )
	{
		typeMessageHandlers[(typeof( T ))] = ( o, channel, g, _ ) => handler( (T)o, channel, g );
	}

	// For handlers that re-dispatch their payload, which need the depth to pass on.
	internal void AddHandler<T>( Action<T, Connection, Guid, int> handler )
	{
		typeMessageHandlers[(typeof( T ))] = ( o, channel, g, depth ) => handler( (T)o, channel, g, depth );
	}

	/// <summary>
	/// A message that changes the game, which a joiner handles in order with what other peers send.
	/// </summary>
	internal void AddGameHandler<T>()
	{
		if ( TypeLibrary?.GetType<T>() is { } type )
			_gameMessageTypes.Add( type.Identity );
	}

	internal void AddHandler<T>( Func<T, Connection, Guid, Task> handler )
	{
		// Async handlers yield before they could recurse, so the depth isn't theirs to pass on.
		typeMessageHandlers[(typeof( T ))] = ( o, channel, g, depth ) =>
		{
			_ = ExceptionWrapAsync( async () => await handler( (T)o, channel, g ) );
		};
	}

	async Task ExceptionWrapAsync( Func<Task> method )
	{
		try
		{
			await method();
		}
		catch ( DisconnectException e )
		{
			IGameInstanceDll.Current?.Disconnect( e.Message );
			Networking.Disconnect();
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}
	}

	/// <summary>
	/// Process any incoming or outgoing messages. This would usually be called on a worker thread unless
	/// threaded networking is disabled.
	/// </summary>
	internal void ProcessMessagesInThread()
	{
		foreach ( var socket in Sockets )
		{
			if ( socket is not SteamLobbySocket )
				socket?.ProcessMessagesInThread();
		}

		if ( Connection is null )
			return;

		lock ( Connection )
		{
			Connection.ProcessMessagesInThread();
		}
	}

	void HandleIncomingMessages()
	{
		Assert.NotNull( sockets, "Socket list is null" ); // should be impossible

		// This network system only exists in the game. Scene networking pushes without boxing a scope.
		var sceneSystem = GameSystem as SceneNetworkSystem;
		using var sceneScope = sceneSystem?.PushScope() ?? default;
		using var gameScope = sceneSystem is null ? GameSystem?.Push() : null;

		// A failed encoder can close a connection while we drain the queue, so they're flushed from a copy
		_flushing.Clear();

		foreach ( var connection in _connections )
		{
			if ( connection.HasPendingSends )
				_flushing.Add( connection );
		}

		foreach ( var connection in _flushing )
			connection.FlushPendingSends();

		_flushing.Clear();
		Connection?.FlushPendingSends();

		// A handler can pump messages again (leaving as host does), the outer loop owns the held scope
		_incomingDepth++;

		try
		{
			foreach ( var socket in sockets )
			{
				socket?.GetIncomingMessages( _handleIncomingMessage ??= HandleIncomingMessage );
			}

			Connection?.GetIncomingMessages( _handleIncomingMessage ??= HandleIncomingMessage );

			if ( _incomingDepth == 1 )
			{
				DispatchEarlyMessages();
				SendBundles();
			}
		}
		finally
		{
			if ( --_incomingDepth == 0 )
			{
				_untrustedScope.Dispose();
				_untrustedScope = default;
			}
		}
	}

	readonly record struct EarlyMessage( Connection Source, ConnectionInfo Info, byte[] Data, int Length, int Depth );

	readonly Queue<EarlyMessage> _earlyMessages = new();
	int _earlyMessageBytes;
	bool _dispatchingEarly;

	enum JoinStage
	{
		None,

		/// <summary>
		/// Our snapshot will have everything that came before it, so what's sent to us until then is dropped.
		/// </summary>
		AwaitingSnapshot,

		/// <summary>
		/// What's sent to us after the snapshot waits until we're in, then it's handled in the order it came.
		/// </summary>
		Loading,
	}

	JoinStage _joinStage;

	/// <summary>
	/// We're not in yet: what peers send waits, or goes, until we are.
	/// </summary>
	internal bool IsJoining => _joinStage != JoinStage.None;

	int _messageHolds;

	/// <summary>
	/// Something is holding what peers send, see <see cref="HoldMessages"/>.
	/// </summary>
	internal bool IsHoldingMessages => _messageHolds > 0;

	/// <summary>
	/// How many messages are waiting to be handled, while joining or for a hold.
	/// </summary>
	internal int HeldMessageCount => _earlyMessages.Count;

	/// <summary>
	/// Hold what peers send, as while joining, until it's disposed - for when what the host sends next needs something
	/// we haven't made yet, such as the scene of a snapshot we're about to load. Then it's handled in the order it came.
	/// </summary>
	internal IDisposable HoldMessages()
	{
		_messageHolds++;
		return new MessageHold( this );
	}

	/// <summary>
	/// Hold what peers send until <paramref name="task"/> is done, however it ends, see <see cref="HoldMessages"/>.
	/// For when what the host sends next needs something that takes a while to get, like a package it started
	/// using: the game carries on meanwhile instead of waiting on it.
	/// </summary>
	internal Task HoldMessagesUntil( Task task )
	{
		var held = Hold();
		_heldUntil = _heldUntil.IsCompleted ? held : Task.WhenAll( _heldUntil, held );
		return held;

		async Task Hold()
		{
			using var hold = HoldMessages();

			try
			{
				await task;
			}
			catch ( Exception e )
			{
				// What was held is handled regardless, like after a wait that failed
				Log.Warning( e, $"Stopped holding messages: {e.Message}" );
			}
		}
	}

	Task _heldUntil = Task.CompletedTask;

	/// <summary>
	/// Done once every <see cref="HoldMessagesUntil"/> is. The snapshot we join with isn't a message that gets
	/// held, but what's in it can need the same things, so loading it waits for this.
	/// </summary>
	async Task WaitForHeldMessages()
	{
		while ( !_heldUntil.IsCompleted )
			await _heldUntil;
	}

	sealed class MessageHold( NetworkSystem system ) : IDisposable
	{
		bool _released;

		public void Dispose()
		{
			if ( _released ) return;
			_released = true;
			system._messageHolds--;
		}
	}

	/// <summary>
	/// Identities of the packed messages the game system handles, see <see cref="AddGameHandler{T}"/>.
	/// </summary>
	readonly HashSet<int> _gameMessageTypes = new();

	// What a flood of messages may cost before we're in. Past this we start joining over, with a fresh snapshot.
	const int MaxEarlyMessageBytes = 32 * 1024 * 1024;

	// What holding one costs besides its bytes, so a flood of tiny ones counts too
	const int EarlyMessageOverhead = 64;

	void HoldEarlyMessage( NetworkMessage msg )
	{
		var data = msg.Data.GetRemainingBytes();

		var cost = data.Length + EarlyMessageOverhead;

		if ( _earlyMessageBytes + cost > MaxEarlyMessageBytes )
		{
			Log.Warning( $"Joining again, {_earlyMessageBytes / 1024} KB of messages arrived before we finished joining" );
			RestartHandshake();
			return;
		}

		var copy = global::System.Buffers.ArrayPool<byte>.Shared.Rent( Math.Max( 1, data.Length ) );
		data.CopyTo( copy );
		_earlyMessages.Enqueue( new EarlyMessage( msg.Source, msg.Source.Info, copy, data.Length, msg.Depth ) );
		_earlyMessageBytes += cost;
	}

	/// <summary>
	/// Handle the messages other peers sent before we finished joining, in the order they came, once we have.
	/// </summary>
	void DispatchEarlyMessages()
	{
		if ( _earlyMessages.Count == 0 || _dispatchingEarly )
			return;

		_dispatchingEarly = true;

		try
		{
			// A queued scene snapshot can take its own hold. Leave later creates queued until the scene is ready.
			while ( !IsJoining && !IsHoldingMessages && _earlyMessages.TryDequeue( out var early ) )
			{
				_earlyMessageBytes -= early.Length + EarlyMessageOverhead;

				// Even from peers that left meanwhile, what the host did about it comes after, see SceneNetworkSystem.OnLeave
				var msg = new NetworkMessage { Source = early.Source, Data = ByteStream.CreateReader( early.Data.AsSpan( 0, early.Length ) ), Depth = early.Depth };

				// Held to what they were allowed when they sent it, not to the defaults of a peer we no longer know
				var preInfo = early.Source.PreInfo;
				early.Source.PreInfo = early.Info ?? preInfo;

				try
				{
					HandleIncomingMessage( msg );
				}
				finally
				{
					early.Source.PreInfo = preInfo;
					msg.Data.Dispose();
					global::System.Buffers.ArrayPool<byte>.Shared.Return( early.Data );
				}
			}
		}
		finally
		{
			_dispatchingEarly = false;
		}
	}

	/// <summary>
	/// Forget what peers sent before we joined, when joining starts over with another snapshot.
	/// </summary>
	void ClearEarlyMessages()
	{
		while ( _earlyMessages.TryDequeue( out var early ) )
			global::System.Buffers.ArrayPool<byte>.Shared.Return( early.Data );

		_earlyMessageBytes = 0;
	}

	/// <summary>
	/// While we join, other peers send to us through the host, so everything comes in the order the host had it.
	/// Also while something's holding them, see <see cref="HoldMessages"/>.
	/// Returns true if the message was dropped or held for later.
	/// </summary>
	bool DropOrHoldWhileJoining( ref NetworkMessage msg )
	{
		var fromHost = msg.Source.IsHost;

		if ( _joinStage == JoinStage.None && _messageHolds == 0 && _earlyMessages.Count == 0 )
			return !fromHost && Connection.Local.IsConnecting && !IsResynced;

		var kind = GetJoinMessageKind( ref msg );

		if ( fromHost && kind == JoinMessageKind.Control )
			return false;

		if ( _joinStage == JoinStage.AwaitingSnapshot || kind == JoinMessageKind.Delta )
			return true;

		HoldEarlyMessage( msg );
		return true;
	}

	enum JoinMessageKind
	{
		/// <summary>
		/// Handshake, tables, heartbeats: the host's are handled right away.
		/// </summary>
		Control,

		/// <summary>
		/// Sent again until acknowledged (dropping an acknowledgement just means that), replaced by the next tick, or
		/// live like voice and stale once we're in, so not worth keeping.
		/// </summary>
		Delta,

		/// <summary>
		/// Changes to the scene, which have to be handled in order.
		/// </summary>
		Game,
	}

	JoinMessageKind GetJoinMessageKind( ref NetworkMessage msg )
	{
		var start = msg.Data.Position;

		try
		{
			var type = msg.Data.Read<InternalMessageType>();

			if ( type is InternalMessageType.DeltaSnapshotCluster or InternalMessageType.DeltaSnapshotAck
				or InternalMessageType.DeltaSnapshotClusterAck or InternalMessageType.ClientTick )
				return JoinMessageKind.Delta;

			// A full snapshot goes once, reliably, with an ownership change right behind it
			if ( type is InternalMessageType.Rpc or InternalMessageType.SetCullState or InternalMessageType.DeltaSnapshot )
				return JoinMessageKind.Game;

			if ( type == InternalMessageType.Request && msg.Data.ReadRemaining > 16 )
			{
				msg.Data.Read<Guid>();
				type = msg.Data.Read<InternalMessageType>();
			}

			if ( type != InternalMessageType.Packed || msg.Data.ReadRemaining < 1 + sizeof( int ) )
				return JoinMessageKind.Control;

			var header = msg.Data.Read<BytePack.Identifier>();
			var identity = msg.Data.Read<int>();

			if ( header != BytePack.Identifier.Runtime )
				return JoinMessageKind.Control;

			if ( identity == TypeLibrary?.GetType<Platform.VoiceChatBroadcastMsg>()?.Identity )
				return JoinMessageKind.Delta;

			return _gameMessageTypes.Contains( identity ) ? JoinMessageKind.Game : JoinMessageKind.Control;
		}
		finally
		{
			msg.Data.Position = start;
		}
	}

	MessageHandler _handleIncomingMessage;
	readonly List<Connection> _flushing = new();
	int _incomingDepth;
	Json.ScriptDeserializationScope _untrustedScope;

	/// <summary>
	/// Don't deserialize scripts from senders we don't trust. Pushing that allocates, so while handling the incoming
	/// messages it stays up across untrusted ones in a row, until a trusted sender's message (not one nested in
	/// another or handled in a nested loop, those stay restricted) or the end. The host's multicasts that bring other
	/// peers' messages have nothing of their own to deserialize, so they don't count.
	/// </summary>
	Json.ScriptDeserializationScope DisableUntrustedScripts( Connection source, int depth, InternalMessageType type )
	{
		if ( _incomingDepth == 0 )
			return source.CanSendScripts ? default : Json.DisableScriptDeserialization();

		if ( !source.CanSendScripts )
		{
			if ( !_untrustedScope.IsActive )
				_untrustedScope = Json.DisableScriptDeserialization();
		}
		else if ( depth == 0 && _incomingDepth == 1 && type is not (InternalMessageType.Multicast or InternalMessageType.MulticastParts) )
		{
			_untrustedScope.Dispose();
			_untrustedScope = default;
		}

		return default;
	}

	/// <summary>
	/// A response to something we asked this connection, or a packed <see cref="UserInfo"/> or
	/// <see cref="RestartHandshakeMsg"/>, judged from the type id before anything is deserialized.
	/// </summary>
	internal bool IsHandshakePayload( ref NetworkMessage msg, Guid responseTo )
	{
		if ( responseTo != Guid.Empty )
			return msg.Source.IsAwaitingResponse( responseTo );

		if ( msg.Data.ReadRemaining < 1 + sizeof( int ) )
			return false;

		var start = msg.Data.Position;
		var header = msg.Data.Read<BytePack.Identifier>();
		var identity = msg.Data.Read<int>();
		msg.Data.Position = start;

		return header == BytePack.Identifier.Runtime
			&& (identity == TypeLibrary.GetType<UserInfo>()?.Identity || identity == TypeLibrary.GetType<RestartHandshakeMsg>()?.Identity);
	}

	// Outer catch so one bad message can't tear down the dispatch path.
	internal void HandleIncomingMessage( NetworkMessage msg )
	{
		if ( !CanDispatchAtDepth( msg.Depth, msg.Source ) ) return;

		try
		{
			HandleIncomingMessageInternal( msg );
		}
		catch ( Exception e )
		{
			msg.Source.WarnFailed( e );
		}
	}

	static readonly ProfileScope CpuReadMessage = new( "Network.ReadMessage" );
	static readonly ProfileScope CpuHandleMessage = new( "Network.HandleMessage" );
	// By the type byte, unknown values included
	static readonly string[] InternalMessageNames = Enumerable.Range( 0, 256 ).Select( x => ((InternalMessageType)x).ToString() ).ToArray();
	internal static string MessageName( InternalMessageType type ) => InternalMessageNames[(int)type];

	void HandleIncomingMessageInternal( NetworkMessage msg )
	{
		if ( !IsHost && !_dispatchingEarly && DropOrHoldWhileJoining( ref msg ) )
			return;

		var type = msg.Data.Read<InternalMessageType>();

		// RPCs are counted by method, wrapped messages once unwrapped
		if ( type is not (InternalMessageType.Rpc or InternalMessageType.Request or InternalMessageType.Response or InternalMessageType.Packed or InternalMessageType.Multicast or InternalMessageType.MulticastParts) )
			Profiler.RecordNetwork( Profiler.NetworkKind.Message, MessageName( type ), msg.Data.Length, false );

		// Don't try to deserialize any scripts if we don't trust the sender!

		using var scriptDisabledScope = DisableUntrustedScripts( msg.Source, msg.Depth, type );

		// Until the host has let a connection in (password, privacy), it only takes handshake messages
		var unadmitted = IsHost && !msg.Source.IsHost && msg.Source.State < Connection.ChannelState.Welcome;
		if ( unadmitted && type is not (InternalMessageType.HeartbeatPing or InternalMessageType.HeartbeatPong
			or InternalMessageType.Packed or InternalMessageType.Request or InternalMessageType.Response) )
			return;

		// Leaving host: acknowledgements, relayed ones included, and what peers change while we announce
		if ( IgnoresWhileLeaving( type ) && type is not (InternalMessageType.Packed or InternalMessageType.Multicast or InternalMessageType.MulticastParts) )
			return;

		if ( type == InternalMessageType.Rpc )
		{
			GameSystem?.OnRpcMessage( msg.Data, msg.Source );
			return;
		}

		if ( type == InternalMessageType.Multicast )
		{
			OnMulticastMessage( msg.Data, msg.Source, msg.Depth );
			return;
		}

		if ( type == InternalMessageType.MulticastParts )
		{
			OnMulticastPartsMessage( msg.Data, msg.Source, msg.Depth );
			return;
		}

		if ( type == InternalMessageType.HeartbeatPing )
		{
			OnHeartbeatPingMessage( msg.Data, msg.Source );
			return;
		}

		if ( type is InternalMessageType.DeltaSnapshot
			or InternalMessageType.DeltaSnapshotAck
			or InternalMessageType.DeltaSnapshotCluster
			or InternalMessageType.DeltaSnapshotClusterAck )
		{
			var dataCount = msg.Data.Read<int>();
			var bs = msg.Data.ReadByteStream( dataCount );
			OnDeltaSnapshotMessage( type, bs, msg.Source );
			bs.Dispose();

			return;
		}

		if ( type == InternalMessageType.ClientTick )
		{
			OnReceiveClientTick( msg.Data, msg.Source );
			return;
		}

		if ( type == InternalMessageType.SetCullState )
		{
			OnReceiveCullStateChange( msg.Data, msg.Source );
			return;
		}

		if ( type == InternalMessageType.HeartbeatPong )
		{
			OnHeartbeatPongMessage( msg.Data, msg.Source );
			return;
		}

		var responseTo = Guid.Empty;
		var requestGuid = Guid.Empty;

		if ( type == InternalMessageType.Request )
		{
			requestGuid = msg.Data.Read<Guid>();
			type = msg.Data.Read<InternalMessageType>();
		}

		if ( type == InternalMessageType.Response )
		{
			responseTo = msg.Data.Read<Guid>();
			type = msg.Data.Read<InternalMessageType>();
		}

		if ( type == InternalMessageType.Packed )
		{
			// Deserializing is enough to hurt, so from a connection we haven't let in only read the handshake
			if ( unadmitted && !IsHandshakePayload( ref msg, responseTo ) )
				return;

			Type named = null;
			object obj;
			try
			{
				using var read = CpuReadMessage.Start();

				// The sender names the type, so it's only a declared type when we handle exactly that one
				named = TypeLibrary.PeekBytesType( ref msg.Data );
				obj = TypeLibrary.FromBytes( ref msg.Data, named is not null && typeMessageHandlers.ContainsKey( named ) ? named : null );
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Skipping message from {msg.Source}, deserialize error ({e.Message})!" );

				// A host using the old layout can fail to decode before we can read its protocol.
				// Other messages can reference assemblies we haven't received yet.
				if ( named == typeof( ServerInfo ) && Networking.System == this && msg.Source == HostConnection
					&& msg.Source.State == Connection.ChannelState.Unconnected && !IsDisconnecting && !IsDisconnected )
				{
					IGameInstanceDll.Current?.Disconnect( "Could not read the server handshake. The server may be running an incompatible version of s&box." );
					Networking.Disconnect();
				}

				return;
			}

			if ( obj is null )
			{
				Log.Warning( $"Got packed null message from {msg.Source}!" );
				return;
			}

			var name = obj.GetType().Name;
			Profiler.RecordNetwork( Profiler.NetworkKind.Message, name, msg.Data.Length, false );

			if ( IgnoresWhileLeaving( obj ) )
				return;

			if ( responseTo != Guid.Empty )
			{
				msg.Source.OnResponse( responseTo, obj );
				return;
			}

			if ( unadmitted && obj is not (UserInfo or RestartHandshakeMsg) )
				return;

			if ( typeMessageHandlers.TryGetValue( obj.GetType(), out var h ) )
			{
				using var handle = CpuHandleMessage.Start( name );
				h( obj, msg.Source, requestGuid, msg.Depth );
				return;
			}

			if ( Networking.Debug )
			{
				// Conna: let's only print this warning if we have network debugging enabled.
				// It's possible we receive some unreliably sent messages before we've loaded assemblies.
				Log.Warning( $"Unhandled packed message type {obj.GetType()} from {msg.Source}!" );
			}

			return;
		}

		if ( messageHandlers.TryGetValue( type, out var handler ) )
		{
			handler( type, msg );
			return;
		}

		Log.Info( $"Unhandled message type: {type} from {msg.Source}" );
	}

	private void OnDeltaSnapshotMessage( InternalMessageType type, ByteStream data, Connection source )
	{
		GameSystem?.OnDeltaSnapshotMessage( type, data, source );
	}

	private void OnReceiveCullStateChange( ByteStream data, Connection source )
	{
		GameSystem?.OnCullStateChangeMessage( data, source );
	}

	internal void OnReceiveClientTick( ByteStream data, Connection source )
	{
		NetworkDebugSystem.Current?.Record( NetworkDebugSystem.MessageType.UserCommands, data.Length );

		// Read and apply visibility origins from the client
		{
			var count = data.Read<char>();

			// Each origin is 3 floats (12 bytes). Reject a count the payload can't hold before allocating
			// or reading, so a crafted packet can't over-allocate or read past the buffer end.
			if ( count * 12 > data.ReadRemaining )
			{
				Log.Warning( $"Ignoring malformed ClientTick from {source}: visibility origin count {(int)count} exceeds payload ({data.ReadRemaining}b remaining, length {data.Length})." );
				return;
			}

			if ( count == 0 )
			{
				if ( source.VisibilityOrigins.Length > 0 )
					source.VisibilityOrigins = [];
			}
			else
			{

				if ( source.VisibilityOrigins.Length != count )
					source.VisibilityOrigins = new Vector3[count];

				for ( var i = 0; i < count; i++ )
				{
					var x = data.Read<float>();
					var y = data.Read<float>();
					var z = data.Read<float>();
					source.VisibilityOrigins[i] = new Vector3( x, y, z );
				}
			}
		}

		// Read and apply the user command from this client
		{
			if ( data.ReadRemaining == 0 )
				return;

			// We should reject user commands from clients if we're not the host
			if ( !Networking.IsHost )
				return;

			// This is a user command directly from another client
			UserCommand cmd = default;
			cmd.Deserialize( ref data, source.Input.Command.Keys );
			source.Input.ApplyUserCommand( cmd );
		}
	}

	private void OnHeartbeatPingMessage( ByteStream data, Connection source )
	{
		if ( IsHost ) return; // Only the host is allowed to send out pings
		if ( !source.IsHost ) return; // Ignore this heartbeat

		var serverRealTime = data.Read<float>();
		var serverGameTime = data.Read<double>();

		// Echo it back to the server, so they can work out our ping
		{
			ByteStream bs = ByteStream.Create( 512 );
			bs.Write( InternalMessageType.HeartbeatPong );
			bs.Write( serverRealTime ); // the time they sent
			source.SendStream( bs, NetFlags.Reliable | NetFlags.SendImmediate );
			bs.Dispose();
		}

		// Tell the game about the new time etc
		GameSystem?.OnHeartbeat( serverGameTime );
	}

	private void OnHeartbeatPongMessage( ByteStream data, Connection source )
	{
		if ( !IsHost ) return; // Only the host accepts replies from pings

		var requestTime = data.Read<float>();
		var rtt = RealTime.Now - requestTime;

		if ( rtt < 0 )
		{
			Log.Warning( "Round-trip time error! Round-trip time was less than zero." );
			return;
		}

		// Cap the max, because it could get silly
		if ( rtt > 2.0f ) rtt = 2.0f;

		source.UpdateRtt( rtt );
	}
}
