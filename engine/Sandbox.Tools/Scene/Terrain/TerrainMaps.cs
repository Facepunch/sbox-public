using System;

namespace Editor.TerrainEditor;

/// <summary>
/// Edits of whole terrain maps. Each returns a new map and leaves the one it was given alone, so callers can undo.
/// </summary>
public static class TerrainMaps
{
	/// <summary>How many materials a control texel can name.</summary>
	public const int MaxMaterials = 32;

	/// <summary>A copy of a terrain's heights. Unlike its <see cref="TerrainStorage.HeightMap"/> it doesn't leave the whole maps in memory.</summary>
	public static ushort[] Heights( TerrainStorage storage ) => storage.Source.Heights.ToArray();

	/// <summary>A copy of a terrain's control map. Unlike its <see cref="TerrainStorage.ControlMap"/> it doesn't leave the whole maps in memory.</summary>
	public static uint[] Control( TerrainStorage storage ) => storage.Source.Control.ToArray();

	/// <summary>
	/// Whether all of a terrain's ground was found and could be read. What wasn't is flat, and stays that way until its data's back, its region
	/// is removed or the whole ground is replaced: other edits leave it as it is.
	/// </summary>
	public static bool IsComplete( TerrainStorage storage ) => storage.IsComplete;

	/// <summary>
	/// Whether a terrain can be saved without losing any ground. Some may still be hidden, when it's painted with materials past the first
	/// <see cref="MaxMaterials"/>: that shows once the terrain's saved with fewer and loaded again.
	/// </summary>
	public static bool CanSave( TerrainStorage storage ) => storage.CanSave;

	/// <summary>Whether a brush has drawn on a terrain and its stroke isn't in the maps yet.</summary>
	public static bool IsBeingEdited( Terrain terrain ) => terrain._unread.Count > 0;

	/// <summary>Replace a terrain's maps with ones of its resolution, or leave one as it is with null.</summary>
	public static void Set( TerrainStorage storage, ushort[] heights = null, uint[] control = null ) => storage.SetMaps( heights, control );

	/// <summary>Resample square heights to a new size, blending between texels.</summary>
	public static ushort[] ResampleHeights( ReadOnlySpan<ushort> heights, int size, int newSize )
	{
		CheckSize( heights.Length, size, newSize );
		if ( size == newSize ) return heights.ToArray();

		var result = new ushort[newSize * newSize];
		var scale = (double)size / newSize;

		for ( int y = 0; y < newSize; y++ )
		{
			// Texel centres line up at the edges of the map, not at its corner texels
			var (y0, y1, fy) = Between( (y + 0.5) * scale - 0.5, size );
			for ( int x = 0; x < newSize; x++ )
			{
				var (x0, x1, fx) = Between( (x + 0.5) * scale - 0.5, size );
				var top = heights[y0 * size + x0] + (heights[y0 * size + x1] - heights[y0 * size + x0]) * fx;
				var bottom = heights[y1 * size + x0] + (heights[y1 * size + x1] - heights[y1 * size + x0]) * fx;
				result[y * newSize + x] = (ushort)Math.Round( top + (bottom - top) * fy );
			}
		}

		return result;
	}

	static (int, int, double) Between( double position, int size )
	{
		position = Math.Clamp( position, 0, size - 1 );
		var low = (int)position;
		return (low, Math.Min( low + 1, size - 1 ), position - low);
	}

	/// <summary>Resample a square control map to a new size. Each texel is copied whole, since its bits are packed.</summary>
	public static uint[] ResampleControl( ReadOnlySpan<uint> control, int size, int newSize )
	{
		CheckSize( control.Length, size, newSize );
		if ( size == newSize ) return control.ToArray();

		var result = new uint[newSize * newSize];
		for ( int y = 0; y < newSize; y++ )
		{
			int row = (int)((y + 0.5) * size / newSize) * size;
			for ( int x = 0; x < newSize; x++ )
				result[y * newSize + x] = control[row + (int)((x + 0.5) * size / newSize)];
		}

		return result;
	}

	static void CheckSize( int length, int size, int newSize )
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero( size );
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero( newSize );
		if ( length != (long)size * size ) throw new ArgumentException( $"The map has {length} texels, not {size}x{size}." );
	}

	/// <summary>
	/// Renumber the materials texels name, after the material list changed. <paramref name="newIndices"/> has each old
	/// material's new index, or -1 where it was removed: ground painted with that shows what it was blended with, or the first
	/// material where there was nothing else. Throws if any would show one past the <see cref="MaxMaterials"/> texels can have.
	/// </summary>
	public static uint[] RemapMaterials( ReadOnlySpan<uint> control, ReadOnlySpan<int> newIndices ) => TerrainMaterialNames.Remap( control, newIndices );

	/// <summary>Each material's new index when the one at <paramref name="removed"/> goes.</summary>
	public static int[] IndicesWithout( int count, int removed )
	{
		var indices = new int[count];
		for ( int i = 0; i < count; i++ ) indices[i] = i == removed ? -1 : i > removed ? i - 1 : i;
		return indices;
	}

	/// <summary>Each material's new index when the one at <paramref name="from"/> moves to <paramref name="to"/>.</summary>
	public static int[] IndicesMoved( int count, int from, int to )
	{
		var order = new List<int>( count );
		for ( int i = 0; i < count; i++ ) order.Add( i );
		order.RemoveAt( from );
		order.Insert( to, from );

		var indices = new int[count];
		for ( int i = 0; i < count; i++ ) indices[order[i]] = i;
		return indices;
	}

	/// <summary>
	/// Paint a control map from weight images the size of it. Each texel takes its two heaviest materials. Holes stay, and so
	/// does the paint where every weight is zero.
	/// </summary>
	/// <param name="control">The map as it is.</param>
	/// <param name="images">RGBA8 pixels, one array an image.</param>
	/// <param name="materials">The material each image's four channels weigh, under <see cref="MaxMaterials"/>, or -1 to leave a channel out.</param>
	public static uint[] PaintFromWeights( ReadOnlySpan<uint> control, IReadOnlyList<byte[]> images, IReadOnlyList<int[]> materials )
	{
		if ( images.Count != materials.Count ) throw new ArgumentException( "Each image needs its materials." );
		foreach ( var image in images )
			if ( image.Length != control.Length * 4L ) throw new ArgumentException( "The image isn't the size of the map." );

		// Two at least, to have a second
		int count = 2;
		foreach ( var channels in materials )
			foreach ( var material in channels ) count = Math.Max( count, material + 1 );

		if ( count > MaxMaterials ) throw new ArgumentException( $"Terrain can only be painted with its first {MaxMaterials} materials" );

		var result = control.ToArray();
		Span<float> weights = stackalloc float[count];

		for ( int i = 0; i < result.Length; i++ )
		{
			weights.Clear();
			for ( int image = 0; image < images.Count; image++ )
			{
				for ( int channel = 0; channel < 4; channel++ )
				{
					int material = materials[image][channel];
					if ( material >= 0 && material < count ) weights[material] += images[image][i * 4 + channel];
				}
			}

			result[i] = Heaviest( weights, new( result[i] ) ).Packed;
		}

		return result;
	}

	/// <summary>Paint a texel with the two materials that weigh the most, or leave it if none weigh anything. There have to be two at least.</summary>
	internal static CompactTerrainMaterial Heaviest( ReadOnlySpan<float> weights, CompactTerrainMaterial texel )
	{
		int first = 0, second = -1;
		for ( int m = 1; m < weights.Length; m++ )
		{
			if ( weights[m] > weights[first] ) { second = first; first = m; }
			else if ( second < 0 || weights[m] > weights[second] ) second = m;
		}

		if ( weights[first] == 0 ) return texel;
		if ( weights[second] == 0 ) second = first;

		texel.BaseTextureId = (byte)first;
		texel.OverlayTextureId = (byte)second;
		texel.BlendFactor = second == first ? (byte)0 : (byte)(weights[second] * 255 / (weights[first] + weights[second]));
		return texel;
	}

	/// <summary>
	/// Whether an RGBA8 image's alpha says nothing: an image saved without alpha reads as opaque everywhere, which isn't a
	/// fourth material painted at full weight.
	/// </summary>
	public static bool IsOpaque( ReadOnlySpan<byte> rgba )
	{
		for ( int i = 3; i < rgba.Length; i += 4 )
			if ( rgba[i] != 255 ) return false;
		return true;
	}

	/// <summary>Resample a square RGBA8 image, blending between pixels.</summary>
	public static byte[] ResampleImage( ReadOnlySpan<byte> rgba, int size, int newSize )
	{
		if ( rgba.Length != size * 4L * size ) throw new ArgumentException( $"The image isn't {size}x{size}." );
		if ( size == newSize ) return rgba.ToArray();

		var result = new byte[newSize * newSize * 4];
		var scale = (double)size / newSize;
		for ( int y = 0; y < newSize; y++ )
		{
			var (y0, y1, fy) = Between( (y + 0.5) * scale - 0.5, size );
			for ( int x = 0; x < newSize; x++ )
			{
				var (x0, x1, fx) = Between( (x + 0.5) * scale - 0.5, size );
				for ( int c = 0; c < 4; c++ )
				{
					var top = rgba[(y0 * size + x0) * 4 + c] * (1 - fx) + rgba[(y0 * size + x1) * 4 + c] * fx;
					var bottom = rgba[(y1 * size + x0) * 4 + c] * (1 - fx) + rgba[(y1 * size + x1) * 4 + c] * fx;
					result[(y * newSize + x) * 4 + c] = (byte)Math.Round( top + (bottom - top) * fy );
				}
			}
		}

		return result;
	}
}
