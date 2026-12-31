using System.Buffers.Binary;

namespace Sandbox.AssetCompiler.Sounds.Vorbis;

/// <summary>Reads bits, lowest first. There are zeros beyond the end.</summary>
ref struct VorbisBits( ReadOnlySpan<byte> data )
{
	readonly ReadOnlySpan<byte> data = data;
	int position;

	/// <summary>Whether more was read than there is.</summary>
	public readonly bool Ended => position > data.Length * 8L;

	/// <summary>The next 57 bits or more.</summary>
	public readonly ulong Peek()
	{
		var at = position >> 3;
		if ( at <= data.Length - 8 ) return BinaryPrimitives.ReadUInt64LittleEndian( data[at..] ) >> (position & 7);
		if ( at >= data.Length ) return 0;
		Span<byte> last = stackalloc byte[8];
		last.Clear();
		data[at..].CopyTo( last );
		return BinaryPrimitives.ReadUInt64LittleEndian( last ) >> (position & 7);
	}

	public void Skip( int count )
	{
		if ( !Ended ) position += count;
	}

	/// <summary>Reads up to 32 bits.</summary>
	public uint Read( int count )
	{
		var value = (uint)(Peek() & ((1ul << count) - 1));
		Skip( count );
		return value;
	}

	public bool ReadFlag() => Read( 1 ) != 0;
}
