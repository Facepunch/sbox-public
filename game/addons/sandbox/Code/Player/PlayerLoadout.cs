/// <summary>
/// Remembers the weapons a player carries and, when the server has Re-equip Last on
/// (<see cref="ServerSettings.ReEquipLast"/>), gives them back on respawn instead of the starter items.
/// Lives on the Player GameObject alongside PlayerInventory. Host only; nothing is kept between games.
/// </summary>
public sealed class PlayerLoadout : Component, Local.IPlayerEvents, Global.IPlayerEvents, Global.ISaveEvents
{
	[RequireComponent] public Player Player { get; set; }
	[RequireComponent] public PlayerInventory Inventory { get; set; }

	private bool _isRestoringLoadout;
	private bool _saveQueued;

	/// <summary>
	/// One entry in a serialized loadout: the prefab resource path.
	/// </summary>
	public struct LoadoutEntry
	{
		public string PrefabPath { get; set; }
	}

	public string SerializeLoadout()
	{
		var entries = Inventory.Weapons
			.Where( w => !string.IsNullOrEmpty( w.GameObject.PrefabInstanceSource ) )
			.Select( w => new LoadoutEntry
			{
				PrefabPath = w.GameObject.PrefabInstanceSource
			} )
			.ToList();

		return entries.Count > 0 ? Json.Serialize( entries ) : null;
	}

	/// <summary>
	/// Remembers the current hotbar on the player's data for Re-equip Last.
	/// </summary>
	public void SaveLoadout()
	{
		if ( _isRestoringLoadout ) return;
		if ( !Player.PlayerData.IsValid() ) return;

		var json = SerializeLoadout();
		if ( string.IsNullOrEmpty( json ) ) return;

		Player.PlayerData.LastLoadout = json;
	}

	public void GiveLoadoutWeapons( string json )
	{
		var entries = Json.Deserialize<List<LoadoutEntry>>( json );
		if ( entries is null ) return;

		_isRestoringLoadout = true;
		try
		{
			foreach ( var entry in entries )
			{
				Inventory.Pickup( entry.PrefabPath, false );
			}
		}
		finally
		{
			_isRestoringLoadout = false;
		}
	}

	/// <summary>
	/// The remembered hotbar to restore on spawn, or null for the starter items.
	/// </summary>
	private string GetSpawnLoadout()
	{
		if ( !ServerSettings.ReEquipLast || !Player.PlayerData.IsValid() )
			return null;

		return Player.PlayerData.LastLoadout;
	}

	/// <summary>
	/// Clears the current inventory, waits a frame, then gives the loadout from JSON and equips the best weapon.
	/// A layout that gives back nothing falls back to the starter items.
	/// </summary>
	private async Task ReplaceLoadoutAsync( string json )
	{
		foreach ( var weapon in Inventory.Weapons.ToList() )
			weapon.DestroyGameObject();

		await Task.Yield();

		GiveLoadoutWeapons( json );

		GiveStarterItemsIfEmpty();

		var best = Inventory.GetBestWeapon();
		if ( best.IsValid() )
			Inventory.SwitchWeapon( best );
	}

	private void GiveStarterItemsIfEmpty()
	{
		if ( !Networking.IsHost || Inventory.Weapons.Any() ) return;

		var e = new PlayerLoadoutEvent { Player = Player, Items = Inventory.StartingItems?.ToList() ?? new() };
		Global.IPlayerEvents.Post( x => x.OnPlayerLoadout( e ) );
		if ( e.Cancelled ) return;

		// the engine gives the starting items, so hand it the edited list for this one call
		var startingItems = Inventory.StartingItems;
		Inventory.StartingItems = e.Items ?? new();

		try
		{
			Inventory.GiveLoadout();
		}
		finally
		{
			Inventory.StartingItems = startingItems;
		}
	}

	void Global.IPlayerEvents.OnPlayerSpawned( Player player )
	{
		if ( player != Player ) return;
		if ( !Networking.IsHost ) return;

		_ = RestoreOnSpawnAsync();
	}

	private async Task RestoreOnSpawnAsync()
	{
		var json = GetSpawnLoadout();
		if ( !string.IsNullOrEmpty( json ) )
		{
			await ReplaceLoadoutAsync( json );
			return;
		}

		GiveStarterItemsIfEmpty();

		var best = Inventory.GetBestWeapon();
		if ( best.IsValid() )
			Inventory.SwitchWeapon( best );
	}

	void Local.IPlayerEvents.OnDied( PlayerDiedParams args )
	{
		if ( !Networking.IsHost ) return;
		SaveLoadout();
	}

	void Local.IPlayerEvents.OnPickup( PlayerPickupEvent e )
	{
		if ( e.Cancelled ) return;
		if ( !Networking.IsHost ) return;
		_ = SaveLoadoutAfterYield();
	}

	void Local.IPlayerEvents.OnDrop( PlayerDropEvent e )
	{
		if ( e.Cancelled ) return;
		if ( !Networking.IsHost ) return;
		_ = SaveLoadoutAfterYield();
	}

	void Local.IPlayerEvents.OnRemoveWeapon( PlayerRemoveWeaponEvent e )
	{
		if ( e.Cancelled ) return;
		if ( !Networking.IsHost ) return;
		_ = SaveLoadoutAfterYield();
	}

	void Local.IPlayerEvents.OnMoveSlot( PlayerMoveSlotEvent e )
	{
		if ( e.Cancelled ) return;
		if ( !Networking.IsHost ) return;
		_ = SaveLoadoutAfterYield();
	}

	private async Task SaveLoadoutAfterYield()
	{
		// Inventory events run before the change. Save the finished hotbar once per batch of changes.
		if ( _isRestoringLoadout || _saveQueued ) return;

		_saveQueued = true;
		await Task.Yield();
		_saveQueued = false;

		if ( Player.IsValid() && Inventory.IsValid() )
			SaveLoadout();
	}

	void Global.ISaveEvents.BeforeSave( string filename )
	{
		if ( !Networking.IsHost ) return;

		var steamId = (long)(Player.Network.Owner?.SteamId ?? default);
		if ( steamId == 0 ) return;

		var json = SerializeLoadout();
		if ( string.IsNullOrEmpty( json ) ) return;

		SaveSystem.Current?.SetMetadata( $"Loadout_{steamId}", json );
	}

	void Global.ISaveEvents.AfterLoad( string filename )
	{
		if ( !Networking.IsHost ) return;

		var steamId = (long)(Player.Network.Owner?.SteamId ?? default);
		if ( steamId == 0 ) return;

		var json = SaveSystem.Current?.GetMetadata( $"Loadout_{steamId}" );
		if ( string.IsNullOrEmpty( json ) ) return;

		_ = RestoreLoadoutFromSaveAsync( json );
	}

	private async Task RestoreLoadoutFromSaveAsync( string json )
	{
		await ReplaceLoadoutAsync( json );
	}
}
