using Sandbox.Npcs;
using Sandbox.UI;
using System.Text.Json;

/// <summary>
/// Enforces configurable limits on spawning and tool usage.
/// Maintains a per-player tracked object list populated from post-events.
/// Limit checks iterate only the player's objects, not the entire scene.
/// Every limit is a row in <see cref="Limits"/>, add new conditions there.
/// </summary>
internal sealed class LimitsSystem : GameObjectSystem<LimitsSystem>, Global.ISpawnEvents, IToolActionEvents
{
	[Range( -1, 1024 )]
	[Title( "Max Props" ), Group( "Limits" ), Order( 0 )]
	[ConVar( "sandbox.limit.props", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum props per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxPropsPerPlayer { get; set; } = -1;

	[Range( -1, 16 )]
	[Title( "Max Explosives" ), Group( "Limits" ), Order( 1 )]
	[ConVar( "sandbox.limit.explosives", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum explosive props per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxExplosivesPerPlayer { get; set; } = -1;

	[Range( -1, 64 )]
	[Title( "Max Balloons" ), Group( "Limits" ), Order( 3 )]
	[ConVar( "sandbox.limit.balloons", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum balloons per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxBalloons { get; set; } = -1;

	[Range( -1, 512 )]
	[Title( "Max Constraints" ), Group( "Limits" ), Order( 2 )]
	[ConVar( "sandbox.limit.constraints", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum constraints per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxConstraints { get; set; } = -1;

	[Range( -1, 64 )]
	[Title( "Max Emitters" ), Group( "Limits" ), Order( 4 )]
	[ConVar( "sandbox.limit.emitters", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum emitters per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxEmitters { get; set; } = -1;

	[Range( -1, 64 )]
	[Title( "Max Thrusters" ), Group( "Limits" ), Order( 5 )]
	[ConVar( "sandbox.limit.thrusters", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum thrusters per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxThrusters { get; set; } = -1;

	[Range( -1, 32 )]
	[Title( "Max Hoverballs" ), Group( "Limits" ), Order( 6 )]
	[ConVar( "sandbox.limit.hoverballs", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum hoverballs per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxHoverballs { get; set; } = -1;

	[Range( -1, 32 )]
	[Title( "Max Wheels" ), Group( "Limits" ), Order( 7 )]
	[ConVar( "sandbox.limit.wheels", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum wheels per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxWheels { get; set; } = -1;

	[Range( -1, 64 )]
	[Title( "Max Cameras" ), Group( "Limits" ), Order( 10 )]
	[ConVar( "sandbox.limit.cameras", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum cameras per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxCameras { get; set; } = -1;

	[Range( -1, 64 )]
	[Title( "Max Dynamite" ), Group( "Limits" ), Order( 11 )]
	[ConVar( "sandbox.limit.dynamite", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum dynamite per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxDynamite { get; set; } = -1;

	[Range( -1, 128 )]
	[Title( "Max Lights" ), Group( "Limits" ), Order( 12 )]
	[ConVar( "sandbox.limit.lights", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum lights (bulbs and spot lights) per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxLights { get; set; } = -1;

	[Range( -1, 64 )]
	[Title( "Max NPCs" ), Group( "Limits" ), Order( 13 )]
	[ConVar( "sandbox.limit.npcs", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum NPCs per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxNpcs { get; set; } = -1;

	[Range( -1, 32 )]
	[Title( "Max Vehicles" ), Group( "Limits" ), Order( 14 )]
	[ConVar( "sandbox.limit.vehicles", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum vehicles per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxVehicles { get; set; } = -1;

	[Range( -1, 64 )]
	[Title( "Max Ragdolls" ), Group( "Limits" ), Order( 15 )]
	[ConVar( "sandbox.limit.ragdolls", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum ragdolls per player. -1 = unlimited, 0 = none allowed." )]
	public static int MaxRagdolls { get; set; } = -1;

	[Range( -1, MaxBuilderBlocksCap )]
	[Title( "Max Building Blocks Per Player" ), Group( "Limits" ), Order( 16 )]
	[ConVar( "sandbox.limit.builder", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Maximum building blocks per player, from the Builder tool, spawn menu, dupes and stacking. -1 = unlimited, 0 = none allowed." )]
	public static int MaxBuilderBlocks
	{
		get => _maxBuilderBlocks;
		set => _maxBuilderBlocks = Math.Clamp( value, -1, MaxBuilderBlocksCap );
	}
	private static int _maxBuilderBlocks = 4096;
	private const int MaxBuilderBlocksCap = 8196;

	/// <summary>
	/// One GameObject as far as the limits care: its own component types (not its children's), its prop's model, and
	/// whether it's tagged as a constraint. The same whether it's a player's live object, a spawn menu entry or a node
	/// of a dupe's saved JSON, so each limit only needs saying once. A dupe's models are only loaded by the limits that
	/// look at them.
	/// </summary>
	private readonly record struct LimitedObject( List<Type> Types, Model PropModel, bool IsConstraint, string PropModelPath = null, GameObject Object = null )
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

		public static LimitedObject Of( GameObject go ) => new(
			null,
			go.GetComponent<Prop>( true )?.Model,
			go.Tags.Has( "constraint" ), Object: go );

		public static LimitedObject OfProp( Model model ) => new( [typeof( Prop )], model, false );
	}

	/// <summary>
	/// A per-player limit: its setting, what the notice calls it, which objects it counts, and which tool actions place
	/// one (spawns and dupes are checked by what they contain, so they need nothing extra).
	/// </summary>
	private sealed record Limit( Func<int> Max, string Category, Func<LimitedObject, bool> Counts, Func<ToolMode, bool> PlacedBy = null );

	private static readonly Limit BuilderBlocks = new( () => MaxBuilderBlocks, "#limit.builder", x => x.Has<BuilderProp>(), tool => tool is BuilderTool );

	private static readonly Limit[] Limits =
	[
		BuilderBlocks,
		new( () => MaxPropsPerPlayer, "#limit.props", x => x.Has<Prop>() ),
		new( () => MaxExplosivesPerPlayer, "#limit.explosives", x => x.IsExplosive ),
		new( () => MaxRagdolls, "#limit.ragdolls", x => x.IsRagdoll ),
		new( () => MaxConstraints, "#limit.constraints", x => x.IsConstraint, tool => tool is BaseConstraintToolMode ),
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

	/// <summary>
	/// Per-player tracked objects keyed by SteamId.
	/// </summary>
	private readonly Dictionary<long, List<GameObject>> _tracked = new();

	/// <summary>
	/// Fast lookup to check if a GameObject is already tracked by any player.
	/// </summary>
	private readonly HashSet<GameObject> _allTracked = new();
	private readonly List<long> _emptyOwners = new();
	private RealTimeSince _sincePrune;
	private bool _trackingSuspended;

	private static int EnabledMask()
	{
		int mask = 0;
		for ( int i = 0; i < Limits.Length; i++ )
			if ( Limits[i].Max() >= 0 ) mask |= 1 << i;
		return mask;
	}

	// Nothing is inspected or tracked while every category is unlimited. Recover existing owned
	// objects once a limit is enabled again.
	private bool PrepareTracking()
	{
		if ( EnabledMask() == 0 )
		{
			if ( !_trackingSuspended )
			{
				_tracked.Clear();
				_allTracked.Clear();
				_emptyOwners.Clear();
			}
			_trackingSuspended = true;
			return false;
		}

		if ( _trackingSuspended )
		{
			_trackingSuspended = false;
			foreach ( var ownable in Scene.GetComponentsInChildren<Ownable>( true ) )
				if ( ownable.Owner is { } owner ) TrackTree( (long)owner.SteamId, ownable.GameObject );
		}
		return true;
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

	public LimitsSystem( Scene scene ) : base( scene )
	{
		Listen( Stage.StartUpdate, 0, PruneDestroyed, "LimitsSystem.PruneDestroyed" );
	}

	// A disconnected owner might never spawn again.
	// Release their destroyed objects too, without changing which player surviving objects count for.
	private void PruneDestroyed()
	{
		if ( !PrepareTracking() ) return;
		if ( _sincePrune < 1 ) return;
		_sincePrune = 0;

		foreach ( var (steamId, list) in _tracked )
		{
			var kept = 0;
			for ( int i = 0; i < list.Count; i++ )
			{
				var go = list[i];
				if ( go.IsValid() ) list[kept++] = go;
				else _allTracked.Remove( go );
			}

			list.RemoveRange( kept, list.Count - kept );
			if ( kept == 0 ) _emptyOwners.Add( steamId );
		}

		foreach ( var steamId in _emptyOwners ) _tracked.Remove( steamId );
		_emptyOwners.Clear();
	}

	public override void Dispose()
	{
		base.Dispose();
		_tracked.Clear();
		_allTracked.Clear();
		_emptyOwners.Clear();
	}

	private void Track( long steamId, GameObject go )
	{
		if ( !go.IsValid() ) return;
		if ( !_allTracked.Add( go ) ) return;

		_tracked.GetOrCreate( steamId ).Add( go );
	}

	/// <summary>
	/// What a player has out, pruning destroyed objects.
	/// </summary>
	private int CountOwned( long steamId, Limit limit )
	{
		int count = 0;
		if ( !_tracked.TryGetValue( steamId, out var list ) ) return count;

		for ( int i = list.Count - 1; i >= 0; i-- )
		{
			var go = list[i];
			if ( !go.IsValid() )
			{
				_allTracked.Remove( go );
				list.RemoveAt( i );
				continue;
			}

			if ( limit.Counts( LimitedObject.Of( go ) ) ) count++;
		}

		return count;
	}

	/// <summary>
	/// Whether adding what <paramref name="adding"/> says to each of <paramref name="limits"/> would take
	/// <paramref name="player"/> over any of them. Tells them about the first one it would.
	/// </summary>
	private bool WouldExceed( Connection player, IEnumerable<Limit> limits, Func<Limit, int> adding )
	{
		foreach ( var limit in limits )
		{
			var max = limit.Max();
			if ( max < 0 ) continue;

			var added = adding( limit );
			if ( added <= 0 ) continue;

			if ( CountOwned( (long)player.SteamId, limit ) + added <= max ) continue;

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
		_ when spawner?.Prefab is { } prefab => prefab.GetAllObjects( true ).Select( LimitedObject.Of ).ToList(),
		_ => []
	};

	/// <summary>
	/// Every GameObject in a dupe, read from its saved JSON before anything is spawned.
	/// </summary>
	private static DupeLimitCounts CountDupeObjects( JsonElement dupeObjects, int mask )
	{
		var result = new DupeLimitCounts { Mask = mask };
		var types = new List<Type>();
		var resolvedTypes = new Dictionary<string, Type>();

		void Read( JsonElement go )
		{
			if ( go.ValueKind != JsonValueKind.Object ) return;

			types.Clear();
			string model = null;

			foreach ( var component in ArrayIn( go, "Components" ) )
			{
				if ( Text( component, "__type" ) is not { } name ) continue;
				if ( !resolvedTypes.TryGetValue( name, out var type ) )
					resolvedTypes[name] = type = TypeLibrary.GetType( name )?.TargetType;
				if ( type is null ) continue;

				types.Add( type );
				if ( type.IsAssignableTo( typeof( Prop ) ) && component.TryGetProperty( "Model", out var reference ) && ModelPath( reference ) is { } path )
					model = path;
			}

			var constraint = HasConstraintTag( Text( go, "Tags" ) );
			var item = new LimitedObject( types, null, constraint, model );
			for ( int i = 0; i < Limits.Length; i++ )
				if ( (mask & (1 << i)) != 0 && Limits[i].Counts( item ) ) result.Counts[i]++;

			foreach ( var child in ArrayIn( go, "Children" ) )
				Read( child );
		}

		if ( dupeObjects.ValueKind == JsonValueKind.Array )
		{
			foreach ( var root in dupeObjects.EnumerateArray() )
				Read( root );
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
		if ( e.Player is null || !PrepareTracking() ) return;
		if ( e.Spawner is DuplicatorSpawner dupe )
		{
			if ( !CheckDupeLimits( e.Player, dupe ) ) e.Cancelled = true;
			return;
		}

		// Refuse the whole spawn if it would take the player over any limit.
		var spawning = ObjectsIn( e.Spawner );
		if ( WouldExceed( e.Player, Limits, limit => spawning.Count( limit.Counts ) ) )
			e.Cancelled = true;
	}

	void Global.ISpawnEvents.OnPostSpawn( Global.ISpawnEvents.PostSpawnData e )
	{
		if ( e.Player is null || e.Objects is null || !PrepareTracking() ) return;

		var steamId = (long)e.Player.SteamId;

		foreach ( var root in e.Objects )
			TrackTree( steamId, root );
	}

	private void TrackTree( long steamId, GameObject root )
	{
		if ( !root.IsValid() ) return;
		Track( steamId, root );

		// A dupe's constraints and building blocks can be children of its roots.
		foreach ( var go in root.GetAllObjects( true ) )
		{
			if ( go != root && (go.Tags.Has( "constraint" ) || go.GetComponent<BuilderProp>( true ).IsValid()) )
				Track( steamId, go );
		}
	}

	void IToolActionEvents.OnToolAction( IToolActionEvents.ActionData e )
	{
		if ( e.UpdatingExisting || e.Input == ToolInput.Reload ) return;
		if ( e.Player is null || !PrepareTracking() ) return;

		// a tool action places one more of whatever each limit it's listed against counts
		var placing = Limits.Where( x => x.PlacedBy?.Invoke( e.Tool ) == true );
		if ( WouldExceed( e.Player, placing, _ => 1 ) )
			e.Cancelled = true;
	}

	void IToolActionEvents.OnPostToolAction( IToolActionEvents.PostActionData e )
	{
		if ( e.Player is null || e.CreatedObjects is not { Count: > 0 } || !PrepareTracking() ) return;

		foreach ( var go in e.CreatedObjects )
			Track( (long)e.Player.SteamId, go );
	}

	/// <summary>
	/// True if <paramref name="player"/> can create <paramref name="adding"/> more building blocks, otherwise tells them.
	/// Call on the host before creating the blocks.
	/// </summary>
	public bool CheckBuilderLimit( Connection player, int adding )
	{
		if ( player is null || !PrepareTracking() || MaxBuilderBlocks < 0 ) return true;
		return !WouldExceed( player, [BuilderBlocks], _ => adding );
	}

	/// <summary>
	/// True if <paramref name="player"/> can spawn the whole dupe within every limit, otherwise tells them which.
	/// A dupe that waits before spawning checks again once it's ready.
	/// </summary>
	public bool CheckDupeLimits( Connection player, DuplicatorSpawner dupe )
	{
		if ( player is null || !PrepareTracking() ) return true;

		var counts = CountsInDupe( dupe );
		return !WouldExceed( player, Limits, limit => counts.Counts[Array.IndexOf( Limits, limit )] );
	}

	/// <summary>
	/// Count objects towards <paramref name="player"/>'s limits now, rather than at the post-spawn event.
	/// For spawners that wait before creating, so a second request in the meantime sees the first one's objects.
	/// </summary>
	public void TrackNow( Connection player, List<GameObject> objects )
	{
		if ( player is null || objects is null || !PrepareTracking() ) return;

		foreach ( var go in objects )
			Track( (long)player.SteamId, go );
	}

	private static void NotifyLimit( Connection player, string category, int limit )
	{
		if ( player is null ) return;

		Notices.SendLocalizedNotice( player, "block", Color.Red, "#limit.reached", new()
		{
			{ "category", category },
			{ "limit", limit.ToString() }
		}, 3 );
	}
}
