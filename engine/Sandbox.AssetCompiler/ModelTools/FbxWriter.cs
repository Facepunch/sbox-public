using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace Sandbox.AssetCompiler.ModelTools;

/// <summary>
/// Writes the nodes of a binary FBX file, whose header says where each ends. Files have a checksum of when they were made,
/// so they're all said to be from the same moment.
/// </summary>
sealed class FbxWriter : IDisposable
{
	public const int Version = 7500;
	public const string CreationTime = "1970-01-01 10:00:00:000";

	/// <summary>What <see cref="CreationTime"/> comes to.</summary>
	public static byte[] FileId => [0x28, 0xb3, 0x2a, 0xeb, 0xb6, 0x24, 0xcc, 0xc2, 0xbf, 0xc8, 0xb0, 0x2a, 0xa9, 0x2b, 0xfc, 0xf1];

	static ReadOnlySpan<byte> FooterId => [0xfa, 0xbc, 0xab, 0x09, 0xd0, 0xc8, 0xd4, 0x66, 0xb1, 0x76, 0xfb, 0x83, 0x1c, 0xf7, 0x26, 0x7e];
	static ReadOnlySpan<byte> FooterEnd => [0xf8, 0x5a, 0x8c, 0x6a, 0xde, 0xf5, 0xd9, 0x7e, 0xec, 0xe9, 0x0c, 0xe3, 0x75, 0x8f, 0x29, 0x0b];

	/// <summary>Smaller arrays than this don't get smaller.</summary>
	const int CompressAbove = 128;
	const int HeaderSize = 25;

	readonly Stream stream;
	readonly BinaryWriter writer;
	readonly long start;
	readonly Stack<long> open = new();

	public FbxWriter( Stream stream )
	{
		this.stream = stream;
		start = stream.Position;
		writer = new( stream, Encoding.UTF8, leaveOpen: true );
		writer.Write( "Kaydara FBX Binary  \0\x1a\0"u8 );
		writer.Write( Version );
	}

	/// <summary>Writes the end of the file.</summary>
	public void Dispose()
	{
		writer.Write( new byte[HeaderSize] );
		writer.Write( FooterId );
		writer.Write( new byte[16 - (stream.Position - start) % 16] );
		writer.Write( 0 );
		writer.Write( Version );
		writer.Write( new byte[120] );
		writer.Write( FooterEnd );
		writer.Dispose();
	}

	/// <summary>Starts a node that others are in.</summary>
	/// <param name="values">Integers, doubles, letters, strings, bytes, or arrays of integers or doubles.</param>
	public void Open( string name, params ReadOnlySpan<object> values ) => open.Push( WriteStart( name, values ) );

	public void Close()
	{
		// What's in a node ends with an empty one
		writer.Write( new byte[HeaderSize] );
		WriteEnd( open.Pop() );
	}

	public void Write( string name, params ReadOnlySpan<object> values ) => WriteEnd( WriteStart( name, values ) );

	/// <summary>Writes a setting of an object.</summary>
	/// <param name="kind">Its type as programs show it, and then what sort that is, which few have.</param>
	public void Property( string name, (string Type, string Sort) kind, string flags, params ReadOnlySpan<object> values ) =>
		Write( "P", [name, kind.Type, kind.Sort, flags, .. values] );

	/// <summary>Gives where the node starts.</summary>
	long WriteStart( string name, ReadOnlySpan<object> values )
	{
		var node = stream.Position;
		writer.Write( 0L );
		writer.Write( (long)values.Length );
		writer.Write( 0L );
		writer.Write( name );
		var first = stream.Position;
		foreach ( var value in values ) Write( value );
		Patch( node + 16, stream.Position - first );
		return node;
	}

	void WriteEnd( long node ) => Patch( node, stream.Position - start );

	void Patch( long position, long value )
	{
		var end = stream.Position;
		stream.Position = position;
		writer.Write( value );
		stream.Position = end;
	}

	void Write( object value )
	{
		switch ( value )
		{
			case int number:
				writer.Write( (byte)'I' );
				writer.Write( number );
				break;
			case long number:
				writer.Write( (byte)'L' );
				writer.Write( number );
				break;
			case double number:
				writer.Write( (byte)'D' );
				writer.Write( number );
				break;
			case char letter:
				writer.Write( (byte)'C' );
				writer.Write( (byte)letter );
				break;
			case string text:
				WriteBytes( 'S', Encoding.UTF8.GetBytes( text ) );
				break;
			case byte[] bytes:
				WriteBytes( 'R', bytes );
				break;
			case int[] numbers:
				WriteArray( 'i', numbers.Length, MemoryMarshal.AsBytes( numbers.AsSpan() ) );
				break;
			case double[] numbers:
				WriteArray( 'd', numbers.Length, MemoryMarshal.AsBytes( numbers.AsSpan() ) );
				break;
			default:
				throw new ArgumentException( $"FBX files have no {value?.GetType()}" );
		}
	}

	void WriteBytes( char type, byte[] bytes )
	{
		writer.Write( (byte)type );
		writer.Write( bytes.Length );
		writer.Write( bytes );
	}

	void WriteArray( char type, int count, ReadOnlySpan<byte> bytes )
	{
		writer.Write( (byte)type );
		writer.Write( count );
		if ( bytes.Length <= CompressAbove )
		{
			writer.Write( 0 );
			writer.Write( bytes.Length );
			writer.Write( bytes );
			return;
		}

		writer.Write( 1 );
		var size = stream.Position;
		writer.Write( 0 );
		using ( var compressed = new ZLibStream( stream, CompressionLevel.Fastest, leaveOpen: true ) ) compressed.Write( bytes );
		var end = stream.Position;
		stream.Position = size;
		writer.Write( checked((uint)(end - size - 4)) );
		stream.Position = end;
	}
}
