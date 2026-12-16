using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NativeEngine;
using Sandbox.Engine;
using Sandbox.Services;

namespace Sandbox.Network;


internal static class NetworkConsoleCommands
{
	[ConCmd( "host", ConVarFlags.Protected )]
	public static void StartServer()
	{
		if ( Networking.IsActive )
		{
			Log.Warning( "You are already connected to a server." );
			return;
		}

		Networking.CreateLobby( new() );
	}

	[ConCmd( "joinlobby", ConVarFlags.Protected )]
	public static async Task FindAndJoinLobby()
	{
		Api.Activity.GameRequested( new( "console" ), replace: false );

		var q = Sandbox.SteamApi.SteamMatchmaking.LobbyList
			.WithKeyValue( "lobby_type", "scene" )
			.WithMaxResults( 2000 );

		Log.Info( "Finding best lobby..." );
		var session = Networking.System;
		var lobbies = await q.RequestAsync( default );

		// Something else connected while we were looking
		if ( !ReferenceEquals( Networking.System, session ) )
			return;

		if ( !lobbies.Any() )
		{
			Log.Info( "No lobbies found" );
			return;
		}

		foreach ( var l in lobbies )
		{
			Log.Info( $"{l.Id} / {l.Owner}" );
		}

		var chosen = lobbies.First();
		Networking.Connect( chosen.Id );
	}

	[ConCmd( "connect", ConVarFlags.Protected )]
	public static void ConnectToServer( string target, string password = null )
	{
		// Same as setting password first
		if ( password is not null )
		{
			Networking.Password = password;
		}

		Api.Activity.GameRequested( new( "console" ), replace: false );
		Networking.Connect( target );
	}

	[ConCmd( "servers", ConVarFlags.Protected )]
	public static void Servers()
	{
		QueryServers();
	}

	private static async void QueryServers()
	{
		try
		{
			Log.Info( "Querying servers..." );

			using var ServerList = new ServerList();
			ServerList.Query();

			while ( ServerList.IsQuerying )
			{
				await Task.Yield();
			}

			foreach ( var e in ServerList )
			{
				Log.Info( e.IPAddressAndPort + " SteamId=" + e.SteamId + " Game=" + e.Game + " Map=" + e.Map + " Players=" + e.Players + " MaxPlayers=" + e.MaxPlayers + " Ping=" + e.Ping );
			}
		}
		catch ( Exception e )
		{
			Log.Error( e );
		}
	}

	[ConCmd( "status", ConVarFlags.Protected )]
	public static unsafe void Status()
	{
		if ( Networking.System is null )
		{
			Log.Warning( "Not connected" );
			return;
		}

		var output = new StringBuilder();

		void Section( string title )
		{
			if ( output.Length > 0 ) output.AppendLine();
			output.AppendLine( $"{title}:" );
		}

		void Field( string label, object value )
		{
			output.AppendLine( $"\t{label + ":",-22}\t{value}" );
		}

		var gameLobby = Networking.System.Sockets.OfType<SteamLobbySocket>().FirstOrDefault();
		var lobbyPrivacy = gameLobby is not null
			? gameLobby.SteamLobby.GetData( "access_level" )
			: null;
		var privacyLabel = lobbyPrivacy switch
		{
			nameof( LobbyPrivacy.FriendsOnly ) => "friends only",
			nameof( LobbyPrivacy.Private ) => "private",
			nameof( LobbyPrivacy.Public ) => "public",
			_ => "unknown privacy"
		};
		var playerCount = Networking.System.ConnectionInfo.All.Values.Count( x => x.State == Connection.ChannelState.Connected );
		output.AppendLine( $"{Networking.ServerName} ({privacyLabel})" );
		output.AppendLine( $"'{Application.GameIdent}' on '{Networking.MapName}'" );
		output.AppendLine( $"{playerCount}/{Networking.MaxPlayers} players" );

		var status = Networking.GetSteamRelayStatus( out var debugMsg );
		Section( "Steam Relay" );
		Field( "Availability", status );
		Field( "Details", debugMsg );
		var relays = Networking.System.ConnectionInfo.All.Values
			.Select( x => Networking.System.FindConnection( x.ConnectionId )?.RelayRoute )
			.Where( x => x is not null )
			.Distinct()
			.ToArray();
		Field( "Relay POP", relays.Length > 0 ? string.Join( ", ", relays ) : "No connections" );

		Section( "Socket Information" );
		Field( "Network Id", Connection.Local.Id );
		Field( "Role", Networking.System.IsHost ? "Host" : "Client" );

		int s = 0;
		foreach ( var socket in Networking.System.Sockets )
		{
			output.AppendLine( $"\tSocket {++s}" );
			Field( "Transport", socket );

			if ( socket is SteamLobbySocket lobbySocket )
			{
				var lobby = lobbySocket.SteamLobby;
				var privacy = lobby.GetData( "access_level" );
				Field( "Lobby Id", lobbySocket.LobbySteamId );
				Field( "Owner Steam Id", lobbySocket.HostSteamId );
				Field( "Members", $"{lobby.MemberCount}/{lobby.MaxMembers}" );
				Field( "Advertised Privacy", string.IsNullOrEmpty( privacy ) ? "Unknown" : privacy );
			}
		}

		if ( Networking.System.Connection is Connection connect )
		{
			output.AppendLine( "\tPrimary Connection" );
			Field( "Name", connect.Name );
			Field( "Id", connect.Id );
			Field( "State", connect.State );
			Field( "Address", connect.Address );
			Field( "Time", connect.Time );
			Field( "Latency", connect.Latency );
			Field( "Relay POP", connect.RelayRoute ?? "N/A" );
			Field( "Messages", $"{connect.MessagesSent} sent / {connect.MessagesRecieved} received" );
		}

		Section( "Player Info" );
		var players = Networking.System.ConnectionInfo.All.Values.ToArray();
		var nameWidth = Math.Max( 24, players.Select( x => x.Name?.Length ?? 0 ).DefaultIfEmpty( 0 ).Max() );
		output.AppendLine( $"\t{"Name".PadRight( nameWidth )}  {"Steam Id",-17}  {"State",-24}  {"Connected For",-13}  {"Unsent",-9}  {"Unacked",-9}  {"Quality Out",-11}  {"Connection Id",-36}  Relay POP" );
		foreach ( var info in players )
		{
			var connectedMinutes = (long)Math.Max( 0, (DateTimeOffset.UtcNow - info.ConnectionTime).TotalMinutes );
			var connection = Networking.System.FindConnection( info.ConnectionId );
			var stats = connection?.Stats ?? default;
			output.AppendLine( $"\t{(info.Name ?? "").PadRight( nameWidth )}  {info.SteamId,-17}  {info.State,-24}  {connectedMinutes + "m",-13}  {stats.PendingReliableBytes.FormatBytes(),-9}  {stats.UnackedReliableBytes.FormatBytes(),-9}  {stats.RemoteConnectionQuality,-11:0.00}  {info.ConnectionId,-36}  {connection?.RelayRoute}" );
		}
		if ( players.Length == 0 ) output.AppendLine( "\tNone" );

		Log.Info( output.ToString() );
	}

	[ConCmd( "net_dump_snapshot", ConVarFlags.Protected | ConVarFlags.Cheat, Help = "Write the snapshot a joining player would be sent to the data folder, with a size breakdown" )]
	public static void DumpSnapshot()
	{
		var system = Networking.System;
		if ( system?.GameSystem is not SceneNetworkSystem sceneSystem || !system.IsHost )
		{
			Log.Warning( "Host a game first, the snapshot comes from the host." );
			return;
		}

		using var sceneScope = sceneSystem.PushScope();
		var scene = Game.ActiveScene;

		// No connection, so nothing is culled and no peer's state changes
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		var capture = sceneSystem.CaptureForDump();
		var captureTime = System.Diagnostics.Stopwatch.GetElapsedTime( start );
		var snapshot = capture.Materialize();

		var stream = ByteStream.Create( 1024 );
		int rawBytes, wireBytes, fullBytes;
		var baseline = SnapshotBaseline.Reader( scene.Source as SceneFile )?.Invoke();
		try
		{
			stream.Write( InternalMessageType.Packed );
			system.Serialize( new InitialSnapshotResponse { Snapshot = snapshot }, ref stream );
			rawBytes = stream.Length;
			wireBytes = fullBytes = Connection.EncodeSnapshot( stream.ToSpan(), count: false ).Length;
			if ( baseline is not null )
				wireBytes = Connection.EncodeSnapshot( stream.ToSpan(), baseline, count: false ).Length;
		}
		finally
		{
			stream.Dispose();
		}

		var folder = $"snapshot_dump_{DateTime.Now:yyyyMMdd_HHmmss}";
		FileSystem.Data.CreateDirectory( $"{folder}/objects" );
		FileSystem.Data.WriteAllText( $"{folder}/scene.json", Indent( snapshot.SceneData ) );

		var blobOwners = new Dictionary<Guid, string>();
		var objects = new List<(string Name, Guid Id, int Json, int Blob, int Table)>();
		foreach ( var create in snapshot.NetworkObjects.OfType<ObjectCreateMsg>() )
		{
			var name = scene.Directory.FindByGuid( create.Guid )?.Name ?? "Unknown";
			objects.Add( (name, create.Guid, create.JsonData?.Length ?? 0, create.BlobData?.Length ?? 0, create.TableData?.Length ?? 0) );

			var json = JsonNode.Parse( create.JsonData );
			FindBlobOwners( json, null, null, "", blobOwners );
			var file = string.Concat( name.Select( c => char.IsLetterOrDigit( c ) ? c : '_' ) );
			FileSystem.Data.WriteAllText( $"{folder}/objects/{objects.Count:D4}_{file}.json", json.ToJsonString( new JsonSerializerOptions { WriteIndented = true } ) );
		}

		static string KB( long bytes ) => $"{bytes / 1024f:0.0} KB";
		static int Total( (string Name, Guid Id, int Json, int Blob, int Table) o ) => o.Json + o.Blob + o.Table;

		var sceneJsonBytes = Encoding.UTF8.GetByteCount( snapshot.SceneData ?? "" );

		var output = new StringBuilder();
		output.AppendLine( $"Join snapshot: {KB( fullBytes )} compressed, {KB( rawBytes )} uncompressed, {captureTime.TotalMilliseconds:0.00} ms capture" );
		if ( baseline is not null )
			output.AppendLine( $"With matching scene: {KB( wireBytes )} compressed" );
		output.AppendLine( "Not culled: a joiner only gets the objects they can see, plus always transmit and snapshot objects." );
		output.AppendLine();
		output.AppendLine( $"{"Scene JSON",-72} {KB( sceneJsonBytes ),10}" );
		output.AppendLine( $"{"Shared scene and object blobs",-72} {KB( snapshot.BlobData?.Length ?? 0 ),10}" );

		var blobs = BlobDataSerializer.ParseFile( snapshot.BlobData );
		if ( !string.IsNullOrEmpty( snapshot.SceneData ) )
			FindBlobOwners( JsonNode.Parse( snapshot.SceneData ), null, null, "", blobOwners );
		foreach ( var (id, data) in blobs.OrderByDescending( x => x.Value.Length ) )
			output.AppendLine( $"\t{blobOwners.GetValueOrDefault( id, $"Unreferenced {id}" ),-64} {KB( data.Length ),10}" );

		var systems = snapshot.GameObjectSystems
			.Select( s => (Name: GlobalContext.Current.TypeLibrary.GetTypeByIdent( s.Type )?.Name ?? $"{s.Type:X8}",
				Raw: (s.SnapshotData?.Length ?? 0) + (s.TableData?.Length ?? 0)) )
			.Where( s => s.Raw > 0 )
			.OrderByDescending( s => s.Raw )
			.ToList();
		output.AppendLine( $"{$"Systems ({systems.Count})",-72} {KB( systems.Sum( s => s.Raw ) ),10}" );
		foreach ( var s in systems )
			output.AppendLine( $"\t{s.Name,-64} {KB( s.Raw ),10}" );

		output.AppendLine( $"{$"Network objects ({objects.Count})",-72} {KB( objects.Sum( Total ) ),10}" );
		output.AppendLine( $"\t{"JSON",-64} {KB( objects.Sum( o => o.Json ) ),10}" );
		output.AppendLine( $"\t{"Blobs",-64} {KB( objects.Sum( o => o.Blob ) ),10}" );
		output.AppendLine( $"\t{"Tables",-64} {KB( objects.Sum( o => o.Table ) ),10}" );
		output.AppendLine();
		output.AppendLine( "By name:" );
		foreach ( var group in objects.GroupBy( o => o.Name ).OrderByDescending( g => g.Sum( Total ) ).Take( 30 ) )
			output.AppendLine( $"\t{$"{group.Key} ({group.Count()}x)",-64} {KB( group.Sum( Total ) ),10}" );

		output.AppendLine();
		output.AppendLine( "Largest:" );
		foreach ( var o in objects.OrderByDescending( Total ).Take( 30 ) )
			output.AppendLine( $"\t{$"{o.Name} {o.Id}",-64} {KB( Total( o ) ),10}" );

		FileSystem.Data.WriteAllText( $"{folder}/summary.txt", output.ToString() );

		Log.Info( output.ToString() );
		Log.Info( $"Written to {FileSystem.Data.GetFullPath( folder )}" );
	}

	/// <summary>
	/// Name the GameObject and component property behind each <c>$blob</c> reference in scene JSON.
	/// </summary>
	static void FindBlobOwners( JsonNode node, string gameObject, string component, string path, Dictionary<Guid, string> owners )
	{
		if ( node is JsonArray array )
		{
			for ( var i = 0; i < array.Count; i++ )
				FindBlobOwners( array[i], gameObject, component, $"{path}[{i}]", owners );
			return;
		}

		if ( node is not JsonObject obj )
			return;

		if ( obj["$blob"] is JsonValue blob && blob.TryGetValue<string>( out var blobId ) && Guid.TryParse( blobId, out var id ) )
		{
			owners.TryAdd( id, $"{gameObject} / {component}{path}" );
			return;
		}

		if ( obj["__type"] is JsonValue type && type.TryGetValue<string>( out var typeName ) )
		{
			component = typeName;
			path = "";
		}
		else if ( obj.ContainsKey( "Components" ) )
		{
			gameObject = obj["Name"] is JsonValue name && name.TryGetValue<string>( out var goName ) ? goName : "?";
			component = null;
			path = "";
		}

		foreach ( var (key, value) in obj )
			FindBlobOwners( value, gameObject, component, $"{path}.{key}", owners );
	}

	static string Indent( string json )
	{
		if ( string.IsNullOrEmpty( json ) )
			return "";

		try
		{
			return JsonNode.Parse( json )?.ToJsonString( new JsonSerializerOptions { WriteIndented = true } ) ?? json;
		}
		catch ( JsonException )
		{
			return json;
		}
	}

	[ConCmd( "disconnect", ConVarFlags.Protected )]
	public static void Disconnect()
	{
		IGameInstanceDll.Current.Disconnect();
	}

	[ConCmd( "reconnect", ConVarFlags.Protected )]
	public static void Reconnect()
	{
		if ( string.IsNullOrWhiteSpace( Networking.LastConnectionString ) )
		{
			Log.Warning( "You were never or are not currently connected to a server." );
			return;
		}

		Api.Activity.GameRequested( new( "console" ), replace: false );
		Networking.Connect( Networking.LastConnectionString );
	}
}
