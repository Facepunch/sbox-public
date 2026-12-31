using System.Buffers.Binary;
using System.Text;

namespace Sandbox.AssetCompiler.Resources;

/// <summary>
/// A compiled file as it's written: a header, a table of four character blocks, the blocks, then data the engine streams
/// in on its own (texture mips, sound samples). The engine finds blocks by name; models also refer to theirs by index.
/// </summary>
public sealed class CompiledResource
{
	const int HeaderSize = 16, EntrySize = 12, HeaderVersion = 12;

	public ushort Version { get; set; }

	public List<(string Name, byte[] Data, int Alignment)> Blocks { get; } = [];

	public byte[] Streaming { get; set; } = [];

	public void Add( string name, byte[] data, int alignment = 16 )
	{
		if ( name?.Length != 4 ) throw new ArgumentException( $"\"{name}\" isn't a four character block name", nameof( name ) );
		Blocks.Add( (name, data, alignment) );
	}

	/// <summary>The block naming the resources this one loads with it.</summary>
	public static byte[] References( IReadOnlyList<string> names )
	{
		var stream = new ResourceStream();
		stream.Allocate( 8 );
		var start = stream.Allocate( names.Count * 16, 8 );
		stream.SetArray( 0, start, names.Count );
		for ( var i = 0; i < names.Count; i++ )
		{
			stream.Set( start + i * 16, ResourceNames.Id( names[i] ) );
			stream.SetString( start + i * 16 + 8, names[i] );
		}
		return stream.ToArray();
	}

	public byte[] ToArray()
	{
		static int Align( int at, int alignment ) => checked(at + alignment - 1) / alignment * alignment;

		var size = HeaderSize + Blocks.Count * EntrySize;
		foreach ( var (_, data, alignment) in Blocks ) size = checked(Align( size, alignment ) + data.Length);

		var file = new byte[checked(size + Streaming.Length)];
		var span = file.AsSpan();
		BinaryPrimitives.WriteInt32LittleEndian( span, size );
		BinaryPrimitives.WriteUInt16LittleEndian( span[4..], HeaderVersion );
		BinaryPrimitives.WriteUInt16LittleEndian( span[6..], Version );
		BinaryPrimitives.WriteInt32LittleEndian( span[8..], Blocks.Count > 0 ? HeaderSize - 8 : 0 );
		BinaryPrimitives.WriteInt32LittleEndian( span[12..], Blocks.Count );

		var entry = HeaderSize;
		var at = HeaderSize + Blocks.Count * EntrySize;
		foreach ( var (name, data, alignment) in Blocks )
		{
			at = Align( at, alignment );
			Encoding.ASCII.GetBytes( name, span[entry..] );
			BinaryPrimitives.WriteInt32LittleEndian( span[(entry + 4)..], at - (entry + 4) );
			BinaryPrimitives.WriteInt32LittleEndian( span[(entry + 8)..], data.Length );
			data.CopyTo( span[at..] );
			entry += EntrySize;
			at += data.Length;
		}

		Streaming.CopyTo( file, size );
		return file;
	}
}
