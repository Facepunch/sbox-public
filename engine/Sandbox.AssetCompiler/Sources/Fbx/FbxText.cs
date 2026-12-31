using System.Buffers;
using System.Buffers.Text;
using System.Text;

namespace Sandbox.AssetCompiler.Sources.Fbx;

/// <summary>
/// The text form of an FBX file: <c>Name: value, value { children }</c>. Arrays are either that many values or, since 7.0,
/// <c>*count { a: values }</c>. Line breaks mean nothing.
/// </summary>
sealed class FbxText( byte[] data )
{
	const int MaxDepth = 64;

	/// <summary>Longer lists than this are arrays, and are kept as only their numbers.</summary>
	const int LongList = 16;

	static readonly SearchValues<byte> NameBytes = SearchValues.Create( "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-()|"u8 );
	static readonly SearchValues<byte> NumberBytes = SearchValues.Create( "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+-.#()"u8 );

	int position;

	/// <summary>From the comment files start with, such as "; FBX 6.1.0 project file".</summary>
	public int Version { get; private set; }

	public void Read( FbxNode root )
	{
		if ( data.AsSpan().StartsWith( "\uFEFF"u8 ) ) position = 3;
		ReadNodes( root, 0 );
		if ( position < data.Length ) throw Bad( "a } that closes nothing" );
	}

	InvalidDataException Bad( string what ) => new( $"There's {what} on line {data.AsSpan( 0, Math.Min( position, data.Length ) ).Count( (byte)'\n' ) + 1}" );

	void ReadNodes( FbxNode parent, int depth )
	{
		if ( depth > MaxDepth ) throw Bad( "too much nesting" );

		while ( Next() is var next and not (0 or (byte)'}') )
		{
			var name = ReadName() ?? throw Bad( "something that isn't a name" );
			var node = new FbxNode( name );
			if ( Next() == '*' ) ReadArray( node );
			else node.Values = ReadValues();

			if ( Next() == '{' )
			{
				position++;
				ReadNodes( node, depth + 1 );
				Close();
			}
			parent.Children.Add( node );
		}
	}

	void Close()
	{
		if ( Next() != '}' ) throw Bad( "a { that nothing closes" );
		position++;
	}

	/// <summary>The next byte that means something, or 0 at the end.</summary>
	byte Next()
	{
		while ( position < data.Length )
		{
			var c = data[position];
			if ( c == ';' ) SkipComment();
			else if ( c is > 32 ) return c;
			else position++;
		}
		return 0;
	}

	void SkipComment()
	{
		var rest = data.AsSpan( position );
		var length = rest.IndexOf( (byte)'\n' );
		var line = length < 0 ? rest : rest[..length];
		if ( Version == 0 && line.IndexOf( "FBX "u8 ) is >= 0 and var at && at + 9 <= line.Length )
		{
			var digits = line.Slice( at + 4, 5 );
			if ( digits[1] == '.' && digits[3] == '.' ) Version = (digits[0] - '0') * 1000 + (digits[2] - '0') * 100 + (digits[4] - '0') * 10;
		}
		position += line.Length;
	}

	/// <summary>A name and the colon after it. Null, with nothing read, if that isn't what's next.</summary>
	string ReadName()
	{
		var start = position;
		var quoted = data[position] == '"';
		string name;
		if ( quoted )
		{
			name = ReadString();
		}
		else
		{
			var length = data.AsSpan( position ).IndexOfAnyExcept( NameBytes );
			if ( length <= 0 ) return null;
			name = Encoding.UTF8.GetString( data, position, length );
			position += length;
		}

		if ( Next() == ':' )
		{
			position++;
			return name;
		}
		position = start;
		return null;
	}

	string ReadString()
	{
		var start = ++position;
		var length = data.AsSpan( start ).IndexOf( (byte)'"' );
		if ( length < 0 ) throw Bad( "text that never ends" );

		position += length + 1;
		var text = Encoding.UTF8.GetString( data, start, length );
		return text.Contains( '&' ) ? text.Replace( "&quot;", "\"" ).Replace( "&cr;", "\r" ).Replace( "&lf;", "\n" ) : text;
	}

	void ReadArray( FbxNode node )
	{
		position++;
		ReadNumber();
		if ( Next() != '{' ) throw Bad( "an array without anything in it" );
		position++;

		var numbers = new List<double>();
		if ( Next() is not (byte)'}' )
		{
			if ( ReadName() is null ) throw Bad( "something that isn't a name" );
			if ( Next() == '"' )
			{
				node.Values = ReadValues();
				Close();
				return;
			}
			if ( Next() is not (byte)'}' ) ReadNumbers( numbers );
		}
		Close();
		node.Values = [new( 'd', 0, 0, numbers.ToArray() )];
	}

	void ReadNumbers( List<double> numbers )
	{
		do
		{
			Next();
			numbers.Add( ReadNumber().Number );
		} while ( Comma() );
	}

	bool Comma()
	{
		if ( Next() != ',' ) return false;
		position++;
		return true;
	}

	FbxValue[] ReadValues()
	{
		var values = new List<FbxValue>();
		do
		{
			var next = Next();
			if ( next is 0 or (byte)'{' or (byte)'}' ) break;

			if ( next == '"' )
			{
				var start = position;
				var text = ReadString();
				if ( Next() == ':' )
				{
					position = start;
					break;
				}
				values.Add( FbxValue.Of( text ) );
				continue;
			}

			// A name rather than a value starts the next node when this one has no values
			if ( values.Count == 0 && char.IsAsciiLetter( (char)next ) )
			{
				var start = position;
				var isName = ReadName() is not null;
				position = start;
				if ( isName ) break;
			}

			values.Add( ReadNumber() );
			if ( values.Count == LongList && values.TrueForAll( x => x.IsNumber ) )
			{
				var numbers = new List<double>( 1024 );
				foreach ( var value in values ) numbers.Add( value.Number );
				if ( Comma() ) ReadNumbers( numbers );
				return [new( 'd', 0, 0, numbers.ToArray() )];
			}
		} while ( Comma() );
		return [.. values];
	}

	/// <summary>A number, or a word, which counts as its first letter.</summary>
	FbxValue ReadNumber()
	{
		var rest = data.AsSpan( position );
		var length = rest.IndexOfAnyExcept( NumberBytes );
		var token = length < 0 ? rest : rest[..length];
		if ( token.IsEmpty ) throw Bad( "something that isn't a value" );
		position += token.Length;

		if ( Utf8Parser.TryParse( token, out long integer, out var used ) && used == token.Length ) return FbxValue.Of( integer );
		if ( Utf8Parser.TryParse( token, out double number, out used ) && used == token.Length ) return FbxValue.Of( number );

		// The C library older exporters were built with writes these as 1.#INF and -1.#IND
		var word = Encoding.ASCII.GetString( token ).ToLowerInvariant();
		if ( word.Contains( "inf" ) ) return FbxValue.Of( word[0] == '-' ? double.NegativeInfinity : double.PositiveInfinity );
		if ( word.Contains( "nan" ) || word.Contains( "#ind" ) ) return FbxValue.Of( double.NaN );
		if ( char.IsAsciiLetter( (char)token[0] ) ) return new( 'C', token[0], token[0], null );
		throw Bad( $"\"{word}\", which isn't a number," );
	}
}
