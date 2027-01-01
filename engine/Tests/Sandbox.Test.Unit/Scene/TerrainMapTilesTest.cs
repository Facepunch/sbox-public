using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Sandbox;

namespace SceneTests;

[TestClass]
[DoNotParallelize] // what's being serialized is the same for every thread
public class TerrainMapTilesTest
{
	// Rolling ground with some noise, and flat in a corner
	static ushort[] Heights( int resolution )
	{
		var heights = new ushort[resolution * resolution];
		for ( int y = 0; y < resolution; y++ )
			for ( int x = 0; x < resolution; x++ )
				heights[y * resolution + x] = x < 200 && y < 200 ? (ushort)65535 : (ushort)(32000 + 31000 * MathF.Sin( x * 0.011f ) * MathF.Cos( y * 0.017f ) + (x * 7919 ^ y * 104729) % 400);

		return heights;
	}

	// Patches of material, some holes, and here and there every bit there is
	static uint[] Control( int resolution )
	{
		var random = new Random( 5 );
		var control = new uint[resolution * resolution];
		for ( int y = 0; y < resolution; y++ )
			for ( int x = 0; x < resolution; x++ )
				control[y * resolution + x] = random.Next( 50 ) == 0 ? (uint)random.NextInt64( uint.MaxValue + 1L )
					: new CompactTerrainMaterial( (byte)(x / 40 % 32), (byte)(y / 30 % 32), (byte)(x * y), x % 90 < 20 && y % 70 < 30 ).Packed;

		return control;
	}

	static TerrainMapTiles<T> Stored<T>( T[] map, int resolution ) where T : unmanaged
	{
		// Somewhere in the middle of other data, as in a file
		var data = TerrainMapTiles<T>.Write( map, resolution );
		return new( [1, 2, 3, .. data, 4, 5], 3, data.Length );
	}

	// As a terrain has them once they're loaded, in regions
	static TerrainMapSource InRegions( ushort[] heights, uint[] control, int resolution )
	{
		var storage = new TerrainStorage();
		storage.SetResolution( resolution );
		(storage.HeightMap, storage.ControlMap) = (heights, control);
		return TerrainRegionsTest.Reload( storage ).Tiles;
	}

	/// <summary>Every tile of a stored map reads as it would be cut from the map, to the bit, and all of them together are the map.</summary>
	[TestMethod]
	[DataRow( 512 )]
	[DataRow( 700 )] // not a whole number of tiles
	[DataRow( 513 )] // a tile of one texel
	[DataRow( 90 )] // less than one
	[DataRow( 1 )]
	public void StoredTilesAreTheMaps( int resolution )
	{
		Check( Heights( resolution ), resolution );
		Check( Control( resolution ), resolution );

		static void Check<T>( T[] map, int resolution ) where T : unmanaged
		{
			var tiles = Stored( map, resolution );
			Assert.AreEqual( resolution, tiles.Resolution );
			CollectionAssert.AreEqual( map, tiles.ToArray() );

			int side = TerrainMapTiles<T>.Side;
			T[] read = new T[side * side], cut = new T[side * side];
			Assert.AreEqual( TerrainTiles.Counts( resolution ).Length, tiles.Levels );
			for ( int level = 0; level < tiles.Levels; level++ )
			{
				for ( int i = 0; i < tiles.Tiles( level ) * tiles.Tiles( level ); i++ )
				{
					int x = i % tiles.Tiles( level ), y = i / tiles.Tiles( level );
					tiles.Read( level, x, y, read );
					TerrainTiles.Cut<T>( map, resolution, level, x, y, TerrainMapTiles<T>.Border, cut );
					CollectionAssert.AreEqual( cut, read, $"level {level} tile {x},{y}" );
				}
			}
		}
	}

	/// <summary>What the terrain is culled and gets its detail by comes out the same from the stored maps as from whole ones.</summary>
	[TestMethod]
	[DataRow( 1024 )]
	[DataRow( 700 )]
	[DataRow( 513 )]
	[DataRow( 90 )]
	[DataRow( 16 )]
	public void StoredMapsBuildWhatWholeMapsDo( int resolution )
	{
		var heights = Heights( resolution );
		var control = Control( resolution );
		var bounds = TerrainHeightBounds.Build( new( heights, resolution ) );
		var tree = TerrainLodTree.Build( new( heights, resolution ) );
		var holes = TerrainHoles.Build( new( control, resolution ) );

		var maps = InRegions( heights, control, resolution );
		var stored = maps.Heights;
		var storedBounds = TerrainHeightBounds.Build( stored );
		var storedTree = TerrainLodTree.Build( stored );
		var storedHoles = TerrainHoles.Build( maps.Control );

		Assert.IsTrue( holes.Any );
		Assert.IsTrue( storedHoles.Any );
		Assert.AreEqual( bounds.Levels, storedBounds.Levels );
		for ( int level = 0; level < bounds.Levels; level++ )
		{
			for ( int y = 0; y < bounds.Tiles( level ); y++ )
			{
				for ( int x = 0; x < bounds.Tiles( level ); x++ )
				{
					Assert.AreEqual( bounds.Range( level, x, y ), storedBounds.Range( level, x, y ) );
					Assert.AreEqual( tree.Error( level, x, y ), storedTree.Error( level, x, y ), $"level {level} node {x},{y}" );
					Assert.AreEqual( holes.HasEdge( level, x, y ), storedHoles.HasEdge( level, x, y ) );
					Assert.AreEqual( holes.IsEmpty( level, x, y ), storedHoles.IsEmpty( level, x, y ) );
				}
			}
		}

		for ( int y = 0; y < stored.Tiles( 0 ); y++ )
		{
			for ( int x = 0; x < stored.Tiles( 0 ); x++ )
			{
				// The texel to each side of the tile's own comes with it, where there is one
				var part = stored.Lookup( x, y );
				Assert.AreEqual( (Math.Max( x * 128 - 1, 0 ), Math.Max( y * 128 - 1, 0 )), (part.Left, part.Top) );
				Assert.AreEqual( Math.Min( x * 128 + 130, resolution ), part.Left + part.Columns );
				Assert.AreEqual( Math.Min( y * 128 + 130, resolution ), part.Top + part.Rows );
				for ( int row = 0; row < part.Rows; row++ )
					Assert.IsTrue( heights.AsSpan( (part.Top + row) * resolution + part.Left, part.Columns ).SequenceEqual( part.Texels.AsSpan( row * part.Columns, part.Columns ) ) );

				// Its range has its far edges, which are the next one's
				var own = Enumerable.Range( y * 128, Math.Min( 129, resolution - y * 128 ) ).SelectMany( row => heights.Skip( row * resolution + x * 128 ).Take( Math.Min( 129, resolution - x * 128 ) ) ).ToArray();
				Assert.AreEqual( (own.Min(), own.Max()), stored.Range( x, y ) );
			}
		}
	}

	/// <summary>Lookups from many threads get the map's texels while the tiles they read come and go, and leave none in memory in the end.</summary>
	[TestMethod]
	public void LookupsAreTheMapsTexels()
	{
		const int resolution = 1500;
		var map = Control( resolution );
		var tiles = InRegions( new ushort[map.Length], map, resolution ).Control;
		int keep = TerrainMap<uint>.KeepMilliseconds;
		TerrainMap<uint>.KeepMilliseconds = 1;
		using var restore = Sandbox.Utility.DisposeAction.Create( () => TerrainMap<uint>.KeepMilliseconds = keep );

		foreach ( var (x, y) in new[] { (0, 0), (127, 127), (128, 128), (resolution - 1, 0), (0, resolution - 1), (resolution - 1, resolution - 1) } )
			Assert.AreEqual( map[y * resolution + x], tiles.At( x, y ) );

		Parallel.For( 0, 8, seed =>
		{
			var random = new Random( seed );
			for ( int i = 0; i < 4000; i++ )
			{
				int x = random.Next( resolution ), y = random.Next( resolution );
				if ( map[y * resolution + x] != tiles.At( x, y ) ) Assert.Fail( $"{x},{y}" );
			}
		} );

		Assert.IsTrue( System.Threading.SpinWait.SpinUntil( () => tiles.Kept == 0, 5000 ), $"{tiles.Kept} still in memory" );
		Assert.AreEqual( map[^1], tiles.At( resolution - 1, resolution - 1 ) );
	}

	/// <summary>A tile that was looked in is let go of soon after it's been left alone long enough, whenever that was.</summary>
	[TestMethod]
	public void LookupsAreKeptAsLongAsTheyShould()
	{
		var tiles = InRegions( new ushort[300 * 300], Control( 300 ), 300 ).Control;
		int keep = TerrainMap<uint>.KeepMilliseconds;
		TerrainMap<uint>.KeepMilliseconds = 600;
		using var restore = Sandbox.Utility.DisposeAction.Create( () => TerrainMap<uint>.KeepMilliseconds = keep );

		// The second one just after the first, which is when it's next looked at
		tiles.At( 0, 0 );
		System.Threading.Thread.Sleep( 100 );
		tiles.At( 200, 0 );
		var time = System.Diagnostics.Stopwatch.StartNew();
		Assert.AreEqual( 2, tiles.Kept );
		Assert.IsTrue( System.Threading.SpinWait.SpinUntil( () => tiles.Kept == 0, 5000 ) );
		Assert.IsTrue( time.ElapsedMilliseconds is > 500 and < 1000, $"{time.ElapsedMilliseconds}" );
	}

	/// <summary>Maps come from downloaded games and from servers. Damaged ones say so, whatever is wrong with them.</summary>
	[TestMethod]
	public void DamagedMapsAreRefused()
	{
		const int resolution = 300;
		var data = TerrainMapTiles<ushort>.Write( Heights( resolution ), resolution );
		var random = new Random( 3 );
		int refused = 0;

		void Try( byte[] damaged, int length )
		{
			try
			{
				new TerrainMapTiles<ushort>( damaged, 0, length ).ToArray();
			}
			catch ( Exception e ) when ( e is InvalidDataException || e is AggregateException { InnerException: InvalidDataException } )
			{
				refused++;
			}
		}

		for ( int i = 0; i < 100; i++ ) Try( data, random.Next( data.Length ) );
		Assert.AreEqual( 100, refused, "cut short" );

		refused = 0;
		for ( int i = 0; i < 300; i++ )
		{
			// Half of them in the header and sizes
			var damaged = data.ToArray();
			damaged[random.Next( i % 2 == 0 ? 60 : data.Length )] ^= (byte)random.Next( 1, 256 );
			Try( damaged, damaged.Length );
		}

		Assert.IsTrue( refused > 100, $"{refused}" );
	}

	/// <summary>An engine from before maps were in tiles inflates them. It has to fail, not read rubbish that then gets saved.</summary>
	[TestMethod]
	public void InflatingTilesFails()
	{
		var data = TerrainMapTiles<uint>.Write( Control( 64 ), 64 );
		using var inflater = new System.IO.Compression.DeflateStream( new MemoryStream( data ), System.IO.Compression.CompressionMode.Decompress );
		Assert.ThrowsException<InvalidDataException>( () => inflater.ReadByte() );
	}
}
