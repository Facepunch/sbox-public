using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Sandbox.AssetCompiler.Sources;

/// <summary>
/// An element of a DMX file: a typed object whose attributes are values, other elements, or arrays of either. Numbers read as
/// <see cref="int"/>, <see cref="float"/>, <see cref="bool"/>, <see cref="ulong"/>, <see cref="byte"/>, <see cref="Vector2"/>,
/// <see cref="Vector3"/>, <see cref="Vector4"/>, <see cref="Angles"/>, <see cref="Rotation"/>, <see cref="Color32"/>,
/// <see cref="TimeSpan"/>, <see cref="Matrix"/> (as 16 floats) or <c>byte[]</c>, and arrays as arrays of those.
/// </summary>
public sealed class DmxElement( string type, string name = "" )
{
	readonly Dictionary<string, object> attributes = new( StringComparer.OrdinalIgnoreCase );

	public string Type { get; } = type;

	public string Name { get; set; } = name;

	public Guid Id { get; set; }

	public IReadOnlyDictionary<string, object> Attributes => attributes;

	public object this[string attribute]
	{
		get => attributes.GetValueOrDefault( attribute );
		set => attributes[attribute] = value;
	}

	/// <summary>An attribute's value, or <paramref name="fallback"/> if it has none of that type.</summary>
	public T Get<T>( string attribute, T fallback = default ) => attributes.TryGetValue( attribute, out var value ) && value is T typed ? typed : fallback;

	/// <summary>An array attribute, or an empty one.</summary>
	public T[] Array<T>( string attribute ) => attributes.TryGetValue( attribute, out var value ) && value is T[] typed ? typed : [];

	/// <summary>The element an attribute refers to, or null.</summary>
	public DmxElement Element( string attribute ) => Get<DmxElement>( attribute );

	/// <summary>The elements an array attribute refers to, leaving out missing ones.</summary>
	public IEnumerable<DmxElement> Elements( string attribute ) => Array<DmxElement>( attribute ).Where( x => x is not null );

	public override string ToString() => $"{Type} \"{Name}\"";
}

/// <summary>
/// Valve's DMX files, which models, animation and texture settings are exported as: a graph of <see cref="DmxElement"/>
/// from its root, encoded as text (keyvalues2) or binary up to version 9.
/// </summary>
public sealed partial class DmxFile
{
	/// <summary>"binary", "keyvalues2" or "keyvalues2_noids".</summary>
	public string Encoding { get; private init; }

	public int EncodingVersion { get; private init; }

	/// <summary>What the data is ("model", "vtex").</summary>
	public string Format { get; private init; }

	public int FormatVersion { get; private init; }

	public DmxElement Root { get; private init; }

	[GeneratedRegex( @"^<!--\s*dmx encoding (\w+) (\d+) format (\w+) (\d+)\s*-->" )]
	private static partial Regex Header();

	static Match MatchHeader( ReadOnlySpan<byte> data ) => Header().Match( System.Text.Encoding.Latin1.GetString( data[..Math.Min( data.Length, 256 )] ) );

	public static bool IsDmx( ReadOnlySpan<byte> data ) => MatchHeader( data ).Success;

	/// <summary>Reads a file. One that's damaged throws <see cref="InvalidDataException"/>.</summary>
	public static DmxFile Read( byte[] data )
	{
		var header = MatchHeader( data );
		if ( !header.Success ) throw new InvalidDataException( "Not a DMX file" );

		var encoding = header.Groups[1].Value;
		var version = int.Parse( header.Groups[2].Value, CultureInfo.InvariantCulture );
		DmxElement root;
		try
		{
			root = encoding switch
			{
				"binary" when version is >= 1 and <= 9 => new BinaryReader( data, header.Length, version ).Read(),
				"keyvalues2" or "keyvalues2_noids" => new TextReader( System.Text.Encoding.UTF8.GetString( data, header.Length, data.Length - header.Length ) ).Read(),
				_ => throw new InvalidDataException( $"DMX encoding {encoding} {version} isn't supported" ),
			};
		}
		catch ( Exception exception ) when ( exception is ArgumentException or IndexOutOfRangeException or FormatException or OverflowException )
		{
			throw new InvalidDataException( "DMX file is damaged", exception );
		}

		return new DmxFile
		{
			Encoding = encoding,
			EncodingVersion = version,
			Format = header.Groups[3].Value,
			FormatVersion = int.Parse( header.Groups[4].Value, CultureInfo.InvariantCulture ),
			Root = root ?? throw new InvalidDataException( "DMX file has no elements" ),
		};
	}

	/// <summary>Attribute types, numbered as version 9 has them. An array type is <see cref="ArrayType"/> more.</summary>
	enum Kind
	{
		Element = 1, Int, Float, Bool, String, Binary, Time, Color, Vector2, Vector3, Vector4, Angles, Quaternion, Matrix, UInt64, UInt8,
	}

	const int ArrayType = 0x20;

	sealed class BinaryReader( byte[] data, int start, int version )
	{
		int at = start;
		string[] strings;

		public DmxElement Read()
		{
			// The header is a string too
			String();

			DmxElement prefix = null;
			if ( version >= 7 && Peek() is 0 or 1 && Int() == 1 )
			{
				// Attributes readable without the rest of the file, which name themselves rather than use the string table
				prefix = new DmxElement( "DmElement" );
				Attributes( prefix, [] );
			}

			if ( version >= 2 )
			{
				var count = version >= 4 ? Int() : UShort();
				Check( count, 1 );
				strings = new string[count];
				for ( var i = 0; i < strings.Length; i++ ) strings[i] = String();
			}

			var elements = new DmxElement[Check( Int(), 16 )];
			for ( var i = 0; i < elements.Length; i++ )
			{
				var type = Symbol();
				// A schema type that nothing used
				if ( version is >= 6 and < 8 ) Symbol();
				var name = version >= 4 ? Symbol() : String();
				elements[i] = new DmxElement( type, name ) { Id = new Guid( Bytes( 16 ) ) };
			}
			foreach ( var element in elements ) Attributes( element, elements );

			if ( elements.Length == 0 ) return prefix;
			if ( prefix is not null ) elements[0]["%prefix%"] = prefix;
			return elements[0];
		}

		void Attributes( DmxElement element, DmxElement[] elements )
		{
			// The least one takes is an empty name, its type and a byte
			var count = Check( Int(), 3 );
			for ( var i = 0; i < count; i++ )
			{
				var name = Symbol();
				int type = Bytes( 1 )[0];

				// Older files number arrays straight after the 14 values there were
				if ( version < 9 && type > 14 ) type = type - 14 + ArrayType;

				if ( type == (int)Kind.Time && version < 3 )
				{
					Bytes( 16 );
					continue;
				}

				var value = type > ArrayType ? ReadArray( (Kind)(type - ArrayType), elements ) : ReadValue( (Kind)type, elements, false );
				if ( name.Equals( "name", StringComparison.OrdinalIgnoreCase ) && value is string text ) element.Name = text;
				else element[name] = value;
			}
		}

		object ReadValue( Kind kind, DmxElement[] elements, bool inArray ) => kind switch
		{
			Kind.Element => Element( elements ),
			Kind.Int => Int(),
			Kind.Float => BitConverter.Int32BitsToSingle( Int() ),
			Kind.Bool => Bytes( 1 )[0] != 0,
			Kind.String => version >= 4 && strings is not null && !inArray ? Symbol() : String(),
			Kind.Binary => Bytes( Int() ).ToArray(),
			Kind.Time => TimeSpan.FromTicks( Int() * (TimeSpan.TicksPerMillisecond / 10) ),
			Kind.Color => Value<Color32>(),
			Kind.Vector2 => Value<Vector2>(),
			Kind.Vector3 => Value<Vector3>(),
			Kind.Vector4 => Value<Vector4>(),
			Kind.Angles => Value<Angles>(),
			Kind.Quaternion => Value<Rotation>(),
			Kind.Matrix => MemoryMarshal.Cast<byte, float>( Bytes( 64 ) ).ToArray(),
			Kind.UInt64 => Value<ulong>(),
			Kind.UInt8 => Bytes( 1 )[0],
			_ => throw new InvalidDataException( $"DMX attribute type {(int)kind} isn't known" ),
		};

		object ReadArray( Kind kind, DmxElement[] elements )
		{
			var count = Int();
			return kind switch
			{
				Kind.Int => Values<int>( count ),
				Kind.Float => Values<float>( count ),
				Kind.Color => Values<Color32>( count ),
				Kind.Vector2 => Values<Vector2>( count ),
				Kind.Vector3 => Values<Vector3>( count ),
				Kind.Vector4 => Values<Vector4>( count ),
				Kind.Angles => Values<Angles>( count ),
				Kind.Quaternion => Values<Rotation>( count ),
				Kind.UInt64 => Values<ulong>( count ),
				Kind.UInt8 => Values<byte>( count ),
				Kind.Element => Each<DmxElement>(),
				Kind.Bool => Each<bool>(),
				Kind.String => Each<string>(),
				Kind.Binary => Each<byte[]>(),
				Kind.Time => Each<TimeSpan>(),
				Kind.Matrix => Each<float[]>(),
				_ => throw new InvalidDataException( $"DMX attribute type {(int)kind + ArrayType} isn't known" ),
			};

			T[] Each<T>()
			{
				var items = new T[Check( count, 1 )];
				for ( var i = 0; i < items.Length; i++ ) items[i] = (T)ReadValue( kind, elements, true );
				return items;
			}
		}

		DmxElement Element( DmxElement[] elements )
		{
			var index = Int();
			if ( index == -1 ) return null;
			if ( index != -2 ) return elements[index];

			// One in another file, by its id
			String();
			return null;
		}

		string Symbol()
		{
			if ( strings is null ) return String();
			var index = version >= 5 ? Int() : UShort();
			return index == -1 ? "" : strings[index];
		}

		int Peek() => BinaryPrimitives.ReadInt32LittleEndian( data.AsSpan( at ) );

		int Int() => BinaryPrimitives.ReadInt32LittleEndian( Bytes( 4 ) );

		int UShort() => BinaryPrimitives.ReadUInt16LittleEndian( Bytes( 2 ) );

		T Value<T>() where T : unmanaged => MemoryMarshal.Read<T>( Bytes( Marshal.SizeOf<T>() ) );

		T[] Values<T>( int count ) where T : unmanaged => MemoryMarshal.Cast<byte, T>( Bytes( checked(count * Marshal.SizeOf<T>()) ) ).ToArray();

		/// <summary>A count of things that each take up some of what's left of the file.</summary>
		int Check( int count, int size ) => count >= 0 && (long)count * size <= data.Length - at ? count : throw new InvalidDataException( $"DMX file has {count} of something, past its end" );

		ReadOnlySpan<byte> Bytes( int count )
		{
			if ( count < 0 || count > data.Length - at ) throw new InvalidDataException( "DMX file is cut short" );
			at += count;
			return data.AsSpan( at - count, count );
		}

		string String()
		{
			var length = data.AsSpan( at ).IndexOf( (byte)0 );
			if ( length < 0 ) throw new InvalidDataException( "DMX file is cut short" );
			var text = System.Text.Encoding.UTF8.GetString( data, at, length );
			at += length + 1;
			return text;
		}
	}

	sealed class TextReader( string text )
	{
		/// <summary>Elements inside each other are read by a method that calls itself, so a file can't have any number of them.</summary>
		const int MaxDepth = 512;

		readonly Dictionary<Guid, DmxElement> elements = [];
		readonly List<Action> references = [];
		int at, depth;

		public DmxElement Read()
		{
			DmxElement root = null;
			while ( Next() is { } type )
			{
				var element = Element( type );

				// Attributes readable on their own come before the file's elements
				if ( !type.Equals( "$prefix_element$", StringComparison.OrdinalIgnoreCase ) ) root ??= element;
			}
			foreach ( var resolve in references ) resolve();
			return root;
		}

		DmxElement Element( string type )
		{
			if ( ++depth > MaxDepth ) throw new InvalidDataException( $"DMX file has elements nested deeper than {MaxDepth}, at line {Line()}" );
			var element = new DmxElement( type );
			Expect( "{" );
			while ( true )
			{
				var name = Required();
				if ( name == "}" && !quoted ) break;

				var kind = Required();
				if ( kind.EndsWith( "_array", StringComparison.OrdinalIgnoreCase ) )
				{
					element[name] = Array( kind[..^6].ToLowerInvariant() );
					continue;
				}

				switch ( kind.ToLowerInvariant() )
				{
					case "elementid":
						element.Id = Guid.TryParse( Required(), out var id ) ? id : default;
						if ( element.Id != default ) elements[element.Id] = element;
						break;
					case "element":
						element[name] = null;
						if ( Guid.TryParse( Required(), out var other ) ) references.Add( () => element[name] = elements.GetValueOrDefault( other ) );
						break;
					case var known when Known( known ):
						var value = Value( known, Required() );
						if ( name.Equals( "name", StringComparison.OrdinalIgnoreCase ) && value is string called ) element.Name = called;
						else element[name] = value;
						break;
					default:
						element[name] = Element( kind );
						break;
				}
			}
			depth--;
			return element;
		}

		object Array( string kind )
		{
			Expect( "[" );
			if ( kind == "element" )
			{
				DmxElement[] list = null;
				var items = new List<DmxElement>();
				while ( Item() is { } item )
				{
					if ( item.Equals( "element", StringComparison.OrdinalIgnoreCase ) )
					{
						var index = items.Count;
						items.Add( null );
						if ( Guid.TryParse( Required(), out var id ) ) references.Add( () => list[index] = elements.GetValueOrDefault( id ) );
					}
					else items.Add( Element( item ) );
				}

				// References fill the array once every element is known
				return list = [.. items];
			}

			var values = new List<object>();
			while ( Item() is { } item ) values.Add( Value( kind, item ) );
			var array = System.Array.CreateInstance( Value( kind, null ).GetType(), values.Count );
			for ( var i = 0; i < values.Count; i++ ) array.SetValue( values[i], i );
			return array;
		}

		static bool Known( string kind ) => kind is "int" or "float" or "bool" or "string" or "binary" or "time" or "color" or "vector2" or "vector3"
			or "vector4" or "qangle" or "quaternion" or "matrix" or "uint64" or "uint8";

		/// <summary>Reads a value, or for null a default one of the same type.</summary>
		static object Value( string kind, string text )
		{
			float[] Floats( int count )
			{
				var numbers = (text ?? "").Split( (char[])null, StringSplitOptions.RemoveEmptyEntries );
				var values = new float[count];
				for ( var i = 0; i < Math.Min( count, numbers.Length ); i++ ) values[i] = Float( numbers[i] );
				return values;
			}

			return kind switch
			{
				"int" => (int)Integer( text ),
				"float" => text is null ? 0f : Float( text ),
				"bool" => text is not null && (text.Equals( "true", StringComparison.OrdinalIgnoreCase ) || Integer( text ) != 0),
				"string" => text ?? "",
				"binary" => Convert.FromHexString( string.Concat( (text ?? "").Where( x => !char.IsWhiteSpace( x ) ) ) ),
				"time" => TimeSpan.FromSeconds( text is null ? 0 : Float( text ) ),
				"color" => Floats( 4 ) is var c ? new Color32( (byte)c[0], (byte)c[1], (byte)c[2], (byte)c[3] ) : default,
				"vector2" => Floats( 2 ) is var v ? new Vector2( v[0], v[1] ) : default,
				"vector3" => Floats( 3 ) is var v ? new Vector3( v[0], v[1], v[2] ) : default,
				"vector4" => Floats( 4 ) is var v ? new Vector4( v[0], v[1], v[2], v[3] ) : default,
				"qangle" => Floats( 3 ) is var v ? new Angles( v[0], v[1], v[2] ) : default,
				"quaternion" => Floats( 4 ) is var v ? new Rotation( v[0], v[1], v[2], v[3] ) : default,
				"matrix" => Floats( 16 ),
				"uint64" => text is null ? 0ul : text.StartsWith( "0x", StringComparison.OrdinalIgnoreCase ) ? Convert.ToUInt64( text, 16 ) : ulong.Parse( text, CultureInfo.InvariantCulture ),
				"uint8" => (byte)Integer( text ),
				_ => throw new InvalidDataException( $"DMX attribute type {kind} isn't known" ),
			};
		}

		static float Float( string text ) => float.TryParse( text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value ) ? value : 0;

		static long Integer( string text ) => long.TryParse( text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value ) ? value : 0;

		/// <summary>The next thing in an array, or null at its end.</summary>
		string Item()
		{
			var item = Required();
			return item == "]" && !quoted ? null : item;
		}

		void Expect( string token )
		{
			if ( Required() is var found && found != token ) throw new InvalidDataException( $"DMX file has \"{found}\" where {token} should be, at line {Line()}" );
		}

		string Required() => Next() ?? throw new InvalidDataException( "DMX file is cut short" );

		int Line() => text.AsSpan( 0, Math.Min( at, text.Length ) ).Count( '\n' ) + 1;

		/// <summary>Whether the last token was in quotes, so isn't a bracket.</summary>
		bool quoted;

		string Next()
		{
			while ( at < text.Length )
			{
				var c = text[at];
				if ( char.IsWhiteSpace( c ) || c is ',' or '\0' or '\uFEFF' ) at++;
				else if ( c == '/' && at + 1 < text.Length && text[at + 1] == '/' )
				{
					while ( at < text.Length && text[at] != '\n' ) at++;
				}
				else break;
			}
			if ( at >= text.Length ) return null;

			quoted = text[at] == '"';
			if ( !quoted )
			{
				if ( text[at] is '{' or '}' or '[' or ']' ) return text[at++].ToString();
				var bare = at;
				while ( at < text.Length && !char.IsWhiteSpace( text[at] ) && text[at] is not (',' or '{' or '}' or '[' or ']' or '"') ) at++;
				return text[bare..at];
			}

			var start = ++at;
			while ( at < text.Length && text[at] is not ('"' or '\\') ) at++;
			if ( at < text.Length && text[at] == '"' ) return text[start..at++];

			var builder = new StringBuilder( text, start, at - start, 256 );
			while ( at < text.Length && text[at] != '"' )
			{
				if ( text[at] != '\\' || at + 1 >= text.Length )
				{
					builder.Append( text[at++] );
					continue;
				}

				// An unknown escape is a Windows path someone didn't escape
				var escaped = text[at + 1];
				var plain = escaped switch { 'n' => '\n', 't' => '\t', 'r' => '\r', '"' => '"', '\\' => '\\', '\'' => '\'', _ => '\0' };
				if ( plain == '\0' ) builder.Append( '\\' ).Append( escaped );
				else builder.Append( plain );
				at += 2;
			}
			if ( at >= text.Length ) throw new InvalidDataException( "DMX file has a string that doesn't end" );
			at++;
			return builder.ToString();
		}
	}
}
