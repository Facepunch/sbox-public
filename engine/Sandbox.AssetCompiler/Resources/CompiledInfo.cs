using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Sandbox.AssetCompiler.Resources;

/// <summary>What a compiled file says about itself, read without the rest of it.</summary>
/// <param name="Info">What it was built from, or null if it doesn't say.</param>
/// <param name="References">Resources the engine loads with it, by name.</param>
/// <param name="Id">The id it keeps when it's moved, or none.</param>
public sealed record CompiledInfo( EditInfo Info, IReadOnlyList<string> References, Guid Id )
{
	/// <summary>The header, block table and the blocks read here are at the start of nearly every file.</summary>
	const int FirstRead = 16 << 10;

	/// <summary>Reads a file, or returns null if it isn't there or isn't a compiled resource.</summary>
	public static CompiledInfo Read( string path )
	{
		try
		{
			using var file = File.OpenHandle( path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete );
			var length = RandomAccess.GetLength( file );
			var start = new byte[Math.Min( length, FirstRead )];
			Fill( file, start, 0 );
			return Read( start, length, ( offset, size ) =>
			{
				if ( offset + size <= start.Length ) return start.AsSpan( (int)offset, size ).ToArray();
				var block = new byte[size];
				Fill( file, block, offset );
				return block;
			} );
		}
		catch ( Exception exception ) when ( exception is IOException or UnauthorizedAccessException or InvalidDataException )
		{
			return null;
		}
	}

	/// <summary>Reads a compiled resource's bytes, or returns null if they aren't one.</summary>
	public static CompiledInfo Read( byte[] data )
	{
		try
		{
			return Read( data, data.Length, ( offset, size ) => data.AsSpan( (int)offset, size ).ToArray() );
		}
		catch ( InvalidDataException )
		{
			return null;
		}
	}

	static void Fill( SafeFileHandle file, Span<byte> buffer, long offset )
	{
		while ( !buffer.IsEmpty )
		{
			var read = RandomAccess.Read( file, buffer, offset );
			if ( read == 0 ) throw new InvalidDataException( "The file is cut short" );
			buffer = buffer[read..];
			offset += read;
		}
	}

	static CompiledInfo Read( ReadOnlySpan<byte> start, long length, Func<long, int, byte[]> read )
	{
		if ( start.Length < 16 || BinaryPrimitives.ReadUInt16LittleEndian( start[4..] ) != 12 ) throw new InvalidDataException( "Not a compiled resource" );

		// Its size without streamed data, which can be missing from the end
		if ( BinaryPrimitives.ReadUInt32LittleEndian( start ) > length ) throw new InvalidDataException( "The file is cut short" );

		var table = 8L + BinaryPrimitives.ReadInt32LittleEndian( start[8..] );
		var count = BinaryPrimitives.ReadInt32LittleEndian( start[12..] );
		if ( count is < 0 or > 4096 || table < 0 || table + count * 12L > length ) throw new InvalidDataException( "The block table runs off the end" );

		var entries = read( table, count * 12 );
		EditInfo info = null;
		IReadOnlyList<string> references = [];
		var id = Guid.Empty;
		for ( var i = 0; i < count; i++ )
		{
			var entry = entries.AsSpan( i * 12, 12 );
			var name = Encoding.ASCII.GetString( entry[..4] );
			if ( name is not ("REDI" or "RERL" or "GUID") ) continue;

			var offset = table + i * 12 + 4 + BinaryPrimitives.ReadInt32LittleEndian( entry[4..] );
			var size = BinaryPrimitives.ReadInt32LittleEndian( entry[8..] );
			if ( size < 0 || offset < 0 || offset + size > length ) throw new InvalidDataException( $"Block {name} runs off the end" );

			var block = read( offset, size );
			if ( name == "REDI" ) info = EditInfo.Read( block );
			else if ( name == "RERL" ) references = ReadReferences( block );
			else if ( size >= 16 ) id = new Guid( block.AsSpan( 0, 16 ) );
		}
		return new CompiledInfo( info, references, id );
	}

	static List<string> ReadReferences( ReadOnlySpan<byte> block )
	{
		var names = new List<string>();
		if ( block.Length < 8 ) return names;

		var start = BinaryPrimitives.ReadInt32LittleEndian( block );
		var count = BinaryPrimitives.ReadInt32LittleEndian( block[4..] );
		if ( count < 0 || start < 0 || start + count * 16L > block.Length ) throw new InvalidDataException( "References run off the end" );
		for ( var i = 0; i < count; i++ )
		{
			var at = start + i * 16 + 8;
			var name = at + BinaryPrimitives.ReadInt32LittleEndian( block[at..] );
			if ( name < 0 || name >= block.Length ) throw new InvalidDataException( "A reference's name is outside its block" );
			var text = block[name..];
			var end = text.IndexOf( (byte)0 );
			names.Add( Encoding.UTF8.GetString( end < 0 ? text : text[..end] ) );
		}
		return names;
	}
}
