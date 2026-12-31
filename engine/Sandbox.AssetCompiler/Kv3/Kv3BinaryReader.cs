using System.Buffers.Binary;
using System.Text;
using Borealis.Source2.Compression;

namespace Sandbox.AssetCompiler;

using Kind = Kv3BinaryWriter.Kind;

/// <summary>
/// Reads the binary encodings sources can be in (versions 0 to 2). The runtime has a reader too, but one that doesn't say
/// which strings name resources.
/// </summary>
sealed class Kv3BinaryReader
{
	const uint Version0 = 0x03564B56, Version1 = 0x4B563301, Version2 = 0x4B563302;

	/// <summary>As deep as the runtime reads.</summary>
	const int MaxDepth = 256;

	/// <summary>The most a file can say it unpacks to, and the most items all its arrays and tables can have.</summary>
	const int MaxSize = 1 << 30, MaxItems = 1 << 24;

	/// <summary>Reads what's in some data from a place in it.</summary>
	sealed class Section
	{
		readonly byte[] data;

		public Section( byte[] data, long start = 0 )
		{
			if ( start > data.Length ) throw Damaged();
			this.data = data;
			At = (int)start;
		}

		public int At { get; private set; }

		public int Left => data.Length - At;

		public ReadOnlySpan<byte> Bytes( int count )
		{
			if ( count < 0 || count > Left ) throw Damaged();
			At += count;
			return data.AsSpan( At - count, count );
		}

		public ReadOnlySpan<byte> Rest() => Bytes( Left );

		public byte Byte() => Bytes( 1 )[0];

		public int UShort() => BinaryPrimitives.ReadUInt16LittleEndian( Bytes( 2 ) );

		public int Int() => BinaryPrimitives.ReadInt32LittleEndian( Bytes( 4 ) );

		public long Long() => BinaryPrimitives.ReadInt64LittleEndian( Bytes( 8 ) );

		/// <summary>A size, or how many there are of something.</summary>
		public int Size( int most = MaxSize ) => Int() is >= 0 and var size && size <= most ? size : throw Damaged();

		public string Text()
		{
			var length = data.AsSpan( At ).IndexOf( (byte)0 );
			var text = Encoding.UTF8.GetString( Bytes( length ) );
			At++;
			return text;
		}
	}

	readonly Section ones, fours, eights, control;
	readonly string[] strings;

	/// <summary>Version 2 has these after everything else.</summary>
	readonly Queue<byte[]> blobs;

	int depth, items;

	Kv3BinaryReader( Section ones, Section fours, Section eights, Section control, Queue<byte[]> blobs = null )
	{
		(this.ones, this.fours, this.eights, this.control, this.blobs) = (ones, fours, eights, control, blobs);
		var names = new List<string>();
		for ( var left = fours.Size(); left > 0; left-- ) names.Add( control.Text() );
		strings = [.. names];
	}

	static InvalidDataException Damaged() => new( "The KV3 data is damaged or cut short" );

	public static bool IsBinary( ReadOnlySpan<byte> file ) => file.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian( file ) is Version0 or Version1 or Version2;

	/// <exception cref="InvalidDataException">It's damaged.</exception>
	public static Kv3Document Read( byte[] file )
	{
		var section = new Section( file );
		var version = (uint)section.Int();
		if ( version == Version0 ) section.Bytes( 16 );
		var format = new Guid( section.Bytes( 16 ) );
		var root = version switch
		{
			Version0 => ReadVersion0( file ),
			Version1 => ReadVersion1( section ),
			_ => ReadVersion2( section ),
		};

		// Binary files have a format's id and not its name
		var generic = Kv3Header.Generic;
		return new( new( generic.EncodingName, generic.EncodingVersion, generic.FormatName, format.ToString() ), root );
	}

	/// <summary>Has everything in the order it's needed.</summary>
	static Kv3Value ReadVersion0( byte[] file )
	{
		var all = new Section( Borealis.Source2.Resources.Kv3.UnpackVersion0( file ) );
		return new Kv3BinaryReader( all, all, all, all ).ReadValue();
	}

	static Kv3Value ReadVersion1( Section file )
	{
		var isPacked = IsPacked( file.Int() );
		var (one, four, eight) = (file.Size(), file.Size(), file.Size());
		var size = file.Size();
		var data = isPacked ? Unpack( file.Rest(), size ) : file.Bytes( size ).ToArray();
		var (fours, eights, control) = Starts( one, four, eight );
		return new Kv3BinaryReader( new( data ), new( data, fours ), new( data, eights ), new( data, control ) ).ReadValue();
	}

	static Kv3Value ReadVersion2( Section file )
	{
		var isPacked = IsPacked( file.Int() );
		file.UShort();
		var frameSize = file.UShort();
		var (one, four, eight, controls) = (file.Size(), file.Size(), file.Size(), file.Size());
		file.Int();
		var (size, packedSize, blobCount, blobBytes) = (file.Size(), file.Size(), file.Size(), file.Size());
		var data = isPacked ? Unpack( file.Bytes( packedSize ), size ) : file.Bytes( size ).ToArray();
		var (fours, eights, control) = Starts( one, four, eight );

		var blobs = new Queue<byte[]>();
		if ( blobCount > 0 )
		{
			// Their lengths, a marker, and then the size of each frame they're packed in
			var lengths = new Section( data, control + controls );
			var frames = new Section( data, control + controls + blobCount * 4L + 4 );
			if ( blobBytes > MostUnpacked( file.Left ) ) throw Damaged();
			var bytes = isPacked ? new byte[blobBytes] : file.Bytes( blobBytes ).ToArray();
			for ( var at = 0; isPacked && at < blobBytes; )
			{
				// Each repeats what's in the ones before it
				var end = Lz4.Decompress( file.Bytes( frames.UShort() ), bytes.AsSpan( 0, Math.Min( blobBytes, at + frameSize ) ), at );
				at = end > at ? end : throw Damaged();
			}

			var rest = new Section( bytes );
			for ( var i = 0; i < blobCount; i++ ) blobs.Enqueue( rest.Bytes( lengths.Int() ).ToArray() );
		}
		return new Kv3BinaryReader( new( data ), new( data, fours ), new( data, eights ), new( data, control ), blobs ).ReadValue();
	}

	static bool IsPacked( int compression ) => compression switch
	{
		0 => false,
		1 => true,
		_ => throw new InvalidDataException( $"KV3 compression {compression} isn't supported, only LZ4 is" ),
	};

	/// <summary>Where values of 4 and 8 bytes start, and types and strings.</summary>
	static (long Fours, long Eights, long Control) Starts( long one, long four, long eight )
	{
		var fours = (one + 3) & ~3;
		var eights = (fours + four * 4 + 7) & ~7;
		return (fours, eights, eights + eight * 8);
	}

	/// <summary>A byte can't stand for more than 255.</summary>
	static long MostUnpacked( int size ) => size * 255L + 64;

	static byte[] Unpack( ReadOnlySpan<byte> packed, int size )
	{
		if ( size > MostUnpacked( packed.Length ) ) throw Damaged();
		var data = new byte[size];
		return Lz4.Decompress( packed, data ) == size ? data : throw Damaged();
	}

	string StringAt( int index ) => index < 0 ? "" : index < strings.Length ? strings[index] : throw Damaged();

	/// <summary>How many items come next. Some take no space in the file, so its size doesn't limit them.</summary>
	int ItemCount()
	{
		var count = fours.Size( MaxItems - items );
		items += count;
		return count;
	}

	(Kind Kind, bool IsResource) ReadKind()
	{
		var kind = control.Byte();
		var flags = (kind & Kv3BinaryWriter.HasFlags) != 0 ? control.Byte() : 0;
		return ((Kind)(kind & ~Kv3BinaryWriter.HasFlags), (flags & Kv3BinaryWriter.ResourceFlag) != 0);
	}

	Kv3Value ReadValue()
	{
		var (kind, isResource) = ReadKind();
		return ReadValue( kind, isResource );
	}

	Kv3Value ReadValue( Kind kind, bool isResource )
	{
		if ( ++depth > MaxDepth ) throw new InvalidDataException( $"KV3 values are nested deeper than {MaxDepth}" );
		var value = ReadData( kind );
		depth--;
		return isResource ? new Kv3TypedValue( "resource", value ) : value;
	}

	Kv3Value ReadData( Kind kind )
	{
		switch ( kind )
		{
			case Kind.Null: return Kv3NullValue.Instance;
			case Kind.Bool: return ones.Byte() != 0;
			case Kind.True: return true;
			case Kind.False: return false;
			case Kind.Int64: return eights.Long();
			case Kind.Int32: return fours.Int();
			case Kind.IntZero: return 0;
			case Kind.IntOne: return 1;
			case Kind.UInt64: return (ulong)eights.Long();
			case Kind.UInt32: return (uint)fours.Int();
			case Kind.Double: return BitConverter.Int64BitsToDouble( eights.Long() );
			case Kind.DoubleZero: return 0.0;
			case Kind.DoubleOne: return 1.0;
			case Kind.String: return StringAt( fours.Int() );
			case Kind.Blob when blobs is null: return ones.Bytes( fours.Int() ).ToArray();
			case Kind.Blob: return blobs.TryDequeue( out var blob ) ? blob : throw Damaged();

			case Kind.Array:
				var array = new Kv3ArrayValue();
				for ( var left = ItemCount(); left > 0; left-- ) array.Add( ReadValue() );
				return array;

			case Kind.UniformArray:
				var same = new Kv3ArrayValue();
				var count = ItemCount();
				var (itemKind, isResource) = ReadKind();
				for ( ; count > 0; count-- ) same.Add( ReadValue( itemKind, isResource ) );
				return same;

			case Kind.Table:
				var table = new Kv3ObjectValue();
				for ( var left = ItemCount(); left > 0; left-- )
				{
					var name = StringAt( fours.Int() );
					table.Add( name, ReadValue() );
				}
				return table;

			default: throw Damaged();
		}
	}
}
