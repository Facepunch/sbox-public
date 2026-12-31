using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Sandbox;

public static class Kv3TextSerializer
{
	public static Kv3Document Parse( string sourceText )
	{
		ArgumentNullException.ThrowIfNull( sourceText );
		return new Parser( sourceText ).ParseDocument();
	}

	public static string Write( Kv3Document document )
	{
		ArgumentNullException.ThrowIfNull( document );
		return Writer.WriteDocument( document );
	}

	public static Kv3Value ParseValue( string sourceText )
	{
		ArgumentNullException.ThrowIfNull( sourceText );
		var document = Parse( $"{Writer.FormatHeader( Kv3Header.Generic )}\n{{\nvalue = {sourceText}\n}}\n" );
		if ( document.Root is not Kv3ObjectValue root || root.Members.Count != 1 )
			throw new Kv3ParseException( "KV3 value wrapper did not parse as an object.", 1, 1, 0 );

		return root.Members[0].Value;
	}

	public static string WriteValue( Kv3Value value )
	{
		ArgumentNullException.ThrowIfNull( value );
		return Writer.WriteStandaloneValue( value );
	}

	private sealed class Parser
	{
		/// <summary>Values inside each other are read by methods that call each other, so a file can't have any number of them.</summary>
		private const int MaxDepth = 512;

		private static readonly Regex HeaderRegex = new(
			"^kv3\\s+encoding:(?<encoding>[^\\s:]+):version\\{(?<encodingVersion>[^}]+)\\}\\s+format:(?<format>[^\\s:]+):version\\{(?<formatVersion>[^}]+)\\}$",
			RegexOptions.Compiled | RegexOptions.CultureInvariant );

		private readonly string _sourceText;
		private int _index;
		private int _line = 1;
		private int _column = 1;
		private int _depth;

		public Parser( string sourceText )
		{
			_sourceText = sourceText;
		}

		private bool IsAtEnd => _index >= _sourceText.Length;
		private char Current => _sourceText[_index];

		public Kv3Document ParseDocument()
		{
			if ( Match( '\uFEFF' ) )
				Advance();

			SkipWhitespace();

			var header = ParseHeader();

			SkipTrivia();
			var root = ParseValue();
			SkipTrivia();

			if ( !IsAtEnd )
				throw CreateError( $"Unexpected trailing content starting with {DescribeCurrentToken()}." );

			return new Kv3Document( header, root );
		}

		private Kv3Header ParseHeader()
		{
			if ( !Match( "<!--" ) )
				throw CreateError( "Expected KV3 header comment '<!-- ... -->' at the start of the document." );

			Advance( 4 );
			var commentStart = _index;

			while ( !IsAtEnd && !Match( "-->" ) )
			{
				Advance();
			}

			if ( IsAtEnd )
				throw CreateError( "Unterminated KV3 header comment." );

			var commentText = _sourceText[commentStart.._index].Trim();
			Advance( 3 );

			var match = HeaderRegex.Match( commentText );
			if ( !match.Success )
				throw CreateError( "Invalid KV3 header. Expected 'kv3 encoding:<name>:version{<guid>} format:<name>:version{<guid>}'." );

			var encodingName = match.Groups["encoding"].Value;
			var encodingVersion = match.Groups["encodingVersion"].Value;
			var formatName = match.Groups["format"].Value;
			var formatVersion = match.Groups["formatVersion"].Value;

			if ( !Guid.TryParse( encodingVersion, out _ ) )
				throw CreateError( $"Invalid KV3 encoding version GUID '{encodingVersion}'." );

			if ( !Guid.TryParse( formatVersion, out _ ) )
				throw CreateError( $"Invalid KV3 format version GUID '{formatVersion}'." );

			return new Kv3Header( encodingName, encodingVersion, formatName, formatVersion );
		}

		private Kv3Value ParseValue()
		{
			if ( ++_depth > MaxDepth )
				throw CreateError( $"Values are nested deeper than {MaxDepth}." );

			var value = ReadValue();
			_depth--;
			return value;
		}

		private Kv3Value ReadValue()
		{
			SkipTrivia();

			if ( IsAtEnd )
				throw CreateError( "Expected a value, but reached end of input." );

			if ( Match( '{' ) )
				return ParseObject();

			if ( Match( '[' ) )
				return ParseArray();

			if ( Match( "#[" ) )
				return ParseBlob();

			if ( Match( '"' ) )
				return new Kv3StringValue( ParseString( allowTripleQuoted: true ) );

			if ( TryParseSpecialFloat( out var specialFloat ) )
				return specialFloat;

			if ( Match( '-' ) || Match( '+' ) || char.IsDigit( Current ) )
				return ParseNumber();

			if ( IsIdentifierStart( Current ) )
			{
				var identifierPosition = _index;
				var identifierLine = _line;
				var identifierColumn = _column;
				var identifier = ParseIdentifier();
				SkipTrivia();

				if ( Match( '|' ) || Match( ':' ) )
				{
					var flags = ParseValueTags();
					Expect( ':', "Expected ':' after typed value identifier." );
					SkipTrivia();
					return new Kv3TypedValue( identifier, flags, ParseValue() );
				}

				if ( string.Equals( identifier, "true", StringComparison.OrdinalIgnoreCase ) )
					return new Kv3BooleanValue( true );

				if ( string.Equals( identifier, "false", StringComparison.OrdinalIgnoreCase ) )
					return new Kv3BooleanValue( false );

				if ( string.Equals( identifier, "null", StringComparison.OrdinalIgnoreCase ) )
					return Kv3NullValue.Instance;

				throw new Kv3ParseException(
					$"Unsupported bare identifier value '{identifier}'.",
					identifierLine,
					identifierColumn,
					identifierPosition );
			}

			throw CreateError( $"Unexpected token {DescribeCurrentToken()} while parsing a value." );
		}

		private Kv3ObjectValue ParseObject()
		{
			Expect( '{', "Expected '{' to start an object." );
			var members = new List<Kv3Member>();

			SkipTrivia();
			if ( TryConsume( '}' ) )
				return new Kv3ObjectValue( members );

			while ( true )
			{
				SkipTrivia();
				var key = ParseObjectKey();

				SkipTrivia();
				Expect( '=', "Expected '=' after object key." );
				SkipTrivia();

				var value = ParseValue();
				members.Add( new Kv3Member( key, value ) );

				SkipTrivia();

				if ( TryConsume( ',' ) )
				{
					SkipTrivia();
					if ( TryConsume( '}' ) )
						break;

					continue;
				}

				if ( TryConsume( '}' ) )
					break;

				if ( !IsStartOfObjectMember() )
					throw CreateError( "Expected another object member, a comma, or '}'." );
			}

			return new Kv3ObjectValue( members );
		}

		private Kv3ArrayValue ParseArray()
		{
			Expect( '[', "Expected '[' to start an array." );
			var values = new List<Kv3Value>();

			SkipTrivia();
			if ( TryConsume( ']' ) )
				return new Kv3ArrayValue( values );

			while ( true )
			{
				values.Add( ParseValue() );
				SkipTrivia();

				if ( TryConsume( ',' ) )
				{
					SkipTrivia();
					if ( TryConsume( ']' ) )
						break;

					continue;
				}

				if ( TryConsume( ']' ) )
					break;

				throw CreateError( "Expected ',' or ']' after array element." );
			}

			return new Kv3ArrayValue( values );
		}

		/// <summary>Bytes as pairs of hex digits, spaced however the writer liked.</summary>
		private Kv3BlobValue ParseBlob()
		{
			Advance();
			Advance();
			var digits = new StringBuilder();
			while ( true )
			{
				SkipTrivia();
				if ( IsAtEnd )
					throw CreateError( "Unterminated binary blob." );

				if ( TryConsume( ']' ) )
					break;

				if ( !char.IsAsciiHexDigit( Current ) )
					throw CreateError( $"Unexpected {DescribeCurrentToken()} in a binary blob." );

				digits.Append( Current );
				Advance();
			}

			if ( digits.Length % 2 != 0 )
				throw CreateError( "Binary blob has half a byte." );

			return new Kv3BlobValue( Convert.FromHexString( digits.ToString() ) );
		}

		private Kv3Value ParseNumber()
		{
			var tokenStart = _index;

			if ( Match( '-' ) || Match( '+' ) )
			{
				Advance();
			}

			if ( Match( "0x" ) || Match( "0X" ) )
				throw CreateError( "Hexadecimal numbers are not supported in this KV3 reader." );

			var hasWholeDigits = false;
			while ( !IsAtEnd && char.IsDigit( Current ) )
			{
				hasWholeDigits = true;
				Advance();
			}

			var isFloatingPoint = false;
			if ( !IsAtEnd && Match( '.' ) )
			{
				isFloatingPoint = true;
				Advance();
				var hasFractionDigits = false;
				while ( !IsAtEnd && char.IsDigit( Current ) )
				{
					hasFractionDigits = true;
					Advance();
				}

				if ( !hasWholeDigits && !hasFractionDigits )
					throw CreateError( "Invalid floating-point number literal." );
			}
			else if ( !hasWholeDigits )
			{
				throw CreateError( "Invalid number literal." );
			}

			if ( !IsAtEnd && (Match( 'e' ) || Match( 'E' )) )
			{
				isFloatingPoint = true;
				Advance();

				if ( !IsAtEnd && (Match( '+' ) || Match( '-' )) )
					Advance();

				var hasExponentDigits = false;
				while ( !IsAtEnd && char.IsDigit( Current ) )
				{
					hasExponentDigits = true;
					Advance();
				}

				if ( !hasExponentDigits )
					throw CreateError( "Invalid exponent in floating-point number literal." );
			}

			var suffixStart = _index;
			while ( !IsAtEnd && char.IsLetter( Current ) )
			{
				Advance();
			}

			if ( !IsAtEnd && !IsValueTerminator( Current ) )
				throw CreateError( $"Unexpected character {DescribeCurrentToken()} in numeric literal." );

			var token = _sourceText[tokenStart.._index];
			var suffix = _sourceText[suffixStart.._index];

			if ( isFloatingPoint )
			{
				if ( suffix.Length > 0 )
					throw CreateError( $"Unsupported floating-point suffix '{suffix}'." );

				if ( !double.TryParse( token, NumberStyles.Float, CultureInfo.InvariantCulture, out var number ) )
					throw CreateError( $"Invalid floating-point number '{token}'." );

				return new Kv3DoubleValue( number );
			}

			if ( suffix.Length > 0 )
				throw CreateError( $"Unsupported integer suffix '{suffix}'." );

			var integerText = token;
			if ( integerText.StartsWith( "-", StringComparison.Ordinal ) )
			{
				if ( !long.TryParse( integerText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var signedValue ) )
					throw CreateError( $"Invalid signed integer '{integerText}'." );

				return new Kv3IntValue( signedValue );
			}

			if ( integerText.StartsWith( "+", StringComparison.Ordinal ) )
				integerText = integerText[1..];

			if ( !ulong.TryParse( integerText, NumberStyles.None, CultureInfo.InvariantCulture, out var unsignedValue ) )
				throw CreateError( $"Invalid unsigned integer '{integerText}'." );

			return unsignedValue <= long.MaxValue
				? new Kv3IntValue( (long)unsignedValue )
				: new Kv3UIntValue( unsignedValue );
		}

		private string ParseString( bool allowTripleQuoted )
		{
			if ( allowTripleQuoted && Match( "\"\"\"" ) )
			{
				Advance( 3 );
				var builder = new StringBuilder();

				while ( !IsAtEnd )
				{
					if ( Match( "\\\"\"\"" ) )
					{
						builder.Append( "\"\"\"" );
						Advance( 4 );
						continue;
					}

					if ( Match( "\"\"\"" ) )
						break;

					if ( Match( '\r' ) )
					{
						builder.Append( '\n' );
						AdvanceMultilineCarriageReturn();
						continue;
					}

					builder.Append( Current );
					Advance();
				}

				if ( IsAtEnd )
					throw CreateError( "Unterminated triple-quoted string literal." );

				Advance( 3 );

				var value = builder.ToString();
				if ( value.StartsWith( '\n' ) )
					value = value[1..];
				if ( value.EndsWith( '\n' ) )
					value = value[..^1];

				return value;
			}

			Expect( '"', "Expected '\"' to start a string literal." );
			var text = new StringBuilder();

			while ( !IsAtEnd )
			{
				var current = Current;
				Advance();

				if ( current == '"' )
					return text.ToString();

				if ( current is '\n' or '\r' )
					throw CreateError( "Unexpected newline in string literal. Use escape sequences or triple quotes." );

				if ( current != '\\' )
				{
					text.Append( current );
					continue;
				}

				if ( IsAtEnd )
					throw CreateError( "Unterminated escape sequence in string literal." );

				var escape = Current;
				Advance();

				text.Append( escape switch
				{
					'n' => '\n',
					't' => '\t',
					_ => escape
				} );
			}

			throw CreateError( "Unterminated string literal." );
		}

		private bool TryParseSpecialFloat( out Kv3Value value )
		{
			if ( TryConsumeSpecialFloat( "nan" ) )
			{
				value = new Kv3DoubleValue( double.NaN );
				return true;
			}

			if ( TryConsumeSpecialFloat( "+inf" ) || TryConsumeSpecialFloat( "inf" ) )
			{
				value = new Kv3DoubleValue( double.PositiveInfinity );
				return true;
			}

			if ( TryConsumeSpecialFloat( "-inf" ) )
			{
				value = new Kv3DoubleValue( double.NegativeInfinity );
				return true;
			}

			value = null;
			return false;
		}

		private bool TryConsumeSpecialFloat( string text )
		{
			if ( _index + text.Length > _sourceText.Length ||
				string.Compare( _sourceText, _index, text, 0, text.Length, StringComparison.OrdinalIgnoreCase ) != 0 )
				return false;

			var end = _index + text.Length;
			if ( end < _sourceText.Length && !IsValueTerminator( _sourceText[end] ) )
				return false;

			Advance( text.Length );
			return true;
		}

		private List<string> ParseValueTags()
		{
			var tags = new List<string>();
			while ( true )
			{
				if ( !TryConsume( '|' ) )
					return tags;

				SkipTrivia();
				var tag = !IsAtEnd && IsIdentifierStart( Current )
					? ParseIdentifier()
					: throw CreateError( "Expected a KV3 value tag identifier." );

				tags.Add( tag );
				SkipTrivia();
			}
		}

		private string ParseObjectKey()
		{
			if ( IsAtEnd )
				throw CreateError( "Expected an object key but reached end of input." );

			if ( Match( '"' ) )
				return ParseString( allowTripleQuoted: false );

			if ( !IsIdentifierStart( Current ) )
				throw CreateError( $"Invalid object key start {DescribeCurrentToken()}." );

			return ParseIdentifier();
		}

		private string ParseIdentifier()
		{
			if ( IsAtEnd || !IsIdentifierStart( Current ) )
				throw CreateError( $"Expected identifier but found {DescribeCurrentToken()}." );

			var start = _index;
			Advance();

			while ( !IsAtEnd && IsIdentifierPart( Current ) )
				Advance();

			return _sourceText[start.._index];
		}

		private bool IsStartOfObjectMember()
		{
			return !IsAtEnd && (Match( '"' ) || IsIdentifierStart( Current ));
		}

		private void SkipTrivia()
		{
			while ( true )
			{
				SkipWhitespace();
				if ( IsAtEnd )
					return;

				if ( Match( "//" ) )
				{
					Advance( 2 );
					while ( !IsAtEnd && !Match( '\n' ) && !Match( '\r' ) )
						Advance();
					continue;
				}

				if ( Match( "/*" ) )
				{
					Advance( 2 );
					while ( !IsAtEnd && !Match( "*/" ) )
						Advance();

					if ( IsAtEnd )
						throw CreateError( "Unterminated block comment." );

					Advance( 2 );
					continue;
				}

				if ( Match( "<!--" ) )
				{
					Advance( 4 );
					while ( !IsAtEnd && !Match( "-->" ) )
						Advance();

					if ( IsAtEnd )
						throw CreateError( "Unterminated HTML comment." );

					Advance( 3 );
					continue;
				}

				return;
			}
		}

		private void SkipWhitespace()
		{
			while ( !IsAtEnd && char.IsWhiteSpace( Current ) )
				Advance();
		}

		private void Expect( char expected, string message )
		{
			if ( !TryConsume( expected ) )
				throw CreateError( message );
		}

		private bool TryConsume( char value )
		{
			if ( IsAtEnd || Current != value )
				return false;

			Advance();
			return true;
		}

		private bool Match( char value ) => !IsAtEnd && Current == value;

		private bool Match( string value )
		{
			if ( _index + value.Length > _sourceText.Length )
				return false;

			return string.CompareOrdinal( _sourceText, _index, value, 0, value.Length ) == 0;
		}

		private void Advance() => Advance( 1 );

		private void AdvanceMultilineCarriageReturn()
		{
			_index++;
			if ( !IsAtEnd && Current == '\n' )
				_index++;

			_line++;
			_column = 1;
		}

		private void Advance( int count )
		{
			for ( var i = 0; i < count; i++ )
			{
				if ( IsAtEnd )
					return;

				var current = _sourceText[_index];
				_index++;

				if ( current == '\r' )
				{
					if ( !IsAtEnd && _sourceText[_index] == '\n' )
						_index++;

					_line++;
					_column = 1;
					continue;
				}

				if ( current == '\n' )
				{
					_line++;
					_column = 1;
					continue;
				}

				_column++;
			}
		}

		private Kv3ParseException CreateError( string message ) => new( message, _line, _column, _index );

		private string DescribeCurrentToken()
		{
			if ( IsAtEnd )
				return "end of input";

			var current = Current;
			return current switch
			{
				'\n' => "newline",
				'\r' => "carriage return",
				'\t' => "tab",
				_ => $"'{current}'"
			};
		}

		private static bool IsIdentifierStart( char value ) => char.IsLetter( value ) || value == '_';
		private static bool IsIdentifierPart( char value ) => char.IsLetterOrDigit( value ) || value == '_';
		private static bool IsValueTerminator( char value ) => char.IsWhiteSpace( value ) || value is ',' or ']' or '}' or '/' or '<';
	}

	private static class Writer
	{
		public static string WriteStandaloneValue( Kv3Value value )
		{
			var builder = new StringBuilder();
			WriteValue( builder, value, indentLevel: 0 );
			return builder.ToString();
		}

		public static string WriteDocument( Kv3Document document )
		{
			var builder = new StringBuilder( 4096 );
			builder.Append( FormatHeader( document.Header ) );
			builder.AppendLine();
			WriteValue( builder, document.Root, indentLevel: 0 );
			builder.AppendLine();
			return builder.ToString();
		}

		public static string FormatHeader( Kv3Header header ) =>
			$"<!-- kv3 encoding:{header.EncodingName}:version{{{header.EncodingVersion}}} format:{header.FormatName}:version{{{header.FormatVersion}}} -->";

		private static void WriteValue( StringBuilder builder, Kv3Value value, int indentLevel )
		{
			switch ( value )
			{
				case Kv3NullValue:
					builder.Append( "null" );
					return;
				case Kv3BooleanValue booleanValue:
					builder.Append( booleanValue.Value ? "true" : "false" );
					return;
				case Kv3IntValue intValue:
					builder.Append( intValue.Value.ToString( CultureInfo.InvariantCulture ) );
					return;
				case Kv3UIntValue uintValue:
					builder.Append( uintValue.Value.ToString( CultureInfo.InvariantCulture ) );
					return;
				case Kv3DoubleValue doubleValue:
					builder.Append( FormatDouble( doubleValue.Value ) );
					return;
				case Kv3StringValue stringValue:
					WriteString( builder, stringValue.Value );
					return;
				case Kv3BlobValue blobValue:
					WriteBlob( builder, blobValue.Value, indentLevel );
					return;
				case Kv3ArrayValue arrayValue:
					WriteArray( builder, arrayValue, indentLevel );
					return;
				case Kv3ObjectValue objectValue:
					WriteObject( builder, objectValue, indentLevel );
					return;
				case Kv3TypedValue typedValue:
					WriteTypedValue( builder, typedValue, indentLevel );
					return;
			}

			throw new InvalidOperationException( $"Unsupported KV3 value type '{value.GetType().Name}'." );
		}

		private static void WriteObject( StringBuilder builder, Kv3ObjectValue objectValue, int indentLevel )
		{
			if ( objectValue.Members.Count == 0 )
			{
				builder.Append( "{ }" );
				return;
			}

			builder.AppendLine( "{" );

			for ( var i = 0; i < objectValue.Members.Count; i++ )
			{
				var member = objectValue.Members[i];
				WriteIndent( builder, indentLevel + 1 );
				WriteObjectKey( builder, member.Name );
				builder.Append( " = " );
				WriteValue( builder, member.Value, indentLevel + 1 );
				builder.AppendLine();
			}

			WriteIndent( builder, indentLevel );
			builder.Append( '}' );
		}

		private static void WriteArray( StringBuilder builder, Kv3ArrayValue arrayValue, int indentLevel )
		{
			if ( arrayValue.Values.Count == 0 )
			{
				builder.Append( "[ ]" );
				return;
			}

			builder.AppendLine( "[" );

			for ( var i = 0; i < arrayValue.Values.Count; i++ )
			{
				WriteIndent( builder, indentLevel + 1 );
				WriteValue( builder, arrayValue.Values[i], indentLevel + 1 );
				builder.AppendLine( "," );
			}

			WriteIndent( builder, indentLevel );
			builder.Append( ']' );
		}

		private static void WriteBlob( StringBuilder builder, byte[] bytes, int indentLevel )
		{
			const int BytesPerLine = 32;
			builder.AppendLine();
			WriteIndent( builder, indentLevel );
			builder.AppendLine( "#[" );
			for ( var i = 0; i < bytes.Length; i += BytesPerLine )
			{
				WriteIndent( builder, indentLevel + 1 );
				foreach ( var value in bytes.AsSpan( i, Math.Min( BytesPerLine, bytes.Length - i ) ) )
					builder.Append( value.ToString( "X2", CultureInfo.InvariantCulture ) ).Append( ' ' );
				builder.AppendLine();
			}
			WriteIndent( builder, indentLevel );
			builder.Append( ']' );
		}

		private static void WriteTypedValue( StringBuilder builder, Kv3TypedValue typedValue, int indentLevel )
		{
			builder.Append( typedValue.TypeName );

			foreach ( var flag in typedValue.Flags )
			{
				builder.Append( '|' );
				builder.Append( flag );
			}

			builder.Append( ':' );
			WriteValue( builder, typedValue.Value, indentLevel );
		}

		private static void WriteObjectKey( StringBuilder builder, string key )
		{
			if ( IsIdentifier( key ) )
			{
				builder.Append( key );
				return;
			}

			WriteString( builder, key );
		}

		private static void WriteString( StringBuilder builder, string text )
		{
			builder.Append( '"' );

			foreach ( var current in text )
			{
				switch ( current )
				{
					case '"':
						builder.Append( "\\\"" );
						break;
					case '\\':
						builder.Append( "\\\\" );
						break;
					case '\n':
						builder.Append( "\\n" );
						break;
					case '\t':
						builder.Append( "\\t" );
						break;
					default:
						if ( char.IsControl( current ) )
							throw new InvalidOperationException( $"KV3 text cannot represent control character U+{(int)current:X4}." );

						builder.Append( current );
						break;
				}
			}

			builder.Append( '"' );
		}

		private static string FormatDouble( double value )
		{
			if ( double.IsNaN( value ) )
				return "nan";
			if ( double.IsPositiveInfinity( value ) )
				return "inf";
			if ( double.IsNegativeInfinity( value ) )
				return "-inf";

			var text = value.ToString( "R", CultureInfo.InvariantCulture );
			if ( text.IndexOf( '.' ) < 0 &&
				text.IndexOfAny( ['e', 'E'] ) < 0 )
			{
				text += ".0";
			}

			return text;
		}

		private static void WriteIndent( StringBuilder builder, int count )
		{
			for ( var i = 0; i < count; i++ )
			{
				builder.Append( '\t' );
			}
		}

		private static bool IsIdentifier( string value )
		{
			if ( string.IsNullOrEmpty( value ) )
				return false;

			if ( !IsIdentifierStart( value[0] ) )
				return false;

			for ( var i = 1; i < value.Length; i++ )
			{
				if ( !IsIdentifierPart( value[i] ) )
					return false;
			}

			return true;
		}

		// Native only reads ASCII names unquoted
		private static bool IsIdentifierStart( char value ) => char.IsAsciiLetter( value ) || value == '_';
		private static bool IsIdentifierPart( char value ) => char.IsAsciiLetterOrDigit( value ) || value == '_';
	}
}
