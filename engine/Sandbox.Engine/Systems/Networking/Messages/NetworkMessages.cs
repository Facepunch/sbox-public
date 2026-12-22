namespace Sandbox.Network;

[Expose]
struct ChannelInfo
{
	public Guid Id { get; set; }
}

[Expose]
struct KickMsg
{
	public string Reason { get; set; }
}

[Expose]
struct RestartHandshakeMsg
{

}

[Expose]
public struct HostStats
{
	public float OutBytesPerSecond { get; set; }
	public float InBytesPerSecond { get; set; }
	public ushort Fps { get; set; }
}

[Expose]
struct ServerNameMsg
{
	public string Name { get; set; }
}

[Expose]
struct ServerDataMsg
{
	public string Name { get; set; }
	public string Value { get; set; }
}

[Expose]
struct MapNameMsg
{
	public string Name { get; set; }
}

[Expose]
struct ServerInfo
{
	public Dictionary<string, string> ServerData { get; set; }
	public string ServerName { get; set; }
	public string MapName { get; set; }
	public ChannelInfo Host { get; set; }
	public ulong HostSteamId { get; set; }
	public ChannelInfo Assigned { get; set; }
	public int MaxPlayers { get; set; }
	public int EngineVersion { get; set; }
	public string GamePackage { get; set; }

	/// <summary>
	/// The Workshop item used by the host's game, or zero for a game loaded from another source.
	/// </summary>
	public ulong GameWorkshopId { get; set; }

	/// <summary>
	/// Which version of the game's workshop item the host has (<see cref="Storage.GetInstalledVersion"/>), or 0 if
	/// it isn't installed from the workshop. Clients with a different revision compare asset manifests during join.
	/// </summary>
	public long GameWorkshopVersion { get; set; }

	public string Map { get; set; }
	public Guid HandshakeId { get; set; }

	/// <summary>
	/// If true then this host is being run from an editor, as such the assemblies
	/// are sent via network tables and loading assemblies from the package is not required.
	/// </summary>
	public bool IsDeveloperHost { get; set; }

	/// <summary>
	/// If true the host hands the game to another peer when it leaves.
	/// </summary>
	public bool HostMigration { get; set; }

	/// <summary>
	/// The host is a dedicated server rather than a player.
	/// </summary>
	public bool IsDedicatedServer { get; set; }

	/// <summary>
	/// The client has to send the server's password (sv_password) to get in.
	/// </summary>
	public bool PasswordRequired { get; set; }
}

/// <summary>
/// The host is about to leave. If <see cref="SuccessorId"/> is set that peer takes over,
/// otherwise the game is over.
/// </summary>
[Expose]
struct HostLeavingMsg
{
	public Guid SuccessorId { get; set; }
}

/// <summary>
/// Peer received <see cref="HostLeavingMsg"/> and everything sent before it.
/// </summary>
[Expose]
struct HostLeavingAckMsg
{
}

/// <summary>
/// Sent through the host when a direct route to a peer starts working: everything we sent through the host
/// before this has arrived once it does.
/// </summary>
[Expose]
struct DirectRouteMsg
{
	public Guid Token { get; set; }
}

/// <summary>
/// Peer received <see cref="DirectRouteMsg"/>.
/// </summary>
[Expose]
struct DirectRouteAckMsg
{
	public Guid Token { get; set; }
}

/// <summary>
/// The leaving host gives the successor the game.
/// </summary>
[Expose]
struct HostHandoffMsg
{
	public SnapshotMsg Snapshot { get; set; }
}

/// <summary>
/// Who the game lets in, sent to the successor just before <see cref="HostHandoffMsg"/> so it keeps
/// the game private. Separate because the handoff is encoded by a serializer that only knows snapshot types.
/// </summary>
[Expose]
struct HostAccessMsg
{
	public LobbyPrivacy Privacy { get; set; }
	public string Password { get; set; }
	public ulong[] InvitedJoiners { get; set; }
	public ulong[] AdmittedJoiners { get; set; }
}

/// <summary>
/// A player in the game invited someone - the host should let them in.
/// </summary>
[Expose]
struct AllowJoinMsg
{
	public ulong SteamId { get; set; }
}

/// <summary>
/// The host has the invite from <see cref="AllowJoinMsg"/>.
/// </summary>
[Expose]
struct AllowJoinAckMsg
{
	public ulong SteamId { get; set; }
}

[Expose]
struct HostHandoffAckMsg
{
}

/// <summary>
/// The new host's snapshot for a peer to rebuild from.
/// </summary>
[Expose]
struct HostResyncMsg
{
	public Guid PreviousHostId { get; set; }
	public SnapshotMsg Snapshot { get; set; }
	public List<string> MountedVPKs { get; set; }

	/// <summary>
	/// Load it as a joiner: what peers send waits until it's loaded, and the host lets us in after.
	/// </summary>
	public bool AsJoin { get; set; }
}

[Expose]
struct HostResyncDoneMsg
{
	/// <summary>
	/// Ours, from the host that let us start joining. A new host doesn't have it for anyone it didn't let in itself.
	/// </summary>
	public Guid HandshakeId { get; set; }

	/// <summary>
	/// A host let us in, see <see cref="Activate"/>.
	/// </summary>
	public bool Active { get; set; }
}

/// <summary>
/// A console command was run on a client but is being forwarded to the server. This is the message
/// that contains the details of that command.
/// </summary>
[Expose]
struct ServerCommand
{
	public string Command { get; set; }
	public string Args { get; set; }
}

/// <summary>
/// A UserInfo ConVar value was changed on a client. This message is intended for the host so that they
/// can propagate this change to all clients.
/// </summary>
[Expose]
struct UserInfoUpdate
{
	public string Command { get; set; }
	public string Value { get; set; }
}

/// <summary>
/// A simple log message packet. This is used by <see cref="Connection.SendLog"/> when logging
/// to another client's console.
/// </summary>
[Expose]
struct LogMsg
{
	public string Message { get; set; }
	public byte Level { get; set; }
}

[Expose]
sealed class Welcome : BytePack.ISerializer
{
	public Guid HandshakeId { get; set; }
	public ulong SceneResource { get; set; }

	// Welcome was a raw Guid in 1132. 1134 appends the scene resource id.
	static object BytePack.ISerializer.BytePackRead( ref ByteStream bs, Type targetType )
	{
		var id = bs.Read<Guid>();
		return new Welcome { HandshakeId = id, SceneResource = bs.ReadRemaining == 0 ? 0 : bs.Read<ulong>() };
	}

	static void BytePack.ISerializer.BytePackWrite( object value, ref ByteStream bs )
	{
		var msg = (Welcome)value;
		bs.Write( msg.HandshakeId );
		bs.Write( msg.SceneResource );
	}
}

[Expose]
public record struct NetworkFile( string Name, byte[] Content )
{

}

[Expose]
internal record struct RequestCodeArchive( string Name, ulong Checksum );

[Expose]
public struct MountedVPKsResponse
{
	public List<string> MountedVPKs { get; set; }
	public Guid HandshakeId { get; set; }
}

[Expose]
struct RequestInitialSnapshot
{
	public Dictionary<string, string> UserData { get; set; }
	public Guid HandshakeId { get; set; }
	public ulong SceneBaseline { get; set; }

	// 1132 uses the same message identity, with just these two fields in BytePack order.
	internal readonly void WriteLegacy( ref ByteStream stream, Internal.TypeLibrary library )
	{
		stream.Write( BytePack.Identifier.Runtime );
		stream.Write( library.GetType<RequestInitialSnapshot>().Identity );
		library.ToBytes( UserData, ref stream );
		library.ToBytes( HandshakeId, ref stream );
	}
}

[Expose]
public struct InitialSnapshotResponse
{
	public SnapshotMsg Snapshot { get; set; }
	public Guid HandshakeId { get; set; }
}

[Expose]
public struct SnapshotMsg
{
	public double Time { get; set; }
	public string SceneData { get; set; }
	public byte[] BlobData { get; set; }
	public List<string> BlobSources { get; set; }
	public List<object> NetworkObjects { get; init; }
	public List<GameObjectSystemData> GameObjectSystems { get; set; }

	internal static SnapshotMsg Create() => new() { GameObjectSystems = [], NetworkObjects = new( 64 ) };

	[Expose]
	public struct GameObjectSystemData
	{
		public byte[] SnapshotData { get; set; }
		public byte[] TableData { get; set; }
		public int Type { get; set; }
		public Guid Id { get; set; }
	}
}

[Expose]
struct ClientReady
{
	public Guid HandshakeId { get; set; }
}

[Expose]
struct Activate
{
	public Guid HandshakeId { get; set; }
}

/// <summary>
/// A peer tells the host it saw someone start joining, after everything it sent before.
/// </summary>
[Expose]
struct JoinSeenMsg
{
	public Guid ConnectionId { get; set; }

	/// <summary>
	/// Which time the host started letting them in, an answer about an earlier one doesn't count.
	/// </summary>
	public ushort Attempt { get; set; }
}

/// <summary>
/// Sent to the server to tell clients to reconnect. This is sent when
/// the server is changing games, or maps, and wants the current players
/// to follow them to the new game, or map.
/// We send the Game and Map to the best of our knowledge, so the client
/// can maybe preload them, while we are.
/// </summary>
[Expose]
public struct ReconnectMsg
{
	public string Game { get; set; }
	public string Map { get; set; }
}
