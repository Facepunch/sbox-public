using System.Buffers.Binary;
using System.Text;
using Sandbox.AssetCompiler.Compression;

namespace Sandbox.AssetCompiler;

/// <summary>
/// Writes KV3 in the engine's binary encoding (version 2), which every compiled resource stores its data in. Values are kept
/// apart by size, with their types and all strings in one control stream, then compressed when that is worth it.
/// </summary>
public sealed class Kv3BinaryWriter
{
	const uint Marker = 'K' << 24 | 'V' << 16 | '3' << 8 | 2;
	const uint EndMarker = 0xFFEEDD00;
	const int FrameSize = 16 * 1024;
	const int SmallestCompressed = 256;

	internal enum Kind : byte
	{
		Null = 1,
		Bool,
		Int64,
		UInt64,
		Double,
		String,
		Blob,
		Array,
		Table,
		UniformArray,
		Int32,
		UInt32,
		True,
		False,
		IntZero,
		IntOne,
		DoubleZero,
		DoubleOne,
	}

	internal const byte HasFlags = 1 << 7;
	internal const byte ResourceFlag = 1 << 0;

	readonly MemoryStream control = new(), ones = new(), fours = new(), eights = new();
	readonly Dictionary<string, int> strings = new( StringComparer.Ordinal );
	readonly List<byte[]> blobs = [];
	int tables, arrays;

	/// <param name="root">The data.</param>
	/// <param name="format">What the data is (<see cref="Kv3Format"/>).</param>
	/// <param name="compress">Compress it if that saves at least a twentieth.</param>
	public static byte[] Write( Kv3Value root, Guid format, bool compress = true ) => new Kv3BinaryWriter().WriteDocument( root, format, compress );

	byte[] WriteDocument( Kv3Value root, Guid format, bool compress )
	{
		Gather( root );
		Put( fours, (uint)strings.Count );
		foreach ( var text in strings.Keys )
		{
			control.Write( Encoding.UTF8.GetBytes( text ) );
			control.WriteByte( 0 );
		}
		WriteValue( root );

		var data = new MemoryStream();
		ones.WriteTo( data );
		while ( data.Length % 4 != 0 ) data.WriteByte( 0 );
		fours.WriteTo( data );
		while ( data.Length % 8 != 0 ) data.WriteByte( 0 );
		eights.WriteTo( data );
		control.WriteTo( data );
		foreach ( var blob in blobs ) Put( data, (uint)blob.Length );
		Put( data, EndMarker );

		var body = data.ToArray();
		var bytes = Join( blobs );
		var size = body.Length;
		var compressed = compress && Compress( ref body, ref bytes, ref size );

		var output = new MemoryStream( 64 + body.Length + bytes.Length + 4 );
		Put( output, Marker );
		output.Write( format.ToByteArray() );

		Span<byte> header = stackalloc byte[44];
		header.Clear();
		BinaryPrimitives.WriteUInt32LittleEndian( header, compressed ? 1u : 0 );
		BinaryPrimitives.WriteUInt16LittleEndian( header[6..], compressed ? (ushort)FrameSize : (ushort)0 );
		BinaryPrimitives.WriteUInt32LittleEndian( header[8..], (uint)ones.Length );
		BinaryPrimitives.WriteUInt32LittleEndian( header[12..], (uint)fours.Length / 4 );
		BinaryPrimitives.WriteUInt32LittleEndian( header[16..], (uint)eights.Length / 8 );
		BinaryPrimitives.WriteUInt32LittleEndian( header[20..], (uint)control.Length );
		BinaryPrimitives.WriteUInt16LittleEndian( header[24..], (ushort)Math.Min( tables, ushort.MaxValue ) );
		BinaryPrimitives.WriteUInt16LittleEndian( header[26..], (ushort)Math.Min( arrays, ushort.MaxValue ) );
		BinaryPrimitives.WriteUInt32LittleEndian( header[28..], (uint)size );
		BinaryPrimitives.WriteUInt32LittleEndian( header[32..], (uint)body.Length );
		BinaryPrimitives.WriteUInt32LittleEndian( header[36..], (uint)blobs.Count );
		BinaryPrimitives.WriteUInt32LittleEndian( header[40..], (uint)blobs.Sum( x => (long)x.Length ) );
		output.Write( header );

		output.Write( body );
		output.Write( bytes );
		if ( blobs.Count > 0 ) Put( output, EndMarker );
		return output.ToArray();
	}

	/// <summary>
	/// Blobs compress in frames a reader can take one at a time, whose sizes follow the data; then the data compresses whole.
	/// </summary>
	static bool Compress( ref byte[] body, ref byte[] bytes, ref int size )
	{
		if ( body.Length + bytes.Length < SmallestCompressed ) return false;

		var data = new MemoryStream();
		data.Write( body );
		var frames = new MemoryStream();
		if ( bytes.Length > 0 )
		{
			// A frame never crosses into the next blob
			var compressor = new Lz4Compressor( bytes );
			foreach ( var (start, length) in Frames( body, bytes ) )
				Put( data, (ushort)compressor.Compress( start, length, frames ) );
		}

		var packed = Lz4Compressor.Compress( data.ToArray() );
		var before = data.Length + bytes.Length;
		if ( before - (packed.Length + frames.Length) < before / 20 ) return false;

		size = (int)data.Length;
		body = packed;
		bytes = frames.ToArray();
		return true;
	}

	static IEnumerable<(int Start, int Length)> Frames( byte[] body, byte[] bytes )
	{
		// The blobs' lengths are the data's last values before its end marker, and add up to the bytes
		var lengths = new List<int>();
		var at = body.Length - 4;
		for ( long total = 0; total < bytes.Length; )
		{
			at -= 4;
			var length = BinaryPrimitives.ReadInt32LittleEndian( body.AsSpan( at ) );
			lengths.Insert( 0, length );
			total += length;
		}

		var start = 0;
		foreach ( var length in lengths )
		{
			for ( var done = 0; done < length; done += FrameSize )
				yield return (start + done, Math.Min( FrameSize, length - done ));
			start += length;
		}
	}

	static byte[] Join( List<byte[]> blobs )
	{
		var bytes = new byte[blobs.Sum( x => x.Length )];
		var at = 0;
		foreach ( var blob in blobs )
		{
			blob.CopyTo( bytes, at );
			at += blob.Length;
		}
		return bytes;
	}

	void Gather( Kv3Value value )
	{
		switch ( value.Untyped() )
		{
			case Kv3StringValue text:
				AddString( text.Value );
				break;
			case Kv3ArrayValue array:
				foreach ( var item in array.Values ) Gather( item );
				break;
			case Kv3ObjectValue obj:
				foreach ( var member in obj.Members )
				{
					AddString( member.Name );
					Gather( member.Value );
				}
				break;
		}
	}

	void AddString( string text )
	{
		if ( text.Length > 0 ) strings.TryAdd( text, strings.Count );
	}

	/// <summary>An empty string has no entry.</summary>
	int StringIndex( string text ) => text.Length > 0 ? strings[text] : -1;

	static byte FlagsOf( Kv3Value value ) => value is Kv3TypedValue typed && Kv3Format.IsResource( typed ) ? ResourceFlag : (byte)0;

	static Kind KindOf( Kv3Value value ) => value.Kind switch
	{
		Kv3ValueKind.Null => Kind.Null,
		Kv3ValueKind.Boolean => Kind.Bool,
		Kv3ValueKind.Int64 => Kind.Int64,
		Kv3ValueKind.UInt64 => Kind.UInt64,
		Kv3ValueKind.Double => Kind.Double,
		Kv3ValueKind.String => Kind.String,
		Kv3ValueKind.Blob => Kind.Blob,
		Kv3ValueKind.Array => Kind.Array,
		Kv3ValueKind.Object => Kind.Table,
		_ => throw new InvalidOperationException( $"KV3 can't store a {value.Kind}" ),
	};

	/// <summary>The smallest type that holds the value.</summary>
	static Kind Compact( Kind kind, Kv3Value value )
	{
		switch ( value )
		{
			case Kv3BooleanValue boolean:
				return boolean.Value ? Kind.True : Kind.False;
			case Kv3IntValue number:
				return number.Value switch { 0 => Kind.IntZero, 1 => Kind.IntOne, >= int.MinValue and <= int.MaxValue => Kind.Int32, _ => kind };
			case Kv3UIntValue number:
				return number.Value switch { 0 => Kind.IntZero, 1 => Kind.IntOne, <= uint.MaxValue => Kind.UInt32, _ => kind };
			case Kv3DoubleValue number:
				return number.Value == 0 ? Kind.DoubleZero : number.Value == 1 ? Kind.DoubleOne : kind;
			case Kv3ArrayValue { Values: [var first, ..] } array:
				var (type, flags) = (first.Untyped().Kind, FlagsOf( first ));
				return array.Values.TrueForAll( x => x.Untyped().Kind == type && FlagsOf( x ) == flags ) ? Kind.UniformArray : kind;
			default:
				return kind;
		}
	}

	void WriteValue( Kv3Value value )
	{
		var data = value.Untyped();
		var kind = Compact( KindOf( data ), data );
		WriteKind( kind, FlagsOf( value ) );
		WriteData( data, kind );
	}

	void WriteKind( Kind kind, byte flags )
	{
		control.WriteByte( flags != 0 ? (byte)((byte)kind | HasFlags) : (byte)kind );
		if ( flags != 0 ) control.WriteByte( flags );
	}

	void WriteData( Kv3Value value, Kind kind )
	{
		switch ( kind )
		{
			case Kind.Bool: ones.WriteByte( ((Kv3BooleanValue)value).Value ? (byte)1 : (byte)0 ); break;
			case Kind.Int64: Put( eights, (ulong)((Kv3IntValue)value).Value ); break;
			case Kind.UInt64: Put( eights, ((Kv3UIntValue)value).Value ); break;
			case Kind.Double: Put( eights, BitConverter.DoubleToUInt64Bits( ((Kv3DoubleValue)value).Value ) ); break;
			case Kind.Int32: Put( fours, (uint)(int)((Kv3IntValue)value).Value ); break;
			case Kind.UInt32: Put( fours, (uint)((Kv3UIntValue)value).Value ); break;
			case Kind.String: Put( fours, (uint)StringIndex( ((Kv3StringValue)value).Value ) ); break;
			case Kind.Blob: blobs.Add( ((Kv3BlobValue)value).Value ); break;

			case Kind.Array:
				arrays++;
				Put( fours, (uint)((Kv3ArrayValue)value).Values.Count );
				foreach ( var item in ((Kv3ArrayValue)value).Values ) WriteValue( item );
				break;

			case Kind.UniformArray:
				arrays++;
				var items = ((Kv3ArrayValue)value).Values;
				Put( fours, (uint)items.Count );

				// The compact type has to fit every item, or they all have the plain one
				var first = items[0].Untyped();
				var plain = KindOf( first );
				var itemKind = Compact( plain, first );
				if ( itemKind != plain && !items.TrueForAll( x => Compact( plain, x.Untyped() ) == itemKind ) )
					itemKind = plain;

				WriteKind( itemKind, FlagsOf( items[0] ) );
				foreach ( var item in items ) WriteData( item.Untyped(), itemKind );
				break;

			case Kind.Table:
				tables++;
				var members = ((Kv3ObjectValue)value).Members;
				Put( fours, (uint)members.Count );
				foreach ( var member in members )
				{
					Put( fours, (uint)StringIndex( member.Name ) );
					WriteValue( member.Value );
				}
				break;
		}
	}

	static void Put( Stream stream, ushort value )
	{
		Span<byte> bytes = stackalloc byte[2];
		BinaryPrimitives.WriteUInt16LittleEndian( bytes, value );
		stream.Write( bytes );
	}

	static void Put( Stream stream, uint value )
	{
		Span<byte> bytes = stackalloc byte[4];
		BinaryPrimitives.WriteUInt32LittleEndian( bytes, value );
		stream.Write( bytes );
	}

	static void Put( Stream stream, ulong value )
	{
		Span<byte> bytes = stackalloc byte[8];
		BinaryPrimitives.WriteUInt64LittleEndian( bytes, value );
		stream.Write( bytes );
	}
}
