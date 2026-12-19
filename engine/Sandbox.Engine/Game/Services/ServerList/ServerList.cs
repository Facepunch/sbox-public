using Sandbox.Engine;
using System.Text.Json;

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
		var entry = JsonSerializer.Deserialize<Entry>( json );
		var tags = entry.Tags;
		var protocol = 0;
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

		// Steam's tag filters are conjunctive. Match either supported protocol here.
		if ( !anyProtocol && !Protocol.CanJoin( protocol ) )
			return;

		Array.Resize( ref tags, count );
		entry.Tags = tags;
		Add( entry );
	}

	internal void OnFinished()
	{
		IsQuerying = false;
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
		public ulong SteamId { get; set; }
		public string Map { get; set; }
		public string Game { get; set; }
		public int GameVersion { get; set; }
		public string Name { get; set; }
		public string[] Tags { get; set; }
		public int Players { get; set; }
		public int MaxPlayers { get; set; }
		public int Ping { get; set; }
		public int Tick { get; set; }
		public bool HasPassword { get; set; }
	}
}
