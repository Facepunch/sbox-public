using Sandbox.Engine;
using System.Text.Json;
using System.Threading;

namespace Sandbox.Services;

/// <summary>
/// Discovers Steam game servers that match the selected filters.
/// </summary>
public class ServerList : List<ServerList.Entry>, IDisposable, IWeakInteropHandle
{
	SteamNative.ServerList serverlist;
	readonly bool anyProtocol;

	/// <summary>
	/// Creates a server list filtered to protocols this client can join.
	/// </summary>
	public ServerList() : this( false )
	{
	}

	/// <summary>
	/// Include unsupported protocols when the browser wants to show outdated servers.
	/// </summary>
	internal ServerList( bool anyProtocol )
	{
		Sandbox.InteropSystem.AllocWeak( this );

		this.anyProtocol = anyProtocol;
		serverlist = SteamNative.ServerList.Create( this );
	}

	~ServerList()
	{
		MainThread.QueueDispose( this );
	}

	/// <summary>
	/// Whether Steam is still collecting results for this query.
	/// </summary>
	public bool IsQuerying { get; private set; }
	uint IWeakInteropHandle.InteropHandle { get; set; }

	/// <summary>
	/// Replaces the list with matching internet servers.
	/// </summary>
	public void Query() => StartQuery( lan: false );

	/// <summary>
	/// Servers on the local network instead of the internet's, matched to the same filters
	/// </summary>
	internal void QueryLan() => StartQuery( lan: true );

	void StartQuery( bool lan )
	{
		ObjectDisposedException.ThrowIf( serverlist.IsNull, this );
		Clear();
		IsQuerying = true;
		serverlist.StartQuery( lan );
	}

	/// <summary>
	/// Internet queries share what Steam last told us, and only ask it for new servers once a minute. Call this when
	/// someone asks to refresh, and the next query looks for new servers too - unless the last one only just did.
	/// </summary>
	public static void Invalidate() => SteamNative.ServerList.Invalidate();

	/// <summary>
	/// Adds a Steam matchmaking filter to this list.
	/// </summary>
	public void AddFilter( string key, string value )
	{
		serverlist.AddFilter( key, value );
	}

	internal void OnServerResponded( string json )
	{
		var entry = ParseResponse( json, out var protocol );

		// Steam's tag filters are conjunctive. Match either supported protocol here.
		if ( anyProtocol || Protocol.CanJoin( protocol ) )
			Add( entry );
	}

	internal static Entry ParseResponse( string json, out int protocol )
	{
		var entry = JsonSerializer.Deserialize<Entry>( json );

		// Steam includes bots in both occupancy and capacity. Remove the same slots from each.
		var bots = Math.Clamp( entry.BotPlayers, 0, Math.Max( entry.Players, 0 ) );
		entry.Players -= bots;
		entry.MaxPlayers = Math.Max( 0, entry.MaxPlayers - bots );

		var tags = entry.Tags;
		protocol = 0;
		int count = 0;
		foreach ( var tag in tags )
		{
			var separator = tag.IndexOf( ':' );
			if ( separator >= 0 && !tag.AsSpan( separator + 1 ).Contains( ':' ) )
			{
				var value = tag.AsSpan( separator + 1 );
				switch ( tag.AsSpan( 0, separator ) )
				{
					case "protocol":
						int.TryParse( value, out protocol );
						break;
					case "game":
						entry.Game = value.ToString().ToLower();
						continue;
					case "gameversion":
						if ( int.TryParse( value, out var version ) )
							entry.GameVersion = version;
						continue;
					case "tick":
						if ( int.TryParse( value, out var tick ) )
							entry.Tick = tick;
						continue;
				}
			}

			tags[count++] = tag;
		}

		Array.Resize( ref tags, count );
		entry.Tags = tags;
		return entry;
	}

	internal void OnFinished()
	{
		IsQuerying = false;
	}

	static readonly Dictionary<ulong, TaskCompletionSource<bool?>> playerRequests = new();
	static ulong lastPlayerRequest;

	// Only Steam's explicit failure callback counts against a server. Local failures are inconclusive.
	internal static async Task<bool?> QueryPlayers( uint address, int queryPort, CancellationToken ct )
	{
		if ( !SteamApi.SteamClient.IsValid ) return null;

		var id = ++lastPlayerRequest;
		var request = new TaskCompletionSource<bool?>( TaskCreationOptions.RunContinuationsAsynchronously );
		playerRequests.Add( id, request );
		try
		{
			if ( !SteamNative.ServerList.RequestPlayers( address, queryPort, id ) )
				return null;

			return await request.Task.WaitAsync( TimeSpan.FromSeconds( 10 ), ct );
		}
		catch ( TimeoutException )
		{
			return null;
		}
		finally
		{
			if ( playerRequests.Remove( id ) )
				SteamNative.ServerList.CancelPlayers( id );
		}
	}

	internal static void OnPlayersReceived( ulong requestId, bool responded )
	{
		if ( playerRequests.Remove( requestId, out var request ) )
			request.SetResult( responded );
	}

	internal static void CancelPlayerQueries()
	{
		foreach ( var (id, request) in playerRequests )
		{
			SteamNative.ServerList.CancelPlayers( id );
			request.SetResult( null );
		}
		playerRequests.Clear();
	}

	static readonly Dictionary<ulong, TaskCompletionSource<Dictionary<string, string>>> rulesRequests = new();
	static ulong lastRulesRequest;

	/// <summary>
	/// Ask one server for its rules, the key values it set. Null if it doesn't answer.
	/// </summary>
	internal static Task<Dictionary<string, string>> QueryRules( uint address, int queryPort )
	{
		var request = new TaskCompletionSource<Dictionary<string, string>>();
		var id = ++lastRulesRequest;
		rulesRequests[id] = request;
		SteamNative.ServerList.RequestRules( address, queryPort, id );
		return request.Task;
	}

	internal static void OnRulesReceived( ulong requestId, string json )
	{
		if ( !rulesRequests.Remove( requestId, out var request ) ) return;

		request.SetResult( string.IsNullOrEmpty( json ) ? null : JsonSerializer.Deserialize<Dictionary<string, string>>( json ) );
	}

	/// <summary>
	/// Stops receiving results and releases the Steam query.
	/// </summary>
	public void Dispose()
	{
		if ( !serverlist.IsNull )
		{
			serverlist.Destroy();
			serverlist = default;
		}

		IsQuerying = false;

		InteropSystem.FreeWeak( this );
		GC.SuppressFinalize( this );
	}

	/// <summary>
	/// A server returned by an internet or LAN query.
	/// </summary>
	public struct Entry
	{
		public string IPAddressAndPort { get; set; }

		// Where it answers queries, for QueryRules
		[System.Text.Json.Serialization.JsonInclude] internal uint QueryAddress { get; set; }
		[System.Text.Json.Serialization.JsonInclude] internal int QueryPort { get; set; }
		[System.Text.Json.Serialization.JsonInclude] internal int BotPlayers { get; set; }
		public ulong SteamId { get; set; }
		public string Map { get; set; }
		public string Game { get; set; }
		public int GameVersion { get; set; }
		public string Name { get; set; }
		public string[] Tags { get; set; }
		/// <summary>Reported players excluding bots declared to Steam.</summary>
		public int Players { get; set; }
		/// <summary>Reported capacity excluding the same bot slots as Players.</summary>
		public int MaxPlayers { get; set; }
		public int Ping { get; set; }
		public int Tick { get; set; }
		public bool HasPassword { get; set; }
	}
}
