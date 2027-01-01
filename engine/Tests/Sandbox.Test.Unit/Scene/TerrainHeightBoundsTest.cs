using System;

namespace SceneTests;

[TestClass]
public class TerrainHeightBoundsTest
{
	/// <summary>
	/// A region's bounds hold every texel in it, at any size and offset, including a resolution that isn't a whole number of
	/// tiles. A bound that missed a texel would cull terrain that's on screen.
	/// </summary>
	[TestMethod]
	public void QueryHoldsEveryTexelInTheRegion()
	{
		const int resolution = 300;
		var random = new Random( 3 );
		var heights = new ushort[resolution * resolution];
		for ( int i = 0; i < heights.Length; i++ ) heights[i] = (ushort)random.Next( 65536 );

		var bounds = Sandbox.TerrainHeightBounds.Build( new( heights, resolution ) );

		for ( int i = 0; i < 500; i++ )
		{
			float x0 = random.Next( -50, resolution ), y0 = random.Next( -50, resolution );
			float x1 = x0 + 1 + random.Next( 200 ), y1 = y0 + 1 + random.Next( 200 );

			bool onMap = x1 > 0 && y1 > 0;
			Assert.AreEqual( onMap, bounds.Query( x0, y0, x1, y1, out var low, out var high ) );
			if ( !onMap ) continue;

			for ( int y = Math.Max( 0, (int)y0 ); y < Math.Min( resolution, (int)y1 ); y++ )
			{
				for ( int x = Math.Max( 0, (int)x0 ); x < Math.Min( resolution, (int)x1 ); x++ )
				{
					var h = heights[y * resolution + x];
					Assert.IsTrue( h >= low && h <= high, $"texel {x},{y} ({h}) outside [{low}, {high}] for [{x0},{y0}]-[{x1},{y1}]" );
				}
			}
		}

		Assert.IsFalse( bounds.Query( resolution + 1, 0, resolution + 5, 4, out _, out _ ), "Off the map" );
	}

	/// <summary>
	/// Rebuilding only an edited region gives the bounds a whole build would. A tile it missed would be culled on screen.
	/// </summary>
	[TestMethod]
	public void RebuildingARegionMatchesAWholeBuild()
	{
		const int resolution = 200;
		var random = new Random( 3 );
		var heights = new ushort[resolution * resolution];
		for ( int i = 0; i < heights.Length; i++ ) heights[i] = (ushort)random.Next( 20000, 40000 );

		var bounds = TerrainHeightBounds.Build( new( heights, resolution ) );
		foreach ( var region in new RectInt[] { new( 15, 15, 2, 2 ), new( 190, 0, 10, 200 ), new( 40, 120, 70, 33 ), new( 0, 0, 1, 1 ) } )
		{
			for ( int y = region.Top; y < region.Bottom; y++ )
				for ( int x = region.Left; x < region.Right; x++ )
					heights[y * resolution + x] = (ushort)random.Next( 0, 65536 );

			var before = bounds;
			before.Query( 0, 0, resolution, resolution, out var lowBefore, out var highBefore );
			bounds = TerrainHeightBounds.Build( new( heights, resolution ), bounds, region );
			var whole = TerrainHeightBounds.Build( new( heights, resolution ) );

			for ( int i = 0; i < 300; i++ )
			{
				int x = random.Next( resolution ), y = random.Next( resolution ), size = random.Next( 1, resolution );
				Assert.AreEqual( whole.Query( x, y, x + size, y + size, out var low, out var high ), bounds.Query( x, y, x + size, y + size, out var l, out var h ) );
				Assert.AreEqual( (low, high), (l, h), $"{x},{y} size {size} after an edit in {region}" );
			}

			before.Query( 0, 0, resolution, resolution, out var lowAfter, out var highAfter );
			Assert.AreEqual( (lowBefore, highBefore), (lowAfter, highAfter), "A frame drawing with the old bounds doesn't see them change" );
		}
	}
}
