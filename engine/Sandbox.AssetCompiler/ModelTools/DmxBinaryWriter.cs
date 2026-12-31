using System.Runtime.InteropServices;
using System.Text;
using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.ModelTools;

/// <summary>Writes a graph of elements as a binary DMX file, which <see cref="DmxFile"/> reads.</summary>
public static class DmxBinaryWriter
{
	const int EncodingVersion = 9;

	/// <summary>An array's type is this much more than that of what's in it.</summary>
	const int ArrayType = 0x20;

	/// <param name="format">What the data is ("model").</param>
	public static void Write( Stream stream, DmxElement root, string format, int version )
	{
		var elements = ElementsOf( root );
		var strings = new List<string>();
		var symbols = new Dictionary<string, int>();
		foreach ( var element in elements.Keys )
		{
			Symbol( element.Type );
			Symbol( element.Name ?? "" );
			foreach ( var (name, value) in element.Attributes )
			{
				Symbol( name );
				if ( value is string text ) Symbol( text );
			}
		}

		using var writer = new BinaryWriter( stream, Encoding.UTF8, leaveOpen: true );
		Text( $"<!-- dmx encoding binary {EncodingVersion} format {format} {version} -->\n" );

		// There's nothing to read before the rest of the file
		writer.Write( 0 );
		writer.Write( strings.Count );
		foreach ( var text in strings ) Text( text );

		writer.Write( elements.Count );
		foreach ( var element in elements.Keys )
		{
			writer.Write( Symbol( element.Type ) );
			writer.Write( Symbol( element.Name ?? "" ) );
			writer.Write( (element.Id == default ? Guid.NewGuid() : element.Id).ToByteArray() );
		}
		foreach ( var element in elements.Keys )
		{
			writer.Write( element.Attributes.Count );
			foreach ( var (name, value) in element.Attributes )
			{
				writer.Write( Symbol( name ) );
				Value( value );
			}
		}

		int Symbol( string text )
		{
			if ( !symbols.TryGetValue( text, out var symbol ) )
			{
				symbols.Add( text, symbol = strings.Count );
				strings.Add( text );
			}
			return symbol;
		}

		void Text( string text )
		{
			writer.Write( Encoding.UTF8.GetBytes( text ) );
			writer.Write( (byte)0 );
		}

		void Value( object value )
		{
			switch ( value )
			{
				case null: Element( null ); break;
				case DmxElement element: Element( element ); break;
				case int number: Type( 2 ); writer.Write( number ); break;
				case float number: Type( 3 ); writer.Write( number ); break;
				case bool isTrue: Type( 4 ); writer.Write( isTrue ); break;
				case string text: Type( 5 ); writer.Write( Symbol( text ) ); break;
				case Color32 color: Type( 8 ); Bytes( [color] ); break;
				case Vector2 vector: Type( 9 ); Bytes( [vector] ); break;
				case Vector3 vector: Type( 10 ); Bytes( [vector] ); break;
				case Vector4 vector: Type( 11 ); Bytes( [vector] ); break;
				case Rotation rotation: Type( 13 ); Bytes( [rotation] ); break;
				case DmxElement[] array:
					Count( 1, array );
					foreach ( var element in array ) writer.Write( element is null ? -1 : elements[element] );
					break;
				case string[] array:
					Count( 5, array );
					foreach ( var text in array ) Text( text );
					break;
				case int[] array: Count( 2, array ); Bytes( array ); break;
				case float[] array: Count( 3, array ); Bytes( array ); break;
				case Color32[] array: Count( 8, array ); Bytes( array ); break;
				case Vector2[] array: Count( 9, array ); Bytes( array ); break;
				case Vector3[] array: Count( 10, array ); Bytes( array ); break;
				case Vector4[] array: Count( 11, array ); Bytes( array ); break;
				case Rotation[] array: Count( 13, array ); Bytes( array ); break;
				default: throw new ArgumentException( $"DMX files have no {value.GetType()}" );
			}
		}

		void Type( int type ) => writer.Write( (byte)type );

		void Element( DmxElement element )
		{
			Type( 1 );
			writer.Write( element is null ? -1 : elements[element] );
		}

		void Count( int type, Array array )
		{
			Type( type + ArrayType );
			writer.Write( array.Length );
		}

		void Bytes<T>( ReadOnlySpan<T> values ) where T : unmanaged => writer.Write( MemoryMarshal.AsBytes( values ) );
	}

	/// <summary>Everything the root refers to, numbered from it.</summary>
	static OrderedDictionary<DmxElement, int> ElementsOf( DmxElement root )
	{
		var elements = new OrderedDictionary<DmxElement, int> { [root] = 0 };
		for ( var i = 0; i < elements.Count; i++ )
		{
			foreach ( var value in elements.GetAt( i ).Key.Attributes.Values )
			{
				if ( value is DmxElement one ) elements.TryAdd( one, elements.Count );
				if ( value is not DmxElement[] many ) continue;
				foreach ( var element in many )
				{
					if ( element is not null ) elements.TryAdd( element, elements.Count );
				}
			}
		}
		return elements;
	}
}
