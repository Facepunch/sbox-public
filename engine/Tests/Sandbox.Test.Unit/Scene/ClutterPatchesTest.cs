using Sandbox.Clutter;

namespace SceneTests;

/// <summary>The patches that clutter grows in when it doesn't cover all of the ground.</summary>
[TestClass]
public class ClutterPatchesTest
{
	const float Size = 4000;

	static float[] Densities( int seed, float coverage )
	{
		var patches = TerrainMaterialScatterer.CreatePatches( seed, Size );
		var densities = new float[150 * 150];
		for ( int i = 0; i < densities.Length; i++ )
			densities[i] = TerrainMaterialScatterer.PatchDensity( patches.Sample( i % 150 * Size * 0.11f, i / 150 * Size * 0.11f ), coverage );
		return densities;
	}

	[TestMethod]
	[DataRow( 0.1f )]
	[DataRow( 0.3f )]
	[DataRow( 0.5f )]
	[DataRow( 0.7f )]
	[DataRow( 0.9f )]
	public void CoverageIsTheShareOfTheGround( float coverage )
	{
		foreach ( var seed in new[] { 0, 1, 77 } )
			Assert.AreEqual( coverage, Densities( seed, coverage ).Average( x => x > 0 ? 1f : 0f ), 0.04f, $"seed {seed}" );
	}

	[TestMethod]
	public void PatchesAreFullInTheMiddleAndThinOutAtTheirEdges()
	{
		var densities = Densities( 1, 0.35f );
		Assert.IsTrue( densities.All( x => x is >= 0 and <= 1 ) );
		Assert.IsTrue( densities.Count( x => x == 1 ) > densities.Length * 0.35f * 0.5f, "more than half of a patch is full" );
		Assert.IsTrue( densities.Count( x => x is > 0 and < 1 ) > densities.Length * 0.35f * 0.3f, "its edge isn't sharp" );
	}

	[TestMethod]
	public void NoCoverageGrowsNothing() => Assert.IsTrue( Densities( 1, 0 ).All( x => x == 0 ) );

	[TestMethod]
	public void SeedsMoveThePatches() => CollectionAssert.AreNotEqual( Densities( 1, 0.5f ), Densities( 2, 0.5f ) );
}
