using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox;

namespace SceneTests;

[TestClass]
public class TerrainTilesTest
{
	const float Units = 40, Height = 10000;

	static ushort[] Heights( int resolution )
	{
		var heights = new ushort[resolution * resolution];
		for ( int y = 0; y < resolution; y++ )
			for ( int x = 0; x < resolution; x++ )
				heights[y * resolution + x] = (ushort)(32000 + 20000 * MathF.Sin( x * 0.011f ) * MathF.Cos( y * 0.017f ) + (x * 7919 ^ y * 104729) % 400);

		return heights;
	}

	/// <summary>
	/// A tile's samples are the map's own texels, 2^level apart, so the ground has the same height wherever two levels both have a sample.
	/// Past the map's edges they're the edge's.
	/// </summary>
	[TestMethod]
	[DataRow( 512 )]
	[DataRow( 700 )] // not a whole number of tiles
	[DataRow( 90 )] // less than one
	public void TilesHoldTheMapsTexels( int resolution )
	{
		var map = Heights( resolution );
		var counts = TerrainTiles.Counts( resolution );
		Assert.AreEqual( 1, counts[^1] );

		foreach ( int border in new[] { 0, 1 } )
		{
			int side = TerrainTiles.Samples + border * 2;
			var samples = new ushort[side * side];
			for ( int level = 0; level < counts.Length; level++ )
			{
				for ( int ty = 0; ty < counts[level]; ty++ )
				{
					for ( int tx = 0; tx < counts[level]; tx++ )
					{
						TerrainTiles.Cut<ushort>( map, resolution, level, tx, ty, border, samples );
						for ( int y = 0; y < side; y++ )
						{
							for ( int x = 0; x < side; x++ )
							{
								int mx = Math.Clamp( (tx * TerrainTiles.Texels - border + x) << level, 0, resolution - 1 );
								int my = Math.Clamp( (ty * TerrainTiles.Texels - border + y) << level, 0, resolution - 1 );
								if ( map[my * resolution + mx] != samples[y * side + x] ) Assert.Fail( $"level {level} tile {tx},{ty} sample {x},{y}" );
							}
						}
					}
				}
			}
		}
	}

	static TerrainTilePool Pool( int resolution, int slotsPerSide, ushort[] heights = null ) =>
		new( TerrainHeightBounds.Build( new( heights ?? Heights( resolution ), resolution ) ), Units, Height, ( level, _, _ ) => Units * (1 << level), slotsPerSide );

	// A camera looking along the ground, 60 degrees across
	static TerrainTilePool.View Camera( float x, float y, float angle )
	{
		var position = new Vector3( x * Units, y * Units, Height * 0.6f );
		Plane Side( float degrees )
		{
			var normal = new Vector3( MathF.Cos( degrees.DegreeToRadian() ), MathF.Sin( degrees.DegreeToRadian() ), 0 );
			return new Plane { Normal = normal, Distance = normal.Dot( position ) };
		}

		Plane Whole( float sign ) => new() { Normal = new Vector3( 0, 0, sign ), Distance = -1e6f };
		return new( position, Vector3.One, 1000, false, Side( angle - 60 ), Side( angle + 60 ), Whole( 1 ), Whole( -1 ) );
	}

	static int Load( TerrainTilePool pool, Random order = null, int most = int.MaxValue )
	{
		var missing = new List<int>();
		int at = 0;
		while ( missing.Count < most && pool.NextMissing( ref at ) is var tile and >= 0 ) missing.Add( tile );
		if ( order is not null ) missing = [.. missing.OrderBy( _ => order.Next() )];
		foreach ( int tile in missing ) pool.Place( tile );
		return missing.Count;
	}

	/// <summary>
	/// Whatever order tiles come and go in, each page points at the finest loaded tile over it. A page left on a slot that's been given
	/// to another tile draws that tile's ground.
	/// </summary>
	[TestMethod]
	[DataRow( 2048, 8 )]
	[DataRow( 1500, 5 )]
	public void PagesPointAtTheFinestLoadedTile( int resolution, int slotsPerSide )
	{
		var pool = Pool( resolution, slotsPerSide );
		var random = new Random( 3 );
		int replaced = 0;

		// The coarsest is loaded before anything draws
		pool.Pick( [], 2 );
		Assert.AreEqual( 1, Load( pool ) );

		for ( int step = 0; step < 60; step++ )
		{
			pool.Pick( [Camera( random.Next( resolution ), random.Next( resolution ), random.Next( 360 ) )], 2 );
			replaced += Load( pool, random, random.Next( 1, 60 ) );

			var slots = new HashSet<uint>();
			for ( int y = 0; y < pool.PagesPerSide; y++ )
			{
				for ( int x = 0; x < pool.PagesPerSide; x++ )
				{
					uint page = pool.Pages[y * pool.PagesPerSide + x];
					int level = (int)(page & 15);
					int finest = Enumerable.Range( 0, pool.Levels ).First( l => pool.IsLoaded( Tile( pool, l, x >> l, y >> l ) ) );
					Assert.AreEqual( finest, level, $"step {step} page {x},{y}" );

					// No two tiles say they're in the same slot
					var (px, py) = ((int)(page >> 4 & 16383), (int)(page >> 18));
					Assert.AreEqual( (0, 0), (px % TerrainTiles.Samples, py % TerrainTiles.Samples) );
					slots.Add( page );
				}
			}

			Assert.AreEqual( slots.Count, slots.Select( p => p >> 4 ).Distinct().Count(), $"step {step}: two tiles in one slot" );
		}

		Assert.IsTrue( replaced > pool.Slots * 2, "the slots were never reused" );
	}

	static int Tile( TerrainTilePool pool, int level, int x, int y ) =>
		Enumerable.Range( 0, int.MaxValue ).First( t => pool.Unpack( t ) == (level, x, y) );

	/// <summary>Near ground in sight gets every texel, and ground behind the camera is there too, coarser, for when it turns.</summary>
	[TestMethod]
	public void DetailGoesWhereTheViewLooks()
	{
		var pool = Pool( 4096, 22 );
		pool.Pick( [Camera( 2048, 2048, 0 )], 2 );
		while ( Load( pool ) > 0 ) { }

		int Level( int x, int y ) => (int)(pool.Pages[y / TerrainTiles.Texels * pool.PagesPerSide + x / TerrainTiles.Texels] & 15);
		Assert.AreEqual( 0, Level( 2048 + 300, 2048 ), "in front" );
		Assert.AreEqual( 0, Level( 2048 - 60, 2048 ), "at its feet" );
		Assert.IsTrue( Level( 2048 - 1200, 2048 ) is 2 or 3, $"behind it is at level {Level( 2048 - 1200, 2048 )}" );
	}

	/// <summary>A pool that's too small leaves out what shows least, keeps what the view wants, and doesn't churn while the view is still.</summary>
	[TestMethod]
	public void AFullPoolSettles()
	{
		var pool = Pool( 4096, 9 );
		TerrainTilePool.View[] view = [Camera( 1000, 3000, 45 )];

		pool.Pick( view, 1 );
		while ( Load( pool ) > 0 ) { }
		Assert.IsTrue( pool.WantedCount > pool.Slots - 4 && pool.WantedCount <= pool.Slots, $"{pool.WantedCount} of {pool.Slots}" );

		foreach ( int tile in pool.Wanted.ToArray() )
			Assert.IsTrue( pool.IsLoaded( tile ), $"tile {pool.Unpack( tile )}" );

		// Tiles with children loaded now count for more, which may move a few. Then it's still
		pool.Pick( view, 1 );
		Load( pool );
		int version = pool.Version;
		for ( int i = 0; i < 4; i++ )
		{
			pool.Pick( view, 1 );
			Load( pool );
		}

		Assert.AreEqual( version, pool.Version );
	}

	/// <summary>A tile's normals are the ones the whole map's compute shader makes: the slope between the heights beside each texel.</summary>
	[TestMethod]
	public void NormalsAreTheMaps()
	{
		var map = Heights( 256 );
		var heights = new ushort[TerrainTiles.NormalHeights * TerrainTiles.NormalHeights];
		var normals = new uint[TerrainTiles.Samples * TerrainTiles.Samples];
		TerrainTiles.Cut<ushort>( map, 256, 0, 1, 0, 1, heights );
		TerrainTiles.Normals( heights, 256, 0, 1, 0, Units / Height, normals );

		float H( int x, int y ) => map[y * 256 + x] / 65535f * Height;
		for ( int y = 0; y < TerrainTiles.Samples; y++ )
		{
			for ( int x = 0; x < TerrainTiles.Texels; x++ )
			{
				int mx = x + TerrainTiles.Texels;
				int left = Math.Max( mx - 1, 0 ), right = Math.Min( mx + 1, 255 ), top = Math.Max( y - 1, 0 ), bottom = y + 1;
				var normal = new Vector3( (H( left, y ) - H( right, y )) / ((right - left) * Units), (H( mx, top ) - H( mx, bottom )) / ((bottom - top) * Units), 1 ).Normal;
				uint packed = normals[y * TerrainTiles.Samples + x];
				Assert.AreEqual( normal.x * 0.5f + 0.5f, (packed & 0xFFFF) / 65535f, 2e-5f, $"{x},{y}" );
				Assert.AreEqual( normal.y * 0.5f + 0.5f, (packed >> 16) / 65535f, 2e-5f, $"{x},{y}" );
			}
		}
	}

	/// <summary>Ground that climbs as far as it goes along has normals at 45 degrees, at every level and up to the map's edges.</summary>
	[TestMethod]
	public void NormalsHaveTheGroundsAngle()
	{
		const int resolution = 500, rise = 100;
		var map = new ushort[resolution * resolution];
		for ( int i = 0; i < map.Length; i++ ) map[i] = (ushort)(i % resolution * rise);

		var heights = new ushort[TerrainTiles.NormalHeights * TerrainTiles.NormalHeights];
		var normals = new uint[TerrainTiles.Samples * TerrainTiles.Samples];
		var counts = TerrainTiles.Counts( resolution );
		for ( int level = 0; level < counts.Length; level++ )
		{
			for ( int tile = 0; tile < counts[level]; tile++ )
			{
				TerrainTiles.Cut<ushort>( map, resolution, level, tile, tile, 1, heights );
				TerrainTiles.Normals( heights, resolution, level, tile, tile, rise / 65535f, normals );
				for ( int i = 0; i < normals.Length; i++ )
				{
					int x = (tile * TerrainTiles.Texels + i % TerrainTiles.Samples) << level, y = (tile * TerrainTiles.Texels + i / TerrainTiles.Samples) << level;
					if ( x >= resolution || y >= resolution ) continue;

					Assert.AreEqual( -MathF.Sqrt( 0.5f ), (normals[i] & 0xFFFF) / 65535f * 2 - 1, 1e-4f, $"level {level} at {x},{y}" );
					Assert.AreEqual( 0, (normals[i] >> 16) / 65535f * 2 - 1, 1e-4f, $"level {level} at {x},{y}" );
				}
			}
		}
	}
}
