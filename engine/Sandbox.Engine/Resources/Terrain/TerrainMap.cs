using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Sandbox;

/// <summary>A terrain's maps, to read a tile at a time.</summary>
internal sealed record TerrainMapSource( TerrainMap<ushort> Heights, TerrainMap<uint> Control );

/// <summary>
/// One of a terrain's maps, the heights (ushort) or the control map (uint), to read in the tiles it streams in (<see cref="TerrainTiles"/>).
/// They come from its regions, or from the whole map when that's in memory. It's the square around the regions, so there can be gaps in
/// it: the control map has holes there, and the heights carry on level from the nearest region's edge.
/// </summary>
internal sealed class TerrainMap<T> where T : unmanaged
{
	private const int RegionSize = TerrainRegion.Size;

	// From this level a tile covers more than one region. Those are read from every 8th texel of the map, which stay in memory
	private const int CoarseLevel = 3, CoarseStep = 1 << CoarseLevel, CoarseTexels = RegionSize / CoarseStep;

	private static bool IsHeights => typeof( T ) == typeof( ushort );
	private static int Border => TerrainMapTiles<T>.Border;
	private static int Side => TerrainMapTiles<T>.Side;

	// Row by row, null for a gap. A whole map without gaps doesn't need them
	private readonly TerrainRegionMap<T>[] _regions;
	private readonly int _side;

	private readonly int[] _counts;
	private readonly T[] _coarse;

	// By finest-level tile, the heights' lowest and highest once something's asked, or this
	private const uint NoRange = ushort.MaxValue;
	private readonly uint[] _ranges;

	/// <summary>The whole map when it's read from memory, where it can change at any time. Null when it's read from regions, which can't.</summary>
	public T[] Whole { get; }

	public int Resolution { get; }
	public int Levels => _counts.Length;

	/// <summary>Tiles a side at a level.</summary>
	public int Tiles( int level ) => _counts[level];

	/// <summary>A map that's whole in memory. Its regions only say where there's ground, which is everywhere without them.</summary>
	public TerrainMap( T[] whole, int resolution, TerrainRegionMap<T>[] regions = null )
	{
		Whole = whole;
		Resolution = resolution;
		_side = (resolution + RegionSize - 1) / RegionSize;
		_regions = regions;
		_counts = TerrainTiles.Counts( resolution );
	}

	/// <param name="resolution">Texels a side. A map that ends inside its last regions has its edge's texels in the rest of them.</param>
	/// <param name="regions">Those in the square around the map, row by row, with null for each gap.</param>
	/// <param name="previous">This map before some of its regions changed. What it knows of the others is kept.</param>
	public TerrainMap( int resolution, TerrainRegionMap<T>[] regions, TerrainMap<T> previous = null ) : this( null, resolution, regions )
	{
		ArgumentOutOfRangeException.ThrowIfNotEqual( regions.Length, _side * _side );
		if ( previous is null || previous.Whole is not null || previous.Resolution != resolution ) previous = null;

		_ranges = previous is null ? new uint[IsHeights ? _counts[0] * _counts[0] : 0] : (uint[])previous._ranges.Clone();
		_read = new T[_counts[0] * _counts[0]][];
		_lastRead = new int[_read.Length];

		// A region's tiles have some of the ones' beside it, and a gap's are all from those
		bool Same( int region )
		{
			int x = region % _side, y = region / _side;
			for ( int ry = Math.Max( y - 1, 0 ); ry <= Math.Min( y + 1, _side - 1 ); ry++ )
				for ( int rx = Math.Max( x - 1, 0 ); rx <= Math.Min( x + 1, _side - 1 ); rx++ )
					if ( previous._regions[ry * _side + rx] != _regions[ry * _side + rx] ) return false;

			return true;
		}

		var changed = Enumerable.Range( 0, _regions.Length ).Where( i => previous is null || !Same( i ) ).ToArray();
		if ( IsHeights )
		{
			const int inside = RegionSize / TerrainTiles.Texels;
			foreach ( var region in changed )
			{
				int left = region % _side * inside, top = region / _side * inside;
				for ( int y = top; y < Math.Min( top + inside, _counts[0] ); y++ )
					for ( int x = left; x < Math.Min( left + inside, _counts[0] ); x++ ) _ranges[y * _counts[0] + x] = NoRange;
			}
		}

		if ( Levels > CoarseLevel )
			_coarse = ReadCoarse( changed, previous );
	}

	private TerrainRegionMap<T> Region( int x, int y ) => (uint)x < (uint)_side && (uint)y < (uint)_side ? _regions[y * _side + x] : null;

	/// <summary>Whether a texel is in a region.</summary>
	public bool IsGround( int x, int y ) => _regions is null || Region( x / RegionSize, y / RegionSize ) is not null;

	/// <summary>Whether any of a tile's samples, those one past its far edges included, are in a region.</summary>
	public bool HasGround( int level, int x, int y )
	{
		if ( _regions is null ) return true;

		int size = TerrainTiles.Texels << level;
		for ( int ry = y * size / RegionSize; ry <= Math.Min( (y + 1) * size / RegionSize, _side - 1 ); ry++ )
			for ( int rx = x * size / RegionSize; rx <= Math.Min( (x + 1) * size / RegionSize, _side - 1 ); rx++ )
				if ( _regions[ry * _side + rx] is not null ) return true;

		return false;
	}

	// Another after the last ones: a coarse tile's samples past the map's edges are its last texels', which aren't every 8th
	private T[] ReadCoarse( int[] changed, TerrainMap<T> previous )
	{
		int side = _side * CoarseTexels + 1;
		var coarse = previous is null ? new T[side * side] : (T[])previous._coarse.Clone();
		Parallel.ForEach( changed, i =>
		{
			int left = i % _side * RegionSize, top = i / _side * RegionSize;
			var samples = ArrayPool<T>.Shared.Rent( Side * Side );
			try
			{
				_regions[i]?.Read( CoarseLevel - 1, 0, 0, samples );
				for ( int y = 0; y < CoarseTexels; y++ )
				{
					var to = coarse.AsSpan( (top / CoarseStep + y) * side + left / CoarseStep, CoarseTexels );
					for ( int x = 0; x < CoarseTexels; x++ )
						to[x] = _regions[i] is null ? Texel( left + x * CoarseStep, top + y * CoarseStep ) : samples[(y * 2 + Border) * Side + x * 2 + Border];
				}
			}
			finally
			{
				ArrayPool<T>.Shared.Return( samples );
			}
		} );

		for ( int i = 0; i < side; i++ )
		{
			coarse[i * side + side - 1] = Texel( side * CoarseStep, i * CoarseStep );
			coarse[(side - 1) * side + i] = Texel( i * CoarseStep, side * CoarseStep );
		}

		return coarse;
	}

	// A texel in a gap or near a region's edge. Those past the map's edges are its edge texels'
	private T Texel( int x, int y )
	{
		x = Math.Clamp( x, 0, _side * RegionSize - 1 );
		y = Math.Clamp( y, 0, _side * RegionSize - 1 );
		if ( Region( x / RegionSize, y / RegionSize ) is { } region ) return region.Edge( x % RegionSize, y % RegionSize );

		var texel = NearestGround( x, y ) is { } at ? Region( at.x / RegionSize, at.y / RegionSize ).Edge( at.x % RegionSize, at.y % RegionSize ) : default;
		return IsHeights ? texel : Hole( texel );
	}

	/// <summary>The nearest texel to one in a gap that's in a region beside that, whose height and material it has. Null if there's nothing beside it.</summary>
	public Vector2Int? NearestGround( int x, int y )
	{
		int rx = x / RegionSize, ry = y / RegionSize;
		x -= rx * RegionSize;
		y -= ry * RegionSize;

		Vector2Int? nearest = null;
		int closest = int.MaxValue;
		for ( int dy = -1; dy <= 1; dy++ )
		{
			for ( int dx = -1; dx <= 1; dx++ )
			{
				if ( Region( rx + dx, ry + dy ) is null ) continue;

				int overX = dx < 0 ? x + 1 : dx > 0 ? RegionSize - x : 0, overY = dy < 0 ? y + 1 : dy > 0 ? RegionSize - y : 0;
				int distance = overX * overX + overY * overY;
				if ( distance >= closest ) continue;

				closest = distance;
				nearest = new( (rx + dx) * RegionSize + (dx < 0 ? RegionSize - 1 : dx > 0 ? 0 : x), (ry + dy) * RegionSize + (dy < 0 ? RegionSize - 1 : dy > 0 ? 0 : y) );
			}
		}

		return nearest;
	}

	private static T Hole( T texel )
	{
		var control = new CompactTerrainMaterial( Unsafe.As<T, uint>( ref texel ) ) { IsHole = true }.Packed;
		return Unsafe.As<uint, T>( ref control );
	}

	/// <summary>The lowest and highest height in a finest-level tile of regions, its far edges included. Safe on any thread.</summary>
	public (ushort Low, ushort High) Range( int x, int y )
	{
		ref uint known = ref _ranges[y * _counts[0] + x];
		uint range = Volatile.Read( ref known );
		if ( range == NoRange ) Volatile.Write( ref known, range = FindRange( x, y ) );
		return ((ushort)range, (ushort)(range >> 16));
	}

	private uint FindRange( int x, int y )
	{
		const int inside = RegionSize / TerrainTiles.Texels;
		int left = x * TerrainTiles.Texels, top = y * TerrainTiles.Texels;
		int right = left + TerrainTiles.Texels, bottom = top + TerrainTiles.Texels;
		var (low, high) = Region( x / inside, y / inside )?.Range( x % inside, y % inside ) ?? (ushort.MaxValue, 0);
		if ( low > high )
		{
			// Level with what's around the gap
			for ( int ty = top; ty <= bottom; ty++ )
				for ( int tx = left; tx <= right; tx++ ) Add( tx, ty );
		}
		else
		{
			// The next region's first texels are past its last tiles
			for ( int i = 0; right % RegionSize == 0 && i <= TerrainTiles.Texels; i++ ) Add( right, top + i );
			for ( int i = 0; bottom % RegionSize == 0 && i <= TerrainTiles.Texels; i++ ) Add( left + i, bottom );
		}

		return low | (uint)high << 16;

		void Add( int tx, int ty )
		{
			var texel = Texel( tx, ty );
			var height = Unsafe.As<T, ushort>( ref texel );
			low = Math.Min( low, height );
			high = Math.Max( high, height );
		}
	}

	/// <summary>Read a tile, <see cref="TerrainMapTiles{T}.Side"/> samples a side. Safe on any thread.</summary>
	public void Read( int level, int x, int y, Span<T> samples )
	{
		if ( Whole is not null )
		{
			TerrainTiles.Cut<T>( Whole, Resolution, level, x, y, Border, samples );
			return;
		}

		if ( level >= CoarseLevel )
		{
			TerrainTiles.Cut<T>( _coarse, _side * CoarseTexels + 1, level - CoarseLevel, x, y, Border, samples );
			return;
		}

		int inside = RegionSize / TerrainTiles.Texels >> level, step = 1 << level;
		int rx = x / inside, ry = y / inside;
		int left = (x % inside * TerrainTiles.Texels - Border) * step, top = (y % inside * TerrainTiles.Texels - Border) * step;

		// The region has the samples that are in it. The rest are the ones' beside it
		var region = Region( rx, ry );
		region?.Read( level, x % inside, y % inside, samples );

		int firstX = left < 0 ? Border : 0, endX = Math.Min( (RegionSize - 1 - left) / step + 1, Side );
		int firstY = top < 0 ? Border : 0, endY = Math.Min( (RegionSize - 1 - top) / step + 1, Side );
		for ( int row = 0; row < Side; row++ )
		{
			bool has = region is not null && row >= firstY && row < endY;
			for ( int column = 0; column < Side; column++ )
			{
				if ( has && column == firstX )
				{
					column = endX - 1;
					continue;
				}

				samples[row * Side + column] = Texel( rx * RegionSize + left + column * step, ry * RegionSize + top + row * step );
			}
		}
	}

	/// <summary>
	/// Read the tiles of a level that have samples in a part of the map and ground in them, on many threads. The samples are only good for the call.
	/// </summary>
	public void ForEach( int level, RectInt part, Action<int, int, T[]> read )
	{
		var (left, right) = TerrainTiles.Over( part.Left, part.Right, TerrainTiles.Texels << level, _counts[level] );
		var (top, bottom) = TerrainTiles.Over( part.Top, part.Bottom, TerrainTiles.Texels << level, _counts[level] );
		ForEach( left, top, right + 1, bottom + 1, ( x, y ) =>
		{
			if ( HasGround( level, x, y ) ) ReadPooled( level, x, y, read );
		} );
	}

	private static void ForEach( int left, int top, int right, int bottom, Action<int, int> run )
	{
		int columns = right - left;
		if ( columns > 0 && bottom > top ) Parallel.For( 0, columns * (bottom - top), i => run( left + i % columns, top + i / columns ) );
	}

	private void ReadPooled( int level, int x, int y, Action<int, int, T[]> read )
	{
		var samples = ArrayPool<T>.Shared.Rent( Side * Side );
		try
		{
			Read( level, x, y, samples );
			read( x, y, samples );
		}
		finally
		{
			ArrayPool<T>.Shared.Return( samples );
		}
	}

	/// <summary>Read part of the map in pieces of rows, on many threads, each with the index in the part of its first texel.</summary>
	public void ForEachRow( RectInt part, Action<int, ReadOnlySpan<T>> read )
	{
		const int texels = TerrainTiles.Texels;
		if ( part.Width <= 0 || part.Height <= 0 ) return;

		ForEach( part.Left / texels, part.Top / texels, (part.Right - 1) / texels + 1, (part.Bottom - 1) / texels + 1, ( tx, ty ) =>
		{
			int left = Math.Max( tx * texels, part.Left ), width = Math.Min( (tx + 1) * texels, part.Right ) - left;
			int top = Math.Max( ty * texels, part.Top ), bottom = Math.Min( (ty + 1) * texels, part.Bottom );
			if ( Whole is not null )
			{
				for ( int y = top; y < bottom; y++ )
					read( (y - part.Top) * part.Width + left - part.Left, Whole.AsSpan( y * Resolution + left, width ) );
				return;
			}

			ReadPooled( 0, tx, ty, ( _, _, samples ) =>
			{
				for ( int y = top; y < bottom; y++ )
					read( (y - part.Top) * part.Width + left - part.Left, samples.AsSpan( (y - ty * texels + Border) * Side + left - tx * texels + Border, width ) );
			} );
		} );
	}

	private RectInt All => new( 0, 0, Resolution, Resolution );

	/// <summary>Read part of the map, row by row, into as many texels as it has.</summary>
	public unsafe void Read( RectInt part, T* texels )
	{
		// A lambda can't have a pointer
		nint to = (nint)texels;
		ForEachRow( part, ( first, row ) => row.CopyTo( new Span<T>( (T*)to + first, row.Length ) ) );
	}

	/// <summary>Part of the map, row by row.</summary>
	public unsafe T[] Read( RectInt part )
	{
		var texels = GC.AllocateUninitializedArray<T>( part.Width * part.Height );
		fixed ( T* to = texels ) Read( part, to );
		return texels;
	}

	/// <summary>Read the whole map into Resolution² texels.</summary>
	public unsafe void ReadMap( T* map ) => Read( All, map );

	/// <summary>A copy of the whole map.</summary>
	public T[] ToArray() => Read( All );

	// Lookups come in clumps, so the finest tiles they've read stay for this long after the last one
	internal static int KeepMilliseconds { get; set; } = 10_000;

	// By tile, null for those not in memory, with when each was last looked in
	private readonly T[][] _read;
	private readonly int[] _lastRead;
	private readonly List<int> _kept = new();
	private readonly Lock _keeping = new();
	private Timer _forget;

	/// <summary>Part of the map: its texels, row by row, and where on the map they are.</summary>
	public readonly record struct Part( T[] Texels, int Left, int Top, int Columns, int Rows );

	/// <summary>
	/// A finest-level tile's texels, with those one past its far edges and the <see cref="TerrainMapTiles{T}.Border"/> around those, as
	/// far as they're on the map. Only for one read from regions. Safe on any thread.
	/// </summary>
	public Part Lookup( int x, int y )
	{
		int left = Math.Max( x * TerrainTiles.Texels - Border, 0 ), top = Math.Max( y * TerrainTiles.Texels - Border, 0 );
		int columns = Math.Min( x * TerrainTiles.Texels + TerrainTiles.Samples + Border, Resolution ) - left;
		int rows = Math.Min( y * TerrainTiles.Texels + TerrainTiles.Samples + Border, Resolution ) - top;

		int tile = y * _counts[0] + x;
		Volatile.Write( ref _lastRead[tile], Environment.TickCount );
		return new( Volatile.Read( ref _read[tile] ) ?? ReadForLookup( tile, x, y, left, top, columns, rows ), left, top, columns, rows );
	}

	/// <summary>One texel of the map. Safe on any thread.</summary>
	public T At( int x, int y )
	{
		if ( Whole is not null ) return Whole[y * Resolution + x];

		var part = Lookup( x / TerrainTiles.Texels, y / TerrainTiles.Texels );
		return part.Texels[(y - part.Top) * part.Columns + x - part.Left];
	}

	private T[] ReadForLookup( int tile, int x, int y, int left, int top, int columns, int rows )
	{
		var texels = GC.AllocateUninitializedArray<T>( columns * rows );
		var samples = ArrayPool<T>.Shared.Rent( Side * Side );
		try
		{
			Read( 0, x, y, samples );

			// Where the first is in the tile, which has samples past the map's edges too
			int first = (top - y * TerrainTiles.Texels + Border) * Side + left - x * TerrainTiles.Texels + Border;
			for ( int row = 0; row < rows; row++ )
				samples.AsSpan( first + row * Side, columns ).CopyTo( texels.AsSpan( row * columns ) );
		}
		finally
		{
			ArrayPool<T>.Shared.Return( samples );
		}

		lock ( _keeping )
		{
			if ( _read[tile] is { } other )
				return other;

			_kept.Add( tile );
			Volatile.Write( ref _read[tile], texels );
			_forget ??= new Timer( static map => ((TerrainMap<T>)map).Forget(), this, KeepMilliseconds, Timeout.Infinite );
		}

		return texels;
	}

	/// <summary>How many tiles are in memory for lookups.</summary>
	internal int Kept { get { lock ( _keeping ) return _kept.Count; } }

	// Let go of tiles nothing has looked in for a while. What's still reading one has its texels
	private void Forget()
	{
		lock ( _keeping )
		{
			int now = Environment.TickCount, oldest = 0;
			for ( int i = _kept.Count - 1; i >= 0; i-- )
			{
				int tile = _kept[i];
				int age = now - Volatile.Read( ref _lastRead[tile] );
				if ( age < KeepMilliseconds )
				{
					oldest = Math.Max( oldest, age );
					continue;
				}

				Volatile.Write( ref _read[tile], null );
				_kept[i] = _kept[^1];
				_kept.RemoveAt( _kept.Count - 1 );
			}

			// Again when the next one has been here that long, and not much more often than that when they keep coming
			if ( _kept.Count > 0 )
			{
				_forget?.Change( Math.Max( KeepMilliseconds - oldest, KeepMilliseconds / 10 + 1 ), Timeout.Infinite );
				return;
			}

			_forget?.Dispose();
			_forget = null;
		}
	}
}
