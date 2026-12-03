using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Borealis.Slang;

/// <summary>
/// VFX, converted shaders and authored modules can use <c>core/shaders/legacy</c>.
/// Engine Slang modules skip that directory when searching for headers.
/// With the engine loaded the set is read from native (<see cref="Embedded"/>), never from the folder.
/// </summary>
public static partial class LegacyShaders
{
	/// <summary>The folder's name under the engine's shaders folder.</summary>
	public const string Folder = "legacy";

	/// <summary>A file only the engine's shaders folder has, which finds it whether or not its <see cref="Folder"/> is there.</summary>
	const string EngineMarker = "sbox/pass.slangh";

	static Func<string, string> embedded;
	static readonly ConcurrentDictionary<string, string> embeddedTexts = new( StringComparer.OrdinalIgnoreCase );
	static readonly ConcurrentDictionary<string, bool> embeddedFolders = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// The set as native embeds it (engine2's packed copy, which ships instead of the folder): the text of the file with an
	/// include name under <see cref="Folder"/> (<c>common/pixel.hlsl</c>), or null. Set by the engine once native is loaded,
	/// after which the folder isn't read, whether it's there or not; null where native isn't loaded (offline builds, tool
	/// runs), which read the folder.
	/// </summary>
	public static Func<string, string> Embedded
	{
		get => embedded;
		set
		{
			embedded = value;
			embeddedTexts.Clear();
			embeddedFolders.Clear();
		}
	}

	/// <summary>
	/// The engine's shaders folder among <paramref name="searchPaths"/>: with the set <see cref="Embedded"/>, the first engine
	/// shaders folder; without it, the first that has a <see cref="Folder"/> folder; otherwise null.
	/// </summary>
	public static string EngineFolder( IEnumerable<string> searchPaths )
	{
		var paths = (searchPaths ?? []).ToList();
		foreach ( var path in paths )
		{
			if ( embedded is not null ? File.Exists( Path.Combine( path, EngineMarker ) ) : Directory.Exists( Path.Combine( path, Folder ) ) ) return Path.GetFullPath( path );
		}

		return null;
	}

	/// <summary>Whether <paramref name="path"/> is in an engine shaders folder's <see cref="Folder"/>, read from the <see cref="Embedded"/> set.</summary>
	public static bool IsEmbedded( string path ) => EmbeddedName( path ) is not null;

	/// <summary>
	/// The embedded text (<see cref="Embedded"/>) of the file at <paramref name="path"/>, when it's in an engine shaders
	/// folder's <see cref="Folder"/>; null for any other path, and for a name the set doesn't have.
	/// </summary>
	public static string EmbeddedText( string path )
	{
		var source = embedded;
		if ( source is null || EmbeddedName( path ) is not { } name ) return null;
		// As File.ReadAllText reads the file: without its byte order mark
		return embeddedTexts.GetOrAdd( name, n => source( n ) is { } text ? (text.StartsWith( '﻿' ) ? text[1..] : text) : null );
	}

	/// <summary>The include name of <paramref name="path"/> in the <see cref="Embedded"/> set (<c>common/pixel.hlsl</c>), or null.</summary>
	static string EmbeddedName( string path )
	{
		if ( embedded is null || string.IsNullOrEmpty( path ) ) return null;
		var full = Path.GetFullPath( path );
		for ( var folder = Path.GetDirectoryName( full ); folder is not null; folder = Path.GetDirectoryName( folder ) )
		{
			if ( !string.Equals( Path.GetFileName( folder ), Folder, StringComparison.OrdinalIgnoreCase ) || !IsEngineLegacyFolder( folder ) ) continue;
			return Path.GetRelativePath( folder, full ).Replace( '\\', '/' );
		}

		return null;
	}

	static bool IsEngineLegacyFolder( string folder ) =>
		embeddedFolders.GetOrAdd( folder, f => File.Exists( Path.Combine( Path.GetDirectoryName( f ), EngineMarker ) ) );

	/// <summary>Whether there's a file at <paramref name="path"/>: in the embedded set for a legacy path (<see cref="IsEmbedded"/>), on disk otherwise.</summary>
	public static bool Exists( string path ) => IsEmbedded( path ) ? EmbeddedText( path ) is not null : File.Exists( path );

	/// <summary>The text of the file at <paramref name="path"/>: from the embedded set for a legacy path (<see cref="IsEmbedded"/>), from disk otherwise; null for none.</summary>
	public static string Read( string path ) => IsEmbedded( path ) ? EmbeddedText( path ) : File.Exists( path ) ? File.ReadAllText( path ) : null;

	/// <summary>The legacy folder of the engine's shaders among <paramref name="searchPaths"/>, or null.</summary>
	public static string In( IEnumerable<string> searchPaths ) => EngineFolder( searchPaths ) is { } engine ? Path.Combine( engine, Folder ) : null;

	/// <summary><paramref name="searchPaths"/> with the legacy folder last, when there is one and it isn't in them already.</summary>
	public static IReadOnlyList<string> With( IReadOnlyList<string> searchPaths )
	{
		if ( In( searchPaths ) is not { } legacy || searchPaths.Any( p => Same( p, legacy ) ) ) return searchPaths;
		return [.. searchPaths, legacy];
	}

	/// <summary>
	/// The text of the include <paramref name="name"/> found in <paramref name="folders"/>, then the legacy include set: for
	/// the readers of a <c>.shader</c>'s includes (the converters), whose names are legacy. Null when there's none.
	/// </summary>
	public static string ReadInclude( string name, IReadOnlyList<string> folders )
	{
		foreach ( var folder in With( folders ) )
		{
			if ( Read( Path.Combine( folder, name ) ) is { } text ) return text;
		}

		return null;
	}

	/// <summary>
	/// Whether a compile of the module at <paramref name="path"/> searches the legacy folder: anything but the engine's own
	/// Slang (under the engine's shaders folder), and a module converted from a <c>.shader</c> wherever it is.
	/// </summary>
	public static bool Sees( string path, string text, IEnumerable<string> searchPaths )
	{
		if ( text is not null && ShaderApi.IsConverted( text ) ) return true;
		if ( EngineFolder( searchPaths ) is not { } engine ) return false;
		var full = Path.GetFullPath( path );
		return !Under( full, engine ) || Under( full, Path.Combine( engine, Folder ) );
	}

	/// <summary>
	/// The file in <paramref name="legacy"/> an include of <paramref name="name"/> finds, or null: a legacy name (none of the
	/// engine's folders has it).
	/// </summary>
	public static string Find( string legacy, string name )
	{
		if ( legacy is null || string.IsNullOrEmpty( name ) || Path.IsPathRooted( name ) || name.Contains( "..", StringComparison.Ordinal ) ) return null;
		var file = Path.Combine( legacy, name );
		return Exists( file ) ? file : null;
	}

	/// <summary>What a legacy file forwards to (its one <c>#include</c> of an <c>sbox/</c> header), or null when it has more.</summary>
	public static string ForwardOf( string file )
	{
		string target = null;
		foreach ( var (_, name, import) in ShaderApi.References( Read( file ) ?? "" ) )
		{
			if ( import || target is not null || !name.StartsWith( "sbox/", StringComparison.OrdinalIgnoreCase ) ) return null;
			target = name;
		}

		return target;
	}

	static bool Under( string file, string folder ) => file.StartsWith( folder.TrimEnd( '/', '\\' ) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase );

	static bool Same( string a, string b ) => string.Equals( Path.GetFullPath( a ).TrimEnd( '/', '\\' ), Path.GetFullPath( b ).TrimEnd( '/', '\\' ), StringComparison.OrdinalIgnoreCase );

	/// <summary>
	/// What a legacy compile sees, as text to compare between engine versions: every file the legacy include set under
	/// <paramref name="engineShaders"/> reaches (its own, and the engine headers they forward to and include), by path, each
	/// with its preprocessor lines and its declarations (types and their members, function signatures, globals, cbuffers)
	/// without comments, function bodies or initializers' values, and with whitespace collapsed. Adding, removing or changing
	/// a declaration a legacy compile sees changes it; changing a function's body or a comment doesn't.
	/// </summary>
	public static string Interface( string engineShaders )
	{
		engineShaders = Path.GetFullPath( engineShaders );
		var legacy = Path.Combine( engineShaders, Folder );
		var files = new SortedDictionary<string, string>( StringComparer.Ordinal );
		var queue = new Queue<string>( Directory.EnumerateFiles( legacy, "*", SearchOption.AllDirectories ).Where( IsHeader ) );
		while ( queue.TryDequeue( out var file ) )
		{
			var relative = Path.GetRelativePath( engineShaders, file ).Replace( '\\', '/' );
			if ( !files.TryAdd( relative, file ) ) continue;
			foreach ( var (_, name, import) in ShaderApi.References( File.ReadAllText( file ) ) )
			{
				// Found as a legacy compile finds it: beside its includer, in the engine's folder, then in the legacy set
				var target = import ? name.Replace( '.', '/' ) + ".slang" : name;
				foreach ( var folder in new[] { Path.GetDirectoryName( file ), engineShaders, legacy } )
				{
					var candidate = Path.GetFullPath( Path.Combine( folder, target ) );
					if ( !File.Exists( candidate ) ) continue;
					queue.Enqueue( candidate );
					break;
				}
			}
		}

		var text = new StringBuilder();
		foreach ( var (relative, file) in files )
		{
			text.Append( "== " ).Append( relative ).Append( '\n' );
			Declarations( File.ReadAllText( file ), text );
		}

		return text.ToString();
	}

	static bool IsHeader( string file ) => Path.GetExtension( file ).ToLowerInvariant() is ".hlsl" or ".fxc" or ".slangh" or ".h";

	/// <summary>A file's preprocessor lines and declarations, one a line, indented by the types they're in.</summary>
	static void Declarations( string source, StringBuilder output )
	{
		var text = Uncommented( source );
		var head = new StringBuilder();
		var depth = 0;
		var lineStart = true;

		void Emit( string line, bool directive = false )
		{
			// A directive keeps its spaces between tokens: #define X (a) isn't #define X(a)
			line = directive ? Whitespace().Replace( line, " " ).Trim() : Collapse( line );
			if ( line.Length == 0 || line == ";" ) return;
			output.Append( ' ', depth * 2 ).Append( line ).Append( '\n' );
		}

		for ( int i = 0; i < text.Length; i++ )
		{
			var c = text[i];
			if ( c == '\n' )
			{
				lineStart = true;
				head.Append( ' ' );
				continue;
			}

			if ( char.IsWhiteSpace( c ) )
			{
				head.Append( ' ' );
				continue;
			}

			// A preprocessor line, as it is
			if ( lineStart && c == '#' )
			{
				var end = text.IndexOf( '\n', i );
				if ( end < 0 ) end = text.Length;
				Emit( text[i..end], directive: true );
				i = end - 1;
				continue;
			}

			lineStart = false;
			switch ( c )
			{
				case ';':
					Emit( head.Append( ';' ).ToString() );
					head.Clear();
					break;
				case '{':
					{
						var declaration = Collapse( head.ToString() );
						head.Clear();
						if ( TypeScope().IsMatch( declaration ) )
						{
							Emit( declaration + "{" );
							depth++;
							break;
						}

						// A function's body or an initializer's values: what it is, not what's in it
						var close = Close( text, i );
						if ( close < 0 ) close = text.Length - 1;
						i = close;
						var semicolon = SkipSpaces( text, i + 1 );
						if ( semicolon < text.Length && text[semicolon] == ';' ) i = semicolon;
						Emit( declaration + (declaration.Contains( '=' ) && !declaration.Contains( '(' ) ? "{...};" : "{...}") );
						break;
					}
				case '}':
					{
						Emit( head.ToString() );
						head.Clear();
						depth = Math.Max( depth - 1, 0 );
						var semicolon = SkipSpaces( text, i + 1 );
						var closed = semicolon < text.Length && text[semicolon] == ';';
						if ( closed ) i = semicolon;
						Emit( closed ? "};" : "}" );
						break;
					}
				default:
					head.Append( c );
					break;
			}
		}

		Emit( head.ToString() );
	}

	static int SkipSpaces( string text, int at )
	{
		while ( at < text.Length && char.IsWhiteSpace( text[at] ) ) at++;
		return at;
	}

	/// <summary>The brace closing the one at <paramref name="open"/> (comments are gone by now), or -1.</summary>
	static int Close( string text, int open )
	{
		var depth = 0;
		for ( int i = open; i < text.Length; i++ )
		{
			if ( text[i] == '"' )
			{
				i = text.IndexOf( '"', i + 1 );
				if ( i < 0 ) return -1;
			}
			else if ( text[i] == '{' ) depth++;
			else if ( text[i] == '}' && --depth == 0 ) return i;
		}

		return -1;
	}

	/// <summary><paramref name="source"/> without comments, with continued lines joined and line ends as <c>\n</c>.</summary>
	static string Uncommented( string source )
	{
		source = source.Replace( "\r\n", "\n", StringComparison.Ordinal ).Replace( '\r', '\n' ).Replace( "\\\n", " ", StringComparison.Ordinal );
		var text = new StringBuilder( source.Length );
		for ( int i = 0; i < source.Length; i++ )
		{
			var c = source[i];
			if ( c == '"' )
			{
				var end = source.IndexOfAny( ['"', '\n'], i + 1 );
				if ( end < 0 ) end = source.Length - 1;
				text.Append( source, i, end - i + 1 );
				i = end;
			}
			else if ( c == '/' && i + 1 < source.Length && source[i + 1] == '/' )
			{
				var end = source.IndexOf( '\n', i );
				if ( end < 0 ) break;
				i = end - 1;
			}
			else if ( c == '/' && i + 1 < source.Length && source[i + 1] == '*' )
			{
				var end = source.IndexOf( "*/", i + 2, StringComparison.Ordinal );
				if ( end < 0 ) break;
				// Its line ends stay, so preprocessor lines after it still start lines
				foreach ( var inner in source.AsSpan( i, end - i ) ) if ( inner == '\n' ) text.Append( '\n' );
				text.Append( ' ' );
				i = end + 1;
			}
			else
			{
				text.Append( c );
			}
		}

		return text.ToString();
	}

	/// <summary>Whitespace collapsed, and dropped where it doesn't separate two words: <c>float4 f( a )</c> as <c>float4 f(a)</c>.</summary>
	static string Collapse( string text )
	{
		text = Whitespace().Replace( text, " " ).Trim();
		return Spacing().Replace( text, "" );
	}

	[GeneratedRegex( @"\s+" )]
	private static partial Regex Whitespace();

	// A space with something other than a word character on either side
	[GeneratedRegex( @"(?<=\W) | (?=\W)" )]
	private static partial Regex Spacing();

	// The start of a declaration whose braces hold declarations: a type, cbuffer or namespace
	[GeneratedRegex( @"^(?:\[[^\]]*\]\s*)*(?:(?:public|internal|private|static|export|__exported)\s+)*(?:struct|class|cbuffer|tbuffer|namespace|interface|enum|extension)\b" )]
	private static partial Regex TypeScope();
}
