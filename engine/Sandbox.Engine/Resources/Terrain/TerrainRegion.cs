using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace Sandbox;

/// <summary>
/// A square of a terrain's ground, <see cref="Size"/> texels a side. A terrain has one wherever there's ground, and each is stored on
/// its own, so changing one leaves the others' data alone. See <see cref="TerrainStorage.AddRegion"/>. One never changes: the terrain
/// gets another in its place, so copies and undo steps can share them.
/// </summary>
public sealed class TerrainRegion : BlobData
{
	/// <summary>Texels a side.</summary>
	public const int Size = 512;

	internal TerrainRegionMap<ushort> Heights { get; private set; } = new();
	internal TerrainRegionMap<uint> Control { get; private set; } = new();

	/// <summary>The data this should have, which wasn't found. It's flat until that's back, and what refers to it is kept as it is.</summary>
	internal override Guid? MissingId => _missingId;
	private Guid? _missingId;
	internal override byte[] MissingData => _missingData;
	private byte[] _missingData;

	/// <summary>All that a file has for its terrain's maps, when they're stored in a way that can't be read. This is there in their place.</summary>
	internal JsonNode Unread { get; private init; }

	/// <summary>The maps an older engine stored whole that this was cut from, and where in them.</summary>
	internal readonly record struct Origin( Guid Maps, int Resolution, int X, int Y );
	internal Origin? CutFrom { get; private set; }

	/// <summary>The materials its texels are of when it was stored. Null if it doesn't say, or if it's been painted since.</summary>
	internal TerrainMaterialNames Materials { get; private set; }

	// What a newer version stored with the maps. It's kept when they change, so if it has to match them it needs another Version
	private (string Name, ArraySegment<byte> Data)[] _others = [];

	/// <summary>Flat ground of the first material.</summary>
	public TerrainRegion() { }

	/// <summary>A region with these texels.</summary>
	internal TerrainRegion( ushort[] heights, uint[] control, Origin? cutFrom = null )
		: this( TerrainRegionMap<ushort>.Pack( heights ), TerrainRegionMap<uint>.Pack( control ), null, cutFrom, [] ) { }

	/// <summary>This region with other texels in one of its maps, or both. Null leaves one as it is. A missing one can only be replaced whole.</summary>
	internal TerrainRegion With( ushort[] heights, uint[] control )
	{
		if ( MissingId is not null && (heights is null || control is null) ) return this;

		var paint = control is null ? Control.Packed : TerrainRegionMap<uint>.Pack( control );
		return new( heights is null ? Heights.Packed : TerrainRegionMap<ushort>.Pack( heights ), paint, Materials is not null && paint.IsSame( Control.Packed ) ? Materials : null, null, _others );
	}

	/// <summary>This region, saying which materials its texels are of.</summary>
	internal TerrainRegion With( TerrainMaterialNames materials ) =>
		MissingId is not null ? this : new( Packed.Heights.Packed, Packed.Control.Packed, materials.UsedBy( Control.ToArray() ), CutFrom, _others );

	/// <summary>This region as if its data was missing, for ground that can't be shown as it should be. It's still stored with what refers to it.</summary>
	internal TerrainRegion Unshown() =>
		MissingId is not null ? this : new() { _missingId = StoredId ?? BlobDataSerializer.DeriveContentGuid( PendingData ), _missingData = PendingData };

	/// <summary>
	/// This region with the texels that aren't the same in two others as the second has them. Null if one of those isn't as either has it, as it's
	/// been changed since. None of the regions can be missing.
	/// </summary>
	internal TerrainRegion With( TerrainRegion before, TerrainRegion after )
	{
		return Change( Heights, before.Heights, after.Heights, out var heights ) && Change( Control, before.Control, after.Control, out var control ) ? With( heights, control ) : null;

		static bool Change<T>( TerrainRegionMap<T> map, TerrainRegionMap<T> before, TerrainRegionMap<T> after, out T[] changed ) where T : unmanaged, IEquatable<T>
		{
			changed = null;
			var (was, now) = (before.ToArray(), after.ToArray());
			if ( was.AsSpan().SequenceEqual( now ) ) return true;

			var texels = map.ToArray();
			for ( int i = 0; i < texels.Length; i++ )
			{
				if ( was[i].Equals( now[i] ) || texels[i].Equals( now[i] ) ) continue;
				if ( !texels[i].Equals( was[i] ) ) return false;
				texels[i] = now[i];
			}

			changed = texels;
			return true;
		}
	}

	/// <summary>Whether another has the same ground, whether or not either says what its materials are.</summary>
	internal bool IsSame( TerrainRegion other )
	{
		if ( this == other ) return true;
		if ( MissingId is not null || other.MissingId is not null ) return MissingId == other.MissingId;

		var (a, b) = (Packed, other.Packed);
		return a.Heights.Packed.IsSame( b.Heights.Packed ) && a.Control.Packed.IsSame( b.Control.Packed )
			&& a._others.Length == b._others.Length && a._others.Zip( b._others ).All( x => x.First.Name == x.Second.Name && x.First.Data.AsSpan().SequenceEqual( x.Second.Data ) );
	}

	// New ground isn't packed until it's saved
	private TerrainRegion Packed => PendingData is null ? Flat.Value : this;
	private static readonly Lazy<TerrainRegion> Flat = new( () => new( new ushort[Size * Size], new uint[Size * Size] ) );

	private TerrainRegion( TerrainRegionMap<ushort>.Data heights, TerrainRegionMap<uint>.Data control, TerrainMaterialNames materials, Origin? cutFrom,
		(string, ArraySegment<byte>)[] others )
	{
		var stream = ByteStream.Create( 1 << 16 );
		try
		{
			stream.Write( Version );
			Write( ref stream, heights, control, materials, cutFrom, others );
			if ( !TryDeferLoad( stream.ToArray() ) )
				throw new InvalidOperationException( "Terrain regions always load on demand" );
		}
		finally
		{
			stream.Dispose();
		}
	}

	internal static TerrainRegion Missing( Guid id ) => new() { _missingId = id };

	internal static TerrainRegion NotRead( JsonNode maps ) =>
		new() { _missingId = BlobDataSerializer.DeriveContentGuid( Encoding.UTF8.GetBytes( maps.ToJsonString() ) ), Unread = maps };

	public override int Version => 1;

	// Its maps are in tiles that unpack one at a time, so it's only ever its stored bytes
	protected override bool LoadOnDemand => true;
	private protected override bool HashesContent => true;
	private protected override bool RefusesDamaged => true;

	public override void Serialize( ref Writer writer ) => Write( ref writer.Stream, Heights.Packed, Control.Packed, Materials, CutFrom, _others );
	public override void Deserialize( ref Reader reader ) => throw new NotSupportedException();

	private static void Write( ref ByteStream stream, in TerrainRegionMap<ushort>.Data heights, in TerrainRegionMap<uint>.Data control, TerrainMaterialNames materials,
		Origin? cutFrom, (string Name, ArraySegment<byte> Data)[] others )
	{
		stream.Write( 4 + (materials is null ? 0 : 1) + (cutFrom is null ? 0 : 1) + others.Length );
		Part( ref stream, "heights", heights.Tiles );
		Part( ref stream, "height edges", heights.Edges );
		Part( ref stream, "control", control.Tiles );
		Part( ref stream, "control edges", control.Edges );
		if ( materials is not null ) Part( ref stream, "materials", materials.ToBytes() );
		if ( cutFrom is { } origin ) Part( ref stream, "cut from", MemoryMarshal.AsBytes( new[] { origin }.AsSpan() ) );
		foreach ( var (name, data) in others ) Part( ref stream, name, data );

		static void Part( ref ByteStream stream, string name, ReadOnlySpan<byte> data )
		{
			stream.Write( name );
			stream.Write( data.Length );
			stream.Write( data );
		}
	}

	protected override void ReadSummary( ref Reader reader )
	{
		var parts = new Dictionary<string, ArraySegment<byte>>();
		for ( int count = reader.Stream.Read<int>(); count > 0; count-- )
		{
			var name = reader.Stream.Read<string>();
			int length = reader.Stream.Read<int>(), start = reader.Stream.Position;
			if ( length < 0 || length > PendingData.Length - start )
				throw new InvalidDataException( "Terrain region is cut short" );

			parts[name] = new( PendingData, start, length );
			reader.Stream.Position = start + length;
		}

		Heights = new( new( Part( "heights" ), Part( "height edges" ) ) );
		Control = new( new( Part( "control" ), Part( "control edges" ) ) );
		if ( parts.TryGetValue( "cut from", out var origin ) && origin.Count == Unsafe.SizeOf<Origin>() )
			CutFrom = MemoryMarshal.Read<Origin>( origin );
		if ( parts.TryGetValue( "materials", out var materials ) )
			Materials = TerrainMaterialNames.Read( materials );

		_others = [.. parts.Where( x => x.Key is not ("heights" or "height edges" or "control" or "control edges" or "materials" or "cut from") ).Select( x => (x.Key, x.Value) )];

		ArraySegment<byte> Part( string name ) => parts.TryGetValue( name, out var part ) ? part : throw new InvalidDataException( $"Terrain region has no {name}" );
	}
}

/// <summary>One of a region's maps, as it's stored.</summary>
internal sealed class TerrainRegionMap<T> where T : unmanaged
{
	/// <summary>The map in tiles, and compressed on their own the texels near its edges.</summary>
	public readonly record struct Data( ArraySegment<byte> Tiles, ArraySegment<byte> Edges )
	{
		public bool IsSame( in Data other ) => Tiles.AsSpan().SequenceEqual( other.Tiles ) && Edges.AsSpan().SequenceEqual( other.Edges );
	}

	private const int Size = TerrainRegion.Size;

	private static bool IsHeights => typeof( T ) == typeof( ushort );

	// The columns and rows near its edges that something else reads: tiles of the regions beside it have those next to theirs, and for
	// the heights' normals one a coarser tile's sample away. They're stored columns first, so nothing unpacks its tiles for them
	private static readonly int[] Lanes = IsHeights ? [0, 1, 2, 4, Size - 4, Size - 2, Size - 1] : [0, Size - 1];

	// New ground is flat, and has neither
	private readonly TerrainMapTiles<T> _tiles;
	private readonly ArraySegment<byte> _storedEdges;
	private volatile T[] _edges;

	/// <summary>A flat map of the first material.</summary>
	public TerrainRegionMap() { }

	public TerrainRegionMap( Data data )
	{
		_tiles = new( data.Tiles.Array, data.Tiles.Offset, data.Tiles.Count );
		_storedEdges = data.Edges;
		if ( _tiles.Resolution != Size )
			throw new InvalidDataException( $"Terrain region is {_tiles.Resolution} texels a side" );
	}

	public static Data Pack( T[] texels ) => new( TerrainMapTiles<T>.Write( texels, Size ), PackEdges( texels ) );

	public Data Packed => _tiles is null ? Pack( new T[Size * Size] ) : new( _tiles.Data, _storedEdges );

	/// <summary>All of it, row by row.</summary>
	public T[] ToArray() => _tiles?.ToArray() ?? new T[Size * Size];

	/// <summary>Read a tile that's part of the region. Samples past its edges are its edges'. Safe on any thread.</summary>
	public void Read( int level, int x, int y, Span<T> samples )
	{
		if ( _tiles is not null ) _tiles.Read( level, x, y, samples );
		else samples[..(TerrainMapTiles<T>.Side * TerrainMapTiles<T>.Side)].Clear();
	}

	/// <summary>The lowest and highest height in a finest-level tile, its far edges included where they're in the region.</summary>
	public (ushort Low, ushort High) Range( int x, int y ) => _tiles?.Range( x, y ) ?? default;

	/// <summary>A texel near one of its edges (on one of <see cref="Lanes"/>). Safe on any thread.</summary>
	public T Edge( int x, int y )
	{
		if ( _tiles is null ) return default;

		var edges = _edges ??= UnpackEdges( _storedEdges );
		int column = Lanes.AsSpan().IndexOf( x );
		if ( column >= 0 ) return edges[column * Size + y];

		int row = Lanes.AsSpan().IndexOf( y );
		if ( row < 0 ) throw new ArgumentOutOfRangeException( nameof( x ), $"{x}, {y} isn't near an edge" );
		return edges[(Lanes.Length + row) * Size + x];
	}

	private static int EdgeTexels => Lanes.Length * 2 * Size;
	private static int EdgeBytes => EdgeTexels * Unsafe.SizeOf<T>();

	private static byte[] PackEdges( T[] texels )
	{
		var edges = new T[EdgeTexels];
		for ( int lane = 0; lane < Lanes.Length; lane++ )
		{
			for ( int y = 0; y < Size; y++ ) edges[lane * Size + y] = texels[y * Size + Lanes[lane]];
			texels.AsSpan( Lanes[lane] * Size, Size ).CopyTo( edges.AsSpan( (Lanes.Length + lane) * Size ) );
		}

		var bytes = new byte[EdgeBytes];
		TerrainMapTiles<T>.Split( edges, Size, bytes );

		var packed = new byte[(int)ZstandardEncoder.GetMaxCompressedLength( bytes.Length )];
		if ( !ZstandardEncoder.TryCompress( bytes, packed, out int length, TerrainMapTiles<T>.Quality, 0 ) )
			throw new InvalidOperationException( "Couldn't compress a terrain region's edges" );

		return packed[..length];
	}

	private static T[] UnpackEdges( ReadOnlySpan<byte> packed )
	{
		var bytes = ArrayPool<byte>.Shared.Rent( EdgeBytes );
		try
		{
			if ( !ZstandardDecoder.TryDecompress( packed, bytes.AsSpan( 0, EdgeBytes ), out int length ) || length != EdgeBytes )
				throw new InvalidDataException( "Terrain region's edges are damaged" );

			var edges = new T[EdgeTexels];
			TerrainMapTiles<T>.Join( bytes.AsSpan( 0, EdgeBytes ), Size, edges );
			return edges;
		}
		finally
		{
			ArrayPool<byte>.Shared.Return( bytes );
		}
	}
}
