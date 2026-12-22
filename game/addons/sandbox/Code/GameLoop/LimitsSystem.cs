using Sandbox.Npcs;
using Sandbox.UI;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// Enforces configurable limits on spawning and tool usage.
/// PlayerData owns the replicated counts. Both sides check the same rules.
/// Every limit is a row in <see cref="Limits"/>, add new conditions there.
/// </summary>
internal sealed class LimitsSystem : GameObjectSystem<LimitsSystem>, Global.ISpawnEvents, IToolActionEvents, Component.INetworkListener, Global.ISaveEvents
{
	[Range( -1, 400 )]
	[Title( "Max Props" ), Group( "Limits" ), Order( 0 )]
	[ConVar( "sandbox.limit.props", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum props per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxPropsPerPlayer { get; set; } = 200;

	[Range( -1, 48 )]
	[Title( "Max Explosives" ), Group( "Limits" ), Order( 1 )]
	[ConVar( "sandbox.limit.explosives", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum explosive props per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxExplosivesPerPlayer { get; set; } = 24;

	[Range( -1, 200 )]
	[Title( "Max Balloons" ), Group( "Limits" ), Order( 3 )]
	[ConVar( "sandbox.limit.balloons", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum balloons per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxBalloons { get; set; } = 100;

	[Range( -1, 2000 )]
	[Title( "Max Constraints" ), Group( "Limits" ), Order( 2 )]
	[ConVar( "sandbox.limit.constraints", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum constraints per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxConstraints { get; set; } = 1000;

	[Range( -1, 40 )]
	[Title( "Max Emitters" ), Group( "Limits" ), Order( 4 )]
	[ConVar( "sandbox.limit.emitters", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum emitters per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxEmitters { get; set; } = 20;

	[Range( -1, 100 )]
	[Title( "Max Thrusters" ), Group( "Limits" ), Order( 5 )]
	[ConVar( "sandbox.limit.thrusters", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum thrusters per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxThrusters { get; set; } = 50;

	[Range( -1, 100 )]
	[Title( "Max Hoverballs" ), Group( "Limits" ), Order( 6 )]
	[ConVar( "sandbox.limit.hoverballs", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum hoverballs per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxHoverballs { get; set; } = 50;

	[Range( -1, 100 )]
	[Title( "Max Wheels" ), Group( "Limits" ), Order( 7 )]
	[ConVar( "sandbox.limit.wheels", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum wheels per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxWheels { get; set; } = 50;

	[Range( -1, 20 )]
	[Title( "Max Cameras" ), Group( "Limits" ), Order( 10 )]
	[ConVar( "sandbox.limit.cameras", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum cameras per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxCameras { get; set; } = 10;

	[Range( -1, 20 )]
	[Title( "Max Dynamite" ), Group( "Limits" ), Order( 11 )]
	[ConVar( "sandbox.limit.dynamite", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum dynamite per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxDynamite { get; set; } = 10;

	[Range( -1, 16 )]
	[Title( "Max Lights" ), Group( "Limits" ), Order( 12 )]
	[ConVar( "sandbox.limit.lights", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum lights (bulbs and spot lights) per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxLights { get; set; } = 8;

	[Range( -1, 20 )]
	[Title( "Max NPCs" ), Group( "Limits" ), Order( 13 )]
	[ConVar( "sandbox.limit.npcs", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum NPCs per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxNpcs { get; set; } = 10;

	[Range( -1, 8 )]
	[Title( "Max Vehicles" ), Group( "Limits" ), Order( 14 )]
	[ConVar( "sandbox.limit.vehicles", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum vehicles per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxVehicles { get; set; } = 4;

	[Range( -1, 20 )]
	[Title( "Max Ragdolls" ), Group( "Limits" ), Order( 15 )]
	[ConVar( "sandbox.limit.ragdolls", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum ragdolls per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxRagdolls { get; set; } = 10;

	[Range( -1, MaxBuilderBlocksCap )]
	[Title( "Max Building Blocks Per Player" ), Group( "Limits" ), Order( 16 )]
	[ConVar( "sandbox.limit.builder", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum building blocks per player, from the Builder tool, spawn menu, dupes and stacking. -1 = unlimited, 0 = none allowed." )]
	public static int MaxBuilderBlocks
	{
		get => _maxBuilderBlocks;
		set => _maxBuilderBlocks = Math.Clamp( value, -1, MaxBuilderBlocksCap );
	}
	private static int _maxBuilderBlocks = 512;
	private const int MaxBuilderBlocksCap = 8196;

	[Range( -1, 200 )]
	[Title( "Max Entities" ), Group( "Limits" ), Order( 17 )]
	[ConVar( "sandbox.limit.entities", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum spawned entities per player without a dedicated category. -1 = unlimited, 0 = none allowed." )]
	public static int MaxEntities { get; set; } = 100;

	/// <summary>
	/// One GameObject as far as the limits care: its own component types (not its children's), its prop's model, and
	/// whether it's tagged as a constraint. The same whether it's a player's live object, a spawn menu entry or a node
	/// of a dupe's saved JSON, so each limit only needs saying once. A dupe's models are only loaded by the limits that
	/// look at them.
	/// </summary>
	private readonly record struct LimitedObject( List<Type> Types, Model PropModel, bool IsConstraint, string PropModelPath = null, GameObject Object = null, bool IsRoot = true )
	{
		public bool Has<T>() where T : Component
		{
			if ( Object is not null ) return Object.GetComponent<T>( true ).IsValid();
			foreach ( var type in Types )
				if ( type.IsAssignableTo( typeof( T ) ) ) return true;
			return false;
		}
		public bool IsRagdoll => (LoadModel()?.Physics?.Parts?.Count ?? 0) > 1;
		public bool IsExplosive => LoadModel()?.Data?.Explosive == true;

		Model LoadModel() => PropModel ?? (PropModelPath is null ? null : Model.Load( PropModelPath ));

		public static LimitedObject Of( GameObject go, bool isRoot ) => new(
			null,
			go.GetComponent<Prop>( true )?.Model,
			go.Tags.Has( "constraint" ), Object: go, IsRoot: isRoot );

		public static LimitedObject OfProp( Model model ) => new( [typeof( Prop )], model, false );
	}

	/// <summary>
	/// A per-player limit: its setting, what the notice calls it, which objects it counts, and which tool actions place
	/// one (spawns and dupes are checked by what they contain, so they need nothing extra).
	/// </summary>
	private sealed record Limit( Func<int> Max, string Category, Func<LimitedObject, bool> Counts, Func<ToolMode, bool> PlacedBy = null );

	private static readonly Limit BuilderBlocks = new( () => MaxBuilderBlocks, "#limit.builder", x => x.Has<BuilderProp>(), tool => tool is BuilderTool );

	private static readonly Limit Constraints = new( () => MaxConstraints, "#limit.constraints", x => x.IsConstraint, tool => tool is BaseConstraintToolMode );

	private static readonly Limit[] Categories =
	[
		BuilderBlocks,
		new( () => MaxPropsPerPlayer, "#limit.props", x => x.Has<Prop>() ),
		new( () => MaxExplosivesPerPlayer, "#limit.explosives", x => x.IsExplosive ),
		new( () => MaxRagdolls, "#limit.ragdolls", x => x.IsRagdoll ),
		Constraints,
		new( () => MaxBalloons, "#limit.balloons", x => x.Has<BalloonEntity>(), tool => tool is BalloonTool ),
		new( () => MaxThrusters, "#limit.thrusters", x => x.Has<ThrusterEntity>(), tool => tool is ThrusterTool ),
		new( () => MaxEmitters, "#limit.emitters", x => x.Has<EmitterEntity>(), tool => tool is EmitterTool ),
		new( () => MaxHoverballs, "#limit.hoverballs", x => x.Has<HoverballEntity>(), tool => tool is HoverballTool ),
		new( () => MaxWheels, "#limit.wheels", x => x.Has<WheelEntity>(), tool => tool is WheelTool ),
		new( () => MaxCameras, "#limit.cameras", x => x.Has<CameraEntity>(), tool => tool is CameraTool ),
		new( () => MaxDynamite, "#limit.dynamite", x => x.Has<DynamiteEntity>() ),
		new( () => MaxLights, "#limit.lights", x => x.Has<PointLightEntity>() || x.Has<SpotLightEntity>(), tool => tool is LightTool ),
		new( () => MaxNpcs, "#limit.npcs", x => x.Has<BaseNpc>() ),
		new( () => MaxVehicles, "#limit.vehicles", x => x.Has<FourWheelVehicle>() ),
	];

	// A seat or addon entity costs one slot. Decorative children and objects with their
	// own category (even if that category is unlimited) don't use the general allowance.
	private static bool IsGeneralEntity( LimitedObject item )
	{
		if ( !item.IsRoot ) return false;
		foreach ( var category in Categories )
			if ( category.Counts( item ) ) return false;

		return true;
	}

	private static readonly Limit[] Limits =
	[
		.. Categories,
		new( () => MaxEntities, "#limit.entities", IsGeneralEntity, tool => tool is ButtonTool )
	];

	/// <summary>
	/// Every limit's category (the key its count is under in <see cref="PlayerData.SpawnCounts"/>) and its
	/// current maximum, below zero when unlimited.
	/// </summary>
	internal static IEnumerable<(string Category, int Max)> All => Limits.Select( x => (x.Category, x.Max()) );

	public LimitsSystem( Scene scene ) : base( scene ) { }

	void Component.INetworkListener.OnBecameHost( Connection previousHost ) => RebuildSpawnCounts();
	void Global.ISaveEvents.AfterLoad( string filename ) => RebuildSpawnCounts();

	private void RebuildSpawnCounts()
	{
		if ( !Networking.IsHost || !Multiplayer ) return;

		var players = new Dictionary<Connection, PlayerData>();
		foreach ( var data in Scene.GetAll<PlayerData>() )
		{
			if ( data.Network.Owner is not { } owner ) continue;
			data.ResetSpawnCounts();
			players[owner] = data;
		}

		// Tool anchors have owners for permissions but aren't independent spawns.
		var attachments = Scene.GetComponentsInChildren<ConstraintCleanup>( true )
			.Select( x => x.Attachment ).ToHashSet();

		foreach ( var ownable in Scene.GetComponentsInChildren<Ownable>( true ) )
		{
			var go = ownable.GameObject;
			var root = go.IsNetworkRoot && !attachments.Contains( go ) && go.GetComponent<BaseCombatWeapon>( true )?.IsHeld != true;
			ownable.SpawnMask = SpawnMaskFor( go, root );
			if ( ownable.SpawnMask != 0 && ownable.Owner is { } owner && players.TryGetValue( owner, out var player ) )
				player.AdjustSpawnCounts( ownable.SpawnMask, 1 );
		}
	}

	internal static int SpawnMaskFor( GameObject go, bool isRoot )
	{
		var item = LimitedObject.Of( go, isRoot );
		int mask = 0;
		for ( int i = 0; i < Limits.Length; i++ )
			if ( Limits[i].Counts( item ) ) mask |= 1 << i;
		return mask;
	}

	internal static IEnumerable<string> CategoriesFor( int mask )
	{
		for ( int i = 0; i < Limits.Length; i++ )
			if ( (mask & (1 << i)) != 0 ) yield return Limits[i].Category;
	}

	// Limits only apply in multiplayer, and never to the host.
	internal static bool Multiplayer => Networking.IsActive && Networking.MaxPlayers > 1;
	private static bool Enforcing => Networking.IsHost && Multiplayer && EnabledMask() != 0;

	private static int EnabledMask()
	{
		int mask = 0;
		for ( int i = 0; i < Limits.Length; i++ )
			if ( Limits[i].Max() >= 0 ) mask |= 1 << i;
		return mask;
	}

	internal sealed class DupeLimitCounts
	{
		internal int Mask;
		internal int[] Counts = new int[Limits.Length];
	}

	private static DupeLimitCounts CountsInDupe( DuplicatorSpawner dupe )
	{
		var mask = EnabledMask();
		var cached = dupe.LimitCounts;
		if ( cached is not null && (cached.Mask & mask) == mask ) return cached;
		return dupe.LimitCounts = dupe.ReadObjects( objects => CountDupeObjects( objects, mask ) );
	}

	private bool WouldExceed( Connection player, IEnumerable<Limit> limits, Func<Limit, int> adding )
	{
		// The host is never limited
		if ( player.IsHost ) return false;

		var data = PlayerData.For( player );
		if ( data is null ) return Networking.IsHost;

		foreach ( var limit in limits )
		{
			var max = limit.Max();
			if ( max < 0 ) continue;

			if ( data.CanAddSpawn( limit.Category, adding( limit ), max ) ) continue;

			NotifyLimit( player, limit.Category, max );
			return true;
		}

		return false;
	}

	/// <summary>
	/// Everything a non-dupe spawn would create.
	/// </summary>
	private static List<LimitedObject> ObjectsIn( ISpawner spawner ) => spawner switch
	{
		PropSpawner prop => [LimitedObject.OfProp( prop.Model )],
		MountSpawner mount => [LimitedObject.OfProp( mount.Model )],
		BuilderSpawner => [new LimitedObject( [typeof( BuilderProp )], null, false )],
		_ when spawner?.Prefab is { } prefab => ObjectsInPrefab( prefab ),
		_ => []
	};

	private static List<LimitedObject> ObjectsInPrefab( GameObject prefab ) =>
		prefab.GetAllObjects( false ).Select( go => LimitedObject.Of( go, go == prefab ) ).ToList();

	// The host checks its own requests in the spawn and tool events.
	private static LimitsSystem Client => !Networking.IsHost && Multiplayer && EnabledMask() != 0 ? Current : null;

	private static IEnumerable<Limit> PlacementLimits( ToolMode tool, bool updatingExisting ) =>
		updatingExisting ? [] : Limits.Where( x => x.PlacedBy?.Invoke( tool ) == true );

	internal static bool CanPlace( ToolMode tool, bool updatingExisting = false ) =>
		Client?.WouldExceed( Connection.Local, PlacementLimits( tool, updatingExisting ), _ => 1 ) != true;

	internal static bool CanSpawn( ISpawner spawner )
	{
		if ( Client is not { } limits ) return true;
		if ( spawner is DuplicatorSpawner dupe ) return limits.CheckDupeLimits( Connection.Local, dupe );
		return limits.CanSpawnObjects( Connection.Local, ObjectsIn( spawner ) );
	}

	// Don't download a package or mount a game just for a prediction. The host can
	// check any content we don't have, including dupes requested by Workshop ID.
	internal static bool CanSpawn( string ident )
	{
		if ( Client is not { } limits ) return true;

		var (type, path, _) = SpawnlistItem.ParseIdent( ident );
		if ( type is "prop" or "mount" )
		{
			var model = path.EndsWith( ".vmdl" ) || path.EndsWith( ".vmdl_c" ) ? ResourceLibrary.Get<Model>( path ) : null;
			return limits.CanSpawnObjects( Connection.Local, [LimitedObject.OfProp( model )] );
		}

		if ( type == "builder" )
			return !limits.WouldExceed( Connection.Local, [BuilderBlocks], _ => 1 );

		var prefab = type switch
		{
			"entity" or "sent" => ResourceLibrary.Get<ScriptedEntity>( path )?.Prefab,
			"prefab" => SpawnlistResource.FindPrefab( path )?.Prefab,
			"mountprefab" => MountedPrefabs.Loaded( path ),
			_ => null
		};
		return prefab?.GetScene() is not { } root || limits.CanSpawnObjects( Connection.Local, ObjectsInPrefab( root ) );
	}

	private bool CanSpawnObjects( Connection player, List<LimitedObject> objects ) =>
		!WouldExceed( player, Limits, limit => objects.Count( limit.Counts ) );

	// Use the expanded prefab scene so overrides can also target nested prefab children.
	// Only copy the fields the patch needs for identity and the limits use for counting.
	private static JsonObject LimitSnapshot( GameObject go )
	{
		var components = new JsonArray();
		foreach ( var component in go.GetComponents<Component>( true ) )
		{
			var entry = new JsonObject
			{
				["__guid"] = component.Id,
				["__type"] = component.GetType().FullName,
				["__enabled"] = component.Enabled
			};
			if ( component is Prop prop ) entry["Model"] = prop.Model?.ResourcePath;
			components.Add( entry );
		}

		var children = new JsonArray();
		foreach ( var child in go.Children ) children.Add( LimitSnapshot( child ) );
		return new JsonObject
		{
			["__guid"] = go.Id,
			["Flags"] = (long)go.Flags,
			["Tags"] = go.Tags.Has( "constraint" ) ? "constraint" : "",
			["Components"] = components,
			["Children"] = children
		};
	}

	/// <summary>
	/// Every GameObject in a dupe, read from its saved JSON before anything is spawned.
	/// </summary>
	private static DupeLimitCounts CountDupeObjects( JsonElement dupeObjects, int mask )
	{
		var result = new DupeLimitCounts { Mask = mask };
		var types = new List<Type>();
		var resolvedTypes = new Dictionary<string, Type>();
		var prefabs = new Dictionary<PrefabFile, JsonObject>();

		void Read( JsonElement go, bool isRoot )
		{
			if ( go.ValueKind != JsonValueKind.Object ) return;

			if ( go.TryGetProperty( "__Prefab", out var source ) )
			{
				var file = DuplicationData.ResolvePrefab( JsonNode.Parse( source.GetRawText() ) );
				if ( file?.RootObject is null ) throw new JsonException( "Missing dupe prefab" );

				if ( !prefabs.TryGetValue( file, out var baseline ) )
					prefabs[file] = baseline = LimitSnapshot( file.GetScene() );

				// Apply the patch once per instance, including added and removed components.
				var patch = go.TryGetProperty( "__PrefabInstancePatch", out var changes )
					? Json.Deserialize<Json.Patch>( changes.GetRawText() ) : new Json.Patch();
				var instance = Json.ApplyPatch( baseline, patch, GameObject.DiffObjectDefinitions );
				go = JsonSerializer.SerializeToElement( instance );
			}

			types.Clear();
			string model = null;

			foreach ( var component in ArrayIn( go, "Components" ) )
			{
				if ( Text( component, "__type" ) is not { } name ) continue;
				if ( !resolvedTypes.TryGetValue( name, out var type ) )
					resolvedTypes[name] = type = DuplicationData.ResolveComponent( name );
				if ( type is null ) continue;

				types.Add( type );
				if ( type.IsAssignableTo( typeof( Prop ) ) && component.TryGetProperty( "Model", out var reference ) && ModelPath( reference ) is { } path )
					model = path;
			}

			var constraint = HasConstraintTag( Text( go, "Tags" ) );
			var item = new LimitedObject( types, null, constraint, model, IsRoot: isRoot );
			for ( int i = 0; i < Limits.Length; i++ )
				if ( (mask & (1 << i)) != 0 && Limits[i].Counts( item ) ) result.Counts[i]++;

			foreach ( var child in ArrayIn( go, "Children" ) )
				Read( child, false );
		}

		if ( dupeObjects.ValueKind == JsonValueKind.Array )
		{
			foreach ( var root in dupeObjects.EnumerateArray() )
				Read( root, true );
		}

		return result;
	}

	private static bool HasConstraintTag( string tags )
	{
		var remaining = tags.AsSpan();
		while ( !remaining.IsEmpty )
		{
			var comma = remaining.IndexOf( ',' );
			var tag = comma < 0 ? remaining : remaining[..comma];
			if ( tag.Trim().SequenceEqual( "constraint".AsSpan() ) ) return true;
			if ( comma < 0 ) break;
			remaining = remaining[(comma + 1)..];
		}
		return false;
	}

	static JsonElement.ArrayEnumerator ArrayIn( JsonElement json, string name ) =>
		json.ValueKind == JsonValueKind.Object && json.TryGetProperty( name, out var array ) && array.ValueKind == JsonValueKind.Array ? array.EnumerateArray() : default;

	static string Text( JsonElement json ) => json.ValueKind == JsonValueKind.String ? json.GetString() : null;
	static string Text( JsonElement json, string name ) => json.ValueKind == JsonValueKind.Object && json.TryGetProperty( name, out var value ) ? Text( value ) : null;

	// a model reference is saved either as its path or as an object holding it
	static string ModelPath( JsonElement json ) => Text( json ) ?? Text( json, "Path" );

	void Global.ISpawnEvents.OnSpawn( Global.ISpawnEvents.SpawnData e )
	{
		if ( e.Cancelled || e.Player is null || !Enforcing ) return;
		if ( e.Spawner is DuplicatorSpawner dupe )
		{
			if ( !CheckDupeLimits( e.Player, dupe ) ) e.Cancelled = true;
			return;
		}

		// Refuse the whole spawn if it would take the player over any limit.
		if ( !CanSpawnObjects( e.Player, ObjectsIn( e.Spawner ) ) )
			e.Cancelled = true;
	}

	void Global.ISpawnEvents.OnPostSpawn( Global.ISpawnEvents.PostSpawnData e ) => TrackNow( e.Player, e.Objects );

	void IToolActionEvents.OnToolAction( IToolActionEvents.ActionData e )
	{
		if ( e.Input == ToolInput.Reload ) return;
		if ( e.Cancelled || e.Player is null || !Enforcing ) return;

		var placing = PlacementLimits( e.Tool, e.UpdatingExisting );
		if ( WouldExceed( e.Player, placing, _ => 1 ) )
			e.Cancelled = true;
	}

	void IToolActionEvents.OnPostToolAction( IToolActionEvents.PostActionData e ) => TrackNow( e.Player, e.CreatedObjects );

	/// <summary>
	/// True if <paramref name="player"/> can create <paramref name="adding"/> more building blocks, otherwise tells them.
	/// Call on the host before creating the blocks.
	/// </summary>
	public bool CheckBuilderLimit( Connection player, int adding )
	{
		if ( player is null || !Networking.IsHost || !Multiplayer || MaxBuilderBlocks < 0 ) return true;
		return !WouldExceed( player, [BuilderBlocks], _ => adding );
	}

	internal bool CheckConstraintLimit( Connection player )
	{
		if ( player is null || !Networking.IsHost || !Multiplayer || MaxConstraints < 0 ) return true;
		return !WouldExceed( player, [Constraints], _ => 1 );
	}

	/// <summary>
	/// True if <paramref name="player"/> can spawn the whole dupe within every limit, otherwise tells them which.
	/// A dupe that waits before spawning checks again once it's ready.
	/// </summary>
	public bool CheckDupeLimits( Connection player, DuplicatorSpawner dupe )
	{
		if ( player is null || !Multiplayer || EnabledMask() == 0 ) return true;

		DupeLimitCounts counts;
		try
		{
			counts = CountsInDupe( dupe );
		}
		catch ( Exception ex )
		{
			if ( !Networking.IsHost ) return true;
			Log.Warning( $"Couldn't count dupe objects: {ex.Message}" );
			return false;
		}

		return !WouldExceed( player, Limits, limit => counts.Counts[Array.IndexOf( Limits, limit )] );
	}

	/// <summary>
	/// Track a whole spawn at once. Async spawners can call this before the post-spawn event.
	/// </summary>
	public void TrackNow( Connection player, List<GameObject> objects )
	{
		if ( !Networking.IsHost || !Multiplayer || objects is not { Count: > 0 } ) return;
		PlayerData.For( player )?.TrackSpawns( objects );
	}

	private static void NotifyLimit( Connection player, string category, int limit )
	{
		if ( player is null ) return;

		var tokens = new Dictionary<string, string>()
		{
			{ "category", category },
			{ "limit", limit.ToString() }
		};

		if ( Networking.IsHost )
			Notices.SendLocalizedNotice( player, "block", Color.Red, "#limit.reached", tokens, 3 );
		else
			Notices.AddNotice( "block", Color.Red, LocalizedText.Resolve( "#limit.reached", tokens ), 3 );
	}
}
