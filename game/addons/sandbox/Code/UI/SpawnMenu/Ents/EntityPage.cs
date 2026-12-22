
/// <summary>
/// Lists local Sandbox entities by category and installed game.
/// </summary>
[Title( "#spawnmenu.tab.entity" ), Order( 2000 ), Icon( "category" )]
public class EntityPage : BaseSpawnMenu
{
	static string CategoryIcon( string category ) => category?.ToLowerInvariant() switch
	{
		"chair" => "chair",
		"pickup" => "inventory_2",
		"vehicle" => "directions_car",
		"world" => "public",
		"animal" => "pets",
		"audio" => "volume_up",
		"effect" => "auto_awesome",
		"showcase" => "star",
		"test toys" or "toyfun" => "toys",
		_ => "category"
	};

	protected override void Rebuild()
	{
		AddOption( "apps", "#spawnmenu.entity.all", () => new EntityListLocal { GroupByCategory = true, Where = IsEntity } );

		var categories = ResourceLibrary.GetAll<ScriptedEntity>()
			.Where( e => !e.IsRemote && e.IsMountAvailable && (!e.Developer || ServerSettings.ShowDeveloperEntities) )
			.Select( e => SpawnMenuCategory.Root( e.Category ) )
			.Where( category => !IsWeaponOrNpc( category ) )
			.Distinct( StringComparer.OrdinalIgnoreCase );

		foreach ( var category in SpawnMenuCategory.OrderByCategory( categories, c => c ) )
		{
			AddOption( CategoryIcon( category ), SpawnMenuCategory.Title( category ), () => new EntityListLocal { Where = IsEntity, Category = category } );
		}

		AddMountedSections( MountedPrefabs.ItemTag, IsEntity );
	}

	static bool IsWeaponOrNpc( string category ) => string.Equals( category, "Weapon", StringComparison.OrdinalIgnoreCase ) || string.Equals( category, "Npc", StringComparison.OrdinalIgnoreCase );

	static bool IsEntity( ScriptedEntity entity ) => !IsWeaponOrNpc( SpawnMenuCategory.Root( entity.Category ) );
}
