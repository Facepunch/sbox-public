using Sandbox.Rendering;

namespace SceneTests;

/// <summary>
/// Covers how charts smaller than a luxel are sized and placed, without allocating textures.
/// </summary>
[TestClass]
public class LightmapUnwrapTests
{
	// One chart 2 x 2 units
	static readonly Vector3[] Tiny = [new( 0, 0, 0 ), new( 2, 0, 0 ), new( 0, 2, 0 )];

	// One chart 40 x 2 units
	static readonly Vector3[] Strip = [new( 0, 0, 0 ), new( 40, 0, 0 ), new( 40, 2, 0 ), new( 0, 0, 0 ), new( 40, 2, 0 ), new( 0, 2, 0 )];

	[TestMethod]
	public void TinyChartTakesOneLuxel()
	{
		var uvs = LightmapUnwrap.Pack( LightmapUnwrap.Split( Tiny ), 8, 1, out var size );

		Assert.AreEqual( new Vector2Int( 1, 1 ), size );
		Assert.IsTrue( uvs.All( x => x == new Vector2( 0.5f, 0.5f ) ) );
	}

	[TestMethod]
	public void ThinChartTakesOneRow()
	{
		var uvs = LightmapUnwrap.Pack( LightmapUnwrap.Split( Strip ), 8, 1, out var size );

		Assert.AreEqual( new Vector2Int( 7, 1 ), size );
		Assert.IsTrue( uvs.All( x => x.y == 0.5f ) );
		Assert.AreEqual( 1f, uvs.Min( x => x.x ) );
		Assert.AreEqual( 6f, uvs.Max( x => x.x ) );
	}

	/// <summary>
	/// A bake saved before charts could collapse reads layout 0 and must draw where it was baked.
	/// </summary>
	[TestMethod]
	public void OldLayoutPadsEveryChart()
	{
		LightmapUnwrap.Pack( LightmapUnwrap.Split( Tiny ), 8, 0, out var tiny );
		var uvs = LightmapUnwrap.Pack( LightmapUnwrap.Split( Strip ), 8, 0, out var strip );

		Assert.AreEqual( new Vector2Int( 3, 3 ), tiny );
		Assert.AreEqual( new Vector2Int( 7, 3 ), strip );
		Assert.AreEqual( 1f, uvs.Min( x => x.y ) );
		Assert.AreEqual( 1.25f, uvs.Max( x => x.y ) );
	}

	[TestMethod]
	public void AcrossStaysOnTheTriangle()
	{
		Assert.AreEqual( new Vector3( 0.5f, 0.25f, 0.25f ), BakedLightmap.Across( 2, 1, 3, 3 ) );

		var centroid = BakedLightmap.Across( 5, 5, 5, 5 );
		Assert.IsTrue( (centroid - new Vector3( 1 / 3f )).Length < 1e-6f );
	}
}
