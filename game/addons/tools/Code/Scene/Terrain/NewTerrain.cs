namespace Editor.TerrainEditor;

/// <summary>
/// Gives a terrain its first ground. It starts part of the way up its height range, with the object lowered to match, so
/// there's something to dig into.
/// </summary>
static class NewTerrain
{
	public static void Create( Terrain terrain )
	{
		var storage = new TerrainStorage { EmbeddedResource = new() { ResourceCompiler = "embed" } };
		var depth = TerrainGenerator.LowestGround;
		var heights = new ushort[storage.Resolution * storage.Resolution];
		Array.Fill( heights, (ushort)MathF.Round( depth / storage.TerrainHeight * ushort.MaxValue ) );
		TerrainMaps.Set( storage, heights );

		terrain.RenderType = ModelRenderer.ShadowRenderType.On;
		terrain.Storage = storage;
		terrain.WorldPosition -= terrain.WorldRotation.Up * depth * terrain.WorldScale.z;
	}
}
