using System;
using System.Collections.Generic;
using Editor.TerrainEditor;

namespace SceneTests;

/// <summary>
/// Terrain maps read a tile at a time out of regions, against the same maps read whole.
/// </summary>
[TestClass]
[DoNotParallelize] // what's being serialized is the same for every thread
public class TerrainRegionsTest
{
	const int Size = TerrainRegion.Size;

	static ushort Height( int x, int y ) => (ushort)(20000 + 9000 * Math.Sin( x * 0.013 ) * Math.Cos( y * 0.017 ) + (x * 7919 + y * 104729) % 97);
	static uint Control( int x, int y ) => new CompactTerrainMaterial( (byte)((x / 40 + y / 56) % 32), (byte)(y % 32), (byte)(x * y), (x / 9 + y / 11) % 13 == 0 ).Packed;

	// A terrain with these regions, of a pattern that's by position on the terrain, stored and read back
	static TerrainStorage Make( params (int X, int Y)[] regions )
	{
		var storage = new TerrainStorage();
		foreach ( var (x, y) in regions )
		{
			if ( !storage.HasRegion( new( x, y ) ) ) storage.AddRegion( new( x, y ) );
		}

		if ( !regions.Contains( (0, 0) ) ) storage.RemoveRegion( new( 0, 0 ) );
		Fill( storage );
		return Reload( storage );
	}

	static void Fill( TerrainStorage storage )
	{
		var (heights, control, size) = (storage.HeightMap, storage.ControlMap, storage.Resolution);
		var origin = storage.Origin * Size;
		for ( int y = 0; y < size; y++ )
		{
			for ( int x = 0; x < size; x++ )
			{
				if ( !storage.IsGround( x, y ) ) continue;
				heights[y * size + x] = Height( x + origin.x, y + origin.y );
				control[y * size + x] = Control( x + origin.x, y + origin.y );
			}
		}

		storage.MapsChanged();
	}

	internal static TerrainStorage Reload( TerrainStorage storage )
	{
		var json = storage.SerializeForFile().ToJsonString();
		var loaded = new TerrainStorage { BinaryData = storage.BinaryData };
		loaded.LoadFromJson( json );
		return loaded;
	}

	static IEnumerable<object[]> Shapes =>
	[
		[new[] { (0, 0) }],
		[new[] { (0, 0), (1, 0), (0, 1), (1, 1) }],
		[new[] { (0, 0), (-1, 0) }],
		[new[] { (0, 0), (1, 1), (2, 0) }],
		[new[] { (-3, -2), (-2, -2), (-3, 0), (1, 1), (0, -1) }],
	];

	/// <summary>
	/// Every tile at every level has what cutting it out of the whole maps gives, over the regions' edges and into the gaps, and so do the
	/// lookups, the heights' ranges and what's made from the tiles.
	/// </summary>
	[TestMethod]
	[DynamicData( nameof( Shapes ) )]
	public void TilesHaveWhatTheWholeMapsDo( (int, int)[] regions )
	{
		var storage = Make( regions );
		var tiles = storage.Tiles;
		int size = storage.Resolution;
		var heights = tiles.Heights.ToArray();
		var control = tiles.Control.ToArray();
		CheckTiles( tiles.Heights, heights, size );
		CheckTiles( tiles.Control, control, size );

		for ( int y = 0; y < size; y += 37 )
		{
			for ( int x = 0; x < size; x += 41 )
			{
				Assert.AreEqual( heights[y * size + x], tiles.Heights.At( x, y ) );
				Assert.AreEqual( control[y * size + x], storage.ControlAt( x, y ).Packed );
			}
		}

		for ( int y = 0; y < tiles.Heights.Tiles( 0 ); y++ )
		{
			for ( int x = 0; x < tiles.Heights.Tiles( 0 ); x++ )
			{
				ushort low = ushort.MaxValue, high = 0;
				for ( int ty = y * 128; ty <= Math.Min( y * 128 + 128, size - 1 ); ty++ )
				{
					foreach ( var height in heights.AsSpan( ty * size + x * 128, Math.Min( 129, size - x * 128 ) ) )
						(low, high) = (Math.Min( low, height ), Math.Max( high, height ));
				}

				Assert.AreEqual( (low, high), tiles.Heights.Range( x, y ), $"{x}, {y}" );
			}
		}

		// Nodes with no ground aren't drawn, so what they have doesn't matter
		var holes = TerrainHoles.Build( tiles.Control );
		var wholeHoles = TerrainHoles.Build( new( control, size ) );
		var bounds = TerrainHeightBounds.Build( tiles.Heights );
		var wholeBounds = TerrainHeightBounds.Build( new( heights, size ) );
		var tree = TerrainLodTree.Build( tiles.Heights );
		var wholeTree = TerrainLodTree.Build( new( heights, size ) );
		for ( int y = 0; y < bounds.Tiles( 0 ); y++ )
		{
			for ( int x = 0; x < bounds.Tiles( 0 ); x++ )
			{
				Assert.AreEqual( wholeHoles.HasEdge( 0, x, y ), holes.HasEdge( 0, x, y ) );
				Assert.AreEqual( wholeHoles.IsEmpty( 0, x, y ), holes.IsEmpty( 0, x, y ) );
				if ( !storage.IsGround( x * 16, y * 16 ) ) continue;

				Assert.AreEqual( wholeBounds.Range( 0, x, y ), bounds.Range( 0, x, y ) );
				Assert.AreEqual( wholeTree.Error( 1, x / 2, y / 2 ), tree.Error( 1, x / 2, y / 2 ) );
			}
		}
	}

	static void CheckTiles<T>( TerrainMap<T> map, T[] whole, int size ) where T : unmanaged
	{
		int border = TerrainMapTiles<T>.Border, side = TerrainMapTiles<T>.Side;
		var tile = new T[side * side];
		var expected = new T[side * side];
		for ( int level = 0; level < map.Levels; level++ )
		{
			for ( int y = 0; y < map.Tiles( level ); y++ )
			{
				for ( int x = 0; x < map.Tiles( level ); x++ )
				{
					map.Read( level, x, y, tile );
					TerrainTiles.Cut<T>( whole, size, level, x, y, border, expected );
					Assert.IsTrue( tile.AsSpan().SequenceEqual( expected ), $"{typeof( T ).Name} tile {x}, {y} at level {level}" );
				}
			}
		}
	}

	/// <summary>What was painted comes back, at the same place on the terrain, and the gaps are holes level with the ground beside them.</summary>
	[TestMethod]
	[DynamicData( nameof( Shapes ) )]
	public void WholeMapsHaveEveryRegion( (int, int)[] regions )
	{
		var storage = Make( regions );
		CollectionAssert.AreEquivalent( regions, storage.Regions.Select( x => (x.x, x.y) ).ToArray() );
		var origin = storage.Origin;
		Assert.AreEqual( (regions.Min( x => x.Item1 ), regions.Min( x => x.Item2 )), (origin.x, origin.y) );

		int size = storage.Resolution;
		Assert.AreEqual( 20000f / 512 * size, storage.TerrainSize, 0.1f, "texels are as far apart as they were" );
		var (heights, control) = (storage.HeightMap, storage.ControlMap);
		for ( int y = 0; y < size; y += 3 )
		{
			for ( int x = 0; x < size; x += 5 )
			{
				bool ground = regions.Contains( (x / Size + origin.x, y / Size + origin.y) );
				Assert.AreEqual( ground, storage.IsGround( x, y ) );
				if ( !ground )
				{
					Assert.IsTrue( new CompactTerrainMaterial( control[y * size + x] ).IsHole );
					continue;
				}

				Assert.AreEqual( Height( x + origin.x * Size, y + origin.y * Size ), heights[y * size + x] );
				Assert.AreEqual( Control( x + origin.x * Size, y + origin.y * Size ), control[y * size + x] );
			}
		}

		for ( int i = 0; i < size * size; i++ )
		{
			// It can be next to more than one
			if ( storage.IsGround( i % size, i / size ) ) continue;
			var beside = new[] { i % size > 0 ? i - 1 : i, i % size < size - 1 ? i + 1 : i, i >= size ? i - size : i, i < size * (size - 1) ? i + size : i }
				.Where( x => storage.IsGround( x % size, x / size ) ).ToArray();
			if ( beside.Length > 0 ) Assert.IsTrue( beside.Any( x => heights[x] == heights[i] ), $"{i % size}, {i / size}" );
		}
	}

	/// <summary>A terrain that isn't a whole number of regions has its edge's texels past there, in what it's stored in and nowhere else.</summary>
	[TestMethod]
	[DataRow( 32 )]
	[DataRow( 256 )]
	[DataRow( 700 )]
	[DataRow( 1025 )]
	public void OtherSizesEndInsideTheirRegions( int size )
	{
		var storage = new TerrainStorage();
		storage.SetResolution( size );
		Fill( storage );
		var (heights, control) = (storage.HeightMap, storage.ControlMap);

		var stored = Reload( storage );
		Assert.AreEqual( size, stored.Resolution );
		CheckTiles( stored.Tiles.Heights, heights, size );
		CheckTiles( stored.Tiles.Control, control, size );
		CollectionAssert.AreEqual( heights, stored.HeightMap );
		CollectionAssert.AreEqual( control, stored.ControlMap );

		// They're filled in when there's more to go beside them
		int regions = stored.Regions.Count;
		var units = stored.TerrainSize / size;
		stored.AddRegion( new( -1, 0 ) );
		Assert.AreEqual( regions + 1, stored.Regions.Count );
		Assert.AreEqual( 0, stored.Resolution % Size );
		Assert.AreEqual( units, stored.TerrainSize / stored.Resolution, 0.001f );
		Assert.AreEqual( heights[^1], stored.HeightMap[(size - 1) * stored.Resolution + Size + size - 1] );
	}

	/// <summary>Changing one region leaves the rest's data as it was, whoever changed it and however.</summary>
	[TestMethod]
	public void OnlyWhatChangedIsStoredAgain()
	{
		var storage = Make( (0, 0), (1, 0), (-1, 1) );
		var before = Ids( storage );
		CollectionAssert.AreEqual( before.Values.ToArray(), Ids( storage ).Values.ToArray() );

		// Through the whole maps, in place and without a word
		int size = storage.Resolution;
		storage.HeightMap[size + Size * 2 + 5]++;
		var after = Ids( storage );
		CollectionAssert.AreEqual( new[] { "x1_y0" }, before.Keys.Where( x => before[x] != after[x] ).ToArray() );

		storage.HeightMap[size + Size * 2 + 5]--;
		CollectionAssert.AreEqual( before.Values.ToArray(), Ids( storage ).Values.ToArray() );

		// A new one, and taking it away again
		storage.AddRegion( new( 0, -1 ) );
		var added = Ids( storage );
		CollectionAssert.AreEqual( new[] { "x0_y-1", "x0_y0", "x1_y0", "x-1_y1" }, added.Keys.ToArray() );
		Assert.IsTrue( before.All( x => added[x.Key] == x.Value ) );
		Assert.IsNotNull( storage.RemoveRegion( new( 0, -1 ) ) );
		CollectionAssert.AreEqual( before.ToArray(), Ids( storage ).ToArray() );
	}

	/// <summary>
	/// Writing part of a map changes that and no more, which is what it says it changed. What's read after, and what's made from only the part
	/// that changed, is what a terrain that's just been loaded has.
	/// </summary>
	[TestMethod]
	[DynamicData( nameof( Shapes ) )]
	public void WritesChangeOnlyTheirPart( (int, int)[] regions ) => CheckWrites( Make( regions ) );

	[TestMethod]
	[DataRow( 90 )]
	[DataRow( 700 )]
	[DataRow( 1025 )]
	public void WritesReachTheEdgesOfOtherSizes( int size )
	{
		var storage = new TerrainStorage();
		storage.SetResolution( size );
		Fill( storage );
		CheckWrites( Reload( storage ) );
	}

	static void CheckWrites( TerrainStorage storage )
	{
		var random = new Random( 3 );
		int size = storage.Resolution;
		var (bounds, tree, holes) = (TerrainHeightBounds.Build( storage.Source.Heights ), TerrainLodTree.Build( storage.Source.Heights ), TerrainHoles.Build( storage.Source.Control ));
		var whole = Reload( storage );
		_ = whole.HeightMap;
		for ( int i = 0; i < 8; i++ )
		{
			// All of it, then parts, of which some are in one region
			int left = i < 2 ? 0 : random.Next( size ), top = i < 2 ? 0 : random.Next( size );
			int width = i < 2 ? size : Math.Min( 1 + random.Next( i < 5 ? 200 : 900 ), size - left ), height = i < 2 ? size : Math.Min( 1 + random.Next( i < 5 ? 200 : 900 ), size - top );
			var part = new RectInt( left, top, width, height );

			var (heights, control) = (storage.Source.Heights.ToArray(), storage.Source.Control.ToArray());
			var (wasHeights, wasControl) = (heights.ToArray(), control.ToArray());
			var before = new TerrainSnapshot( storage );
			RectInt? changed;
			if ( i % 2 == 0 )
			{
				var texels = storage.Source.Heights.Read( part );
				for ( int t = 0; t < texels.Length; t++ ) if ( t % 5 > 0 ) texels[t] = (ushort)(texels[t] / 2 + random.Next( 9 ));
				changed = storage.Write( part, texels );
				Assert.IsNull( storage.Write( part, texels ), "it's what's there" );
				Lay( heights, texels );
				whole.Write( part, texels );
			}
			else
			{
				var texels = storage.Source.Control.Read( part );
				for ( int t = 0; t < texels.Length; t++ ) if ( t % 7 > 0 ) texels[t] = new CompactTerrainMaterial( (byte)random.Next( 32 ), 3, (byte)t, random.Next( 40 ) == 0 ).Packed;
				changed = storage.Write( part, texels );
				Assert.IsNull( storage.Write( part, texels ), "it's what's there" );
				Lay( control, texels );
				whole.Write( part, texels );
			}

			void Lay<T>( T[] map, T[] texels )
			{
				for ( int y = 0; y < part.Height; y++ )
					for ( int x = 0; x < part.Width; x++ )
						if ( storage.IsGround( part.Left + x, part.Top + y ) ) map[(part.Top + y) * size + part.Left + x] = texels[y * part.Width + x];
			}

			// Only its regions got new data
			var after = new TerrainSnapshot( storage );
			if ( after.Changed( before ) is { Width: > 0 } around )
			{
				Assert.IsTrue( around.Left > part.Left - Size && around.Top > part.Top - Size && around.Right < part.Right + Size && around.Bottom < part.Bottom + Size, $"{part} changed {around}" );
			}
			else
			{
				Assert.IsNull( changed );
			}

			var source = storage.Tiles;
			Assert.IsNotNull( source, "the whole maps are in memory" );
			var loaded = Reload( storage ).Tiles;
			var (newHeights, newControl) = (loaded.Heights.ToArray(), loaded.Control.ToArray());
			CheckTiles( source.Heights, newHeights, size );
			CheckTiles( source.Control, newControl, size );
			var said = changed ?? default;
			for ( int t = 0; t < newHeights.Length; t++ )
			{
				int x = t % size, y = t / size;
				bool written = newHeights[t] == heights[t] && newControl[t] == control[t], same = newHeights[t] == wasHeights[t] && newControl[t] == wasControl[t];
				if ( !written && storage.IsGround( x, y ) ) Assert.Fail( $"{x}, {y} isn't what was written" );

				// Nothing's drawn past a gap's first texels
				if ( !same && (x < said.Left || x >= said.Right || y < said.Top || y >= said.Bottom) && NearGround( x, y ) ) Assert.Fail( $"{x}, {y} changed, which isn't in {changed}" );
			}

			bool NearGround( int x, int y )
			{
				for ( int dy = -1; dy <= 1; dy++ )
					for ( int dx = -1; dx <= 1; dx++ )
						if ( x + dx >= 0 && x + dx < size && y + dy >= 0 && y + dy < size && storage.IsGround( x + dx, y + dy ) ) return true;

				return false;
			}

			for ( int y = 0; y < source.Heights.Tiles( 0 ); y++ )
				for ( int x = 0; x < source.Heights.Tiles( 0 ); x++ ) Assert.AreEqual( loaded.Heights.Range( x, y ), source.Heights.Range( x, y ) );

			bounds = TerrainHeightBounds.Build( source.Heights, bounds, changed ?? default );
			tree = TerrainLodTree.Build( source.Heights, tree, changed ?? default );
			holes = TerrainHoles.Build( source.Control, holes, changed ?? default );
			var (allBounds, allTree, allHoles) = (TerrainHeightBounds.Build( loaded.Heights ), TerrainLodTree.Build( loaded.Heights ), TerrainHoles.Build( loaded.Control ));
			for ( int level = 0; level < bounds.Levels; level++ )
			{
				int texels = TerrainHeightBounds.TileTexels << level;
				for ( int node = 0; node < bounds.Tiles( level ) * bounds.Tiles( level ); node++ )
				{
					int x = node % bounds.Tiles( level ), y = node / bounds.Tiles( level );
					Assert.AreEqual( (allHoles.HasEdge( level, x, y ), allHoles.IsEmpty( level, x, y )), (holes.HasEdge( level, x, y ), holes.IsEmpty( level, x, y )) );

					// What a gap has doesn't matter, on its own or in a bigger node
					if ( storage.HasGaps && (texels > Size || !storage.IsGround( x * texels, y * texels )) ) continue;

					Assert.AreEqual( allBounds.Range( level, x, y ), bounds.Range( level, x, y ) );
					Assert.AreEqual( allTree.Error( level, x, y ), tree.Error( level, x, y ) );
				}
			}

			// There and back, by only the regions that differ
			before.Restore( storage, after );
			CollectionAssert.AreEqual( wasHeights, storage.Tiles.Heights.ToArray() );
			CollectionAssert.AreEqual( wasControl, storage.Tiles.Control.ToArray() );
			after.Restore( storage, before );
			CollectionAssert.AreEqual( newHeights, storage.Tiles.Heights.ToArray() );
			CollectionAssert.AreEqual( newControl, storage.Tiles.Control.ToArray() );
		}

		// Whole maps in memory take the same writes, and store the same
		Assert.IsNull( whole.Tiles );
		CollectionAssert.AreEqual( Ids( storage ).ToArray(), Ids( whole ).ToArray() );
	}

	/// <summary>Whole maps can be replaced one at a time, and don't stay in memory.</summary>
	[TestMethod]
	public void ReplacedMapsAreStoredInRegions()
	{
		var storage = Make( (0, 0), (1, 1) );
		int size = storage.Resolution;
		var (heights, control) = (TerrainMaps.Heights( storage ), TerrainMaps.Control( storage ));
		TerrainMaps.Set( storage, heights: [.. heights.Select( x => (ushort)(x / 3) )] );
		Assert.IsNotNull( storage.Tiles );
		CollectionAssert.AreEqual( control, TerrainMaps.Control( storage ) );
		Assert.AreEqual( heights[Size * size + Size] / 3, storage.Tiles.Heights.At( Size, Size ) );

		TerrainMaps.Set( storage, control: new uint[size * size] );
		Assert.AreEqual( 0u, storage.ControlAt( Size, Size ).Packed );
		Assert.IsTrue( storage.ControlAt( Size, 0 ).IsHole, "there's no ground there" );
		Assert.AreEqual( heights[5] / 3, storage.Tiles.Heights.At( 5, 0 ) );
	}

	static Dictionary<string, string> Ids( TerrainStorage storage ) =>
		storage.SerializeForFile()["Maps"].AsObject().ToDictionary( x => x.Key, x => x.Value["$blob"].ToString() );

	/// <summary>What's removed can be put back just as it was, which is how the editor undoes it.</summary>
	[TestMethod]
	public void RemovedRegionsGoBack()
	{
		var storage = Make( (0, 0), (1, 0), (1, 1) );
		var (heights, control, id) = (storage.Tiles.Heights.ToArray(), storage.Tiles.Control.ToArray(), Id( storage ));
		var (size, resolution) = (storage.TerrainSize, storage.Resolution);
		int revision = storage.MapsRevision;

		var region = storage.RemoveRegion( new( 0, 0 ) );
		Assert.AreEqual( new Vector2Int( 1, 0 ), storage.Origin );
		Assert.AreNotEqual( revision, storage.MapsRevision );
		Assert.AreNotEqual( id, Id( storage ) );

		storage.AddRegion( new( 0, 0 ), region );
		Assert.AreEqual( (size, resolution, Vector2Int.Zero), (storage.TerrainSize, storage.Resolution, storage.Origin) );
		CollectionAssert.AreEqual( heights, storage.Tiles.Heights.ToArray() );
		CollectionAssert.AreEqual( control, storage.Tiles.Control.ToArray() );
		Assert.AreEqual( id, Id( storage ) );

		Assert.IsNull( storage.RemoveRegion( new( 5, 5 ) ) );
		storage.RemoveRegion( new( 0, 0 ) );
		storage.RemoveRegion( new( 1, 0 ) );
		Assert.IsNull( storage.RemoveRegion( new( 1, 1 ) ), "there's always one" );
		Assert.AreEqual( 1, storage.Regions.Count );
	}

	static Guid Id( TerrainStorage storage )
	{
		storage.SerializeForFile();
		return storage.MapsContentId;
	}

	/// <summary>New ground meets what's beside it without a step, and has its material.</summary>
	[TestMethod]
	public void NewGroundCarriesOn()
	{
		var storage = Make( (0, 0), (2, 0), (1, 1) );
		storage.AddRegion( new( 1, 0 ) );

		int size = storage.Resolution;
		var heights = storage.HeightMap;
		for ( int i = 8; i < Size - 8; i++ )
		{
			// Against the ones on the left and right, and the one after it
			Assert.AreEqual( heights[i * size + Size - 1], heights[i * size + Size], 40 );
			Assert.AreEqual( heights[i * size + Size * 2], heights[i * size + Size * 2 - 1], 40 );
			Assert.AreEqual( heights[Size * size + Size + i], heights[(Size - 1) * size + Size + i], 40 );
		}

		Assert.AreEqual( 1, storage.ControlMap.AsSpan( Size, Size ).ToArray().Distinct().Count() );
		Assert.IsFalse( storage.ControlAt( Size, 0 ).IsHole );
	}

	[TestMethod]
	public void RegionsCantBeTooFarApart()
	{
		var storage = new TerrainStorage();
		Assert.IsFalse( storage.CanAddRegion( new( 0, 0 ) ) );
		Assert.IsTrue( storage.CanAddRegion( new( TerrainStorage.MaxRegionsPerSide - 1, 0 ) ) );
		Assert.IsFalse( storage.CanAddRegion( new( TerrainStorage.MaxRegionsPerSide, 0 ) ) );
		Assert.IsFalse( storage.CanAddRegion( new( 0, -TerrainStorage.MaxRegionsPerSide ) ) );
		Assert.IsFalse( storage.CanAddRegion( new( int.MinValue, 0 ) ) );
		Assert.IsFalse( storage.CanAddRegion( new( int.MinValue, int.MaxValue ) ) );
		Assert.ThrowsException<ArgumentException>( () => storage.AddRegion( new( 0, 0 ) ) );

		// A file can have one that's as far away as they go, which can't be any further when it's made finer
		const int furthest = 1 << 20;
		storage.SetRegions( [new( furthest, 0 ), new( furthest - 1, 0 )] );
		Assert.IsTrue( TerrainMaps.IsComplete( Reload( storage ) ) );
		Assert.AreEqual( 2, TerrainDetail.Options( storage ).Count );
		Assert.ThrowsException<ArgumentException>( () => storage.SetRegions( [new( furthest + 1, 0 )] ) );
		Assert.AreEqual( 2, storage.Regions.Count );
	}

	/// <summary>A merge can leave a setting in the file twice too. The last is used.</summary>
	[TestMethod]
	public void SettingsThatAreThereTwiceAreRead()
	{
		var storage = Make( (0, 0) );
		var json = storage.SerializeForFile().ToJsonString();
		var loaded = new TerrainStorage { BinaryData = storage.BinaryData };
		var maps = $"\"Maps\":{storage.SerializeForFile()["Maps"].ToJsonString()}";
		loaded.LoadFromJson( json.Replace( "\"Resolution\":512", "\"Resolution\":1024,\"Resolution\":512" ).Replace( "\"TerrainHeight\":", "\"TerrainHeight\":7,\"TerrainHeight\":" )
			.Replace( maps, $"{maps},{maps}" ) );
		Assert.AreEqual( (Size, storage.TerrainHeight, true), (loaded.Resolution, loaded.TerrainHeight, TerrainMaps.IsComplete( loaded )) );
		Assert.AreEqual( Id( storage ), Id( loaded ) );
	}

	/// <summary>
	/// Two people adding ground to the same terrain in source control leaves a file with both's regions and one's size. It's made to fit.
	/// </summary>
	[TestMethod]
	public void MergedFilesFitTheirRegions()
	{
		var storage = Make( (0, 0) );
		var one = storage.SerializeForFile();
		storage.AddRegion( new( 1, 0 ) );
		storage.AddRegion( new( 2, 0 ) );
		var both = storage.SerializeForFile();
		var data = storage.BinaryData;
		both["Resolution"] = one["Resolution"].DeepClone();
		both["TerrainSize"] = one["TerrainSize"].DeepClone();

		var merged = new TerrainStorage { BinaryData = data };
		merged.LoadFromJson( both.ToJsonString() );
		Assert.AreEqual( Size * 3, merged.Resolution );
		Assert.AreEqual( storage.TerrainSize, merged.TerrainSize, 0.1f );
		CollectionAssert.AreEqual( storage.Tiles.Heights.ToArray(), merged.Tiles.Heights.ToArray() );
	}

	/// <summary>
	/// One person makes a flat terrain smaller, which leaves its region's data the same, and another changes ground that's past there then. A merge
	/// has both without a conflict. The ground's as big as it was, where it was.
	/// </summary>
	[TestMethod]
	[DataRow( Size, 256, 400, 400, false )]
	[DataRow( Size, 256, 256, 0, false )]
	[DataRow( Size, 256, 3, 256, true )]
	[DataRow( Size, 511, 511, 511, true )]
	[DataRow( Size * 2, 700, 100, 701, false )]
	[DataRow( Size * 2, 700, 1023, 100, true )]
	public void GroundPastTheMapsIsKept( int size, int smaller, int x, int y, bool isPaint )
	{
		var storage = new TerrainStorage();
		storage.SetResolution( size );
		var flat = Ids( storage );
		storage.SetResolution( smaller );
		CollectionAssert.AreEqual( flat.ToArray(), Ids( storage ).ToArray() );
		var said = storage.SerializeForFile()["Resolution"].DeepClone();

		storage.SetResolution( size );
		var at = new RectInt( x, y, 1, 1 );
		if ( isPaint ) storage.Write( at, new[] { new CompactTerrainMaterial( 2 ).Packed } );
		else storage.Write( at, new ushort[] { 999 } );
		var json = storage.SerializeForFile();
		var data = storage.BinaryData;
		json["Resolution"] = said;

		var merged = new TerrainStorage { BinaryData = data };
		merged.LoadFromJson( json.ToJsonString() );
		Assert.AreEqual( size, merged.Resolution );
		Assert.AreEqual( 20000, merged.TerrainSize );
		Assert.AreEqual( Guid.Empty, merged.MapsContentId, "what was made from the maps was made from less" );
		CollectionAssert.AreEqual( storage.WholeMaps.Heights, merged.WholeMaps.Heights );
		CollectionAssert.AreEqual( storage.WholeMaps.Control, merged.WholeMaps.Control );

		var again = Reload( merged );
		Assert.AreEqual( size, again.Resolution );
		Assert.AreNotEqual( Guid.Empty, again.MapsContentId );
		CollectionAssert.AreEqual( Ids( merged ).ToArray(), Ids( again ).ToArray() );
	}

	/// <summary>
	/// A terrain can come from anyone, so what it says its size is doesn't get it more memory than the biggest one takes.
	/// </summary>
	[TestMethod]
	[DataRow( int.MaxValue, new string[0], TerrainStorage.MaxResolution )]
	[DataRow( -5, new string[0], Size )]
	[DataRow( 0, new string[0], Size )]
	[DataRow( Size, new[] { "x0_y0", "x100000_y0" }, Size )]
	[DataRow( Size, new[] { "x-1048576_y-1048576", "x1048576_y1048576" }, Size )]
	[DataRow( Size, new[] { "x0_y0", "x2147483647_y-2147483648" }, Size )]
	public void ClaimedSizesAreKeptInCheck( int resolution, string[] regions, int expected )
	{
		var json = new TerrainStorage().SerializeForFile();
		json["Resolution"] = resolution;
		json["Maps"] = regions.Length == 0 ? null : new System.Text.Json.Nodes.JsonObject( regions.Select( x => KeyValuePair.Create( x, json["Maps"]["x0_y0"].DeepClone() ) ) );

		var before = GC.GetAllocatedBytesForCurrentThread();
		var loaded = new TerrainStorage();
		loaded.LoadFromJson( json.ToJsonString() );
		Assert.IsTrue( GC.GetAllocatedBytesForCurrentThread() - before < 4 * 1024 * 1024 );
		Assert.AreEqual( expected, loaded.Resolution );
		Assert.AreEqual( expected * expected / (Size * Size), loaded.Regions.Count );
		Assert.AreEqual( 0, loaded.Tiles.Heights.At( expected - 1, expected - 1 ) );
	}

	/// <summary>One in a scene is loaded without anything that comes after, so it has to have a size by then.</summary>
	[TestMethod]
	public void EmbeddedTerrainsHaveASize()
	{
		var storage = new TerrainStorage();
		storage.DeserializeEmbedded( new() { ["Maps"] = null, ["Resolution"] = 0 } );
		Assert.AreEqual( Size, storage.Resolution );
		Assert.AreEqual( 1, storage.Regions.Count );
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => TerrainTiles.Counts( 0 ) );
	}

	/// <summary>
	/// The maps an older engine stored say how long they are too, and their id can't tell if they're damaged. They're missing if they can't both be
	/// found, as saving flat ground in their place would lose them.
	/// </summary>
	[TestMethod]
	[DataRow( 2, "splatmap", 0, true )]
	[DataRow( 2, "splatmap", 1 << 30, false )]
	[DataRow( 2, "splatmap", 1, false )]
	[DataRow( 2, "splatmap", int.MinValue, false )]
	[DataRow( 0, "splatmap", 0, false )]
	[DataRow( 1, "splatmap", 0, false )]
	[DataRow( 3, "splatmap", 0, false )]
	[DataRow( 2, "splatmaq", 0, false )]
	public void OldMapsThatCantBeFoundAreMissing( int maps, string control, int extraLength, bool complete )
	{
		var (id, stored, json) = Old( maps, control, extraLength );
		var loaded = new TerrainStorage { BinaryData = BlobDataSerializer.Pack( [(id, stored)] ) };
		var before = GC.GetAllocatedBytesForCurrentThread();
		loaded.LoadFromJson( json );
		Assert.IsTrue( GC.GetAllocatedBytesForCurrentThread() - before < 4 * 1024 * 1024 );
		Assert.AreEqual( complete, TerrainMaps.IsComplete( loaded ) );
		Assert.AreEqual( Size * Size, loaded.WholeMaps.Control.Length );

		var saved = loaded.SerializeForFile()["Maps"];
		Assert.AreEqual( complete ? null : id.ToString(), saved["$blob"]?.ToString() );
		Assert.AreEqual( complete, saved["x0_y0"] is not null );
	}

	/// <summary>What's wrong with them may only show once they're unpacked. That can be to save them.</summary>
	[TestMethod]
	[DataRow( "a byte is wrong", false )]
	[DataRow( "a byte is wrong", true )]
	[DataRow( "cut short", false )]
	[DataRow( "cut short", true )]
	[DataRow( "all cut", false )]
	[DataRow( "a smaller square", false )]
	public void OldMapsThatCantBeUnpackedAreMissing( string how, bool readFirst )
	{
		var (id, stored, json) = Old( 2, "splatmap", 0 );
		var at = ControlAt( stored );
		if ( how == "a byte is wrong" ) stored[at + 4] = 0xff;
		if ( how == "cut short" ) BitConverter.TryWriteBytes( stored.AsSpan( at ), BitConverter.ToInt32( stored, at ) / 2 );
		if ( how == "a smaller square" ) stored = WithControl( stored, 100 * 100 );
		if ( how == "all cut" ) BitConverter.TryWriteBytes( stored.AsSpan( at ), 0 );
		var loaded = new TerrainStorage { BinaryData = BlobDataSerializer.Pack( [(id, stored)] ) };
		loaded.LoadFromJson( json );
		if ( readFirst ) Assert.AreEqual( Size * Size, loaded.WholeMaps.Control.Length );

		Assert.AreEqual( id.ToString(), loaded.SerializeForFile()["Maps"]["$blob"]?.ToString() );
		Assert.IsFalse( BlobDataSerializer.ParseFile( loaded.BinaryData ).ContainsKey( id ), "it could be written over what's been put right" );
		Assert.IsFalse( TerrainMaps.IsComplete( loaded ) );
		Assert.AreEqual( Guid.Empty, loaded.MapsContentId );
		Assert.IsFalse( loaded.SaveToDisk( "never/written.terrain", "" ) );
		Assert.IsNull( loaded.Write( new RectInt( 0, 0, 1, 1 ), new ushort[] { 5 } ) );

		// A copy has them too, and so does a copy of that
		for ( int i = 0; i < 2; i++ )
		{
			var copied = loaded.Serialize();
			Assert.AreEqual( id.ToString(), copied["Maps"]["$blob"]?.ToString() );
			CollectionAssert.AreEqual( stored, BlobDataSerializer.ParseFile( loaded.BinaryData )[id] );

			var copy = new TerrainStorage { BinaryData = loaded.BinaryData };
			copy.LoadFromJson( copied.ToJsonString() );
			Assert.AreEqual( Size * Size, copy.WholeMaps.Control.Length );
			Assert.IsFalse( TerrainMaps.IsComplete( copy ) );
			loaded = copy;
		}
	}

	/// <summary>The first terrains were a texel wider, and upgrading one leaves its paint like that. It can also have a count that's wrong.</summary>
	[TestMethod]
	[DataRow( Size )]
	[DataRow( Size + 1 )]
	public void OldPaintCanHaveTheWrongCount( int side )
	{
		var (id, stored, json) = Old( 2, "splatmap", 0 );
		stored = WithControl( stored, side * side );
		BitConverter.TryWriteBytes( stored.AsSpan( ControlAt( stored ) - 4 ), 77 );
		var loaded = new TerrainStorage { BinaryData = BlobDataSerializer.Pack( [(id, stored)] ) };
		loaded.LoadFromJson( json );
		var control = loaded.WholeMaps.Control;
		Assert.IsTrue( TerrainMaps.IsComplete( loaded ) );
		Assert.AreEqual( Size * Size, control.Length );
		Assert.IsTrue( control.All( x => x == 3 ) );
	}

	/// <summary>
	/// An old terrain's file can have the wrong resolution, or none. Its maps are as big as they are, and none of them is lost to fit what it says. If
	/// they aren't the same size as each other either, they're kept until it's put right.
	/// </summary>
	[TestMethod]
	[DataRow( 300, 300, 300 )]
	[DataRow( 100, 300, 300 )]
	[DataRow( 700, 300, 300 )]
	[DataRow( 0, 300, 300 )]
	[DataRow( null, 300, 300 )]
	[DataRow( null, 700, 700 )]
	[DataRow( 100, 301, 300 )]
	[DataRow( 300, 200, 300 )]
	[DataRow( 100, 200, null )]
	[DataRow( 300, 400, null )]
	public void OldMapsAreAsBigAsTheyAre( int? said, int control, int? expected )
	{
		int side = expected ?? 300;
		foreach ( bool mapsFirst in new[] { true, false } )
		{
			var (id, stored, json) = Old( 2, "splatmap", 0, side );
			var node = System.Text.Json.Nodes.JsonNode.Parse( json ).AsObject();
			var maps = node["Maps"].DeepClone();
			node.Remove( "Maps" );
			node.Remove( "Resolution" );
			if ( mapsFirst ) node["Maps"] = maps;
			if ( said is { } resolution ) node["Resolution"] = resolution;
			if ( !mapsFirst ) node["Maps"] = maps;

			if ( control != side ) stored = WithControl( stored, control * control );
			BitConverter.TryWriteBytes( stored.AsSpan( ControlAt( stored ) - 4 ), control * control );
			var loaded = new TerrainStorage { BinaryData = BlobDataSerializer.Pack( [(id, stored)] ) };
			loaded.LoadFromJson( node.ToJsonString() );
			Assert.AreEqual( expected ?? said, loaded.Resolution );
			Assert.AreEqual( 20000, loaded.TerrainSize );
			var heights = loaded.WholeMaps.Heights;
			Assert.AreEqual( expected is not null, TerrainMaps.IsComplete( loaded ) );
			if ( expected is null )
			{
				Assert.AreEqual( id.ToString(), loaded.SerializeForFile()["Maps"]["$blob"]?.ToString() );
				continue;
			}

			Assert.AreEqual( (side + 511) / 512 * ((side + 511) / 512), loaded.Regions.Count );
			CollectionAssert.AreEqual( Enumerable.Range( 0, side * side ).Select( i => (ushort)(i * 31) ).ToArray(), heights );
		}
	}

	// Where the length of an old terrain's paint is
	static int ControlAt( byte[] stored ) => stored.AsSpan().IndexOf( "splatmap"u8 ) + 8 + 1 + 4;

	// The same maps with other paint, but the count they had
	static byte[] WithControl( byte[] stored, int texels )
	{
		var map = new uint[texels];
		map.AsSpan().Fill( 3 );
		using var compressed = new System.IO.MemoryStream();
		using ( var deflate = new System.IO.Compression.DeflateStream( compressed, System.IO.Compression.CompressionMode.Compress, leaveOpen: true ) )
			deflate.Write( System.Runtime.InteropServices.MemoryMarshal.AsBytes( map.AsSpan() ) );

		return [.. stored[..ControlAt( stored )], .. BitConverter.GetBytes( (int)compressed.Length ), .. compressed.ToArray()];
	}

	// A terrain as an older engine stored it, with nothing painted
	static (Guid Id, byte[] Stored, string Json) Old( int maps, string control, int extraLength, int side = Size )
	{
		using var stream = new System.IO.MemoryStream();
		using var writer = new System.IO.BinaryWriter( stream );
		writer.Write( 1 ); // version
		writer.Write( maps );
		Write( "heightmap", Enumerable.Range( 0, side * side ).Select( i => (ushort)(i * 31) ).ToArray(), 0 );
		Write( control, new uint[side * side], extraLength );

		void Write<T>( string name, T[] map, int extra ) where T : unmanaged
		{
			using var compressed = new System.IO.MemoryStream();
			using ( var deflate = new System.IO.Compression.DeflateStream( compressed, System.IO.Compression.CompressionMode.Compress, leaveOpen: true ) )
				deflate.Write( System.Runtime.InteropServices.MemoryMarshal.AsBytes( map.AsSpan() ) );

			writer.Write( name.Length );
			writer.Write( System.Text.Encoding.UTF8.GetBytes( name ) );
			writer.Write( (byte)(typeof( T ) == typeof( ushort ) ? 2 : 4) );
			writer.Write( map.Length );
			writer.Write( (int)compressed.Length + extra );
			writer.Write( compressed.ToArray() );
		}

		var id = Guid.NewGuid();
		var json = new TerrainStorage().SerializeForFile();
		json["Maps"] = new System.Text.Json.Nodes.JsonObject { ["$blob"] = id.ToString() };
		return (id, stream.ToArray(), json.ToJsonString());
	}

	/// <summary>
	/// A map in tiles has the size of each, so one that's too short for them is refused before there's anything to put them in.
	/// </summary>
	[TestMethod]
	[DataRow( TerrainStorage.MaxResolution )]
	[DataRow( TerrainStorage.MaxResolution * 2 )]
	[DataRow( int.MaxValue )]
	public void TilesThatDontFitAreRefused( int resolution )
	{
		var stored = TerrainMapTiles<ushort>.Write( new ushort[64 * 64], 64 );
		BitConverter.TryWriteBytes( stored.AsSpan( 4 ), resolution );

		var before = GC.GetAllocatedBytesForCurrentThread();
		Assert.ThrowsException<System.IO.InvalidDataException>( () => new TerrainMapTiles<ushort>( stored, 0, stored.Length ) );
		Assert.IsTrue( GC.GetAllocatedBytesForCurrentThread() - before < 64 * 1024 );
	}

	/// <summary>
	/// A region whose data can't be found is flat, and the file goes on asking for it. The others are as they were.
	/// </summary>
	[TestMethod]
	[DataRow( "gone" )]
	[DataRow( "cut short" )]
	[DataRow( "a byte is wrong" )]
	[DataRow( "another's" )]
	[DataRow( "newer" )]
	public void MissingRegionsAreKeptTrackOf( string how )
	{
		var storage = Make( (0, 0), (1, 0) );
		var json = storage.SerializeForFile();
		var data = BlobDataSerializer.ParseFile( storage.BinaryData );
		var lost = Guid.Parse( json["Maps"]["x1_y0"]["$blob"].ToString() );
		var stored = data[lost].ToArray();
		switch ( how )
		{
			case "gone": data.Remove( lost ); break;
			case "cut short": data[lost] = stored[..100]; break;
			case "a byte is wrong": stored[^1000]++; data[lost] = stored; break;
			case "another's": data[lost] = data.First( x => x.Key != lost ).Value; break;
			case "newer":
				stored[0]++;
				lost = BlobDataSerializer.DeriveContentGuid( stored );
				json["Maps"]["x1_y0"]["$blob"] = lost.ToString();
				data[lost] = stored;
				break;
		}

		var loaded = new TerrainStorage { BinaryData = BlobDataSerializer.Pack( data.Select( x => (x.Key, x.Value) ) ) };
		loaded.LoadFromJson( json.ToJsonString() );
		Assert.AreEqual( Guid.Empty, loaded.MapsContentId );
		Assert.AreEqual( (ushort)0, loaded.Tiles.Heights.At( Size + 9, 9 ) );
		Assert.AreEqual( Height( 9, 9 ), loaded.Tiles.Heights.At( 9, 9 ) );
		Assert.IsFalse( loaded.SaveToDisk( "never/written.terrain", "" ) );

		// Editing doesn't put flat ground in its place
		string Now() => loaded.SerializeForFile()["Maps"]["x1_y0"]["$blob"].ToString();
		int size = loaded.Resolution;
		var before = new TerrainSnapshot( loaded );
		var texels = Enumerable.Repeat( (ushort)5, 16 * 16 ).ToArray();
		Assert.AreEqual( new RectInt( Size - 9, 0, 10, 17 ), loaded.Write( new RectInt( Size - 8, 0, 16, 16 ), texels ) );
		Assert.AreEqual( lost.ToString(), Now() );
		loaded.SetMaps( null, new uint[size * size] );
		loaded.SetMaps( new ushort[size * size], null );
		Assert.AreEqual( lost.ToString(), Now() );
		loaded.HeightMap[9]++;
		loaded.HeightMap[Size + 9]++;
		Assert.AreEqual( lost.ToString(), Now() );
		Assert.IsFalse( TerrainMaps.IsComplete( loaded ) );

		// Unless it's all replaced, or it's taken out
		loaded.SetMaps( new ushort[size * size], new uint[size * size] );
		Assert.AreNotEqual( lost.ToString(), Now() );
		Assert.IsTrue( TerrainMaps.IsComplete( loaded ) );
		before.Restore( loaded );
		Assert.AreEqual( lost.ToString(), Now() );
		loaded.RemoveRegion( new( 1, 0 ) );
		Assert.IsTrue( TerrainMaps.IsComplete( loaded ) );
	}

	/// <summary>
	/// Maps stored in a way that can't be read, as a newer version might, are written back as they were. The ground is flat until then.
	/// </summary>
	[TestMethod]
	[DataRow( "another map" )]
	[DataRow( "too far apart" )]
	[DataRow( "not an id" )]
	[DataRow( "no id" )]
	[DataRow( "more than an id" )]
	[DataRow( "whole maps too" )]
	[DataRow( "whole maps with no id" )]
	[DataRow( "a list" )]
	[DataRow( "twice" )]
	[DataRow( "two ids" )]
	[DataRow( "two ids, one empty" )]
	[DataRow( "all twice" )]
	public void UnreadableMapsAreKept( string how )
	{
		var storage = Make( (0, 0), (1, 0) );
		var json = storage.SerializeForFile();
		var region = json["Maps"]["x0_y0"].DeepClone();
		if ( how == "another map" ) json["Maps"]["grass"] = region;
		if ( how == "too far apart" ) json["Maps"][$"x{TerrainStorage.MaxResolution / Size}_y0"] = region;
		if ( how == "not an id" ) json["Maps"]["x0_y0"]["$blob"] = "x0_y0";
		if ( how == "no id" ) json["Maps"]["x0_y0"]["$blob"] = Guid.Empty.ToString();
		if ( how == "more than an id" ) json["Maps"]["x0_y0"]["scale"] = 2;
		if ( how == "whole maps with no id" ) json["Maps"] = new System.Text.Json.Nodes.JsonObject { ["$blob"] = Guid.Empty.ToString() };
		if ( how == "a list" ) json["Maps"] = new System.Text.Json.Nodes.JsonArray( region );
		if ( how == "whole maps too" ) ((System.Text.Json.Nodes.JsonObject)json["Maps"]).Insert( 0, "$blob", region["$blob"].DeepClone() );

		// What's left of a merge where both changed a region
		var maps = json["Maps"].ToJsonString();
		var (text, once) = (json.ToJsonString(), maps);
		if ( how == "twice" ) maps = $"{maps[..^1]},\"x0_y0\":{json["Maps"]["x1_y0"].ToJsonString()}}}";
		if ( how == "two ids" ) maps = maps.Replace( region.ToJsonString(), $"{region.ToJsonString()[..^1]},{json["Maps"]["x1_y0"].ToJsonString()[1..]}" );
		if ( how == "two ids, one empty" ) maps = maps.Replace( region.ToJsonString(), $"{{\"$blob\":\"{Guid.Empty}\",{region.ToJsonString()[1..]}" );
		text = text.Replace( once, maps );
		if ( how == "all twice" )
		{
			var other = $"{{\"x0_y0\":{region.ToJsonString()}}}";
			text = text.Replace( $"\"Maps\":{maps}", $"\"Maps\":{maps},\"Maps\":{other}" );
			maps = $"[{maps},{other}]";
		}

		var loaded = new TerrainStorage { BinaryData = storage.BinaryData };
		loaded.LoadFromJson( text );
		void Check()
		{
			Assert.IsFalse( TerrainMaps.IsComplete( loaded ) );
			Assert.AreEqual( Guid.Empty, loaded.MapsContentId );
			Assert.AreEqual( maps, loaded.SerializeForFile()["Maps"].ToJsonString() );
			Assert.AreEqual( storage.Resolution, loaded.Resolution );
			Assert.IsFalse( loaded.SaveToDisk( "never/written.terrain", "" ) );
		}

		Check();
		Assert.AreEqual( (ushort)0, loaded.Tiles.Heights.At( 9, 9 ) );
		Assert.IsFalse( loaded.CanAddRegion( new( 1, 0 ) ) );
		Assert.IsNull( loaded.Write( new RectInt( 0, 0, 1, 1 ), new ushort[] { 5 } ) );
		loaded.HeightMap[9]++;
		Check();

		var before = new TerrainSnapshot( loaded );
		loaded.SetResolution( Size );
		Assert.IsTrue( TerrainMaps.IsComplete( loaded ) );
		before.Restore( loaded );
		Check();
	}

	/// <summary>What a newer version stores with a region's maps is still there when this one has changed them.</summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void NewerPartsAreKept( bool wholeMaps )
	{
		var storage = Make( (0, 0) );
		var json = storage.SerializeForFile();
		var stored = BlobDataSerializer.ParseFile( storage.BinaryData ).Values.Single();

		// After the version there's how many parts there are, and then each one's name and data
		byte[] part = [4, 0, 0, 0, .. "snow"u8, 3, 0, 0, 0, 7, 8, 9];
		stored[4]++;
		stored = [.. stored, .. part];
		var id = BlobDataSerializer.DeriveContentGuid( stored );
		json["Maps"]["x0_y0"]["$blob"] = id.ToString();
		var loaded = new TerrainStorage { BinaryData = BlobDataSerializer.Pack( [(id, stored)] ) };
		loaded.LoadFromJson( json.ToJsonString() );
		Assert.AreEqual( Height( 9, 9 ), loaded.Tiles.Heights.At( 9, 9 ) );

		if ( wholeMaps ) loaded.HeightMap[9 * Size + 9] = 5;
		else loaded.Write( new RectInt( 9, 9, 1, 1 ), new ushort[] { 5 } );
		loaded.MapsChanged();
		var saved = Reload( loaded );
		Assert.AreEqual( (ushort)5, saved.Tiles.Heights.At( 9, 9 ) );
		saved.SerializeForFile();
		var kept = BlobDataSerializer.ParseFile( saved.BinaryData ).Values.Single();
		Assert.IsTrue( kept.AsSpan().EndsWith( part ) );
		Assert.AreEqual( stored[4], kept[4] );
	}

	/// <summary>
	/// A region as it was first stored goes on loading. If this fails, files that people have can't be read any more: what's changed needs another
	/// version, and this one has to be read as it was.
	/// </summary>
	[TestMethod]
	public void FirstVersionGoesOnLoading()
	{
		var stored = Convert.FromBase64String( System.IO.File.ReadAllText( System.IO.Path.Combine( AppContext.BaseDirectory, "Data", "Terrain", "region_v1.txt" ) ) );
		var id = BlobDataSerializer.DeriveContentGuid( stored );
		var json = new TerrainStorage().SerializeForFile();
		json["Maps"]["x0_y0"]["$blob"] = id.ToString();
		var loaded = new TerrainStorage { BinaryData = BlobDataSerializer.Pack( [(id, stored)] ) };
		loaded.LoadFromJson( json.ToJsonString() );
		Assert.IsTrue( TerrainMaps.IsComplete( loaded ) );

		var (heights, control) = FirstVersion();
		CollectionAssert.AreEqual( heights, loaded.Tiles.Heights.ToArray() );
		CollectionAssert.AreEqual( control, loaded.Tiles.Control.ToArray() );

		// Coarser tiles, the ranges and the edges are stored too, and it says what it was cut from
		var made = new TerrainRegion( heights, control );
		foreach ( var (level, x, y) in new[] { (1, 1, 2), (2, 1, 0) } )
		{
			var (was, now) = (new ushort[TerrainMapTiles<ushort>.Side * TerrainMapTiles<ushort>.Side], new ushort[TerrainMapTiles<ushort>.Side * TerrainMapTiles<ushort>.Side]);
			loaded.Tiles.Heights.Read( level, x, y, was );
			new TerrainMap<ushort>( Size, [made.Heights] ).Read( level, x, y, now );
			CollectionAssert.AreEqual( now, was );
		}

		Assert.AreEqual( new TerrainMap<ushort>( Size, [made.Heights] ).Range( 1, 1 ), loaded.Tiles.Heights.Range( 1, 1 ) );
		Assert.AreEqual( new TerrainRegion.Origin( new Guid( "11111111-2222-4333-8444-555555555555" ), 1024, 512, 0 ), Stored( loaded ).CutFrom );
	}

	// Its only region, which can be taken out once there's another
	static TerrainRegion Stored( TerrainStorage storage )
	{
		storage.AddRegion( new( 1, 0 ) );
		return storage.RemoveRegion( new( 0, 0 ) );
	}

	// Mostly flat, so the file's small
	internal static (ushort[] Heights, uint[] Control) FirstVersion()
	{
		var (heights, control) = (new ushort[Size * Size], new uint[Size * Size]);
		for ( int y = 0; y < Size; y++ )
		{
			for ( int x = 0; x < Size; x++ )
			{
				heights[y * Size + x] = (ushort)(1000 + x / 8 * 3 + y / 16 * 500 + (x is > 60 and < 90 && y is > 60 and < 80 ? (x * 7919 + y * 104729) % 97 : 0));
				control[y * Size + x] = new CompactTerrainMaterial( (byte)(x / 128), (byte)(y / 128 + 4), (byte)(x / 16 * 8), x is > 200 and < 210 && y == 300 ).Packed;
			}
		}

		return (heights, control);
	}

	/// <summary>
	/// Undoing an edit leaves what's been done to the same region since by something else: another scene can have the terrain open too, and its file
	/// can come from source control.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void UndoLeavesOtherChanges( bool reloaded )
	{
		var storage = Make( (0, 0), (1, 0) );
		var before = new TerrainSnapshot( storage );
		storage.Write( new RectInt( 100, 100, 2, 1 ), new ushort[] { 5, 6 } );
		var after = new TerrainSnapshot( storage );
		if ( reloaded ) storage = Reload( storage );

		storage.Write( new RectInt( 102, 100, 1, 1 ), new ushort[] { 8 } );
		storage.Write( new RectInt( 300, 300, 1, 1 ), new uint[] { 9 } );
		Assert.IsTrue( before.Restore( storage, after ) );
		CollectionAssert.AreEqual( new ushort[] { Height( 99, 100 ), Height( 100, 100 ), Height( 101, 100 ), 8 }, storage.Tiles.Heights.Read( new RectInt( 99, 100, 4, 1 ) ) );
		Assert.AreEqual( 9u, storage.ControlAt( 300, 300 ).Packed );

		Assert.IsTrue( after.Restore( storage, before ) );
		CollectionAssert.AreEqual( new ushort[] { 5, 6, 8 }, storage.Tiles.Heights.Read( new RectInt( 100, 100, 3, 1 ) ) );
		Assert.AreEqual( 9u, storage.ControlAt( 300, 300 ).Packed );

		// What's been changed again since isn't in either
		storage.Write( new RectInt( 101, 100, 1, 1 ), new ushort[] { 7 } );
		Assert.IsFalse( before.Restore( storage, after ) );
		CollectionAssert.AreEqual( new ushort[] { 5, 7, 8 }, storage.Tiles.Heights.Read( new RectInt( 100, 100, 3, 1 ) ) );
	}

	/// <summary>Ground that's been made finer or coarser since isn't where an undo step has it, even if it's all the same.</summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void ResampledGroundIsntUndone( bool addsRegion )
	{
		var storage = new TerrainStorage();
		storage.SetMaps( Enumerable.Repeat( (ushort)47, Size * Size ).ToArray(), null );
		var before = new TerrainSnapshot( storage );
		if ( addsRegion ) storage.AddRegion( new( 1, 0 ) );
		else storage.SetMaps( Enumerable.Repeat( (ushort)80, Size * Size ).ToArray(), null );
		var after = new TerrainSnapshot( storage );

		var units = storage.TerrainSize / storage.Resolution;
		TerrainDetail.Resample( storage, TerrainDetail.Options( storage ).Last( x => x.UnitsPerTexel < units && x.Resolution <= Size * 4 ) );
		var (id, regions) = (Id( storage ), storage.Regions.ToArray());
		Assert.IsFalse( before.Restore( storage, after ) );
		Assert.AreEqual( id, Id( storage ) );
		CollectionAssert.AreEqual( regions, storage.Regions.ToArray() );
	}

	/// <summary>A terrain can end inside its last regions. Undoing a region that made them whole would hide what's been painted there since.</summary>
	[TestMethod]
	public void UndoDoesntHideGround()
	{
		var storage = new TerrainStorage();
		storage.SetResolution( 700 );
		float size = storage.TerrainSize;
		var before = new TerrainSnapshot( storage );
		storage.AddRegion( new( 2, 0 ) );
		var after = new TerrainSnapshot( storage );
		Assert.IsTrue( before.Restore( storage, after ) );
		Assert.AreEqual( (700, size), (storage.Resolution, storage.TerrainSize) );
		Assert.IsTrue( after.Restore( storage, before ) );
		Assert.AreEqual( Size * 3, storage.Resolution );

		storage.Write( new RectInt( 750, 9, 1, 1 ), new ushort[] { 5 } );
		Assert.IsFalse( before.Restore( storage, after ) );
		Assert.AreEqual( (ushort)5, storage.Tiles.Heights.At( 750, 9 ) );
	}

	/// <summary>New ground isn't packed until it's saved, and is still the same once it has been.</summary>
	[TestMethod]
	public void NewGroundIsTheSameOnceItsSaved()
	{
		var storage = new TerrainStorage();
		var before = new TerrainSnapshot( storage );
		storage.AddRegion( new( 2, 0 ) );
		var after = new TerrainSnapshot( storage );
		storage = Reload( storage );
		Assert.IsTrue( after.IsSame( new TerrainSnapshot( storage ) ) );
		Assert.IsFalse( before.IsSame( after ) );
		Assert.IsTrue( before.Restore( storage, after ) );
		Assert.AreEqual( 1, storage.Regions.Count );
	}

	/// <summary>So does undoing regions that were added or removed, wherever they are. If it would lose something, it isn't undone.</summary>
	[TestMethod]
	[DataRow( 1, false )]
	[DataRow( -1, false )]
	[DataRow( 1, true )]
	[DataRow( -1, true )]
	public void UndoingRegionsLeavesOtherChanges( int added, bool reloaded )
	{
		var position = new Vector2Int( added, 0 );
		var storage = Make( (0, 0) );
		float size = storage.TerrainSize;
		var before = new TerrainSnapshot( storage );
		storage.AddRegion( position );
		var after = new TerrainSnapshot( storage );
		if ( reloaded ) storage = Reload( storage );

		void Set( Vector2Int region, ushort height ) => storage.Write( new RectInt( (region.x - storage.Origin.x) * Size + 9, (region.y - storage.Origin.y) * Size + 9, 1, 1 ), new[] { height } );
		ushort At( Vector2Int region ) => storage.Tiles.Heights.At( (region.x - storage.Origin.x) * Size + 9, (region.y - storage.Origin.y) * Size + 9 );
		void Is( params Vector2Int[] regions )
		{
			CollectionAssert.AreEquivalent( regions, storage.Regions.ToArray() );
			Assert.AreEqual( size, storage.TerrainSize / storage.Resolution * Size, 0.01f );
			Assert.AreEqual( (ushort)27000, At( default ) );
			storage = Reload( storage );
			CollectionAssert.AreEquivalent( regions, storage.Regions.ToArray() );
		}

		// Another scene paints and adds some more
		Set( default, 27000 );
		Assert.IsTrue( before.Restore( storage, after ) );
		Is( default( Vector2Int ) );
		Assert.IsTrue( after.Restore( storage, before ) );
		Is( default, position );
		var another = new Vector2Int( 1, 2 );
		storage.AddRegion( another );
		Set( another, 5 );
		Assert.IsTrue( before.Restore( storage, after ) );
		Is( default, another );
		Assert.AreEqual( (ushort)5, At( another ) );
		Assert.IsTrue( after.Restore( storage, before ) );
		Is( default, position, another );
		Assert.AreEqual( (ushort)5, At( another ) );

		// What's been painted in the region that would go isn't in either
		Set( position, 6 );
		Assert.IsFalse( before.Restore( storage, after ) );
		Is( default, position, another );
		Assert.AreEqual( (ushort)6, At( position ) );

		// Nor is there anywhere for texels of another size
		var units = storage.TerrainSize / storage.Resolution;
		before = new TerrainSnapshot( storage );
		TerrainDetail.Resample( storage, TerrainDetail.Options( storage ).First( x => x.UnitsPerTexel > units ) );
		after = new TerrainSnapshot( storage );
		Set( storage.Regions.First(), 7 );
		var was = storage.SerializeForFile().ToJsonString();
		Assert.IsFalse( before.Restore( storage, after ) );
		Assert.AreEqual( was, storage.SerializeForFile().ToJsonString() );
	}

	/// <summary>
	/// Undo steps can outlast the ground they're for: if the terrain's file loads again without its data, there's only flat ground to put
	/// the rest of it in, which would be saved over what's missing.
	/// </summary>
	[TestMethod]
	[DataRow( "whole maps" )]
	[DataRow( "a region" )]
	[DataRow( "unreadable" )]
	public void MissingGroundIsntUndone( string missing )
	{
		var storage = Make( (0, 0) );
		var json = storage.SerializeForFile();
		var before = new TerrainSnapshot( storage );
		storage.Write( new RectInt( 9, 9, 1, 1 ), new ushort[] { 5 } );
		var after = new TerrainSnapshot( storage );

		var reference = new System.Text.Json.Nodes.JsonObject { ["$blob"] = Guid.NewGuid().ToString() };
		if ( missing == "whole maps" ) json["Maps"] = reference;
		if ( missing == "a region" ) json["Maps"]["x0_y0"] = reference;
		if ( missing == "unreadable" ) json["Maps"]["grass"] = reference;
		var loaded = new TerrainStorage();
		loaded.LoadFromJson( json.ToJsonString() );
		Assert.IsTrue( after.Fits( loaded ) );
		Assert.IsFalse( before.Restore( loaded, after ) );
		Assert.IsFalse( after.Restore( loaded, before ) );
		Assert.IsFalse( TerrainMaps.IsComplete( loaded ) );
		Assert.AreEqual( json["Maps"].ToJsonString(), loaded.SerializeForFile()["Maps"].ToJsonString() );
		Assert.IsFalse( loaded.SaveToDisk( "never/written.terrain", "" ) );
	}

	/// <summary>
	/// The texels beside the ground in a gap are the same whether the maps are whole or read from regions, also where regions meet at a corner.
	/// Collision is made from either.
	/// </summary>
	[TestMethod]
	[DataRow( "0,0 1,1" )]
	[DataRow( "1,0 0,1" )]
	[DataRow( "0,0 1,0 0,1" )]
	[DataRow( "1,0 0,1 1,1" )]
	[DataRow( "0,0 2,0 1,1 0,2 2,2" )]
	public void GapsAreTheSameEitherWay( string regions )
	{
		var positions = regions.Split( ' ' ).Select( x => x.Split( ',' ).Select( int.Parse ).ToArray() ).Select( x => (x[0], x[1]) ).ToArray();
		var whole = Make( positions );
		int size = whole.Resolution;
		_ = whole.HeightMap;

		// Something else at each corner, one at a time
		ushort height = 1000;
		foreach ( var region in whole.Regions )
		{
			foreach ( var corner in new Vector2Int[] { new( 0, 0 ), new( Size - 1, 0 ), new( 0, Size - 1 ), new( Size - 1, Size - 1 ) } )
			{
				var at = (region - whole.Origin) * Size + corner;
				whole.Write( new RectInt( at.x, at.y, 1, 1 ), new[] { height += 1000 } );
				whole.Write( new RectInt( at.x, at.y, 1, 1 ), new[] { new CompactTerrainMaterial( (byte)(height / 1000 % 32) ).Packed } );
			}
		}

		var tiles = Reload( whole ).Tiles;
		var (heights, control) = (tiles.Heights.ToArray(), tiles.Control.ToArray());
		int beside = 0;
		for ( int y = 0; y < size; y++ )
		{
			for ( int x = 0; x < size; x++ )
			{
				bool near = false;
				for ( int i = 0; i < 9; i++ )
				{
					int nx = x + i % 3 - 1, ny = y + i / 3 - 1;
					near |= nx >= 0 && ny >= 0 && nx < size && ny < size && whole.IsGround( nx, ny );
				}

				if ( !near ) continue;
				if ( !whole.IsGround( x, y ) ) beside++;
				Assert.AreEqual( heights[y * size + x], whole.HeightMap[y * size + x], $"{x}, {y}" );
				Assert.AreEqual( control[y * size + x], whole.ControlMap[y * size + x], $"{x}, {y}" );
			}
		}

		Assert.IsTrue( beside > Size );
	}

	/// <summary>Changing how fine a terrain is leaves its ground where it is, whichever regions it has, and the snapshot from before puts it back.</summary>
	[TestMethod]
	[DynamicData( nameof( Shapes ) )]
	public void DetailChangesLeaveTheGroundInPlace( (int, int)[] regions )
	{
		var storage = Make( regions );
		var before = new TerrainSnapshot( storage );
		var was = Make( regions );
		var units = was.TerrainSize / was.Resolution;
		var options = TerrainDetail.Options( storage );
		Assert.AreEqual( options.Count, options.Select( x => x.UnitsPerTexel ).Distinct().Count() );
		Assert.IsTrue( options.Contains( new( was.Resolution, units ) ) );

		foreach ( var option in options.Where( x => x.UnitsPerTexel != units && x.Resolution <= 3072 ) )
		{
			TerrainDetail.Resample( storage, option );
			Assert.AreEqual( option.Resolution, storage.Resolution );
			Assert.AreEqual( option.UnitsPerTexel, storage.TerrainSize / storage.Resolution, 0.001f );
			Assert.IsFalse( before.Fits( storage ) );

			// Under the middle of each of its texels
			int size = storage.Resolution;
			for ( int y = 3; y < size; y += 41 )
			{
				for ( int x = 5; x < size; x += 43 )
				{
					var at = new Vector2( x + 0.5f, y + 0.5f ) + new Vector2( storage.Origin.x, storage.Origin.y ) * Size;
					at *= option.UnitsPerTexel / units;
					int wx = (int)MathF.Floor( at.x ) - was.Origin.x * Size, wy = (int)MathF.Floor( at.y ) - was.Origin.y * Size;
					bool ground = wx >= 0 && wy >= 0 && wx < was.Resolution && wy < was.Resolution && was.IsGround( wx, wy );
					if ( !ground )
					{
						Assert.IsTrue( storage.ControlAt( x, y ).IsHole, $"{x}, {y} of {size}" );
						continue;
					}

					Assert.AreEqual( was.ControlAt( wx, wy ), storage.ControlAt( x, y ), $"{x}, {y} of {size}" );
					if ( wx % Size is > 8 and < Size - 8 && wy % Size is > 8 and < Size - 8 )
						Assert.AreEqual( was.HeightMap[wy * was.Resolution + wx], storage.HeightMap[y * size + x], 600.0 );
				}
			}

			before.Restore( storage );
			Assert.IsTrue( before.Fits( storage ) );
			Assert.AreEqual( was.TerrainSize, storage.TerrainSize );
			Assert.AreEqual( Id( was ), Id( storage ) );
		}
	}

	/// <summary>Traces look the maps up from many threads.</summary>
	[TestMethod]
	public void ReadsFromManyThreads()
	{
		var storage = Make( (0, 0), (1, 1) );
		var copy = Reload( storage );
		System.Threading.Tasks.Parallel.For( 0, 2000, i =>
		{
			int x = i * 7919 % copy.Resolution, y = i * 104729 % copy.Resolution;
			if ( i % 500 == 499 ) _ = copy.HeightMap;
			if ( copy.IsGround( x, y ) ) Assert.AreEqual( Control( x, y ), copy.ControlAt( x, y ).Packed );
			else Assert.IsTrue( copy.ControlAt( x, y ).IsHole );
		} );
	}

	/// <summary>
	/// Whatever reads the maps while regions are added and removed finds them all from before a change or all from after it, and once it's changed
	/// they're what it is now.
	/// </summary>
	[TestMethod]
	public void RegionsChangeForEveryReaderAtOnce()
	{
		var storage = Make( (0, 0), (1, 0), (0, 1), (1, 1), (-1, 0) );
		var first = storage.RemoveRegion( new( -1, 0 ) );
		var last = storage.RemoveRegion( new( 1, 1 ) );

		// They start a region earlier when that one's there
		static void Check( ushort height, int resolution ) => Assert.AreEqual( Height( resolution == Size * 3 ? 9 - Size : 9, 9 ), height );

		bool done = false;
		var readers = Enumerable.Range( 0, 4 ).Select( reader => System.Threading.Tasks.Task.Run( () =>
		{
			while ( !System.Threading.Volatile.Read( ref done ) )
			{
				if ( reader == 0 )
				{
					var whole = storage.WholeMaps.Heights;
					Check( whole[9 * (int)Math.Sqrt( whole.Length ) + 9], (int)Math.Sqrt( whole.Length ) );
				}
				else
				{
					var map = storage.Source.Heights;
					Check( map.At( 9, 9 ), map.Resolution );
				}
			}
		} ) ).ToArray();

		try
		{
			for ( int i = 0; i < 150 && !readers.Any( x => x.IsFaulted ); i++ )
			{
				storage.AddRegion( new( 1, 1 ), last );
				Assert.IsTrue( storage.Source.Heights.IsGround( Size + 9, Size + 9 ) );
				storage.RemoveRegion( new( 1, 1 ) );
				Assert.IsFalse( storage.Source.Heights.IsGround( Size + 9, Size + 9 ) );
				storage.AddRegion( new( -1, 0 ), first );
				Assert.AreEqual( Size * 3, storage.Source.Heights.Resolution );
				storage.RemoveRegion( new( -1, 0 ) );
			}
		}
		finally
		{
			System.Threading.Volatile.Write( ref done, true );
			System.Threading.Tasks.Task.WaitAll( readers );
		}
	}
}
