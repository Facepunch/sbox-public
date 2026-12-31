using System;
using System.IO;
using System.Text;

namespace Editor;

/// <summary>
/// Reads the entity and model event classes the engine's .fgd files define.
/// </summary>
internal sealed class DefinitionFile
{
	readonly Dictionary<string, MapClass> _classes = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<string> _files = new( StringComparer.OrdinalIgnoreCase );

	string _path;
	string _text;
	int _position;
	Token _token;

	enum TokenType { End, Name, String, Symbol }

	readonly record struct Token( TokenType Type, string Text )
	{
		public bool Is( char symbol ) => Type == TokenType.Symbol && Text[0] == symbol;
	}

	/// <summary>
	/// Every class these files and what they include define, in order. A later definition of a class replaces an earlier one.
	/// </summary>
	public static List<MapClass> Read( params string[] paths )
	{
		var file = new DefinitionFile();
		foreach ( var path in paths ) file.ReadFile( path );
		return [.. file._classes.Values];
	}

	/// <summary>
	/// The classes this text defines. It can't include files.
	/// </summary>
	internal static List<MapClass> Parse( string text )
	{
		var file = new DefinitionFile { _path = "text", _text = text };
		file.ReadClasses();
		return [.. file._classes.Values];
	}

	void ReadFile( string path )
	{
		if ( !_files.Add( Path.GetFullPath( path ) ) ) return;

		var outer = (_path, _text, _position, _token);
		(_path, _text, _position) = (path, File.ReadAllText( path ), 0);
		ReadClasses();
		(_path, _text, _position, _token) = outer;
	}

	void ReadClasses()
	{
		Next();

		while ( _token.Type != TokenType.End )
		{
			Expect( '@' );
			var kind = TakeName();

			if ( kind.Equals( "include", StringComparison.OrdinalIgnoreCase ) )
				Include( Take( TokenType.String ) );
			else if ( ClassType( kind ) is { } type )
				ReadClass( type );
			else
				SkipDirective();
		}
	}

	// Found beside the file including it, or from the folder above
	void Include( string name )
	{
		var folder = Path.GetDirectoryName( Path.GetFullPath( _path ) );
		var path = Path.Combine( folder, name );
		if ( !File.Exists( path ) ) path = Path.Combine( folder, "..", name );
		ReadFile( path );
	}

	static GameDataClassType? ClassType( string kind ) => kind.ToLowerInvariant() switch
	{
		"baseclass" => GameDataClassType.BaseClass,
		"struct" => GameDataClassType.Struct,
		"overrideclass" => GameDataClassType.OverrideClass,
		"pointclass" => GameDataClassType.GenericPointClass,
		"solidclass" => GameDataClassType.GenericSolidClass,
		"npcclass" => GameDataClassType.NPCClass,
		"filterclass" => GameDataClassType.FilterClass,
		"moveclass" => GameDataClassType.MoveClass,
		"keyframeclass" => GameDataClassType.KeyframeClass,
		"pathclass" => GameDataClassType.PathClass,
		"pathnodeclass" => GameDataClassType.PathNodeClass,
		"cableclass" => GameDataClassType.CableClass,
		"modelgamedata" => GameDataClassType.ModelGameData,
		"modelbreakcommand" => GameDataClassType.ModelBreakCommand,
		"modelanimevent" => GameDataClassType.ModelAnimEvent,
		_ => null
	};

	void SkipDirective()
	{
		while ( _token.Type != TokenType.End && !_token.Is( '@' ) ) Next();
	}

	void ReadClass( GameDataClassType type )
	{
		var bases = new List<MapClass>();
		var helpers = new List<Tuple<string, string[]>>();

		// Editor helpers, of which only the base classes and what's for compiled models matter
		while ( !_token.Is( '=' ) )
		{
			var helper = TakeName();
			if ( _token.Is( '{' ) )
			{
				Skip( '{', '}' );
			}
			else if ( _token.Is( '(' ) )
			{
				if ( helper.ToLowerInvariant() is "game_data_list" or "suppress_from_model_kv" )
				{
					Next();
					var parameters = new List<string>();
					while ( !TryTake( ')' ) )
					{
						parameters.Add( TakeText() );
						TryTake( ',' );
					}
					helpers.Add( new( helper.ToLowerInvariant(), [.. parameters] ) );
					continue;
				}

				if ( !helper.Equals( "base", StringComparison.OrdinalIgnoreCase ) )
				{
					Skip( '(', ')' );
					continue;
				}

				Next();
				while ( !TryTake( ')' ) )
				{
					var name = TakeName();
					bases.Add( _classes.TryGetValue( name, out var found ) ? found : throw Error( $"unknown base class {name}" ) );
					TryTake( ',' );
				}
			}
		}

		Expect( '=' );
		var mapClass = new MapClass( TakeName() ) { ClassType = type, Description = "" };
		mapClass.DisplayName = mapClass.Name;
		mapClass.EditorHelpers.AddRange( helpers );
		if ( TryTake( ':' ) ) mapClass.Description = TakeText();

		foreach ( var from in bases )
		{
			foreach ( var variable in from.Variables ) AddVariable( mapClass, variable );
			mapClass.Inputs.AddRange( from.Inputs );
			mapClass.Outputs.AddRange( from.Outputs );
		}

		Expect( '[' );
		while ( !TryTake( ']' ) )
		{
			var name = TakeName();

			if ( name is "input" or "output" && !_token.Is( '(' ) )
				ReadInputOutput( mapClass, name == "input" );
			else
				AddVariable( mapClass, ReadVariable( name ) );
		}

		_classes.Remove( mapClass.Name );
		_classes[mapClass.Name] = mapClass;
	}

	static void AddVariable( MapClass mapClass, MapClassVariable variable )
	{
		var existing = mapClass.Variables.FindIndex( x => x.Name.Equals( variable.Name, StringComparison.OrdinalIgnoreCase ) );
		if ( existing >= 0 ) mapClass.Variables[existing] = variable;
		else mapClass.Variables.Add( variable );
	}

	void ReadInputOutput( MapClass mapClass, bool isInput )
	{
		InputOutputBase inOut = isInput ? new Input() : new Output();
		inOut.Name = TakeName();
		inOut.Type = InputOutputTypeOf( TakeTypeName() );
		inOut.Description = TryTake( ':' ) ? TakeText() : "";

		if ( isInput ) mapClass.Inputs.Add( (Input)inOut );
		else mapClass.Outputs.Add( (Output)inOut );
	}

	static InputOutputType InputOutputTypeOf( string type ) => type.ToLowerInvariant() switch
	{
		"void" => InputOutputType.Void,
		"integer" or "int" => InputOutputType.Int,
		"bool" or "boolean" => InputOutputType.Bool,
		"string" => InputOutputType.String,
		"float" => InputOutputType.Float,
		"vector" => InputOutputType.Vector,
		"target_destination" or "ehandle" => InputOutputType.EHandle,
		"color255" => InputOutputType.Color,
		"script" => InputOutputType.Script,
		_ => InputOutputType.Invalid
	};

	// name(type) { metadata } : "Title" : default : "description" = [ choices ]
	MapClassVariable ReadVariable( string name )
	{
		var variable = new MapClassVariable
		{
			Name = name,
			LongName = name,
			Description = "",
			PropertyTypeOverride = TakeTypeName(),
			DefaultValue = ""
		};

		if ( TryTake( '{' ) )
		{
			while ( !TryTake( '}' ) )
			{
				var key = TakeName();
				Expect( '=' );
				variable.Metadata[key] = TakeText();
			}

			variable.GroupName = variable.Metadata.GetValueOrDefault( "group" );
		}

		if ( TryTake( ':' ) )
		{
			if ( HasText ) variable.LongName = TakeText();

			if ( TryTake( ':' ) )
			{
				if ( HasText ) variable.DefaultValue = TakeText();
				if ( TryTake( ':' ) && HasText ) variable.Description = TakeText();
			}
		}

		if ( TryTake( '=' ) ) Skip( '[', ']' );
		return variable;
	}

	bool HasText => _token.Type is TokenType.String or TokenType.Name;

	// A value, or several strings joined by +
	string TakeText()
	{
		if ( !HasText ) throw Error( "expected a value" );
		var text = _token.Text;
		Next();

		while ( TryTake( '+' ) ) text += Take( TokenType.String );
		return text;
	}

	string TakeTypeName()
	{
		Expect( '(' );
		var type = TakeName();
		while ( TryTake( ':' ) ) type += ":" + TakeName();
		Expect( ')' );
		return type;
	}

	string TakeName() => Take( TokenType.Name );

	string Take( TokenType type )
	{
		if ( _token.Type != type ) throw Error( $"expected a {type.ToString().ToLowerInvariant()}" );
		var text = _token.Text;
		Next();
		return text;
	}

	bool TryTake( char symbol )
	{
		if ( !_token.Is( symbol ) ) return false;
		Next();
		return true;
	}

	void Expect( char symbol )
	{
		if ( !TryTake( symbol ) ) throw Error( $"expected {symbol}" );
	}

	void Skip( char open, char close )
	{
		Expect( open );
		for ( var depth = 1; depth > 0; Next() )
		{
			if ( _token.Type == TokenType.End ) throw Error( $"missing {close}" );
			if ( _token.Is( open ) ) depth++;
			else if ( _token.Is( close ) ) depth--;
		}
	}

	Exception Error( string message ) =>
		new InvalidDataException( $"{_path}({_text.AsSpan( 0, Math.Min( _position, _text.Length ) ).Count( '\n' ) + 1}): {message}, got \"{_token.Text}\"" );

	static bool IsNameCharacter( char c ) => char.IsLetterOrDigit( c ) || c is '_' or '.' or '-' or '$' or '&' or '#';

	void Next()
	{
		while ( _position < _text.Length )
		{
			if ( char.IsWhiteSpace( _text[_position] ) )
			{
				_position++;
			}
			else if ( string.CompareOrdinal( _text, _position, "//", 0, 2 ) == 0 )
			{
				var end = _text.IndexOf( '\n', _position );
				_position = end < 0 ? _text.Length : end;
			}
			else
			{
				break;
			}
		}

		if ( _position >= _text.Length )
		{
			_token = new( TokenType.End, "" );
			return;
		}

		var start = _position;
		if ( _text[start] == '"' )
		{
			var text = new StringBuilder();
			for ( _position++; _position < _text.Length && _text[_position] != '"'; _position++ )
			{
				// Only a quote and a line break are escaped: paths have plain backslashes
				if ( _text[_position] == '\\' && _position + 1 < _text.Length && _text[_position + 1] is '"' or 'n' )
					text.Append( _text[++_position] == 'n' ? '\n' : '"' );
				else
					text.Append( _text[_position] );
			}

			_position++;
			_token = new( TokenType.String, text.ToString() );
		}
		else if ( IsNameCharacter( _text[start] ) )
		{
			while ( _position < _text.Length && IsNameCharacter( _text[_position] ) ) _position++;
			_token = new( TokenType.Name, _text[start.._position] );
		}
		else
		{
			_token = new( TokenType.Symbol, _text[_position++].ToString() );
		}
	}
}
