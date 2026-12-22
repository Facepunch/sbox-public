using Sandbox.Hashing;
using System.IO;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Sandbox;

/// <summary>
/// Index the stored entries written by BakeCacheWriter without keeping a ZipArchiveEntry and a
/// string per thumbnail. The hash is only a lookup hint. Check the exact name in the local header.
/// Other ZIP layouts fall back to ZipArchive.
/// </summary>
internal sealed class BakeCacheIndex
{
	const int MaxNameBytes = 256;
	readonly record struct Entry( uint Offset, int Length );
	readonly Dictionary<ulong, Entry> entries;
	readonly FileStream file;

	BakeCacheIndex( FileStream file, int capacity )
	{
		this.file = file;
		entries = new( capacity );
	}

	internal static BakeCacheIndex TryOpen( FileStream file )
	{
		// The writer adds no archive comment. Even with a ZIP64 entry count, the standard
		// footer still gives the byte range unless the directory or its offset exceeds 4 GiB.
		Span<byte> end = stackalloc byte[22];
		if ( file.Length < end.Length ) return null;
		file.Position = file.Length - end.Length;
		file.ReadExactly( end );
		if ( ReadUInt32LittleEndian( end ) != 0x06054b50 || ReadUInt32LittleEndian( end[4..] ) != 0
			|| ReadUInt16LittleEndian( end[20..] ) != 0 ) return null;

		var count = ReadUInt16LittleEndian( end[10..] );
		var size = ReadUInt32LittleEndian( end[12..] );
		var offset = ReadUInt32LittleEndian( end[16..] );
		long limit = (long)offset + size;
		if ( offset == uint.MaxValue || size > 128 << 20 || limit > file.Length - end.Length ) return null;

		// Spawn icon keys are 54 or 55 bytes plus the fixed 46 byte central directory header.
		var index = new BakeCacheIndex( file, count == ushort.MaxValue ? (int)(size / 100) : count );
		file.Position = offset;
		Span<byte> header = stackalloc byte[46];
		Span<byte> name = stackalloc byte[MaxNameBytes];
		while ( file.Position < limit )
		{
			if ( limit - file.Position < header.Length ) return null;
			file.ReadExactly( header );
			if ( ReadUInt32LittleEndian( header ) != 0x02014b50 || ReadUInt32LittleEndian( header[8..] ) != 0
				|| ReadUInt32LittleEndian( header[30..] ) != 0 ) return null; // flags, compression, extra data or comment

			var length = ReadUInt32LittleEndian( header[24..] );
			var keyLength = ReadUInt16LittleEndian( header[28..] );
			var local = ReadUInt32LittleEndian( header[42..] );
			if ( keyLength > MaxNameBytes || keyLength > limit - file.Position || length > Array.MaxLength
				|| length != ReadUInt32LittleEndian( header[20..] ) || (long)local + 30 + keyLength + length > offset ) return null;

			var key = name[..keyLength];
			file.ReadExactly( key );
			if ( !Ascii.IsValid( key ) || !index.entries.TryAdd( XxHash3.HashToUInt64( key ), new( local, (int)length ) ) ) return null;
		}

		return Math.Min( index.entries.Count, ushort.MaxValue ) == count ? index : null;
	}

	internal bool TryGet( string key, out byte[] data )
	{
		data = null;
		if ( key.Length > MaxNameBytes || !Ascii.IsValid( key ) ) return false;
		Span<byte> name = stackalloc byte[key.Length];
		Encoding.ASCII.GetBytes( key, name );
		if ( !entries.TryGetValue( XxHash3.HashToUInt64( name ), out var entry ) ) return false;

		file.Position = entry.Offset;
		Span<byte> local = stackalloc byte[30 + key.Length];
		file.ReadExactly( local );
		if ( ReadUInt32LittleEndian( local ) != 0x04034b50 || ReadUInt32LittleEndian( local[6..] ) != 0
			|| ReadUInt32LittleEndian( local[18..] ) != entry.Length || ReadUInt32LittleEndian( local[22..] ) != entry.Length
			|| ReadUInt32LittleEndian( local[26..] ) != key.Length || !local[30..].SequenceEqual( name ) ) return false;

		var bytes = new byte[entry.Length];
		file.ReadExactly( bytes );
		data = bytes;
		return true;
	}

	internal void Close() => file.Dispose();
}
