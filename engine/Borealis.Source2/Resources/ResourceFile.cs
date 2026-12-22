using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Borealis.Source2.Resources;

/// <summary>
/// A compiled Source 2 resource (<c>.shader_c</c>, <c>.vmat_c</c>, <c>.vtex_c</c>...): a header and a table of
/// four-character blocks. See <c>ResourceFileHeader_t</c> and <c>Sandbox.Resources.ResourceWriter</c>.
/// </summary>
public sealed class ResourceFile
{
	/// <summary>The file's bytes.</summary>
	public byte[] Data { get; }

	/// <summary>Bytes before the streamed data (texture mips follow them).</summary>
	public int HeaderSize { get; }

	/// <summary>The resource type's version (<c>VFX_SHADER_RESOURCE_VERSION</c> for shaders).</summary>
	public int ResourceVersion { get; }

	readonly Dictionary<string, (int Offset, int Size)> blocks = new();
	readonly List<(string Type, int Offset, int Size)> entries = new();

	ResourceFile( byte[] data )
	{
		Data = data;
		var header = ReadHeader( data );
		HeaderSize = header.HeaderSize;
		ResourceVersion = header.Version;

		for ( int i = 0; i < header.Count; i++ )
		{
			var (entry, offset, size) = ReadEntry( data, header.Table, i );
			var type = Encoding.ASCII.GetString( data, entry, 4 );
			blocks.TryAdd( type, (offset, size) );
			entries.Add( (type, offset, size) );
		}
	}

	/// <summary>
	/// The header's size, the resource version, and where the block table starts and how many entries it has, each checked
	/// against the bytes: packages are untrusted, so a negative or overflowing field is rejected here rather than read past.
	/// </summary>
	internal static (int HeaderSize, int Version, int Table, int Count) ReadHeader( ReadOnlySpan<byte> data )
	{
		if ( data.Length < 16 ) throw new InvalidDataException( "Too small to be a resource" );

		var headerSize = BinaryPrimitives.ReadUInt32LittleEndian( data );
		if ( headerSize > int.MaxValue ) throw new InvalidDataException( $"Resource header size {headerSize} is out of range" );
		var headerVersion = BinaryPrimitives.ReadUInt16LittleEndian( data[4..] );
		if ( headerVersion != 12 ) throw new InvalidDataException( $"Resource header version {headerVersion}, expected 12" );
		var version = BinaryPrimitives.ReadUInt16LittleEndian( data[6..] );

		var table = 8L + BinaryPrimitives.ReadInt32LittleEndian( data[8..] );
		var count = BinaryPrimitives.ReadInt32LittleEndian( data[12..] );
		if ( count < 0 ) throw new InvalidDataException( $"Resource has {count} blocks" );
		if ( count > 0 && (table < 0 || table + count * 12L > data.Length) ) throw new InvalidDataException( "Resource block table runs off the end" );
		return ((int)headerSize, version, (int)Math.Max( table, 0 ), count);
	}

	/// <summary>Block table entry <paramref name="index"/>: where it is, and where its block starts and how long it is, checked.</summary>
	internal static (int Entry, int Offset, int Size) ReadEntry( ReadOnlySpan<byte> data, int table, int index )
	{
		var entry = table + index * 12;
		var offset = entry + 4L + BinaryPrimitives.ReadInt32LittleEndian( data[(entry + 4)..] );
		var size = BinaryPrimitives.ReadInt32LittleEndian( data[(entry + 8)..] );
		if ( size < 0 || offset < 0 || offset + size > data.Length ) throw new InvalidDataException( $"Resource block {index} runs off the end" );
		return (entry, (int)offset, size);
	}

	/// <summary>Read a resource from its bytes.</summary>
	public static ResourceFile Read( byte[] data ) => new( data );

	/// <summary>
	/// The header's size and where a block (its four-character name in ASCII) starts and how long it is, read from a
	/// resource's bytes as <see cref="Read"/> and <see cref="Find"/> read them, without keeping anything: for reads that
	/// stream and mustn't make garbage. Throws if there's no such block.
	/// </summary>
	public static (int HeaderSize, int Offset, int Size) FindBlock( ReadOnlySpan<byte> data, ReadOnlySpan<byte> block )
	{
		var header = ReadHeader( data );
		for ( int i = 0; i < header.Count; i++ )
		{
			var (entry, offset, size) = ReadEntry( data, header.Table, i );
			if ( data.Slice( entry, 4 ).SequenceEqual( block ) ) return (header.HeaderSize, offset, size);
		}

		throw new InvalidDataException( $"Resource has no {Encoding.ASCII.GetString( block )} block" );
	}

	/// <summary>Decode the structured DATA block using its embedded schema or binary KV3.</summary>
	internal Dictionary<string, object> ReadData()
		=> Has( "NTRO" ) ? new IntrospectionReader( this ).Read() : ReadObject( Block( "DATA" ) );

	internal static Dictionary<string, object> ReadObject( ReadOnlySpan<byte> block )
		=> Kv3.Read( block ) as Dictionary<string, object> ?? throw new InvalidDataException( "Resource block isn't an object" );

	/// <summary>Read a resource from disk.</summary>
	public static ResourceFile Load( string path ) => new( File.ReadAllBytes( path ) );

	/// <summary>Whether it has a block of this type.</summary>
	public bool Has( string block ) => blocks.ContainsKey( block );

	/// <summary>Where a block starts in <see cref="Data"/> and how long it is; throws if there's none.</summary>
	public (int Offset, int Size) Find( string block ) => blocks.TryGetValue( block, out var found ) ? found : throw new InvalidDataException( $"Resource has no {block} block" );

	/// <summary>A block's bytes, or empty when there's none.</summary>
	public ReadOnlySpan<byte> Block( string block ) => blocks.TryGetValue( block, out var found ) ? Data.AsSpan( found.Offset, found.Size ) : default;

	/// <summary>The block types it has.</summary>
	public IEnumerable<string> Blocks => blocks.Keys;

	/// <summary>
	/// The block table in order, each block's type, where it starts in <see cref="Data"/> and how long it is; a type listed
	/// twice is here twice (<see cref="Find"/> gives the first, as <c>Resource_FindBlockInfo</c> does).
	/// </summary>
	public IReadOnlyList<(string Type, int Offset, int Size)> Entries => entries;
}
