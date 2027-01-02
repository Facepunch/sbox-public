using System.Runtime.InteropServices;

namespace Sandbox;

/// <summary>
/// The square tiles a terrain's maps stream in. A level-L tile covers <see cref="Texels"/> x 2^L texels of the map a side and holds
/// every 2^L-th of them, so a coarser tile has the very samples the finer ones under it have at those texels. The samples one past
/// its far edges are its neighbours' first, for filtering across the edge.
/// </summary>
internal static class TerrainTiles
{
	public const int Texels = 128;

	/// <summary>Samples a side.</summary>
	public const int Samples = Texels + 1;

	/// <summary>Heights a side to make a tile's normals from: another around every edge.</summary>
	public const int NormalHeights = Samples + 2;

	/// <summary>Tiles a side at each level, up to one for the whole map.</summary>
	public static int[] Counts( int resolution )
	{
		ArgumentOutOfRangeException.ThrowIfLessThan( resolution, 1 );
		var counts = new List<int>();
		for ( int tiles = (resolution + Texels - 1) / Texels; ; tiles = (tiles + 1) / 2 )
		{
			counts.Add( tiles );
			if ( tiles == 1 ) return [.. counts];
		}
	}

	/// <summary>
	/// The first and last of <paramref name="count"/> tiles in a row, <paramref name="size"/> texels each, that have any of the texels from
	/// <paramref name="start"/> up to <paramref name="end"/>, or right after them as a tile's last samples are.
	/// </summary>
	public static (int First, int Last) Over( int start, int end, int size, int count ) =>
		start >= end ? (0, -1) : (Math.Max( (start + size - 1) / size - 1, 0 ), Math.Min( (end - 1) / size, count - 1 ));

	/// <summary>
	/// Copy a tile's samples from a map, <paramref name="border"/> more around it. Those past the map's edges are its edge texels'.
	/// </summary>
	public static void Cut<T>( ReadOnlySpan<T> map, int resolution, int level, int x, int y, int border, Span<T> samples ) where T : unmanaged
	{
		int side = Samples + border * 2, step = 1 << level;
		int left = (x * Texels - border) * step, top = (y * Texels - border) * step;

		// The samples that aren't past an edge
		int first = left < 0 ? border : 0;
		int count = Math.Clamp( (resolution - 1 - left) / step + 1, first, side );

		for ( int row = 0; row < side; row++ )
		{
			var from = map.Slice( Math.Clamp( top + row * step, 0, resolution - 1 ) * resolution, resolution );
			var to = samples.Slice( row * side, side );

			to[..first].Fill( from[0] );
			to[count..].Fill( from[^1] );

			if ( step == 1 )
			{
				from.Slice( left + first, count - first ).CopyTo( to[first..] );
				continue;
			}

			for ( int i = first, texel = left + first * step; i < count; i++, texel += step )
				to[i] = from[texel];
		}
	}

	/// <summary>
	/// A tile's normals, as terrain/cs_terrain_normal bakes a whole map's (RG1616), from <see cref="NormalHeights"/> heights a side.
	/// <paramref name="spacing"/> is the distance between the map's texels over the terrain's height.
	/// </summary>
	public static void Normals( ReadOnlySpan<ushort> heights, int resolution, int level, int tileX, int tileY, float spacing, Span<uint> normals )
	{
		Span<float> across = stackalloc float[Samples], down = stackalloc float[Samples];
		Slopes( tileX, across );
		Slopes( tileY, down );

		for ( int y = 0; y < Samples; y++ )
		{
			var above = heights.Slice( y * NormalHeights + 1, Samples );
			var here = heights.Slice( (y + 1) * NormalHeights, NormalHeights );
			var below = heights.Slice( (y + 2) * NormalHeights + 1, Samples );
			var to = normals.Slice( y * Samples, Samples );

			for ( int x = 0; x < to.Length; x++ )
			{
				float nx = (here[x] - here[x + 2]) * across[x], ny = (above[x] - below[x]) * down[y];
				float scale = 0.5f / MathF.Sqrt( nx * nx + ny * ny + 1 );
				to[x] = Unorm( nx * scale + 0.5f ) | Unorm( ny * scale + 0.5f ) << 16;
			}
		}

		// The slope of a height more on one side of a sample than the other. The map ends at its edges, so there they're closer
		void Slopes( int tile, Span<float> slopes )
		{
			for ( int i = 0, step = 1 << level; i < slopes.Length; i++ )
			{
				int texel = (tile * Texels + i) * step;
				int apart = Math.Min( texel + step, resolution - 1 ) - Math.Max( texel - step, 0 );
				slopes[i] = 1 / MathF.Max( Math.Max( apart, 1 ) * spacing * ushort.MaxValue, 1e-6f );
			}
		}

		static uint Unorm( float value ) => (uint)(value * ushort.MaxValue + 0.5f);
	}

	/// <summary>
	/// Heights as bytes that compress well: how far each is from what the ones left of and above it make likely, the low bytes then the high.
	/// </summary>
	public static void SplitHeights( ReadOnlySpan<ushort> heights, int side, Span<byte> bytes )
	{
		var low = bytes[..heights.Length];
		var high = bytes.Slice( heights.Length, heights.Length );
		for ( int i = 0; i < heights.Length; i++ )
		{
			int left = i % side == 0 ? 0 : heights[i - 1], above = i < side ? 0 : heights[i - side];
			int corner = i % side == 0 || i < side ? 0 : heights[i - side - 1];

			// Small differences either way are small numbers
			short off = (short)(heights[i] - left - above + corner);
			ushort folded = (ushort)(off << 1 ^ off >> 15);
			low[i] = (byte)folded;
			high[i] = (byte)(folded >> 8);
		}
	}

	public static void JoinHeights( ReadOnlySpan<byte> bytes, int side, Span<ushort> heights )
	{
		var low = bytes[..heights.Length];
		var high = bytes.Slice( heights.Length, heights.Length );
		for ( int row = 0; row < heights.Length; row += side )
		{
			// How far the row above is under this one so far along
			int over = 0;
			for ( int i = row; i < row + side; i++ )
			{
				int folded = low[i] | high[i] << 8;
				over += folded >> 1 ^ -(folded & 1);
				heights[i] = (ushort)(row == 0 ? over : heights[i - side] + over);
			}
		}
	}

	/// <summary>
	/// Control texels (<see cref="CompactTerrainMaterial"/>) as bytes that compress well: the base materials, the overlays, the blends and
	/// then the rest. The first two have three of the other bits each, so any value comes back as it was.
	/// </summary>
	public static void SplitControl( ReadOnlySpan<uint> control, Span<byte> bytes )
	{
		int count = control.Length;
		for ( int i = 0; i < count; i++ )
		{
			uint texel = control[i];
			bytes[i] = (byte)(texel & 31 | (texel >> 18 & 7) << 5);
			bytes[count + i] = (byte)(texel >> 5 & 31 | (texel >> 21 & 7) << 5);
			bytes[count * 2 + i] = (byte)(texel >> 10);
			bytes[count * 3 + i] = (byte)(texel >> 24);
		}
	}

	public static void JoinControl( ReadOnlySpan<byte> bytes, Span<uint> control )
	{
		int count = control.Length;
		var bases = bytes[..count];
		var overlays = bytes.Slice( count, count );
		var blends = bytes.Slice( count * 2, count );
		var rest = bytes.Slice( count * 3, count );
		for ( int i = 0; i < count; i++ )
		{
			uint b = bases[i], o = overlays[i];
			control[i] = b & 31 | (b >> 5) << 18 | (o & 31) << 5 | (o >> 5) << 21 | (uint)blends[i] << 10 | (uint)rest[i] << 24;
		}
	}
}
