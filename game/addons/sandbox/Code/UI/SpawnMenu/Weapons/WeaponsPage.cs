[Title( "#spawnmenu.tab.weapons" ), Order( 2010 ), Icon( "target" )]
public class WeaponsPage : BaseSpawnMenu
{
	static bool IsWeapon( ScriptedEntity entity ) => SpawnMenuCategory.Matches( entity.Category, "Weapon" );

	protected override void Rebuild()
	{
		AddOption( "apps", "#spawnmenu.entity.all", () => new EntityListLocal { Where = IsWeapon, Category = "Weapon" } );
		AddOption( "sports_martial_arts", "#spawnmenu.weapon.melee", () => new EntityListLocal { Where = IsWeapon, Category = "Weapon/Melee" } );
		AddOption( "handyman", "#spawnmenu.weapon.utility", () => new EntityListLocal { Where = IsWeapon, Category = "Weapon/Utility" } );
		AddOption( "target", "#spawnmenu.weapon.weapons", () => new EntityListLocal { Where = IsWeapon, Category = "Weapon", IncludeSubcategories = false } );

		AddMountedSections( MountedPrefabs.WeaponTag, IsWeapon );
	}
}
