using static System.Buffers.Binary.BinaryPrimitives;

namespace Sandbox.Resources;

/// <summary>
/// Writes the Source 2 resource container format.
///
/// File layout:
/// - ResourceFileHeader_t (16 bytes)
/// - ResourceBlockEntry_t[] (12 bytes each)
/// - Block data (DATA block, etc.)
/// - Streaming data (texture bits, etc.)
///
/// All offsets in CResourcePointer/CResourceArray are relative to the field's own position.
/// </summary>
internal partial class ResourceWriter
{
	const ushort RESOURCE_FILE_HEADER_VERSION = 12;
	const uint RESOURCE_BLOCK_ID_DATA = 0x41544144; // 'DATA'

	public ushort ResourceVersion { get; set; } = 0;

	readonly record struct Block( uint TypeId, int Size, Action<Span<byte>> Write )
	{
		public Block( uint typeId, byte[] data ) : this( typeId, data.Length, data.CopyTo ) { }
	}

	readonly List<Block> _blocks = [];

	byte[] _streamingData;

	/// <summary>
	/// Set the DATA block content (e.g., VTEX_Header_t for textures)
	/// </summary>
	public void SetDataBlock( byte[] data )
	{
		RegisterAdditionalBlock( RESOURCE_BLOCK_ID_DATA, data );
	}

	public int RegisterAdditionalBlock( uint typeId, byte[] data )
	{
		ArgumentNullException.ThrowIfNull( data );

		_blocks.Add( new Block( typeId, data ) );

		return _blocks.Count - 1;
	}

	/// <summary>Write a block directly into its zeroed slice of the final file.</summary>
	public int RegisterAdditionalBlock( uint typeId, int size, Action<Span<byte>> write )
	{
		ArgumentOutOfRangeException.ThrowIfNegative( size );
		ArgumentNullException.ThrowIfNull( write );

		_blocks.Add( new Block( typeId, size, write ) );
		return _blocks.Count - 1;
	}

	/// <summary>
	/// Set the streaming data (e.g., texture bits)
	/// </summary>
	public void SetStreamingData( byte[] data )
	{
		_streamingData = data;
	}

	/// <summary>
	/// Write the complete resource file
	/// </summary>
	public byte[] ToArray()
	{
		var blocks = _blocks;
		if ( _externalRefs.Count > 0 )
			blocks = [.. _blocks, new Block( RESOURCE_BLOCK_ID_RERL, BuildRERLBlock() )];

		const int headerSize = 16;
		const int blockEntrySize = 12;
		int dataPos = checked(headerSize + blockEntrySize * blocks.Count);
		int nonStreamingSize = dataPos;
		foreach ( var block in blocks )
			nonStreamingSize = checked(nonStreamingSize + block.Size);

		var file = new byte[checked(nonStreamingSize + (_streamingData?.Length ?? 0))];
		var span = file.AsSpan();
		WriteInt32LittleEndian( span, nonStreamingSize );
		WriteUInt16LittleEndian( span[4..], RESOURCE_FILE_HEADER_VERSION );
		WriteUInt16LittleEndian( span[6..], ResourceVersion );
		WriteInt32LittleEndian( span[8..], blocks.Count > 0 ? headerSize - 8 : 0 );
		WriteInt32LittleEndian( span[12..], blocks.Count );

		int entry = headerSize;
		foreach ( var block in blocks )
		{
			WriteUInt32LittleEndian( span[entry..], block.TypeId );
			WriteInt32LittleEndian( span[(entry + 4)..], dataPos - (entry + 4) );
			WriteInt32LittleEndian( span[(entry + 8)..], block.Size );
			block.Write( span.Slice( dataPos, block.Size ) );
			entry += blockEntrySize;
			dataPos += block.Size;
		}

		_streamingData?.CopyTo( file, nonStreamingSize );
		return file;
	}
}
