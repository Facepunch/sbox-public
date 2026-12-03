public sealed partial class PlayerInventory
{
	/// <summary>
	/// A row in the HUD's pickup feed: ammo (with an amount) or a weapon.
	/// </summary>
	public sealed class PickupNotice
	{
		public string Title { get; init; }
		public Texture Icon { get; init; }

		/// <summary>Ammo type this row counts, so repeat pickups add up. Null for a weapon.</summary>
		public BaseAmmoResource Ammo { get; init; }

		/// <summary>How much was picked up. Zero for a weapon, which shows no amount.</summary>
		public int Amount { get; set; }
		public float ExpiresAt { get; set; }
	}

	const float PickupNoticeDuration = 3f;
	const int MaxPickupNotices = 4;

	private readonly List<PickupNotice> _pickupNotices = new();
	public IReadOnlyList<PickupNotice> PickupNotices => _pickupNotices;

	/// <summary>Give reserve ammo and report the amount actually accepted to its owner.</summary>
	public new int GiveAmmo( BaseAmmoResource type, int amount )
	{
		var added = base.GiveAmmo( type, amount );
		NotifyAmmoPickup( type, added );
		return added;
	}

	private void NotifyAmmoPickup( BaseAmmoResource type, int amount )
	{
		if ( !Networking.IsHost || type is null || amount <= 0 ) return;
		ReceiveAmmoPickup( type.ResourcePath, amount );
	}

	[Rpc.Owner]
	private void ReceiveAmmoPickup( string resourcePath, int amount )
	{
		if ( !Player.IsValid() || !Player.IsLocalPlayer || amount <= 0 ) return;
		var type = ResourceLibrary.Get<BaseAmmoResource>( resourcePath );
		if ( type is null ) return;

		var existing = _pickupNotices.FirstOrDefault( notice => notice.Ammo == type && notice.ExpiresAt > RealTime.Now );
		if ( existing is not null )
		{
			existing.Amount += amount;
			existing.ExpiresAt = RealTime.Now + PickupNoticeDuration;
			return;
		}

		AddPickupNotice( new PickupNotice { Title = type.Title, Icon = type.Icon, Ammo = type, Amount = amount } );
	}

	/// <summary>
	/// Shows a weapon in the pickup feed. The name and icon are resolved now, as the weapon can be gone before the row is.
	/// </summary>
	private void AddWeaponPickupNotice( BaseCombatWeapon weapon )
	{
		AddPickupNotice( new PickupNotice { Title = InventorySection.Localize( weapon.DisplayName ), Icon = InventorySection.GetIcon( weapon ) } );
	}

	private void AddPickupNotice( PickupNotice notice )
	{
		var now = RealTime.Now;
		_pickupNotices.RemoveAll( x => x.ExpiresAt <= now );
		if ( _pickupNotices.Count >= MaxPickupNotices ) _pickupNotices.RemoveAt( 0 );

		notice.ExpiresAt = now + PickupNoticeDuration;
		_pickupNotices.Add( notice );
	}
}
