namespace Sandbox;

public static partial class SandboxToolExtensions
{
	/// <summary>
	/// Schedule a normal map update after editing terrain heights on the GPU. Give the edited texel region so the terrain
	/// draws it in full detail until the edit is read back (<see cref="Terrain.SyncCPUTexture"/>).
	/// </summary>
	public static void InvalidateHeightMap( this Terrain terrain, RectInt? region = null )
	{
		terrain.HeightsChangedOnGpu( region );
	}
}
