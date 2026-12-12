namespace SceneTests;

/// <summary>
/// Covers how a bake finds and stores its lights, without the GPU.
/// </summary>
[TestClass]
public class LightmapLightTests
{
	/// <summary>
	/// A cell lists only the lights whose reach overlaps it, and the sun in every cell.
	/// </summary>
	[TestMethod]
	public void LightGridHoldsOnlyLightsThatReachACell()
	{
		var grid = BakedLightmap.BuildLightGrid( [(Vector3.Zero, float.PositiveInfinity), (new Vector3( 10, 10, 10 ), 20), (new Vector3( 3190, 3190, 10 ), 20), (new Vector3( 9000, 0, 0 ), 20)],
			new BBox( Vector3.Zero, new Vector3( 3200, 3200, 100 ) ) );

		int[] At( Vector3 point )
		{
			var cell = (point - grid.Min) / grid.Cell;
			var index = ((int)cell.z * grid.Size.y + (int)cell.y) * grid.Size.x + (int)cell.x;
			return grid.Lights[grid.Starts[index]..grid.Starts[index + 1]];
		}

		CollectionAssert.AreEqual( new[] { 0, 1 }, At( new Vector3( 5, 5, 5 ) ) );
		CollectionAssert.AreEqual( new[] { 0, 2 }, At( new Vector3( 3195, 3195, 5 ) ) );
		CollectionAssert.AreEqual( new[] { 0 }, At( new Vector3( 1600, 1600, 50 ) ) );
		Assert.AreEqual( 2, grid.MostInACell );
	}
}
