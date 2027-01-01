using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Sandbox;

/// <summary>
/// The heights (ushort) or the control map (uint) as they're stored: in the tiles they stream in (<see cref="TerrainTiles"/>), at every
/// level. Each is compressed alone, so a terrain draws and answers queries without the whole map ever being in memory. A tile of
/// heights has another sample around every edge, for its normals.
/// </summary>
internal sealed class TerrainMapTiles<T> where T : unmanaged
{
	// A stored map that starts with this is in tiles. No Deflate data does, which is what the maps were before, so an engine from then
	// fails to read these instead of reading them wrong
	private const byte Marker = 0xFF;
	private const byte Format = 1;

	// The marker, the format, two spare bytes and the resolution. Then every tile's size, and the heights' ranges
	private const int HeaderSize = 8;

	private const int MaxResolution = TerrainStorage.MaxResolution;

	// Higher takes several times as long for a few percent
	internal const int Quality = 3;

	private static bool IsHeights => typeof( T ) == typeof( ushort );

	/// <summary>Samples beyond a tile's own around it.</summary>
	public static int Border => IsHeights ? 1 : 0;

	/// <summary>Samples a side, with the border.</summary>
	public static int Side => TerrainTiles.Samples + Border * 2;

	private static int SampleBytes => Side * Side * Unsafe.SizeOf<T>();

	private readonly ArraySegment<byte> _data;

	// Tiles a side at each level, and by level where its tiles start in the arrays by tile
	private readonly int[] _counts, _first;

	// By tile: where it is in the array the data's in, with the end of the last
	private readonly int[] _start;

	// By finest-level tile, the heights' lowest and highest
	private readonly (ushort Low, ushort High)[] _ranges;

	/// <summary>The stored map.</summary>
	public ArraySegment<byte> Data => _data;

	public int Resolution { get; }
	public int Levels => _counts.Length;

	/// <summary>Tiles a side at a level.</summary>
	public int Tiles( int level ) => _counts[level];

	private static int[] First( int[] counts, out int tiles )
	{
		var first = new int[counts.Length];
		tiles = 0;
		for ( int level = 0; level < counts.Length; level++ )
		{
			first[level] = tiles;
			tiles += counts[level] * counts[level];
		}

		return first;
	}

	/// <summary>Store a map.</summary>
	public static byte[] Write( T[] map, int resolution )
	{
		ArgumentOutOfRangeException.ThrowIfLessThan( resolution, 1 );
		ArgumentOutOfRangeException.ThrowIfGreaterThan( resolution, MaxResolution );
		ArgumentOutOfRangeException.ThrowIfNotEqual( map.Length, resolution * resolution );

		var counts = TerrainTiles.Counts( resolution );
		var first = First( counts, out int tiles );
		var stored = new byte[tiles][];
		var ranges = new (ushort Low, ushort High)[IsHeights ? counts[0] * counts[0] : 0];

		for ( int level = 0; level < counts.Length; level++ )
		{
			int l = level, count = counts[level];
			Parallel.For( 0, count * count, i =>
			{
				int bound = (int)ZstandardEncoder.GetMaxCompressedLength( SampleBytes );
				var samples = ArrayPool<T>.Shared.Rent( Side * Side );
				var bytes = ArrayPool<byte>.Shared.Rent( SampleBytes );
				var compressed = ArrayPool<byte>.Shared.Rent( bound );
				try
				{
					TerrainTiles.Cut<T>( map, resolution, l, i % count, i / count, Border, samples );
					Split( samples.AsSpan( 0, Side * Side ), Side, bytes );
					if ( !ZstandardEncoder.TryCompress( bytes.AsSpan( 0, SampleBytes ), compressed, out int written, Quality, 0 ) )
						throw new InvalidOperationException( "Couldn't compress a terrain tile" );

					stored[first[l] + i] = compressed.AsSpan( 0, written ).ToArray();
					if ( IsHeights && l == 0 ) ranges[i] = Range( samples );
				}
				finally
				{
					ArrayPool<T>.Shared.Return( samples );
					ArrayPool<byte>.Shared.Return( bytes );
					ArrayPool<byte>.Shared.Return( compressed );
				}
			} );
		}

		var data = new byte[checked(HeaderSize + tiles * sizeof( int ) + ranges.Length * 4 + stored.Sum( x => x.Length ))];
		data[0] = Marker;
		data[1] = Format;
		BinaryPrimitives.WriteInt32LittleEndian( data.AsSpan( 4 ), resolution );

		var sizes = data.AsSpan( HeaderSize );
		var lows = sizes[(tiles * sizeof( int ))..];
		var at = lows[(ranges.Length * 4)..];
		for ( int tile = 0; tile < tiles; tile++ )
		{
			BinaryPrimitives.WriteInt32LittleEndian( sizes[(tile * sizeof( int ))..], stored[tile].Length );
			stored[tile].CopyTo( at );
			at = at[stored[tile].Length..];
		}

		for ( int tile = 0; tile < ranges.Length; tile++ )
		{
			BinaryPrimitives.WriteUInt16LittleEndian( lows[(tile * 4)..], ranges[tile].Low );
			BinaryPrimitives.WriteUInt16LittleEndian( lows[(tile * 4 + 2)..], ranges[tile].High );
		}

		return data;
	}

	// The tile's own samples, without the border
	private static (ushort Low, ushort High) Range( T[] samples )
	{
		var heights = MemoryMarshal.Cast<T, ushort>( samples );
		ushort low = ushort.MaxValue, high = 0;
		for ( int y = 0; y < TerrainTiles.Samples; y++ )
		{
			foreach ( var height in heights.Slice( (y + Border) * Side + Border, TerrainTiles.Samples ) )
			{
				if ( height < low ) low = height;
				if ( height > high ) high = height;
			}
		}

		return (low, high);
	}

	/// <summary>Whether a stored map is in tiles.</summary>
	public static bool IsTiled( ReadOnlySpan<byte> stored ) => stored.Length > 0 && stored[0] == Marker;

	/// <summary>Open a stored map, <paramref name="length"/> bytes of <paramref name="data"/>, which is kept.</summary>
	public TerrainMapTiles( byte[] data, int start, int length )
	{
		var stored = data.AsSpan( start, length );
		if ( length < HeaderSize || !IsTiled( stored ) || stored[1] != Format )
			throw new InvalidDataException( "Not a terrain map this engine can read" );

		Resolution = BinaryPrimitives.ReadInt32LittleEndian( stored[4..] );
		if ( Resolution is < 1 or > MaxResolution )
			throw new InvalidDataException( $"Terrain map is {Resolution} texels a side" );

		_data = new( data, start, length );
		_counts = TerrainTiles.Counts( Resolution );
		_first = First( _counts, out int tiles );
		int ranges = IsHeights ? _counts[0] * _counts[0] : 0;
		int directory = HeaderSize + tiles * sizeof( int ) + ranges * 4;
		if ( length < directory )
			throw new InvalidDataException( "Terrain map is cut short" );

		_ranges = new (ushort, ushort)[ranges];
		_start = new int[tiles + 1];
		long at = start + directory;
		for ( int tile = 0; tile <= tiles; tile++ )
		{
			_start[tile] = (int)at;
			if ( tile == tiles ) break;

			int size = BinaryPrimitives.ReadInt32LittleEndian( stored[(HeaderSize + tile * sizeof( int ))..] );
			at += size;
			if ( size < 0 || at > start + (long)length )
				throw new InvalidDataException( "Terrain map is cut short" );
		}

		for ( int tile = 0; tile < _ranges.Length; tile++ )
		{
			var range = stored[(HeaderSize + tiles * sizeof( int ) + tile * 4)..];
			_ranges[tile] = (BinaryPrimitives.ReadUInt16LittleEndian( range ), BinaryPrimitives.ReadUInt16LittleEndian( range[2..] ));
			if ( _ranges[tile].Low > _ranges[tile].High )
				throw new InvalidDataException( "Terrain map's heights are damaged" );
		}
	}

	/// <summary>The lowest and highest height in a finest-level tile, its far edges included.</summary>
	public (ushort Low, ushort High) Range( int x, int y ) => _ranges[y * _counts[0] + x];

	/// <summary>Read a tile, <see cref="Side"/> samples a side. Safe on any thread.</summary>
	public void Read( int level, int x, int y, Span<T> samples )
	{
		int tile = _first[level] + y * _counts[level] + x;
		var bytes = ArrayPool<byte>.Shared.Rent( SampleBytes );
		try
		{
			var stored = _data.Array.AsSpan( _start[tile], _start[tile + 1] - _start[tile] );
			if ( !ZstandardDecoder.TryDecompress( stored, bytes.AsSpan( 0, SampleBytes ), out int written ) || written != SampleBytes )
				throw new InvalidDataException( $"Terrain tile {x}, {y} at level {level} is damaged" );

			Join( bytes.AsSpan( 0, SampleBytes ), Side, samples[..(Side * Side)] );
		}
		finally
		{
			ArrayPool<byte>.Shared.Return( bytes );
		}
	}

	/// <summary>All of it, row by row.</summary>
	public T[] ToArray()
	{
		var map = GC.AllocateUninitializedArray<T>( Resolution * Resolution );
		Parallel.For( 0, _counts[0] * _counts[0], i =>
		{
			int left = i % _counts[0] * TerrainTiles.Texels, top = i / _counts[0] * TerrainTiles.Texels;
			int width = Math.Min( TerrainTiles.Texels, Resolution - left ), height = Math.Min( TerrainTiles.Texels, Resolution - top );
			var samples = ArrayPool<T>.Shared.Rent( Side * Side );
			try
			{
				Read( 0, i % _counts[0], i / _counts[0], samples );
				for ( int y = 0; y < height; y++ )
					samples.AsSpan( (y + Border) * Side + Border, width ).CopyTo( map.AsSpan( (top + y) * Resolution + left ) );
			}
			finally
			{
				ArrayPool<T>.Shared.Return( samples );
			}
		} );

		return map;
	}

	/// <summary>Samples, <paramref name="side"/> to a row, as bytes that compress better.</summary>
	internal static void Split( ReadOnlySpan<T> samples, int side, Span<byte> bytes )
	{
		if ( IsHeights ) TerrainTiles.SplitHeights( MemoryMarshal.Cast<T, ushort>( samples ), side, bytes );
		else TerrainTiles.SplitControl( MemoryMarshal.Cast<T, uint>( samples ), bytes );
	}

	internal static void Join( ReadOnlySpan<byte> bytes, int side, Span<T> samples )
	{
		if ( IsHeights ) TerrainTiles.JoinHeights( bytes, side, MemoryMarshal.Cast<T, ushort>( samples ) );
		else TerrainTiles.JoinControl( bytes, MemoryMarshal.Cast<T, uint>( samples ) );
	}
}
