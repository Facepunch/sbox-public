using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Borealis.Source2.Resources;

/// <summary>
/// Reads the little-endian, field-by-field layout <c>CUtlBuffer</c> writes.
/// </summary>
/// <remarks>
/// Reads, seeks and counts are bounds-checked. Invalid ranges throw <see cref="InvalidDataException"/>.
/// </remarks>
internal sealed class ByteReader
{
	readonly int end;
	int position;

	public ByteReader( byte[] data, int position = 0, int end = -1 )
	{
		ArgumentNullException.ThrowIfNull( data );
		this.end = end == -1 ? data.Length : end;
		if ( this.end < 0 || this.end > data.Length ) throw new InvalidDataException( $"Range ending at {end} is outside {data.Length} bytes" );
		Data = data;
		Position = position;
	}

	public byte[] Data { get; }

	/// <summary>Where the next read starts; anywhere from the start to the end.</summary>
	public int Position
	{
		get => position;
		set
		{
			if ( value < 0 || value > end ) throw new InvalidDataException( $"Position {value} is outside 0..{end}" );
			position = value;
		}
	}

	public int Remaining => end - position;

	ReadOnlySpan<byte> Take( int count )
	{
		if ( count < 0 || count > end - position ) throw new InvalidDataException( $"Read of {count} bytes at {position} runs past {end}" );
		var span = Data.AsSpan( position, count );
		position += count;
		return span;
	}

	public byte Byte() => Take( 1 )[0];
	public sbyte SByte() => (sbyte)Take( 1 )[0];
	public bool Bool() => Take( 1 )[0] != 0;
	public short Short() => BinaryPrimitives.ReadInt16LittleEndian( Take( 2 ) );
	public ushort UShort() => BinaryPrimitives.ReadUInt16LittleEndian( Take( 2 ) );
	public int Int() => BinaryPrimitives.ReadInt32LittleEndian( Take( 4 ) );
	public uint UInt() => BinaryPrimitives.ReadUInt32LittleEndian( Take( 4 ) );
	public long Long() => BinaryPrimitives.ReadInt64LittleEndian( Take( 8 ) );
	public ulong ULong() => BinaryPrimitives.ReadUInt64LittleEndian( Take( 8 ) );
	public float Float() => BinaryPrimitives.ReadSingleLittleEndian( Take( 4 ) );
	public byte[] Bytes( int count ) => Take( count ).ToArray();
	public ReadOnlySpan<byte> Span( int count ) => Take( count );
	public void Skip( int count ) => Take( count );

	/// <summary>Read a count in the inclusive range from zero to <paramref name="max"/>.</summary>
	public int Count( int max )
	{
		var count = Int();
		if ( count < 0 || count > max ) throw new InvalidDataException( $"Count {count} at {Position - 4} out of range 0..{max}" );
		return count;
	}

	/// <summary>A fixed-size, null-padded string.</summary>
	public string Fixed( int size )
	{
		var span = Take( size );
		var length = span.IndexOf( (byte)0 );
		return Encoding.UTF8.GetString( length < 0 ? span : span[..length] );
	}

	/// <summary>A null-terminated string.</summary>
	public string Terminated()
	{
		var length = Data.AsSpan( position, end - position ).IndexOf( (byte)0 );
		if ( length < 0 ) throw new InvalidDataException( $"Unterminated string at {position}" );
		var value = Encoding.UTF8.GetString( Data, position, length );
		position += length + 1;
		return value;
	}

	/// <summary><c>SerializeUInt32BackwardsCompatible</c>: a ushort, or 0xFFFF and a uint.</summary>
	public int CompactCount()
	{
		var value = UShort();
		if ( value != 0xFFFF ) return value;
		var wide = UInt();
		if ( wide > int.MaxValue ) throw new InvalidDataException( $"Count {wide} at {position - 4} is out of range" );
		return (int)wide;
	}
}
