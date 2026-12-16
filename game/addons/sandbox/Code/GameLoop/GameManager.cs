using Sandbox.Npcs;
using Sandbox.UI;

public sealed partial class GameManager : GameObjectSystem<GameManager>, Component.INetworkListener, ISceneStartup, IScenePhysicsEvents, ICleanupEvents, Global.ISaveEvents
{
	public GameManager( Scene scene ) : base( scene )
	{
	}

	void ISceneStartup.OnHostInitialize()
	{
		if ( !Networking.IsActive )
		{
			Networking.CreateLobby( new Sandbox.Network.LobbyConfig() { Privacy = Sandbox.Network.LobbyPrivacy.Public, MaxPlayers = 32, Name = "Sandbox", DestroyWhenHostLeaves = false } );
		}
	}

	internal void Notify( string text )
	{
		Assert.True( Networking.IsHost, "Only the host can send notifications" );
		NotifyRpc( text );
	}

	[Rpc.Broadcast( NetFlags.HostOnly )]
	private void NotifyRpc( string text )
	{
		Sandbox.Platform.Chat.AddText( text );
	}

	/// <summary>
	/// Broadcasts a phrase reference and data so each player formats the message locally.
	/// </summary>
	internal void NotifyLocalized( string phrase, Dictionary<string, string> tokens )
	{
		Assert.True( Networking.IsHost, "Only the host can send notifications" );
		NotifyLocalizedRpc( phrase, Sandbox.Json.Serialize( tokens ) );
	}

	[Rpc.Broadcast( NetFlags.HostOnly )]
	private void NotifyLocalizedRpc( string phrase, string tokensJson )
	{
		var tokens = Sandbox.Json.Deserialize<Dictionary<string, string>>( tokensJson );
		Sandbox.Platform.Chat.AddText( LocalizedText.Resolve( phrase, tokens ) );
	}

	bool Component.INetworkListener.AcceptConnection( Connection channel, ref string reason )
	{
		var e = new ConnectingEvent { Client = channel, Reason = reason };
		Scene.RunEvent<Global.IConnectionEvents>( x => x.OnConnecting( e ) );

		reason = e.Reason;
		return !e.Cancelled;
	}

	void Component.INetworkListener.OnHostChanged( Connection previousHost, Connection newHost )
	{
		// The new host only had our preview. Resend the full copy even if the toolgun is holstered.
		var tool = Player.FindLocalToolMode<DuplicatorTool>();
		if ( tool.IsValid() && !string.IsNullOrWhiteSpace( tool.CopiedJson ) )
			tool.Load( tool.CopiedJson );
	}

	// Connection IDs change on reconnect. Only reclaim objects still owned by the old ID.
	private readonly Dictionary<long, Guid> _disconnectedOwners = new();

	private void RestoreOwnership( Connection channel )
	{
		if ( !_disconnectedOwners.Remove( (long)channel.SteamId, out var previous ) ) return;

		foreach ( var ownable in Scene.GetComponentsInChildren<Ownable>( true ) )
			if ( ownable.OwnedBy( previous ) ) ownable.Owner = channel;
	}

	void Component.INetworkListener.OnActive( Connection channel )
	{
		channel.CanSpawnObjects = false;

		RestoreOwnership( channel );
		var playerData = CreatePlayerInfo( channel );
		Scene.RunEvent<Global.IConnectionEvents>( x => x.OnPlayerJoined( playerData ) );

		SpawnPlayer( playerData );
		CheckConnectionAchievement( channel );
		CheckFriendsOnlineStat();
	}

	/// <summary>
	/// Called when someone leaves the server. This will only be called for the host.
	/// </summary>
	void Component.INetworkListener.OnDisconnected( Connection channel )
	{
		if ( (long)channel.SteamId != 0 && channel.Id != Guid.Empty )
			_disconnectedOwners[(long)channel.SteamId] = channel.Id;

		var pd = PlayerData.For( channel );
		if ( pd is not null )
		{
			Scene.RunEvent<Global.IConnectionEvents>( x => x.OnPlayerLeft( pd ) );
			pd.GameObject.Destroy();
		}

		UndoSystem.Current?.RemovePlayer( channel.SteamId );
	}

	private PlayerData CreatePlayerInfo( Connection channel )
	{
		var existingPlayerInfo = PlayerData.For( channel );
		if ( existingPlayerInfo.IsValid() )
			return existingPlayerInfo;

		var go = new GameObject( true, $"PlayerInfo - {channel.DisplayName}" );
		var data = go.AddComponent<PlayerData>();

		go.NetworkSpawn( channel );
		go.Network.SetOwnerTransfer( OwnerTransfer.Fixed );

		return data;
	}

	/// <summary>
	/// Spawns a player for this connection if they don't already have one. Host only.
	/// Fires <see cref="Global.IPlayerEvents.OnPlayerRespawning"/> first, so listeners can move or
	/// cancel the spawn. Pass <paramref name="force"/> to skip that event - for addons that cancelled
	/// the normal flow and now want the player in the world. Returns the new player, or null if the
	/// connection already has one, a listener cancelled, or callbacks invalidated the spawn.
	/// </summary>
	public Player SpawnPlayer( Connection connection, bool force = false ) => SpawnPlayer( PlayerData.For( connection ), force );

	/// <inheritdoc cref="SpawnPlayer(Connection, bool)"/>
	public Player SpawnPlayer( PlayerData playerData, bool force = false )
	{
		Assert.NotNull( playerData, "PlayerData is null" );
		Assert.True( Networking.IsHost, "Only the host can spawn players" );

		if ( !playerData.IsValid() || playerData.GameObject.IsDestroyed )
			return null;

		var owner = playerData.Network.Owner;
		if ( !IsCurrentPlayerData( playerData, owner ) || FindLivePlayer( owner ).IsValid() )
			return null;

		var startLocation = FindSpawnLocation().WithScale( 1 );
		if ( !force )
		{
			var respawnEvent = new PlayerRespawnEvent { PlayerData = playerData, SpawnLocation = startLocation };
			Global.IPlayerEvents.Post( x => x.OnPlayerRespawning( respawnEvent ) );
			if ( respawnEvent.Cancelled )
				return null;

			startLocation = respawnEvent.SpawnLocation;
		}

		// A listener can spawn this player itself or remove its connection/data.
		if ( !IsCurrentPlayerData( playerData, owner ) || FindLivePlayer( owner ).IsValid() )
			return null;

		var playerGo = GameObject.Clone( "/prefabs/engine/player.prefab", new CloneConfig { Name = owner.DisplayName, StartEnabled = false, Transform = startLocation } );
		var player = playerGo.Components.Get<Player>( true );
		player.PlayerData = playerData;

		bool IsCurrentSpawn() => IsCurrentPlayerData( playerData, owner ) && player.IsValid()
			&& !playerGo.IsDestroyed && player.PlayerData == playerData && player.Network.Owner == owner;
		Player AbandonSpawn()
		{
			// Only this call's new root belongs to the aborted spawn, not a replacement
			// created by a reentrant listener.
			if ( playerGo.IsValid() && !playerGo.IsDestroyed ) playerGo.Destroy();
			return null;
		}

		if ( !IsCurrentPlayerData( playerData, owner ) || !playerGo.NetworkSpawn( owner ) || !IsCurrentSpawn() )
			return AbandonSpawn();

		Local.IPlayerEvents.PostToGameObject( playerGo, x => x.OnSpawned() );
		if ( !IsCurrentSpawn() ) return AbandonSpawn();

		Global.IPlayerEvents.Post( x => x.OnPlayerSpawned( player ) );
		if ( !IsCurrentSpawn() ) return AbandonSpawn();

		return player;
	}

	private Player FindLivePlayer( Connection owner ) => Scene.GetAll<Player>()
		.FirstOrDefault( x => x.IsValid() && !x.GameObject.IsDestroyed && x.Network.Owner == owner );

	private bool IsCurrentPlayerData( PlayerData playerData, Connection owner ) => Networking.IsHost
		&& Scene.IsValid() && Game.ActiveScene == Scene && playerData.IsValid()
		&& !playerData.GameObject.IsDestroyed && playerData.Scene == Scene
		&& owner is not null && playerData.Network.Owner == owner && Connection.All.Contains( owner );

	/// <summary>
	/// Forcefully respawns a player, whether they're dead or alive. Host only. Removes their current
	/// player object and any observer without a death. Objects queued for deletion do not block the
	/// replacement. Spawns a fresh player without consulting
	/// <see cref="Global.IPlayerEvents.OnPlayerRespawning"/>. This is the entry point for addons
	/// that run their own round flow: cancel the normal respawn, then call this when it's time.
	/// </summary>
	public Player Respawn( Connection connection )
	{
		Assert.True( Networking.IsHost, "Only the host can respawn players" );

		var playerData = PlayerData.For( connection );
		if ( !playerData.IsValid() )
			return null;

		var existing = FindLivePlayer( connection );
		if ( existing.IsValid() )
		{
			existing.GameObject.Destroy();
		}

		DestroyObservers( connection );

		return SpawnPlayer( playerData, force: true );
	}

	/// <summary>
	/// Clean up any lingering death observers for this connection.
	/// </summary>
	private void DestroyObservers( Connection connection )
	{
		foreach ( var observer in Scene.GetAllComponents<PlayerObserver>().Where( x => x.Network.Owner == connection ).ToArray() )
		{
			observer.GameObject.Destroy();
		}
	}

	void Global.ISaveEvents.AfterLoad( string filename )
	{
		if ( !Networking.IsHost ) return;

		// Make sure we spawn any players that weren't included in the loaded save
		foreach ( var connection in Connection.All )
		{
			var playerData = CreatePlayerInfo( connection );
			SpawnPlayer( playerData );
		}
	}

	/// <summary>
	/// Called by the client (via PlayerObserver) when they want to respawn. If a listener cancels the
	/// respawn the observer is kept, so the player stays spectating until an addon calls
	/// <see cref="Respawn"/> or the next request goes through.
	/// </summary>
	[Rpc.Host]
	internal void RequestRespawn()
	{
		var connection = Rpc.Caller;

		// Someone still joining has no PlayerData yet
		var playerData = PlayerData.For( connection );
		if ( !playerData.IsValid() ) return;

		var player = SpawnPlayer( playerData );
		if ( !player.IsValid() )
			return;

		DestroyObservers( connection );
	}

	/// <summary>Approximate standing-player hull, used for spawn clearance and floor settling.</summary>
	private static readonly BBox PlayerHull = new( new Vector3( -16f, -16f, 0f ), new Vector3( 16f, 16f, 72f ) );

	/// <summary>The last position we spawned a player at, so we can avoid reusing it.</summary>
	private Vector3? _lastSpawnPosition;

	/// <summary>
	/// Find a place to respawn: the highest priority floor-settled spawn point nobody is standing on,
	/// avoiding the last one used.
	/// </summary>
	Transform FindSpawnLocation()
	{
		var spawnPoints = SpawnPoint.GetAllByPriority( Scene );

		// No spawn points — fall back to the world origin and warn. The map needs a SpawnPoint.
		if ( spawnPoints.Count == 0 )
		{
			Log.Warning( "No SpawnPoint components in the scene — spawning at the world origin. Add a SpawnPoint to the map to fix this." );
			return Transform.Zero;
		}

		// Lower priorities are only used once every higher one is occupied. Within a priority, push the
		// last one used to the back (stable sort, so the shuffle is kept).
		var last = _lastSpawnPosition;
		var seeds = spawnPoints
			.OrderByDescending( x => x.Priority )
			.ThenBy( x => last.HasValue && x.WorldPosition.Distance( last.Value ) < 16f ? 1 : 0 )
			.Select( x => x.Transform.World );

		var transform = SpawnPlacement.FindSpawnPosition( seeds, PlayerHull );

		_lastSpawnPosition = transform.Position;
		return transform;
	}

	[Rpc.Broadcast( NetFlags.HostOnly )]
	private static void NotifyConsole( string msg )
	{
		Log.Info( msg );
	}

	/// <summary>
	/// Called on the host when a played is killed
	/// </summary>
	internal void OnDeath( Player player, DamageInfo dmg, GameObject attacker )
	{
		Assert.True( Networking.IsHost );

		Assert.True( player.IsValid(), "Player invalid" );
		Assert.True( player.PlayerData.IsValid(), $"{player.GameObject.Name}'s PlayerData invalid" );

		var source = attacker?.GetComponentInParent<IKillSource>( true );
		var npc = source is null ? attacker?.GetComponentInParent<BaseNpc>( true ) : null;
		if ( source == null && npc == null ) return;

		var isSuicide = source is Player p && p == player;

		if ( !isSuicide )
			source?.OnKill( player.GameObject );

		// Fire kill event on the killer if they're a player
		if ( !isSuicide && source is Player killer )
		{
			var killEvent = new PlayerKillEvent { Player = killer, Victim = player.GameObject, DamageInfo = dmg };
			Local.IPlayerEvents.PostToGameObject( killer.GameObject, x => x.OnKill( killEvent ) );
			Global.IPlayerEvents.Post( x => x.OnPlayerKill( killEvent ) );
		}

		player.PlayerData.Deaths++;

		var weapon = dmg.Weapon;
		var icon = KillIcon( weapon );
		var damageTags = dmg.Tags.ToString() + ( isSuicide ? " suicide" : "" );
		var attackerTags = isSuicide ? "" : source?.Tags ?? "npc";
		var attackerName = isSuicide ? null : source?.DisplayName ?? npc.DisplayName;
		var attackerSteamId = isSuicide ? 0L : source?.SteamId ?? 0L;
		var playerName = player.Network.Owner?.DisplayName ?? "Unknown";
		var playerSteamId = (long)(player.Network.Owner?.SteamId ?? default);
		Scene.RunEvent<Feed>( x => x.NotifyKill( playerName, playerSteamId, attackerName, attackerSteamId, damageTags, attackerTags, "", icon ) );

		if ( string.IsNullOrEmpty( attackerName ) )
		{
			NotifyConsole( $"{playerName} died (tags: {dmg.Tags})" );
		}
		else if ( weapon.IsValid() )
		{
			NotifyConsole( $"{attackerName} killed {(isSuicide ? "self" : playerName)} with {weapon.Name} (tags: {dmg.Tags})" );
		}
		else
		{
			NotifyConsole( $"{attackerName} killed {(isSuicide ? "self" : playerName)} (tags: {dmg.Tags})" );
		}
	}

	/// <summary>
	/// Called on the host when an NPC is killed. Credits the attacker and adds a kill feed entry.
	/// </summary>
	internal void OnNpcDeath( BaseNpc victim, DamageInfo dmg, GameObject attacker )
	{
		Assert.True( Networking.IsHost );
		Assert.True( victim.IsValid(), "NPC invalid" );

		var source = attacker?.GetComponentInParent<IKillSource>( true );
		var npc = source is null ? attacker?.GetComponentInParent<BaseNpc>( true ) : null;
		source?.OnKill( victim.GameObject );

		if ( source is Player killer )
		{
			var killEvent = new PlayerKillEvent { Player = killer, Victim = victim.GameObject, DamageInfo = dmg };
			Local.IPlayerEvents.PostToGameObject( killer.GameObject, x => x.OnKill( killEvent ) );
			Global.IPlayerEvents.Post( x => x.OnPlayerKill( killEvent ) );
		}

		var icon = KillIcon( dmg.Weapon );
		var attackerName = source?.DisplayName ?? npc?.DisplayName;
		var attackerSteamId = source?.SteamId ?? 0L;
		var attackerTags = source?.Tags ?? (npc is null ? "" : "npc");

		Scene.RunEvent<Feed>( x => x.NotifyKill( victim.DisplayName, 0, attackerName, attackerSteamId, dmg.Tags.ToString(), attackerTags, "npc", icon ) );
	}

	/// <summary>
	/// The kill feed icon of what did the damage: its own kill icon, else the icon of the engine weapon it is.
	/// </summary>
	static Texture KillIcon( GameObject weapon )
	{
		if ( !weapon.IsValid() ) return null;
		return weapon.GetComponentInChildren<IKillIcon>()?.DisplayIcon ?? weapon.GetComponentInChildren<BaseInventoryItem>()?.DisplayIcon;
	}

	/// <summary>
	/// Change a property, remotely
	/// </summary>
	[Rpc.Host]
	internal static void ChangeProperty( Component c, string propertyName, object value )
	{
		if ( !CanEditComponent( c, Rpc.Caller ) ) return;

		var tl = TypeLibrary.GetType( c.GetType() );
		if ( tl is null ) return;

		var prop = tl.GetProperty( propertyName );
		if ( prop is null ) return;
		if ( !prop.HasAttribute<PropertyAttribute>() ) return;
		if ( !Rpc.Caller.IsHost && !IsClientEditable( c, prop, value ) ) return;

		prop.SetValue( c, value );

		// Broadcast the change to everyone

		// BUG - this is optimal I think, but doesn't work??
		// c.GameObject.Network.Refresh( c );

		c.GameObject.Network?.Refresh();
	}

	// Players only get what the context menu offers them, with a value of the property's own type
	internal static bool IsClientEditable( Component component, PropertyDescription prop, object value )
	{
		var offered = prop.HasAttribute<ClientEditableAttribute>() || prop.Name switch
		{
			nameof( ModelRenderer.Tint ) => component is ModelRenderer or Prop,
			nameof( ModelRenderer.RenderType ) => component is ModelRenderer,
			nameof( Collider.Surface ) => component is Collider,
			_ => false
		};

		if ( !offered ) return false;
		if ( value is null ) return !prop.PropertyType.IsValueType;
		if ( !value.GetType().IsAssignableTo( prop.PropertyType ) ) return false;

		return value switch
		{
			float f => float.IsFinite( f ),
			double d => double.IsFinite( d ),
			Vector2 v => !v.IsNaN && !v.IsInfinity,
			Vector3 v => !v.IsNaN && !v.IsInfinity,
			Vector4 v => !v.IsNaN && !v.IsInfinity,
			Color c => float.IsFinite( c.r ) && float.IsFinite( c.g ) && float.IsFinite( c.b ) && float.IsFinite( c.a ),
			Angles a => float.IsFinite( a.pitch ) && float.IsFinite( a.yaw ) && float.IsFinite( a.roll ),
			Rotation r => float.IsFinite( r.x ) && float.IsFinite( r.y ) && float.IsFinite( r.z ) && float.IsFinite( r.w ),
			_ => true
		};
	}

	static bool CanEditComponent( Component component, Connection caller )
	{
		return component.IsValid() && component.GameObject.HasAccess( caller )
			&& (caller.IsHost || !component.GameObject.FindPlayer().IsValid());
	}

	[Rpc.Host]
	internal static void TogglePipProperty( Component component, string propertyName )
	{
		if ( !CanEditComponent( component, Rpc.Caller ) || !component.Active ) return;
		if ( !ToolMode.AllowsSelection( component.GameObject, Rpc.Caller ) ) return;

		var property = TypeLibrary.GetType( component.GetType() )?.GetProperty( propertyName );
		if ( !Pip.ToggleAttribute.Supports( property ) ) return;

		// Flip the host's current value so two players can each toggle it once.
		property.SetValue( component, !(bool)property.GetValue( component ) );
		component.GameObject.Network?.Refresh();
	}

	[Rpc.Host]
	internal static async void ChangeMaterialOverride( ModelRenderer renderer, int materialIndex, string materialPath )
	{
		if ( !renderer.IsValid() ) return;
		if ( !renderer.GameObject.HasAccess( Rpc.Caller ) ) return;

		Material material = null;

		if ( !string.IsNullOrEmpty( materialPath ) )
		{
			material = Material.Load( materialPath );
			material ??= await Cloud.Load<Material>( materialPath );
		}

		if ( !renderer.IsValid() ) return;

		renderer.Materials.SetOverride( materialIndex, material );

		renderer.GameObject.Network?.Refresh();
	}

	/// <summary>
	/// Set the material that replaces every slot on a renderer, or clear it with a null/empty path.
	/// </summary>
	[Rpc.Host]
	internal static async void ChangeWholeMaterialOverride( ModelRenderer renderer, string materialPath )
	{
		if ( !renderer.IsValid() ) return;
		if ( !renderer.GameObject.HasAccess( Rpc.Caller ) ) return;

		Material material = null;

		if ( !string.IsNullOrEmpty( materialPath ) )
		{
			material = Material.Load( materialPath );
			material ??= await Cloud.Load<Material>( materialPath );
		}

		if ( !renderer.IsValid() ) return;

		renderer.MaterialOverride = material;

		renderer.GameObject.Network?.Refresh();
	}

	[Rpc.Host]
	internal static void ChangeMaterialGroup( ModelRenderer renderer, string group )
	{
		if ( !renderer.IsValid() ) return;
		if ( !renderer.GameObject.HasAccess( Rpc.Caller ) ) return;

		renderer.MaterialGroup = group;

		var prop = renderer.GetComponent<Prop>();
		if ( prop.IsValid() )
			prop.MaterialGroup = group;

		renderer.GameObject.Network?.Refresh();
	}

	[Rpc.Host]
	internal static void ChangeBodyGroup( ModelRenderer renderer, string partName, int choice )
	{
		if ( !renderer.IsValid() ) return;
		if ( !renderer.GameObject.HasAccess( Rpc.Caller ) ) return;

		// several objects can be selected at once, skip the ones whose model doesn't have this choice
		var part = renderer.Model?.Parts.Get( partName );
		if ( part is null || choice < 0 || choice >= part.Choices.Count ) return;

		renderer.SetBodyGroup( part.Index, choice );

		var prop = renderer.GetComponent<Prop>();
		if ( prop.IsValid() )
			prop.BodyGroups = renderer.BodyGroups;

		renderer.GameObject.Network?.Refresh();
	}

	void IScenePhysicsEvents.OnOutOfBounds( Rigidbody body )
	{
		if ( !body.IsValid() || body.GameObject.IsDestroyed ) return;

		var player = body.GetComponentInParent<Player>( true );
		if ( player.IsValid() && player.Controller.IsValid() && player.Controller.Body == body )
		{
			player.RemoveOutOfBounds();
			return;
		}

		body.DestroyGameObject();
	}

	void ICleanupEvents.OnCleanup( int removedObjects, int restoredObjects )
	{
		// player corpses aren't networked, so the host's cleanup misses everyone else's
		foreach ( var corpse in Scene.GetAllComponents<DeathCameraTarget>().ToArray() )
			corpse.GameObject.Destroy();

		var phrase = restoredObjects > 0 ? "cleanup.restored" : "cleanup.removed";
		var message = Game.Language.GetPhrase( phrase, new()
		{
			{ "removed", removedObjects },
			{ "restored", restoredObjects }
		} );

		Notices.AddNotice( "cleaning_services", Color.Green, message );
	}
}
