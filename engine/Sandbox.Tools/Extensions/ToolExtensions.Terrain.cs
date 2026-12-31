using System;

namespace Sandbox;

public static partial class SandboxToolExtensions
{
	/// <summary>
	/// Schedule a normal map update after editing terrain heights on the GPU. The terrain is still culled and drawn by its old
	/// heights until the edit is read back.
	/// </summary>
	[Obsolete( "Pass the edited region, so raised ground isn't culled or drawn coarse before it's read back." )]
	public static void InvalidateHeightMap( this Terrain terrain )
	{
		terrain.HeightsChangedOnGpu( null );
	}

	/// <summary>
	/// Schedule a normal map update after editing terrain heights on the GPU. The terrain draws the edited texel region in
	/// full detail until the edit is read back (<see cref="Terrain.SyncCPUTexture"/>).
	/// </summary>
	public static void InvalidateHeightMap( this Terrain terrain, RectInt region )
	{
		terrain.HeightsChangedOnGpu( region );
	}

	/// <summary>
	/// Call after editing the control map on the GPU. The terrain draws the edited texel region in full detail, so holes in it
	/// show, until the edit is read back (<see cref="Terrain.SyncCPUTexture"/>).
	/// </summary>
	public static void InvalidateControlMap( this Terrain terrain, RectInt region )
	{
		terrain.ControlChangedOnGpu( region );
	}
}
