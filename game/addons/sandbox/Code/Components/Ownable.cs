using System.Text.Json.Serialization;

/// <summary>
/// Tracks the current owner of this object.
/// </summary>
public sealed class Ownable : Component
{
	[Sync( SyncFlags.FromHost )]
	private Guid _ownerId { get; set; }

	// Host only. Other components may already be gone when OnDestroy runs.
	internal int SpawnMask;

	internal bool OwnedBy( Guid id ) => _ownerId == id;

	[Property, ReadOnly, JsonIgnore]
	public Connection Owner
	{
		get => Connection.Find( _ownerId );
		internal set
		{
			var id = value?.Id ?? Guid.Empty;
			if ( id == _ownerId ) return;

			var previous = Owner;
			_ownerId = id;
			if ( !Networking.IsHost || SpawnMask == 0 ) return;

			PlayerData.For( previous )?.AdjustSpawnCounts( SpawnMask, -1 );
			PlayerData.For( value )?.AdjustSpawnCounts( SpawnMask, 1 );
		}
	}

	/// <summary>
	/// Sets a gameObject as owned by a connection. If the gameObject already has an Ownable component, it'll just update the owner.
	/// </summary>
	/// <param name="go"></param>
	/// <param name="owner"></param>
	/// <returns></returns>
	public static Ownable Set( GameObject go, Connection owner )
	{
		var ownable = go.GetOrAddComponent<Ownable>();
		ownable.Owner = owner;
		return ownable;
	}

	internal static Dictionary<Guid, int> CountByOwner()
		=> Game.ActiveScene.GetAll<Ownable>().Where( x => x.GameObject.IsRoot ).CountBy( x => x._ownerId ).ToDictionary();

	protected override void OnDestroy()
	{
		if ( Networking.IsHost && SpawnMask != 0 && !Scene.IsDestroyed )
			PlayerData.For( Owner )?.AdjustSpawnCounts( SpawnMask, -1 );
	}

	/// <summary>
	/// When enabled, players can only change objects they own. Host and admins are always exempt.
	/// </summary>
	[Title( "Prop Protection" )]
	[ConVar( "sandbox.ownership.checks", ConVarFlags.Replicated | ConVarFlags.Server | ConVarFlags.GameSetting, Help = "Enforce ownership, players can only interact with their own props." )]
	public static bool OwnershipChecks { get; private set; } = false;

	internal bool CallerHasAccess( Connection caller )
	{
		if ( !OwnershipChecks ) return true;
		if ( Permissions.Has( caller, Permissions.Admin ) ) return true;

		var owner = Owner;
		return owner is null || owner == caller;
	}
}

public static class OwnableExtensions
{
	/// <summary>
	/// Whether a host RPC from <paramref name="caller"/> may change this object. A player and everything
	/// they carry only answers to that player, props follow <see cref="Ownable.OwnershipChecks"/>.
	/// </summary>
	public static bool HasAccess( this GameObject go, Connection caller )
	{
		if ( !go.IsValid() || caller is null ) return false;
		if ( caller.IsHost ) return true;

		if ( go.FindPlayer() is { } player )
			return player.Network.Owner == caller || Permissions.Has( caller, Permissions.Admin );

		var ownable = go.Components.Get<Ownable>( FindMode.Enabled | FindMode.Disabled | FindMode.InSelf | FindMode.InAncestors );
		return !ownable.IsValid() || ownable.CallerHasAccess( caller );
	}

	/// <summary>
	/// The player this object belongs to. Not the scene root, seats and vehicles parent the player.
	/// </summary>
	public static Player FindPlayer( this GameObject go )
		=> go.Components.Get<Player>( FindMode.Enabled | FindMode.Disabled | FindMode.InSelf | FindMode.InAncestors );
}
