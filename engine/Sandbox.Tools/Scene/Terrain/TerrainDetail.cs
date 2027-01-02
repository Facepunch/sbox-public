using System;

namespace Editor.TerrainEditor;

/// <summary>
/// How finely a terrain can be made of texels, without changing where its ground is. A square of regions from its object on can have any
/// of the usual resolutions. Others get twice or half as many texels, so each region becomes four, or up to four become one.
/// </summary>
public static class TerrainDetail
{
	const int Largest = TerrainStorage.MaxRegionsPerSide * TerrainRegion.Size;

	/// <summary>Texels a side of all of it, and how far apart they'd be.</summary>
	public readonly record struct Option( int Resolution, float UnitsPerTexel );

	/// <summary>The choices, coarsest first, with what it is now.</summary>
	public static List<Option> Options( TerrainStorage storage )
	{
		int resolution = storage.Resolution;
		var units = storage.TerrainSize / resolution;
		var options = new List<Option> { new( resolution, units ) };
		if ( IsSquare( storage ) )
		{
			for ( int size = TerrainRegion.Size; size <= Largest; size *= 2 )
				if ( size != resolution ) options.Add( new( size, storage.TerrainSize / size ) );
		}
		else
		{
			options.Add( new( TerrainStorage.Around( Halved( storage ) ).Side * TerrainRegion.Size, units * 2 ) );
			if ( resolution * 2 <= Largest && TerrainStorage.CanStore( Doubled( storage ) ) ) options.Add( new( resolution * 2, units / 2 ) );
		}

		return [.. options.OrderByDescending( x => x.UnitsPerTexel )];
	}

	/// <summary>Resample a terrain's maps to one of its options.</summary>
	public static void Resample( TerrainStorage storage, Option option )
	{
		int size = storage.Resolution;
		var (heights, control, origin) = (TerrainMaps.Heights( storage ), TerrainMaps.Control( storage ), storage.Origin);
		var units = storage.TerrainSize / size;
		if ( IsSquare( storage ) )
		{
			storage.SetResolution( option.Resolution );
		}
		else if ( option.UnitsPerTexel < units )
		{
			storage.SetRegions( Doubled( storage ) );
		}
		else
		{
			// What becomes one region has to start at an even one. What it has beyond the ground there was is a hole
			var halved = Halved( storage );
			var (first, side) = TerrainStorage.Around( halved );
			(heights, control) = Pad( heights, control, size, (origin - first * 2) * TerrainRegion.Size, side * 2 * TerrainRegion.Size );
			size = side * 2 * TerrainRegion.Size;
			storage.SetRegions( halved );
		}

		TerrainMaps.Set( storage, TerrainMaps.ResampleHeights( heights, size, option.Resolution ), TerrainMaps.ResampleControl( control, size, option.Resolution ) );
		storage.TerrainSize = option.UnitsPerTexel * option.Resolution;
	}

	/// <summary>Whether a terrain is a whole square of regions that starts at its object.</summary>
	public static bool IsSquare( TerrainStorage storage )
	{
		int side = (storage.Resolution + TerrainRegion.Size - 1) / TerrainRegion.Size;
		return storage.Origin == default && storage.Regions.Count == side * side;
	}

	static Vector2Int[] Doubled( TerrainStorage storage ) => [.. storage.Regions.SelectMany( x => new[] { x * 2, x * 2 + new Vector2Int( 1, 0 ), x * 2 + new Vector2Int( 0, 1 ), x * 2 + 1 } )];
	static Vector2Int[] Halved( TerrainStorage storage ) => [.. storage.Regions.Select( x => new Vector2Int( x.x >> 1, x.y >> 1 ) ).Distinct()];

	// Maps with more around them: holes, level with the nearest texel
	static (ushort[], uint[]) Pad( ushort[] heights, uint[] control, int size, Vector2Int at, int newSize )
	{
		var newHeights = new ushort[newSize * newSize];
		var newControl = new uint[newSize * newSize];
		for ( int y = 0; y < newSize; y++ )
		{
			int row = Math.Clamp( y - at.y, 0, size - 1 );
			for ( int x = 0; x < newSize; x++ )
			{
				int column = Math.Clamp( x - at.x, 0, size - 1 );
				var material = new CompactTerrainMaterial( control[row * size + column] );
				if ( row != y - at.y || column != x - at.x ) material.IsHole = true;
				newHeights[y * newSize + x] = heights[row * size + column];
				newControl[y * newSize + x] = material.Packed;
			}
		}

		return (newHeights, newControl);
	}
}
