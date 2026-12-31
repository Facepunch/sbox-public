using System.Buffers.Binary;

namespace Sandbox.AssetCompiler.Sounds;

/// <summary>Reads bits, highest first. There are zeros beyond the end.</summary>
ref struct BitReader( ReadOnlySpan<byte> data )
{
	readonly ReadOnlySpan<byte> data = data;

	public int Position;

	public readonly int Length => data.Length * 8;

	/// <summary>The next 57 bits or more, from the top.</summary>
	public readonly ulong Peek()
	{
		var at = Position >> 3;
		if ( at <= data.Length - 8 ) return BinaryPrimitives.ReadUInt64BigEndian( data[at..] ) << (Position & 7);
		if ( at >= data.Length ) return 0;
		Span<byte> last = stackalloc byte[8];
		last.Clear();
		data[at..].CopyTo( last );
		return BinaryPrimitives.ReadUInt64BigEndian( last ) << (Position & 7);
	}

	/// <summary>Reads up to 32 bits.</summary>
	public int Read( int count )
	{
		if ( count == 0 ) return 0;
		var value = (int)(Peek() >> (64 - count));
		Position += count;
		return value;
	}

	/// <summary>Reads up to 57 bits, the first of which says whether they're negative.</summary>
	public long ReadSigned( int count )
	{
		if ( count == 0 ) return 0;
		var value = (long)Peek() >> (64 - count);
		Position += count;
		return value;
	}
}
