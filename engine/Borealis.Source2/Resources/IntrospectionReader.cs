using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Borealis.Source2.Resources;

/// <summary>Read a DATA structure described by its embedded NTRO dictionary. Offsets are relative to the field storing them.</summary>
internal sealed class IntrospectionReader
{
	enum FieldType : ushort
	{
		Struct = 1, Enum = 2, ExternalReference = 3, SByte = 10, Byte = 11, Int16 = 12, UInt16 = 13,
		Int32 = 14, UInt32 = 15, UInt64 = 17, Float = 18, Vector2 = 21, Vector3 = 22, Vector4 = 23,
		Quaternion = 25, Fltx4 = 27, Boolean = 30, ResourceString = 31, Matrix3x4 = 33, Matrix3x4a = 36, Transform = 40, FourVectors = 44
	}

	const byte ResourcePointer = 3, ResourceArray = 4;
	readonly record struct Structure( int Size, uint Base, int Fields, int Count );
	readonly Dictionary<uint, Structure> structures = new();
	readonly Dictionary<ulong, string> references = new();
	readonly ReadOnlyMemory<byte> schema, data;
	readonly uint root;
	long remainingValues;
	readonly Dictionary<int, string> fieldNames = new();

	static ReadOnlyMemory<byte> Block( ResourceFile file, string name )
	{
		var (offset, size) = file.Find( name );
		return file.Data.AsMemory( offset, size );
	}

	public IntrospectionReader( ResourceFile file, string blockName = "DATA", string rootType = null )
	{
		schema = Block( file, "NTRO" );
		data = Block( file, blockName );
		remainingValues = 16L * data.Length + 256;
		var descriptors = schema.Span;
		var (first, count) = ArrayRange( descriptors, 4, 40 );
		if ( count == 0 ) throw new InvalidDataException( "Empty NTRO structure table" );
		root = rootType == null ? UInt( descriptors, first + 4 ) : 0;
		for ( int i = 0; i < count; i++ )
		{
			int at = first + i * 40;
			if ( rootType != null && String( descriptors, Relative( descriptors, at + 8 ) ) == rootType )
				root = UInt( descriptors, at + 4 );
			var (fields, length) = ArrayRange( descriptors, at + 28, 24 );
			structures.Add( UInt( descriptors, at + 4 ), new Structure( UShort( descriptors, at + 20 ), UInt( descriptors, at + 24 ), fields, length ) );
		}

		if ( rootType != null && root == 0 ) throw new InvalidDataException( $"Missing NTRO structure {rootType}" );

		if ( !file.Has( "RERL" ) ) return;
		var external = file.Block( "RERL" );
		var (start, total) = ArrayRange( external, 0, 16 );
		for ( int i = 0; i < total; i++ )
		{
			int at = start + i * 16;
			var id = BinaryPrimitives.ReadUInt64LittleEndian( external[at..] );
			var offset = BinaryPrimitives.ReadInt64LittleEndian( external[(at + 8)..] );
			if ( offset < -(at + 8L) || offset >= external.Length - (at + 8L) ) throw new InvalidDataException( "RERL name exceeds block" );
			references[id] = String( external, (int)(at + 8L + offset) );
		}
	}

	public Dictionary<string, object> Read() => Object( root, 0, 0 );

	Dictionary<string, object> Object( uint id, int at, int depth )
	{
		var result = new Dictionary<string, object>( StringComparer.Ordinal );
		Fields( result, id, at, depth );
		return result;
	}

	void Fields( Dictionary<string, object> result, uint id, int at, int depth )
	{
		if ( depth > 128 || --remainingValues < 0 ) throw new InvalidDataException( "NTRO structure nesting or size exceeds limit" );
		if ( !structures.TryGetValue( id, out var structure ) ) throw new InvalidDataException( $"Unknown NTRO structure {id:X8}" );
		var bytes = data.Span;
		Check( bytes, at, structure.Size );
		if ( structure.Base != 0 ) Fields( result, structure.Base, at, depth + 1 );
		var descriptors = schema.Span;
		if ( (remainingValues -= structure.Count) < 0 ) throw new InvalidDataException( "NTRO structure exceeds value limit" );
		for ( int i = 0; i < structure.Count; i++ )
		{
			int field = structure.Fields + i * 24;
			if ( !fieldNames.TryGetValue( field, out var name ) )
				fieldNames[field] = name = String( descriptors, Relative( descriptors, field ) );
			int pos = at + UShort( descriptors, field + 6 );
			int count = UShort( descriptors, field + 4 );
			var type = (FieldType)UShort( descriptors, field + 20 );
			uint typeId = UInt( descriptors, field + 16 );
			var (links, levels) = ArrayRange( descriptors, field + 8, 1 );
			bool array = count > 0;
			if ( levels == 1 && descriptors[links] == ResourcePointer )
			{
				result[name] = UInt( bytes, pos ) == 0 ? null : Value( type, typeId, Relative( bytes, pos ), depth );
				continue;
			}
			if ( levels != 0 )
			{
				if ( levels != 1 || descriptors[links] != ResourceArray ) throw new InvalidDataException( $"Unsupported NTRO indirection in {name}" );
				(pos, count) = ArrayRange( bytes, pos, 1 );
				array = true;
			}

			if ( !array )
			{
				result[name] = Value( type, typeId, pos, depth );
				continue;
			}

			if ( count == 0 ) { result[name] = Array.Empty<object>(); continue; }
			int stride = type switch
			{
				FieldType.Struct when structures.TryGetValue( typeId, out var nested ) => nested.Size,
				FieldType.ExternalReference or FieldType.UInt64 => 8,
				FieldType.SByte or FieldType.Byte or FieldType.Boolean => 1,
				FieldType.Int16 or FieldType.UInt16 => 2,
				FieldType.Enum or FieldType.UInt32 or FieldType.Int32 or FieldType.Float or FieldType.ResourceString => 4,
				FieldType.Vector2 => 8,
				FieldType.Vector3 => 12,
				FieldType.Vector4 or FieldType.Quaternion or FieldType.Fltx4 => 16,
				FieldType.Transform => 32,
				FieldType.Matrix3x4 or FieldType.Matrix3x4a or FieldType.FourVectors => 48,
				_ => throw new InvalidDataException( $"Unsupported NTRO array element {type}" )
			};
			Check( bytes, pos, (long)stride * count );
			if ( (remainingValues -= count) < 0 ) throw new InvalidDataException( "NTRO array exceeds value limit" );
			if ( type == FieldType.Byte ) { result[name] = bytes.Slice( pos, count ).ToArray(); continue; }
			var items = new object[count];
			for ( int j = 0; j < count; j++ ) items[j] = Value( type, typeId, pos + j * stride, depth );
			result[name] = items;
		}
	}

	object Value( FieldType type, uint id, int pos, int depth )
	{
		var bytes = data.Span;
		switch ( type )
		{
			case FieldType.Struct: return Object( id, pos, depth + 1 );
			case FieldType.ExternalReference:
				Check( bytes, pos, 8 );
				return references.GetValueOrDefault( BinaryPrimitives.ReadUInt64LittleEndian( bytes[pos..] ) );
			case FieldType.Boolean: Check( bytes, pos, 1 ); return bytes[pos] != 0;
			case FieldType.SByte: Check( bytes, pos, 1 ); return (int)(sbyte)bytes[pos];
			case FieldType.Byte: Check( bytes, pos, 1 ); return bytes[pos];
			case FieldType.Int16: return (int)(short)UShort( bytes, pos );
			case FieldType.UInt16: return (uint)UShort( bytes, pos );
			case FieldType.UInt32: return UInt( bytes, pos );
			case FieldType.UInt64:
				Check( bytes, pos, 8 );
				return BinaryPrimitives.ReadUInt64LittleEndian( bytes[pos..] );
			case FieldType.Enum:
			case FieldType.Int32: return (int)UInt( bytes, pos );
			case FieldType.Float: return BitConverter.Int32BitsToSingle( (int)UInt( bytes, pos ) );
			case FieldType.Vector2:
			case FieldType.Vector3:
			case FieldType.Vector4:
			case FieldType.Fltx4:
			case FieldType.Quaternion:
			case FieldType.Matrix3x4:
			case FieldType.Matrix3x4a:
			case FieldType.FourVectors:
			case FieldType.Transform:
				int components = type switch
				{
					FieldType.Vector2 => 2,
					FieldType.Vector3 => 3,
					FieldType.Transform => 8,
					FieldType.Matrix3x4 or FieldType.Matrix3x4a or FieldType.FourVectors => 12,
					_ => 4
				};
				Check( bytes, pos, components * 4 );
				var vector = new object[components];
				for ( int i = 0; i < components; i++ ) vector[i] = BinaryPrimitives.ReadSingleLittleEndian( bytes[(pos + i * 4)..] );
				return vector;
			case FieldType.ResourceString: return UInt( bytes, pos ) == 0 ? "" : String( bytes, Relative( bytes, pos ) );
			default: throw new InvalidDataException( $"Unsupported NTRO field type {type}" );
		}
	}

	static void Check( ReadOnlySpan<byte> bytes, int pos, long length )
	{
		if ( pos < 0 || length < 0 || pos + length > bytes.Length ) throw new InvalidDataException( "NTRO field exceeds block" );
	}

	static ushort UShort( ReadOnlySpan<byte> bytes, int pos )
	{
		Check( bytes, pos, 2 );
		return BinaryPrimitives.ReadUInt16LittleEndian( bytes[pos..] );
	}

	static uint UInt( ReadOnlySpan<byte> bytes, int pos )
	{
		Check( bytes, pos, 4 );
		return BinaryPrimitives.ReadUInt32LittleEndian( bytes[pos..] );
	}

	static int Relative( ReadOnlySpan<byte> bytes, int pos )
	{
		long target = pos + (long)(int)UInt( bytes, pos );
		if ( target < 0 || target > bytes.Length ) throw new InvalidDataException( "NTRO offset exceeds block" );
		return (int)target;
	}

	static (int Start, int Count) ArrayRange( ReadOnlySpan<byte> bytes, int pos, int stride )
	{
		int start = Relative( bytes, pos );
		uint count = UInt( bytes, pos + 4 );
		Check( bytes, start, (long)count * stride );
		return (start, (int)count);
	}

	static string String( ReadOnlySpan<byte> bytes, int pos )
	{
		var tail = bytes[pos..];
		int length = tail.IndexOf( (byte)0 );
		if ( length < 0 ) throw new InvalidDataException( "Unterminated NTRO string" );
		return Encoding.UTF8.GetString( tail[..length] );
	}
}
