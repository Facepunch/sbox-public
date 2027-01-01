using static Editor.ProjectPublisher.PackageManifest;

namespace EditorTests;

[TestClass]
public class PublishedFiles
{
	/// <summary>The data of a resource stays out of a game, as its compiled resource has it. A folder that only looks like one doesn't.</summary>
	[TestMethod]
	[DataRow( "resources/test_scene_data/source/meshes.bin", false )]
	[DataRow( "resources/test_prefab_data/source/terrain/ground.bin", false )]
	[DataRow( "resources/test_Terrain_data/source/terrain.bin", false )]
	[DataRow( "resources/test.scene.new", false )]
	[DataRow( "resources/test.scene.last.last", false )]
	[DataRow( "resources/save_game_data/source/level.bin", true )]
	[DataRow( "resources/save.game.last", true )]
	[DataRow( "resources/whats.new", true )]
	[DataRow( "resources/test_scene_data/navmesh/baked.navdata", true )]
	public void SourceDataIsLeftOut( string path, bool allowed ) => Assert.AreEqual( allowed, ResourceFileAllowed( path ) );
}
