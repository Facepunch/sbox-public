using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Borealis.ShaderRuntime;

/// <summary>
/// Reads one cooked shader's runtime payload, either from memory the caller already holds or from a stream through a small
/// window, hashing each byte as it arrives so the payload never needs its own copy. Strings and records that repeat byte for
/// byte decode once per payload and are shared. Also a <see cref="Stream"/>, for the nested surface records.
/// </summary>
internal sealed class ArchiveReader : Stream
{
	/// <summary>The longest string interned; longer ones are decoded on their own.</summary>
	const int MaxInternedString = 1024;
	const int WindowBytes = 64 << 10;

	readonly Stream source;
	readonly IncrementalHash hash;
	readonly long length;
	byte[] buffer;
	/// <summary>The payload offset of <c>buffer[0]</c>; negative when reading a payload inside a larger array.</summary>
	long bufferBase;
	int pos, end;
	long sourceLeft;
	int pinDepth, pinIndex;
	readonly Dictionary<string, string> strings = new( StringComparer.Ordinal );
	readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> stringLookup;
	readonly Dictionary<byte[], object>[] records = new Dictionary<byte[], object>[8];

	ArchiveReader( byte[] buffer, int offset, int count, Stream source, long length )
	{
		this.buffer = buffer;
		this.source = source;
		this.length = length;
		stringLookup = strings.GetAlternateLookup<ReadOnlySpan<char>>();
		if ( source is null )
		{
			pos = offset;
			end = offset + count;
			bufferBase = -offset;
		}
		else
		{
			sourceLeft = length;
			hash = IncrementalHash.CreateHash( HashAlgorithmName.SHA256 );
		}
	}

	/// <summary>A payload held in memory, which the caller has verified. Nothing read refers back to <paramref name="payload"/>.</summary>
	internal static ArchiveReader FromMemory( byte[] payload, int offset, int count ) => new( payload, offset, count, null, count );

	/// <summary>A payload of <paramref name="length"/> bytes from the stream's position; <see cref="HashMatches"/> checks it once read.</summary>
	internal static ArchiveReader FromStream( Stream source, long length ) => new( ArrayPool<byte>.Shared.Rent( (int)Math.Min( length, WindowBytes ) ), 0, 0, source, length );

	/// <summary>Bytes of the payload not yet read.</summary>
	internal long Remaining => length - Position;

	/// <summary>
	/// Whether a streamed payload's SHA-256 is <paramref name="digest"/>. Reads and hashes whatever is left, so it also judges a
	/// payload whose parsing failed part way: a corrupt payload reports corruption rather than the first table it broke.
	/// </summary>
	internal bool HashMatches( ReadOnlySpan<byte> digest )
	{
		if ( hash is null ) return true;
		pinDepth = 0;
		pos = end = 0;
		while ( sourceLeft > 0 )
		{
			var got = source.Read( buffer, 0, (int)Math.Min( buffer.Length, sourceLeft ) );
			if ( got <= 0 ) return false;
			hash.AppendData( buffer, 0, got );
			sourceLeft -= got;
			bufferBase += got;
		}
		Span<byte> actual = stackalloc byte[32];
		return hash.GetHashAndReset( actual ) == 32 && CryptographicOperations.FixedTimeEquals( actual, digest );
	}

	internal int ReadInt32() { Fill( 4 ); var value = BinaryPrimitives.ReadInt32LittleEndian( buffer.AsSpan( pos ) ); pos += 4; return value; }
	internal uint ReadUInt32() { Fill( 4 ); var value = BinaryPrimitives.ReadUInt32LittleEndian( buffer.AsSpan( pos ) ); pos += 4; return value; }
	internal float ReadSingle() { Fill( 4 ); var value = BinaryPrimitives.ReadSingleLittleEndian( buffer.AsSpan( pos ) ); pos += 4; return value; }
	internal bool ReadBoolean() { Fill( 1 ); return buffer[pos++] != 0; }

	/// <summary>A table length: -1 for null, otherwise no more than the bytes left.</summary>
	internal int Count()
	{
		var count = ReadInt32();
		if ( count < -1 || count > Remaining ) throw new InvalidDataException( "Invalid table length." );
		return count;
	}

	/// <summary>A length-prefixed byte array, or null; a new array, never a view of the payload.</summary>
	internal byte[] Bytes()
	{
		var count = Count();
		if ( count <= 0 ) return count == 0 ? [] : null;
		var bytes = GC.AllocateUninitializedArray<byte>( count );
		ReadExactly( bytes );
		return bytes;
	}

	/// <summary>A length-prefixed UTF-8 string, or null. Each distinct short string is made once per payload.</summary>
	internal string String()
	{
		var count = Count();
		if ( count <= 0 ) return count == 0 ? "" : null;
		if ( count > MaxInternedString )
		{
			Fill( count );
			var decoded = Encoding.UTF8.GetString( buffer, pos, count );
			pos += count;
			return decoded;
		}
		Fill( count );
		var utf8 = buffer.AsSpan( pos, count );
		pos += count;
		// UTF-8 never decodes to more chars than it has bytes.
		Span<char> chars = stackalloc char[count];
		chars = chars[..Encoding.UTF8.GetChars( utf8, chars )];
		if ( stringLookup.TryGetValue( chars, out var known ) ) return known;
		var text = new string( chars );
		strings.Add( text, text );
		return text;
	}

	internal void SkipBytes() { var count = Count(); if ( count > 0 ) Skip( count ); }

	/// <summary>Skips a table of <paramref name="size"/>-byte items.</summary>
	internal void SkipFixed( int size ) { var count = Count(); if ( count > 0 ) Skip( (long)count * size ); }

	internal void Skip( long count )
	{
		if ( count > Remaining ) throw new EndOfStreamException();
		while ( count > 0 )
		{
			if ( pos == end ) Fill( 1 );
			var step = (int)Math.Min( count, end - pos );
			pos += step;
			count -= step;
		}
	}

	/// <summary>
	/// A record shared with any earlier one written with identical bytes. <paramref name="skip"/> measures the record without
	/// making anything; a record is only kept for sharing once <paramref name="read"/> has consumed exactly those bytes, so a hit
	/// returns what reading the same bytes made, and a skip that disagrees with its read costs sharing, never correctness.
	/// Records must not depend on anything outside their bytes.
	/// </summary>
	internal T Shared<T>( int table, Action<ArchiveReader> skip, Func<ArchiveReader, T> read ) where T : class
	{
		var start = Pin();
		try
		{
			try
			{
				skip( this );
			}
			catch ( Exception ex ) when ( ex is InvalidDataException or EndOfStreamException )
			{
				// The read decides whether the bytes are corrupt.
				pos = (int)(start - bufferBase);
				return read( this );
			}
			var measured = Position;
			var known = records[table] ??= new( ArrayKeyComparer<byte>.Instance );
			if ( known.GetAlternateLookup<ReadOnlySpan<byte>>().TryGetValue( Pinned( start ), out var shared ) ) return (T)shared;
			pos = (int)(start - bufferBase);
			var value = read( this );
			if ( Position == measured ) known.Add( Pinned( start ).ToArray(), value );
			return value;
		}
		finally
		{
			pinDepth--;
		}
	}

	/// <summary>Keeps bytes from the current position in the window until the matching unpin.</summary>
	long Pin()
	{
		if ( pinDepth++ == 0 ) pinIndex = pos;
		return Position;
	}

	ReadOnlySpan<byte> Pinned( long start ) => buffer.AsSpan( (int)(start - bufferBase), pos - (int)(start - bufferBase) );

	/// <summary>Makes at least <paramref name="need"/> unread bytes available at <see cref="pos"/>.</summary>
	void Fill( int need )
	{
		if ( end - pos >= need ) return;
		if ( source is null || need - (end - pos) > sourceLeft ) throw new EndOfStreamException();
		var keep = pinDepth > 0 ? pinIndex : pos;
		if ( keep > 0 )
		{
			buffer.AsSpan( keep, end - keep ).CopyTo( buffer );
			end -= keep;
			pos -= keep;
			if ( pinDepth > 0 ) pinIndex -= keep;
			bufferBase += keep;
		}
		if ( buffer.Length - pos < need )
		{
			var grown = ArrayPool<byte>.Shared.Rent( Math.Max( buffer.Length * 2, pos + need ) );
			buffer.AsSpan( 0, end ).CopyTo( grown );
			ArrayPool<byte>.Shared.Return( buffer );
			buffer = grown;
		}
		while ( end - pos < need )
		{
			var got = source.Read( buffer, end, (int)Math.Min( buffer.Length - end, sourceLeft ) );
			if ( got <= 0 ) throw new EndOfStreamException();
			hash.AppendData( buffer, end, got );
			end += got;
			sourceLeft -= got;
		}
	}

	public override int Read( Span<byte> destination )
	{
		if ( destination.IsEmpty || Remaining == 0 ) return 0;
		if ( pos == end )
		{
			// Large unpinned reads (SPIR-V) go straight from the source into their own array.
			if ( pinDepth == 0 && source is not null && destination.Length >= buffer.Length )
			{
				bufferBase += end;
				pos = end = 0;
				var got = source.Read( destination[..(int)Math.Min( destination.Length, sourceLeft )] );
				if ( got <= 0 ) throw new EndOfStreamException();
				hash.AppendData( destination[..got] );
				sourceLeft -= got;
				bufferBase += got;
				return got;
			}
			Fill( 1 );
		}
		var count = Math.Min( destination.Length, end - pos );
		buffer.AsSpan( pos, count ).CopyTo( destination );
		pos += count;
		return count;
	}

	public override int Read( byte[] buffer, int offset, int count ) => Read( buffer.AsSpan( offset, count ) );
	public override int ReadByte()
	{
		if ( Remaining == 0 ) return -1;
		Fill( 1 );
		return buffer[pos++];
	}

	public override bool CanRead => true;
	public override bool CanSeek => false;
	public override bool CanWrite => false;
	public override long Length => length;
	public override long Position { get => bufferBase + pos; set => throw new NotSupportedException(); }
	public override void Flush() { }
	public override long Seek( long offset, SeekOrigin origin ) => throw new NotSupportedException();
	public override void SetLength( long value ) => throw new NotSupportedException();
	public override void Write( byte[] buffer, int offset, int count ) => throw new NotSupportedException();

	protected override void Dispose( bool disposing )
	{
		if ( disposing && source is not null && buffer is not null )
		{
			ArrayPool<byte>.Shared.Return( buffer );
			buffer = null;
			hash.Dispose();
		}
		base.Dispose( disposing );
	}
}

/// <summary>Archive records and variant keys are looked up by span, without allocating a search key.</summary>
internal sealed class ArrayKeyComparer<T> : IEqualityComparer<T[]>, IAlternateEqualityComparer<ReadOnlySpan<T>, T[]> where T : unmanaged, IEquatable<T>
{
	internal static readonly ArrayKeyComparer<T> Instance = new();

	public bool Equals( T[] x, T[] y ) => ReferenceEquals( x, y ) || x is not null && y is not null && x.AsSpan().SequenceEqual( y );
	public int GetHashCode( T[] value ) => GetHashCode( value.AsSpan() );
	public bool Equals( ReadOnlySpan<T> alternate, T[] other ) => alternate.SequenceEqual( other );
	public T[] Create( ReadOnlySpan<T> alternate ) => alternate.ToArray();

	public int GetHashCode( ReadOnlySpan<T> alternate )
	{
		var hash = new HashCode();
		hash.AddBytes( System.Runtime.InteropServices.MemoryMarshal.AsBytes( alternate ) );
		return hash.ToHashCode();
	}
}
