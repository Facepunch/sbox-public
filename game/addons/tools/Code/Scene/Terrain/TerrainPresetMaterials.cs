namespace Editor.TerrainEditor;

/// <summary>The materials that come with the engine to paint each terrain preset with.</summary>
static class TerrainPresetMaterials
{
	public const string Grass = "grass/terrain_grass_b", DryGrass = "grass/terrain_grass_dry_a", Gravel = "gravel/terrain_gravel_b", Dirt = "dirt/terrain_dirt_a", Desert = "desert/terrain_desert_a", Sand = "sand/terrain_sand_a",
		Cliff = "cliff/terrain_cliff_a", DesertCliff = "cliff/terrain_cliff_desert_a", Snow = "snow/terrain_snow_a2";

	/// <summary>A preset's materials, in the order of <see cref="TerrainGenerator.Paint"/>. Null where it has none.</summary>
	public static TerrainMaterial[] For( TerrainPreset preset )
	{
		string[] names = preset switch
		{
			TerrainPreset.Hills => [Grass, Cliff, null, null, DryGrass, Dirt],
			TerrainPreset.Mountains => [Grass, Cliff, null, Snow, DryGrass, Gravel],
			TerrainPreset.Island => [Grass, Cliff, Sand, null, DryGrass, Gravel],
			TerrainPreset.Canyons => [Desert, DesertCliff, Sand, null, Sand, null],
			TerrainPreset.Dunes => [Sand, null, null, null, null, null],
			_ => [Grass, null, null, null, null, null],
		};

		return [.. names.Select( x => x is null ? null : Find( x ) )];
	}

	public static TerrainMaterial Find( string name ) => ResourceLibrary.Get<TerrainMaterial>( $"materials/sbox/terrain/{name}.tmat" );

	/// <summary>Whether a terrain's materials are all ones a preset gave it.</summary>
	public static bool AreAll( IEnumerable<TerrainMaterial> materials ) =>
		!materials.Except( Enum.GetValues<TerrainPreset>().SelectMany( For ).Where( x => x is not null ) ).Any();
}
