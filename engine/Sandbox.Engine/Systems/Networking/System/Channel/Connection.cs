using Sandbox.Network;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Sandbox;

/// <summary>
/// A connection, usually to a server or a client.
/// </summary>
[Expose, ActionGraphIgnore]
public abstract partial class Connection : BytePack.ISerializer
{
	/// <summary>
	/// Travels as its id and resolves to the receiver's connection object.
	/// </summary>
	static void BytePack.ISerializer.BytePackWrite( object value, ref ByteStream bs )
	{
		bs.Write( value is Connection connection ? connection.Id : Guid.Empty );
	}

	static object BytePack.ISerializer.BytePackRead( ref ByteStream bs, Type targetType )
	{
		var id = bs.Read<Guid>();
		return id == Guid.Empty ? null : Find( id );
	}

	/// <summary>
	/// Send one wire packet. A transport that sends it later than this call takes a reference to it, see <see cref="NetPacket"/>.
	/// </summary>
	internal abstract void InternalSend( NetPacket packet, NetFlags flags );
	internal abstract void InternalRecv( NetworkSystem.MessageHandler handler );
	internal abstract void InternalClose( int closeCode, string closeReason );

	/// <summary>
	/// Called when we receive <see cref="ServerInfo"/> from this <see cref="Connection"/>.
	/// </summary>
	/// <param name="userInfo">Our outgoing <see cref="UserInfo"/> data.</param>
	/// <param name="serverInfo"></param>
	/// <returns>Whether or not we want to continue to connect.</returns>
	internal virtual bool OnReceiveServerInfo( ref UserInfo userInfo, ServerInfo serverInfo )
	{
		return true;
	}

	/// <summary>
	/// Called when we receive <see cref="UserInfo"/> from this <see cref="Connection"/>.
	/// </summary>
	/// <param name="info"></param>
	/// <returns>Whether or not we want to allow this connection</returns>
	internal virtual async Task<bool> OnReceiveUserInfo( UserInfo info )
	{
		// Wait for inventory verification before connection completes
		if ( info.InventoryBlob?.Length > 0 )
			await ProcessInventoryBlobAsync( info.InventoryBlob );

		return true;
	}

	/// <summary>
	/// Is there no room for them on the server? Asked after the game had a chance to let them wait.
	/// </summary>
	internal virtual bool IsServerFull => false;

	/// <summary>
	/// Get whether this connection has a specific permission.
	/// </summary>
	public virtual bool HasPermission( string permission )
	{
		// The host has every permission by default.
		return IsHost;
	}

	/// <summary>
	/// This connection's unique identifier.
	/// </summary>
	[ActionGraphInclude]
	public Guid Id { get; protected set; }

	/// <summary>
	/// A unique identifier that is set when the connection starts handshaking. This identifier will
	/// be passed into all handshake messages, so that if a new handshaking process starts while one
	/// is already active, old handshake messages will be ignored.
	/// </summary>
	internal Guid HandshakeId { get; set; }

	/// <summary>
	/// When the host started their handshake, a <see cref="System.Diagnostics.Stopwatch"/> timestamp. 0 for one it hasn't.
	/// </summary>
	internal long JoinStarted { get; set; }

	/// <summary>
	/// Set while the game lets them wait, see <see cref="Component.INetworkListener.OnConnecting"/>. Cancelled when they leave.
	/// </summary>
	internal System.Threading.CancellationTokenSource JoinWait { get; set; }

	/// <summary>
	/// They left or started over, so the game can stop waiting.
	/// </summary>
	internal void EndJoinWait()
	{
		var wait = JoinWait;
		JoinWait = null;

		try
		{
			wait?.Cancel();
		}
		catch ( Exception e )
		{
			// Game code that registered on the token
			Log.Error( e, "Exception when a waiting player left" );
		}
	}

	/// <summary>
	/// Why the connection ended, as the transport knows it. Null when it doesn't say.
	/// </summary>
	internal string EndReason { get; set; }

	/// <summary>
	/// The <see cref="NetworkSystem"/> this connection belongs to.
	/// </summary>
	internal NetworkSystem System { get; set; }

	/// <summary>
	/// An array of Pvs sources from this connection.
	/// </summary>
	internal Vector3[] VisibilityOrigins = [];

	/// <summary>
	/// Calculate the closest distance (squared) to a position based on the Pvs sources from
	/// this <see cref="Connection"/>.
	/// </summary>
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	public float DistanceSquared( Vector3 position )
	{
		if ( VisibilityOrigins == null || VisibilityOrigins.Length == 0 )
			return float.PositiveInfinity;

		var minSq = float.PositiveInfinity;
		var sources = VisibilityOrigins;
		var count = sources.Length;

		for ( var i = 0; i < count; i++ )
		{
			var source = VisibilityOrigins[i];
			var distance = source.DistanceSquared( position );

			if ( distance > minSq )
				continue;

			if ( distance == 0f )
				return 0f;

			minSq = distance;
		}

		return minSq;
	}

	/// <summary>
	/// Calculate the closest distance to a position based on the Pvs sources from
	/// this <see cref="Connection"/>.
	/// </summary>
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	internal float Distance( Vector3 position )
	{
		return MathF.Sqrt( DistanceSquared( position ) );
	}

	/// <summary>
	/// Can this connection spawn networked objects?
	/// </summary>
	public bool CanSpawnObjects
	{
		get => IsHost || (Info?.CanSpawnObjects ?? true);
		set
		{
			Assert.True( Networking.IsHost );

			var info = Info;
			if ( info is null ) return;
			if ( info.CanSpawnObjects == value ) return;

			info.CanSpawnObjects = value;
			info.UpdateStringTable();
		}
	}

	/// <summary>
	/// Can this connection refresh networked objects that they own?
	/// </summary>
	public bool CanRefreshObjects
	{
		get => IsHost || (Info?.CanRefreshObjects ?? true);
		set
		{
			Assert.True( Networking.IsHost );

			var info = Info;
			if ( info is null ) return;
			if ( info.CanRefreshObjects == value ) return;

			info.CanRefreshObjects = value;
			info.UpdateStringTable();
		}
	}

	/// <summary>
	/// Can this connection destroy networked objects they own?
	/// </summary>
	public bool CanDestroyObjects
	{
		get => IsHost || (Info?.CanDestroyObjects ?? true);
		set
		{
			Assert.True( Networking.IsHost );

			var info = Info;
			if ( info is null ) return;
			if ( info.CanDestroyObjects == value ) return;

			info.CanDestroyObjects = value;
			info.UpdateStringTable();
		}
	}

	/// <summary>
	/// Can this connection send ActionGraph / Doo scripts?
	/// </summary>
	internal bool CanSendScripts => IsHost;

	public virtual float Latency => 0;

	/// <summary>
	/// The player's name.
	/// </summary>
	/// <seealso cref="DisplayName"/>
	[ActionGraphInclude]
	public string Name
	{
		get
		{
			if ( IsDedicatedServer ) return "Server";

			return Preferences.StreamerMode
				? Utility.Steam.GetAnonymousName( SteamId )
				: Info?.Name ?? "Unknown Player";
		}
	}

	/// <summary>
	/// True if this connection is a dedicated server host rather than a player.
	/// </summary>
	[ActionGraphInclude]
	public bool IsDedicatedServer => IsHost && Networking.IsDedicatedServer;

	[ActionGraphInclude]
	public virtual float Time => 0.0f;

	[ActionGraphInclude]
	public virtual string Address => "unknown";

	[ActionGraphInclude]
	public virtual bool IsHost => System is not null && System.HostConnection == this;

	/// <summary>
	/// True if this connection was established and has since dropped.
	/// </summary>
	internal virtual bool IsConnectionLost => false;

	/// <summary>
	/// True if this channel is still currently connecting.
	/// </summary>
	[ActionGraphInclude]
	public bool IsConnecting => State <= ChannelState.Snapshot;

	/// <summary>
	/// True if this channel is fully connnected and fully logged on.
	/// </summary>
	[ActionGraphInclude]
	public bool IsActive => State == ChannelState.Connected;

	private int _messagesSent;
	private int _messagesReceived;

	/// <summary>
	/// How many messages have been sent to this connection?
	/// </summary>
	public int MessagesSent
	{
		get => Interlocked.CompareExchange( ref _messagesSent, 0, 0 );
		internal set => Interlocked.Exchange( ref _messagesSent, value );
	}

	/// <summary>
	/// How many messages have been received from this connection?
	/// </summary>
	public int MessagesRecieved
	{
		get => Interlocked.CompareExchange( ref _messagesReceived, 0, 0 );
		internal set => Interlocked.Exchange( ref _messagesReceived, value );
	}

	/// <summary>
	/// Kick this <see cref="Connection"/> from the server. Only the host can kick clients.
	/// </summary>
	/// <param name="reason">The reason to display to this client.</param>
	public virtual void Kick( string reason )
	{
		Assert.NotNull( System );

		if ( !System.IsHost )
			return;

		if ( string.IsNullOrWhiteSpace( reason ) )
			reason = "Kicked";

		// TODO: do we immediately close this connection locally
		// instead of waiting for a disconnection message?

		SendMessage( new KickMsg
		{
			Reason = reason
		} );
	}

	/// <summary>
	/// Tell someone who is waiting to join what they're waiting for, on their loading screen.
	/// Only works on the host, during <see cref="Component.INetworkListener.OnConnecting"/>.
	/// </summary>
	/// <param name="title">The line where the loading screen says what it's doing, such as "You are number 4 in line".</param>
	/// <param name="detail">Smaller, under the title, such as "About 6 minutes".</param>
	public void SetJoinStatus( string title, string detail = null )
	{
		Assert.True( Networking.IsHost );

		if ( JoinWait is null )
			return;

		SendMessage( new JoinStatusMsg { HandshakeId = HandshakeId, Title = title, Detail = detail } );
	}

	/// <summary>
	/// Log a message to the console for this connection.
	/// </summary>
	public void SendLog( LogLevel level, string message )
	{
		if ( Local == this || System is null )
		{
			switch ( level )
			{
				case LogLevel.Info:
					Log.Info( message );
					break;
				case LogLevel.Warn:
					Log.Warning( message );
					break;
				case LogLevel.Error:
					Log.Error( message );
					break;
			}

			return;
		}

		var msg = new LogMsg { Level = (byte)level, Message = message };
		SendMessage( msg, NetFlags.Reliable );
	}

	internal void InitializeSystem( NetworkSystem parent )
	{
		System = parent;
	}

	internal void SendMessage<T>( InternalMessageType type, T t )
	{
		Assert.NotNull( System );

		var msg = ByteStream.Create( 256 );
		msg.Write( type );

		System.Serialize( t, ref msg );

		SendStream( msg );
		msg.Dispose();
	}

	/// <summary>
	/// Get stats about this connection such as bandwidth usage and how many packets are being
	/// sent and received.
	/// </summary>
	public virtual ConnectionStats Stats => default;

	/// <summary>
	/// The Steam relay POP this connection goes through and the peer's data center, or null if it isn't a Steam connection.
	/// </summary>
	internal virtual string RelayRoute => null;

	internal static string DescribeRelayRoute( string relay, string remote )
	{
		var route = string.IsNullOrEmpty( relay ) ? "direct" : relay;
		return string.IsNullOrEmpty( remote ) ? route : $"{route} (peer near {remote})";
	}

	/// <summary>
	/// Send a message to this connection.
	/// </summary>
	public void SendMessage<T>( T t )
	{
		SendMessage( t, NetFlags.Reliable );
	}

	internal void SendMessage<T>( T t, NetFlags flags )
	{
		Assert.NotNull( System );

		var msg = ByteStream.Create( 256 );
		msg.Write( InternalMessageType.Packed );

		System.Serialize( t, ref msg );

		SendStream( msg, flags );
		msg.Dispose();
	}

	/// <summary>
	/// Encode and send a message. Peers behind the host get it through the host before it's encoded.
	/// All other code should prefer calling <see cref="Send(NetPacket, NetFlags)"/> with an already-encoded packet.
	/// </summary>
	internal void SendStream( ByteStream stream, NetFlags flags = NetFlags.Reliable )
	{
		if ( RelayFor( flags ) && (!HasPendingSends || (flags & NetFlags.Reliable) == 0) )
		{
			System?.SendMulticast( [Id], stream.ToSpan(), flags );
			return;
		}

		var packet = EncodePacket( stream );
		try { Send( packet, flags ); }
		finally { packet.Release(); }
	}

	/// <summary>
	/// Send an already wire-encoded payload. Chunks it into <see cref="MaxChunkSize"/> packets
	/// if the payload exceeds the threshold and the message is reliable.
	/// </summary>
	internal const int MaxChunkSize = 128 * 1024; // ~quarter of Steam's k_cbMaxSteamNetworkingSocketsMessageSizeSend

	// The most chunks a receiver puts back together, so 128 MB a message
	internal const int MaxChunks = 1024;

	internal void Send( NetPacket encoded, NetFlags flags )
	{
		byte[][] packets = null;
		Send( encoded, flags, ref packets );
	}

	/// <summary>
	/// Like <see cref="Send(NetPacket, NetFlags)"/>, but any chunks built for <paramref name="encoded"/> are kept in
	/// <paramref name="packets"/> so a broadcast can hand the same ones to every recipient. The caller still owns
	/// <paramref name="encoded"/>.
	/// </summary>
	internal void Send( NetPacket encoded, NetFlags flags, ref byte[][] packets )
	{
		if ( sendsClosed )
		{
			return;
		}
		if ( RelayFor( flags ) && (!HasPendingSends || (flags & NetFlags.Reliable) == 0) )
		{
			System?.SendMulticast( [Id], Decode( encoded.Span ), flags, counted: true );
			return;
		}

		// Each connection's copy, by what it carries
		if ( encoded.WireName is not null )
			NetworkDebugSystem.TrackWire( encoded.WireName, encoded.Length, outbound: true, decoded: encoded.DecodedLength );

		// What we hold for the host is only the reliable ones, see PaceRelayed
		if ( HasPendingSends && (!IsHost || (flags & NetFlags.Reliable) != 0) )
		{
			// Keep the complete message so it can be sent through either route when drained.
			QueueSend( Task.FromResult<byte[][]>( [encoded.Span.ToArray()] ), flags );
			return;
		}

		var isReliable = (flags & NetFlags.Reliable) != 0;

		if ( !isReliable || encoded.Length <= MaxChunkSize )
		{
			InternalSend( encoded, flags );
			return;
		}

		packets ??= CreatePackets( encoded.Span, flags );

		foreach ( var chunk in packets )
		{
			var packet = NetPacket.Wrap( chunk );
			InternalSend( packet, flags );
			packet.Release();
		}
	}

	/// <summary>
	/// This is called on a worker thread and should handle any threaded processing of messages.
	/// </summary>
	internal virtual void ProcessMessagesInThread()
	{

	}

	internal void GetIncomingMessages( NetworkSystem.MessageHandler handler )
	{
		InternalRecv( handler );
	}

	internal void Close( int reasonCode, string reasonString )
	{
		if ( sendsClosed )
		{
			return;
		}
		sendsClosed = true;
		JoinBaseline = null;
		sendCancellation?.Cancel();
		sendCancellation?.Dispose();
		sendCancellation = null;
		pendingSends.Clear();
		_chunkBufferLength = -1;
		InternalClose( reasonCode, reasonString );
	}

	ChannelState InternalState { get; set; }

	/// <summary>
	/// Current internal progression of this connection.
	/// </summary>
	internal ChannelState State
	{
		get
		{
			return Info?.State ?? InternalState;
		}
		set
		{
			InternalState = value;

			var info = Info;
			if ( info is null ) return;
			if ( info.State == value ) return;

			info.State = value;
			info.UpdateStringTable();
		}
	}

	/// <summary>
	/// Connection progress serialized by the connection-info string table.
	/// Explicit registration is required because this is an internal nested type.
	/// </summary>
	[Expose]
	internal enum ChannelState
	{
		Unconnected,
		LoadingServerInformation,
		Welcome,
		MountVPKs,
		Snapshot,
		Connected,
	}

	public override string ToString() => Name;

	/// <summary>
	/// Generate an ID for this connection. This is called by the server to allocate
	/// the connection an identifier. We're avoiding sequential, allocated ids because
	/// who needs to deal with that bullshit.
	/// </summary>
	internal void GenerateConnectionId()
	{
		Id = Guid.NewGuid();
	}

	/// <summary>
	/// Update this channel's info. Usually called from the host.
	/// </summary>
	internal void UpdateFrom( ChannelInfo host )
	{
		Id = host.Id;
	}

	/// <summary>
	/// Called once a second.
	/// </summary>
	internal virtual void Tick( NetworkSystem parent )
	{

	}

	/// <summary>
	/// The ping of this connection (in milliseconds.)
	/// </summary>
	[ActionGraphInclude]
	public float Ping => Info?.Ping ?? 0f;

	/// <summary>
	/// The server has worked out the round trip time on a connection using the heartbeat.
	/// We want to keep a sliding window of this timing and use it to predict the latency.
	/// </summary>
	internal void UpdateRtt( float rtt )
	{
		Info?.UpdatePing( (rtt * 1000f * 0.5f).CeilToInt() );
	}

	internal ConnectionInfo Info => FindConnectionInfo( Id ) ?? PreInfo;

	/// <summary>
	/// The host starts letting them in again. Peers that see it name the attempt, see <see cref="JoinSeenMsg"/>.
	/// </summary>
	internal ushort NextJoinAttempt()
	{
		var info = Info;
		if ( info is null )
			return 0;

		info.JoinAttempt++;
		info.UpdateStringTable();
		return info.JoinAttempt;
	}

	/// <summary>
	/// The connection info before connection is added
	/// </summary>
	internal ConnectionInfo PreInfo { get; set; }

	/// <summary>
	/// Last <see cref="DisplayName"/> source and its filtered result. Steam's text filter is a native call,
	/// and UI like nameplates and scoreboards reads the display name of every player every frame.
	/// </summary>
	sealed record FilteredName( string Source, ulong SteamId, string Value );
	FilteredName _filteredName;

	/// <summary>
	/// The player's name but with any potential nicknames or naughty words filtered out.
	/// You don't want to be using this in serverside logic really.
	/// </summary>
	/// <seealso cref="Name"/>
	[ActionGraphInclude]
	public string DisplayName
	{
		get
		{
			if ( IsDedicatedServer ) return Name;

			string source = null;
			if ( Sandbox.SteamApi.SteamFriends.IsInstalled )
			{
				var personaName = FriendInfo.DisplayName;
				if ( !string.IsNullOrWhiteSpace( personaName ) )
					source = personaName;
			}

			source ??= Name;
			var steamId = SteamId;

			// Filter again only when the name or account changes
			var cached = _filteredName;
			if ( cached is not null && cached.SteamId == steamId.ValueUnsigned && string.Equals( cached.Source, source, StringComparison.Ordinal ) )
				return cached.Value;

			var filtered = Utility.Steam.FilterName( source, steamId );
			_filteredName = new FilteredName( source, steamId.ValueUnsigned, filtered );
			return filtered;
		}
	}

	/// <summary>
	/// The Steam Id of this connection. For a dedicated server this is the game server's Steam Id.
	/// Clients get the host's Steam Id from the host itself, so it isn't verified on IP connections.
	/// </summary>
	[ActionGraphInclude]
	public SteamId SteamId => Info?.SteamId ?? FallbackSteamId;

	/// <summary>
	/// The Steam Id the host sent us in its <see cref="ServerInfo"/>. Dedicated servers have no
	/// <see cref="ConnectionInfo"/>, so this is the only place clients get their Steam Id from.
	/// </summary>
	internal SteamId HostSteamId { get; set; }

	SteamId FallbackSteamId
	{
		get
		{
			if ( this is LocalConnection && Application.IsDedicatedServer )
			{
				// Still the uninitialized default until the game server has logged on
				var steamId = Utility.Steam.SteamId;
				return steamId.AccountType == SteamId.AccountTypes.Invalid ? default : steamId;
			}

			return HostSteamId;
		}
	}

	/// <summary>
	/// Steam friend information for this connection.
	/// This is not available on the dedicated server.
	/// </summary>
	public Friend FriendInfo
	{
		get
		{
			if ( SteamId.ValueUnsigned == 0 )
				return default;

			if ( field.Id != SteamId.ValueUnsigned )
				field = new( SteamId.ValueUnsigned );

			return field;
		}
	}

	/// <summary>
	/// The SteamID of the account that actually owns the game in a Steam Family.
	/// If not in a Steam Family this is the same as <see cref="SteamId"/>
	/// </summary>
	/// <remarks>
	/// This is only valid on the host.
	/// </remarks>
	public SteamId OwnerSteamId { get; internal set; }

	/// <summary>
	/// The Id of the party that this user is a part of. This can be used to compare to other users to 
	/// group them into parties.
	/// </summary>
	[ActionGraphInclude]
	public SteamId PartyId => Info?.PartyId ?? default;

	public DateTimeOffset ConnectionTime => Info?.ConnectionTime ?? default;

	[ActionGraphInclude]
	public string GetUserData( string key ) => Info?.GetUserData( key ) ?? default;

	private HashSet<int> _verifiedInventoryItems;

	/// <summary>
	/// Check if this connection has a specific inventory item in their Steam Inventory
	/// </summary>
	public bool HasInventoryItem( int definitionId )
	{
		if ( this == Local )
			return Services.Inventory.HasItem( definitionId );

		return _verifiedInventoryItems?.Contains( definitionId ) ?? false;
	}

	private async Task ProcessInventoryBlobAsync( byte[] blob )
	{
		using var result = SteamNative.Inventory.Deserialize( blob );
		if ( result.IsNull )
		{
			Log.Warning( $"Connection {Name}: inventory blob deserialization failed" );
			return;
		}

		// Steam might take a sec to verify the inventory proof...
		if ( await Services.Inventory.ReadItemsAsync( result, global::System.TimeSpan.FromSeconds( 5 ) ) is not { } items )
		{
			Log.Warning( $"Connection {Name}: inventory result not OK after deserialization" );
			return;
		}

		_verifiedInventoryItems = items.Select( x => x.DefinitionId ).ToHashSet();
	}

	/// <summary>
	/// New, updated UserInfo data arrived. Replace our old data with this.
	/// </summary>
	internal void UpdateUserData( Dictionary<string, string> userData )
	{
		Info?.UpdateUserData( userData );
	}

	/// <summary>
	/// Set or update an individual UserInfo data key.
	/// </summary>
	/// <param name="key"></param>
	/// <param name="value"></param>
	internal void SetUserData( string key, string value )
	{
		Info?.SetUserData( key, value );
	}
}
