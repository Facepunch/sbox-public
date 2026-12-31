using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Sandbox.AssetCompiler.Sources.Fbx;

/// <summary>
/// One value of a node. Numbers have both forms. An array in a binary file stays packed until <see cref="FbxNode.Numbers"/>
/// unpacks it: <see cref="Integer"/> is where it is.
/// </summary>
readonly record struct FbxValue( char Type, long Integer, double Number, object Data )
{
	public const char Text = 'S', Blob = 'R', TextArray = '*';

	public static FbxValue Of( long value ) => new( 'L', value, value, null );
	public static FbxValue Of( double value ) => new( 'D', double.IsFinite( value ) && Math.Abs( value ) < 9e18 ? (long)value : 0, value, null );
	public static FbxValue Of( string value ) => new( Text, 0, 0, value );

	public bool IsText => Type == Text;
	public bool IsNumber => Type is not (Text or Blob or TextArray) && char.IsUpper( Type );
	public bool IsArray => Type is TextArray or 'f' or 'd' or 'l' or 'i' or 'b' or 'c';
}

/// <summary>FBX files are trees of named nodes, each with a few values or one big array.</summary>
sealed class FbxNode( string name )
{
	const int ArrayHeader = 12;

	public string Name { get; } = name;

	public FbxValue[] Values { get; set; } = [];

	public List<FbxNode> Children { get; } = [];

	/// <summary>What packed arrays are in.</summary>
	public byte[] File { get; init; }

	public FbxNode Find( string name )
	{
		foreach ( var child in Children )
		{
			if ( child.Name == name ) return child;
		}
		return null;
	}

	public IEnumerable<FbxNode> FindAll( string name ) => Children.Where( x => x.Name == name );

	public string Text( int index ) => index < Values.Length ? Values[index].Data as string : null;

	public long Integer( int index, long fallback = 0 ) => index < Values.Length && Values[index].IsNumber ? Values[index].Integer : fallback;

	public double Number( int index, double fallback = 0 ) => index < Values.Length && Values[index].IsNumber ? Values[index].Number : fallback;

	/// <summary>A child's first value as text.</summary>
	public string ChildText( string name ) => Find( name )?.Text( 0 );

	/// <summary>A child's array, or null without one.</summary>
	public T[] ChildNumbers<T>( string name ) where T : unmanaged, INumber<T> => Find( name )?.Numbers<T>();

	/// <summary>Every number it has, whether they're one array or, as old files have them, separate values.</summary>
	public T[] Numbers<T>() where T : unmanaged, INumber<T>
	{
		if ( Values.Length > 0 && Values[0].IsArray ) return Unpack<T>( Values[0] );

		var numbers = new T[Values.Count( x => x.IsNumber )];
		var count = 0;
		foreach ( var value in Values )
		{
			if ( value.IsNumber ) numbers[count++] = value.Type is 'D' or 'F' ? T.CreateSaturating( value.Number ) : T.CreateTruncating( value.Integer );
		}
		return numbers;
	}

	T[] Unpack<T>( FbxValue value ) where T : unmanaged, INumber<T>
	{
		if ( value.Data is double[] parsed ) return Convert<double, T>( parsed );

		var header = File.AsSpan( (int)value.Integer );
		var count = BinaryPrimitives.ReadUInt32LittleEndian( header );
		var encoding = BinaryPrimitives.ReadUInt32LittleEndian( header[4..] );
		var stored = BinaryPrimitives.ReadInt32LittleEndian( header[8..] );
		var size = value.Type switch { 'd' or 'l' => 8, 'f' or 'i' => 4, _ => 1 };

		// Deflate can't pack more than 1032 to 1, so a count beyond that is damage rather than a big mesh
		if ( count * (long)size > (encoding == 0 ? stored : stored * 1040L + 1024) ) throw new InvalidDataException( $"{Name} is damaged" );

		var bytes = (int)count * size;
		if ( encoding == 0 ) return Convert<T>( value.Type, header.Slice( ArrayHeader, bytes ) );
		if ( encoding != 1 ) throw new InvalidDataException( $"{Name} is packed in a way nothing reads ({encoding})" );

		using var source = new MemoryStream( File, (int)value.Integer + ArrayHeader, stored );
		using var inflate = new ZLibStream( source, CompressionMode.Decompress );

		// The usual case, where what's stored is what's wanted, needs no copy
		if ( value.Type == TypeOf<T>() )
		{
			var result = GC.AllocateUninitializedArray<T>( (int)count );
			inflate.ReadExactly( MemoryMarshal.AsBytes( result.AsSpan() ) );
			return result;
		}

		var unpacked = GC.AllocateUninitializedArray<byte>( bytes );
		inflate.ReadExactly( unpacked );
		return Convert<T>( value.Type, unpacked );
	}

	static char TypeOf<T>() => typeof( T ) == typeof( double ) ? 'd' : typeof( T ) == typeof( float ) ? 'f' : typeof( T ) == typeof( long ) ? 'l' : typeof( T ) == typeof( int ) ? 'i' : '\0';

	static T[] Convert<T>( char type, ReadOnlySpan<byte> bytes ) where T : unmanaged, INumber<T> => type switch
	{
		'd' => Convert<double, T>( MemoryMarshal.Cast<byte, double>( bytes ) ),
		'f' => Convert<float, T>( MemoryMarshal.Cast<byte, float>( bytes ) ),
		'l' => Convert<long, T>( MemoryMarshal.Cast<byte, long>( bytes ) ),
		'i' => Convert<int, T>( MemoryMarshal.Cast<byte, int>( bytes ) ),
		_ => Convert<byte, T>( bytes ),
	};

	static T[] Convert<TFrom, T>( ReadOnlySpan<TFrom> from ) where TFrom : unmanaged, INumber<TFrom> where T : unmanaged, INumber<T>
	{
		if ( typeof( TFrom ) == typeof( T ) ) return MemoryMarshal.Cast<TFrom, T>( from ).ToArray();

		var result = new T[from.Length];
		for ( var i = 0; i < result.Length; i++ ) result[i] = T.CreateSaturating( from[i] );
		return result;
	}

	public override string ToString() => $"{Name}: {string.Join( ", ", Values.Select( x => x.Data ?? x.Number ) )}";
}
