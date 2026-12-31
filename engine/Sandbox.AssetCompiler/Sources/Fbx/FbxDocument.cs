using System.Buffers.Binary;
using System.Text;

namespace Sandbox.AssetCompiler.Sources.Fbx;

/// <summary>An FBX file's nodes, from its binary or text form, before anything is made of them.</summary>
sealed class FbxDocument
{
	const int MaxDepth = 64;

	static ReadOnlySpan<byte> BinaryMagic => "Kaydara FBX Binary  \0"u8;

	/// <summary>7400 for 7.4.</summary>
	public int Version { get; private set; }

	public bool IsText { get; private init; }

	/// <summary>Holds the file's top nodes.</summary>
	public FbxNode Root { get; private init; }

	public static FbxDocument Read( byte[] data )
	{
		var document = data.AsSpan().StartsWith( BinaryMagic ) ? ReadBinary( data ) : ReadText( data );
		return document.Root.Find( "Objects" ) is not null ? document : throw new InvalidDataException( "It has nothing in it, or isn't an FBX file" );
	}

	static FbxDocument ReadBinary( byte[] data )
	{
		const int header = 27;
		if ( data.Length < header ) throw new InvalidDataException( "The file is cut short" );

		var version = BinaryPrimitives.ReadInt32LittleEndian( data.AsSpan( 23 ) );
		var root = new FbxNode( "" );
		new BinaryNodes( data, version ).Read( root, header, data.Length, 0 );
		return new() { Version = version, Root = root };
	}

	static FbxDocument ReadText( byte[] data )
	{
		var root = new FbxNode( "" );
		var reader = new FbxText( data );
		reader.Read( root );
		var version = (int)(root.Find( "FBXHeaderExtension" )?.Find( "FBXVersion" )?.Integer( 0 ) ?? 0);
		return new() { Version = version > 0 ? version : reader.Version, IsText = true, Root = root };
	}

	/// <summary>
	/// Binary nodes start with where they end, how many values they have and how long those are, which became 64 bit in 7.5.
	/// </summary>
	sealed class BinaryNodes( byte[] data, int version )
	{
		readonly bool wide = version >= 7500;
		readonly Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> names = new Dictionary<string, string>().GetAlternateLookup<ReadOnlySpan<char>>();

		int HeaderSize => wide ? 25 : 13;

		static InvalidDataException Damaged() => new( "The file is damaged or cut short" );

		long Word( int offset, int index ) => wide
			? BinaryPrimitives.ReadInt64LittleEndian( data.AsSpan( offset + index * 8 ) )
			: BinaryPrimitives.ReadUInt32LittleEndian( data.AsSpan( offset + index * 4 ) );

		/// <summary>Nodes repeat a few hundred names.</summary>
		string Name( ReadOnlySpan<byte> bytes )
		{
			var text = (Span<char>)stackalloc char[bytes.Length];
			Encoding.Latin1.GetChars( bytes, text );
			if ( names.TryGetValue( text, out var name ) ) return name;
			return names[text] = text.ToString();
		}

		public void Read( FbxNode parent, int offset, int end, int depth )
		{
			if ( depth > MaxDepth ) throw Damaged();

			while ( offset < end )
			{
				if ( end - offset < HeaderSize ) throw Damaged();

				var nodeEnd = Word( offset, 0 );
				var valueCount = Word( offset, 1 );
				var valueBytes = Word( offset, 2 );
				var nameLength = data[offset + HeaderSize - 1];
				if ( nodeEnd == 0 && nameLength == 0 ) return;

				var values = offset + HeaderSize + nameLength;
				if ( nodeEnd > end || valueBytes < 0 || values + valueBytes > nodeEnd || valueCount < 0 || valueCount > valueBytes ) throw Damaged();

				var node = new FbxNode( Name( data.AsSpan( offset + HeaderSize, nameLength ) ) ) { File = data };
				node.Values = ReadValues( values, (int)(values + valueBytes), (int)valueCount );
				parent.Children.Add( node );
				Read( node, (int)(values + valueBytes), (int)nodeEnd, depth + 1 );
				offset = (int)nodeEnd;
			}
		}

		FbxValue[] ReadValues( int offset, int end, int count )
		{
			if ( count == 0 ) return [];

			var values = new FbxValue[count];
			for ( var i = 0; i < count; i++ )
			{
				if ( offset >= end ) throw Damaged();

				var type = (char)data[offset++];
				var size = type switch
				{
					'C' or 'B' or 'Z' => 1,
					'Y' => 2,
					'I' or 'F' => 4,
					'L' or 'D' => 8,
					'S' or 'R' => 4,
					'f' or 'd' or 'l' or 'i' or 'b' or 'c' => 12,
					_ => throw new InvalidDataException( $"The file has a value of type '{type}', which nothing reads" ),
				};
				if ( end - offset < size ) throw Damaged();

				var span = data.AsSpan( offset );
				values[i] = type switch
				{
					'C' or 'B' or 'Z' => new( type, span[0], span[0], null ),
					'Y' => FbxValue.Of( (long)BinaryPrimitives.ReadInt16LittleEndian( span ) ),
					'I' => FbxValue.Of( (long)BinaryPrimitives.ReadInt32LittleEndian( span ) ),
					'L' => FbxValue.Of( BinaryPrimitives.ReadInt64LittleEndian( span ) ),
					'F' => FbxValue.Of( (double)BinaryPrimitives.ReadSingleLittleEndian( span ) ),
					'D' => FbxValue.Of( BinaryPrimitives.ReadDoubleLittleEndian( span ) ),
					_ => new( type, offset, 0, null ),
				};
				offset += size;

				if ( type is 'S' or 'R' )
				{
					var length = BinaryPrimitives.ReadInt32LittleEndian( span );
					if ( length < 0 || length > end - offset ) throw Damaged();

					// Blobs are embedded textures, which nothing here wants
					if ( type == 'S' ) values[i] = FbxValue.Of( Encoding.UTF8.GetString( data, offset, length ) );
					offset += length;
				}
				else if ( char.IsLower( type ) )
				{
					var length = BinaryPrimitives.ReadInt32LittleEndian( span[8..] );
					if ( length < 0 || length > end - offset ) throw Damaged();
					offset += length;
				}
			}
			return values;
		}
	}
}
