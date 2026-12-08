using System;

namespace SceneTests;

/// <summary>
/// Covers probe placement and bake limits without allocating textures.
/// </summary>
[TestClass]
public class LightmapProbeSpacingTests
{
	/// <summary>
	/// Flatgrass fits more than 64 probes across at the minimum spacing.
	/// </summary>
	[TestMethod]
	public void FitsWholeCellsAtMinimumSpacing()
	{
		var lightmap = new BakedLightmap( null ) { ProbeSpacing = 8 };

		Assert.AreEqual( 16, lightmap.ProbeSpacing );
		Assert.AreEqual( new Vector3Int( 121, 121, 34 ), lightmap.GetProbeGridSize( new Vector3( 1936, 1936, 556 ), false, 0 ) );
		Assert.AreEqual( new Vector3Int( 1, 1, 1 ), lightmap.GetProbeGridSize( new Vector3( 1, 16, 31 ), false, 0 ) );
	}

	/// <summary>
	/// A grid too big for the volume texture or the trace buffer is coarsened to fit, not refused.
	/// </summary>
	[TestMethod]
	public void CoarsensGridsThatExceedBakeLimits()
	{
		var lightmap = new BakedLightmap( null ) { ProbeSpacing = 16 };
		var extent = new Vector3( 16, 16, 8192 );

		var coarse = lightmap.GetProbeGridSize( extent, false, 0 );
		Assert.IsTrue( coarse.z >= 1 && coarse.z * 6 <= 2048 );
		Assert.AreEqual( new Vector3Int( 1, 1, 512 ), lightmap.GetProbeGridSize( extent, true, 0 ) );

		var wide = lightmap.GetProbeGridSize( new Vector3( 100000, 100000, 1000 ), false, 20_000_000 );
		Assert.IsTrue( (long)wide.x * wide.y * wide.z * 6 <= 10_000_000 );

		Assert.ThrowsException<InvalidOperationException>( () => lightmap.GetProbeGridSize( extent, true, 30_000_000 ) );
	}
}
