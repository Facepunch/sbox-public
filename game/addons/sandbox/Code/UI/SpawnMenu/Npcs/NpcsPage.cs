using Sandbox.UI;

[Title( "#spawnmenu.tab.npcs" ), Order( 2005 ), Icon( "person" )]
public class NpcsPage : BaseSpawnMenu
{
	static bool IsNpc( ScriptedEntity entity ) => SpawnMenuCategory.Matches( entity.Category, "Npc" );

	protected override void Rebuild()
	{
		AddOption( "apps", "#spawnmenu.entity.all", () => new EntityListLocal { Where = IsNpc, Category = "Npc" } );
		AddOption( "person", "#spawnmenu.npc.humanoid", () => new EntityListLocal { Where = IsNpc, Category = "Npc/Humanoid" } );
		AddOption( "smart_toy", "#spawnmenu.npc.other", () => new EntityListLocal { Where = IsNpc, Category = "Npc/Other" } );

		AddMountedSections( MountedPrefabs.NpcTag, IsNpc );
	}

	protected override void OnMenuHeader( Panel header )
	{
		header.AddChild<NpcWeaponPicker>();
	}
}
