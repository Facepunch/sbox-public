using System.IO;

namespace Borealis.Source2.Resources;

public static partial class Kv3
{
	readonly record struct Counts( int Bytes, int Shorts, int Ints, int Eights );

	sealed class Values
	{
		public readonly ByteReader Bytes, Shorts, Ints, Eights;
		public readonly int End;

		// Version 0 interleaves names, types and values in one stream.
		public Values( ByteReader stream ) => Bytes = Shorts = Ints = Eights = stream;

		public Values( byte[] data, Counts counts, int offset, uint version )
		{
			ByteReader Section( int count, int width )
			{
				long start = count > 0 || (width == 8 && version < Version5)
					? ((long)offset + width - 1) & -width : offset;
				long end = start + (long)count * width;
				if ( end > data.Length ) throw new InvalidDataException( "KV3 values run past their buffer" );
				offset = (int)end;
				return new ByteReader( data, (int)start, offset );
			}

			Bytes = Section( counts.Bytes, 1 );
			Shorts = Section( counts.Shorts, 2 );
			Ints = Section( counts.Ints, 4 );
			Eights = Section( counts.Eights, 8 );
			End = offset;
		}
	}

	// Shared boxes for the values that repeat most (flags, small ints, zero and one), which documents hold by the
	// thousand; boxes are immutable, so every reader can hand out the same ones
	static readonly object True = true, False = false, LongZero = 0L, LongOne = 1L, DoubleZero = 0.0, DoubleOne = 1.0;
	static readonly object FloatZero = 0f, FloatOne = 1f;
	const int SmallMax = 255;
	static readonly object[] IntBoxes = BoxRange( i => i - 1 ), UIntBoxes = BoxRange( i => (uint)i );

	static object[] BoxRange<T>( Func<int, T> make )
	{
		var boxes = new object[SmallMax + 1];
		for ( int i = 0; i < boxes.Length; i++ ) boxes[i] = make( i );
		return boxes;
	}

	// Ints from -1, uints from 0
	static object Box( int value ) => (uint)(value + 1) <= SmallMax ? IntBoxes[value + 1] : value;
	static object Box( uint value ) => value <= SmallMax ? UIntBoxes[value] : value;
	static object Box( long value ) => value == 0 ? LongZero : value == 1 ? LongOne : value;

	// By bits, so -0 keeps its sign
	static object Box( float value ) => BitConverter.SingleToInt32Bits( value ) switch { 0 => FloatZero, 0x3F800000 => FloatOne, _ => value };
	static object Box( double value ) => BitConverter.DoubleToInt64Bits( value ) switch { 0 => DoubleZero, 0x3FF0000000000000 => DoubleOne, _ => value };

	sealed class Parser
	{
		readonly Values values, auxiliary;
		readonly uint version;
		readonly ByteReader types, objectLengths;
		readonly string[] strings;
		readonly int valueLimit;
		int nextBlob, depth;
		public readonly int StringsStart;
		public byte[][] Blobs = [];

		public Parser( ByteReader stream )
		{
			version = Version0;
			values = new Values( stream );
			types = stream;
			valueLimit = stream.Remaining;
			strings = ReadStrings( stream, stream );
		}

		public Parser( byte[] data, Counts counts, uint version, int? stringAndTypeBytes )
		{
			this.version = version;
			valueLimit = data.Length;
			values = new Values( data, counts, 0, version );
			StringsStart = values.End;
			var end = stringAndTypeBytes.HasValue ? (long)StringsStart + stringAndTypeBytes.Value : data.Length;
			if ( end > data.Length ) throw new InvalidDataException( "KV3 string and type table exceeds buffer" );
			types = new ByteReader( data, StringsStart, (int)end );
			strings = ReadStrings( values.Ints, types );
		}

		public Parser( Values main, Values auxiliary, ByteReader types, ByteReader objectLengths )
		{
			version = Version5;
			values = main;
			this.auxiliary = auxiliary;
			this.types = types;
			this.objectLengths = objectLengths;
			valueLimit = types.Data.Length;
			strings = ReadStrings( auxiliary.Ints, auxiliary.Bytes );
		}

		static string[] ReadStrings( ByteReader counts, ByteReader text )
		{
			var result = new string[counts.Count( text.Remaining )];
			for ( int i = 0; i < result.Length; i++ ) result[i] = text.Terminated();
			return result;
		}

		byte Type()
		{
			var type = types.Byte();
			if ( (type & 0x80) == 0 ) return type;
			types.Skip( 1 );
			return (byte)(type & (version >= Version3 ? 0x3F : 0x7F));
		}

		string String( int index )
		{
			if ( index < 0 ) return "";
			if ( index >= strings.Length ) throw new InvalidDataException( $"KV3 string {index} of {strings.Length}" );
			return strings[index];
		}

		public object Root() => Value( Type() );

		object Value( byte type, Values lane = null )
		{
			if ( type is 8 or 9 or 10 || (type == 24 && version >= Version4) || (type == 25 && version == Version5) )
			{
				if ( ++depth > MaxDepth ) throw new InvalidDataException( $"KV3 values nested deeper than {MaxDepth}" );
				try
				{
					return Container( type );
				}
				finally
				{
					depth--;
				}
			}

			lane ??= values;
			switch ( type )
			{
				case 1: return null;
				case 2: return lane.Bytes.Byte() != 0 ? True : False;
				case 3: return Box( lane.Eights.Long() );
				case 4: return lane.Eights.ULong();
				case 5: return Box( BitConverter.Int64BitsToDouble( lane.Eights.Long() ) );
				case 6: return String( values.Ints.Int() );
				case 7 when version is Version0 or Version1: return values.Bytes.Bytes( values.Ints.Count( values.Bytes.Remaining ) );
				case 7:
					if ( nextBlob >= Blobs.Length ) throw new InvalidDataException( "KV3 blob value without a blob" );
					return Blobs[nextBlob++];
				case 11: return Box( lane.Ints.Int() );
				case 12: return Box( (uint)lane.Ints.Int() );
				case 13: return True;
				case 14: return False;
				case 15: return LongZero;
				case 16: return LongOne;
				case 17: return DoubleZero;
				case 18: return DoubleOne;
				case 19: return Box( BitConverter.Int32BitsToSingle( lane.Ints.Int() ) );
				case 20 when version >= Version4: return Box( (int)(short)lane.Shorts.UShort() );
				case 21 when version >= Version4: return Box( (uint)lane.Shorts.UShort() );
				case 22 when version >= Version4: return Box( (int)(sbyte)lane.Bytes.Byte() );
				case 23 when version >= Version4: return Box( (uint)lane.Bytes.Byte() );
				case 26 when version >= Version5: return UIntBoxes[0];
				case 27 when version >= Version5: return UIntBoxes[1];
				default: throw new InvalidDataException( $"KV3 value type {type} isn't supported" );
			}
		}

		// Arrays and objects: an array's members take a type each, an object's a name; a typed array's may take nothing at
		// all, so its count is held to the data's size
		object Container( byte type )
		{
			switch ( type )
			{
				case 8:
					var array = new object[values.Ints.Count( types.Remaining )];
					for ( int i = 0; i < array.Length; i++ ) array[i] = Value( Type() );
					return array;
				case 9:
					var count = (objectLengths ?? values.Ints).Count( values.Ints.Remaining / 4 );
					var obj = new Dictionary<string, object>( count, StringComparer.Ordinal );
					for ( int i = 0; i < count; i++ )
					{
						var name = String( values.Ints.Int() );
						obj[name] = Value( Type() );
					}

					return obj;
				default:
					var typed = new object[type >= 24 ? values.Bytes.Byte() : values.Ints.Count( valueLimit )];
					var elementType = Type();
					var lane = type == 25 ? auxiliary : values;
					for ( int i = 0; i < typed.Length; i++ ) typed[i] = Value( elementType, lane );
					return typed;
			}
		}
	}
}
