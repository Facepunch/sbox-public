using System.Text.RegularExpressions;

namespace Sandbox.ShaderCompiler;

/// <summary>
/// A module's text as one stage's compile reads it. A <c>.shader</c> writes its vertex, pixel and compute entry points side by
/// side at the top level, with no <c>#if ( PROGRAM == ... )</c> round them, and each stage compiles what it uses:
/// <list type="bullet">
/// <item>the other stages' entry functions (<c>[shader( "..." )]</c>) are blanked, so the combos declared inside an entry are
/// that stage's alone;</item>
/// <item>in a module with no <c>PROGRAM</c> conditionals and entries for more than one stage, so are its top-level functions
/// and globals that nothing the stage compiles names (its entries, its types, the other code kept, its macros, what its
/// includes name), and its top-level includes the stage takes nothing from (no name, macro or combo the stage uses):
/// stage-only code is stage-only by what calls it, and a stage's resources, constants and combos are laid out as when each
/// stage had its own block.</item>
/// </list>
/// Blanking keeps newlines and conditional directives, so lines number as written and <c>#if</c> branches stay balanced.
/// A module with <c>PROGRAM</c> conditionals (converted vfx, packages, the legacy set) is left as written apart from the
/// other stages' entries, which its conditionals already leave out.
/// </summary>
internal static partial class EntryStages
{
	enum Kind { Other, Entry, Function, Global }

	readonly record struct Unit( int Start, int End, Kind Kind, StageKind? Stage, string Name, int FirstToken, int EndToken, bool Body = false, bool Input = false );

	readonly record struct Token( int Start, int End, bool Identifier );

	/// <summary>
	/// The text for <paramref name="stage"/>'s compile; the text itself when nothing in it is another stage's. With
	/// <paramref name="include"/>, what the module's includes name for the stage and don't declare themselves (a callback a
	/// header declares and the module defines, a global a header's macro reads) is kept too.
	/// </summary>
	public static string For( string text, StageKind stage, PassPreprocessor.Includer include = null, string path = null )
	{
		if ( text is null || !text.Contains( "shader", StringComparison.Ordinal ) ) return text;

		var (tokens, defines, flat, units) = Read( text );
		if ( !units.Exists( u => u.Kind == Kind.Entry ) ) return text;

		var keep = new bool[units.Count];
		List<Included> includes = null;

		// A stage a flat module has no entry for (a vertex and pixel module's compute stage, a compute module's vertex stage)
		// reads none of it: only its directives, so its preprocessing is as short as the stage's #if block made it. Except
		// the vertex stage of one with a pixel entry, whose vertex entry an include can give (sbox/ui/vertex.slangh's)
		var own = units.Exists( u => u.Kind == Kind.Entry && u.Stage == stage );
		if ( flat && !own && !(stage == StageKind.Vertex && units.Exists( u => u.Kind == Kind.Entry && u.Stage == StageKind.Pixel )) )
		{
			var none = text.ToCharArray();
			foreach ( var unit in units ) Blank( text, none, unit.Start, unit.End );
			foreach ( Match m in IncludeLine().Matches( text ) ) Blank( text, none, m.Index, m.Index + m.Length );
			return new string( none );
		}

		// A compute module (one stage, its kernels) compiles all of it, as written
		if ( flat && units.Exists( u => u.Kind == Kind.Entry && u.Stage is not null and not StageKind.Compute ) )
		{
			// What the stage compiles names: its entries, the types and declarations kept whatever the stage, the macros and conditions
			var reached = new HashSet<string>( defines, StringComparer.Ordinal );

			// A material's inputs (CreateInputTexture2D) are the pixel stage's, as when they sat in its block (with none, every
			// stage's); another stage keeps one it uses. Material descriptions read the stages in order, the first declaration winning
			var inputs = stage == StageKind.Pixel || !units.Exists( u => u.Kind == Kind.Entry && u.Stage == StageKind.Pixel );
			for ( var u = 0; u < units.Count; u++ )
			{
				var unit = units[u];
				if ( unit.Kind == Kind.Other || unit.Kind == Kind.Entry && (unit.Stage == stage || unit.Stage is null) || unit.Input && inputs )
				{
					keep[u] = true;
					Names( text, tokens, unit, reached );
				}
			}

			// The includes at the top level, each with what it first brings in (theirs too, in the lines this stage compiles)
			includes = include is null ? [] : Includes( path ?? "", text, units, stage, include );

			// A combo the module declares itself is no reason to keep a header that declares it too (gbuffer.slangh's S_MODE_DEPTH)
			var combos = new HashSet<string>( StringComparer.Ordinal );
			foreach ( Match m in ComboName().Matches( text ) ) combos.Add( m.Groups["name"].Value );
			foreach ( var included in includes ) included.Provided.ExceptWith( combos );
			var declared = new HashSet<string>( StringComparer.Ordinal );
			foreach ( var included in includes ) declared.UnionWith( included.Declared );

			// Then, until nothing more is reached: an include something reached or a kept include needs is from (or one that
			// provides no names, read for its declarations' lines), the module reaching what it names that the includes don't
			// declare (a callback the module defines, a global a macro reads); and the functions and globals named, with what
			// they name
			var needed = new HashSet<string>( reached, StringComparer.Ordinal ) { PassModule.Entry( stage ), stage == StageKind.Vertex ? "DepthVs" : "DepthPs" };
			for ( var changed = true; changed; )
			{
				changed = false;
				foreach ( var included in includes )
				{
					if ( included.Kept || !included.Effects && included.Provided.Count > 0 && !included.Provided.Overlaps( needed ) ) continue;
					included.Kept = changed = true;
					needed.UnionWith( included.Named );
					foreach ( var name in included.Named )
					{
						if ( !declared.Contains( name ) ) reached.Add( name );
					}
				}

				for ( var u = 0; u < units.Count; u++ )
				{
					if ( keep[u] || units[u].Kind == Kind.Entry || units[u].Name is not { } name || !reached.Contains( name ) ) continue;
					keep[u] = changed = true;
					Names( text, tokens, units[u], reached );
				}

				needed.UnionWith( reached );
			}
		}
		else
		{
			for ( var u = 0; u < units.Count; u++ ) keep[u] = units[u].Kind != Kind.Entry || units[u].Stage is null || units[u].Stage == stage;
		}

		char[] blanked = null;
		for ( var u = 0; u < units.Count; u++ )
		{
			if ( keep[u] ) continue;
			blanked ??= text.ToCharArray();
			Blank( text, blanked, units[u].Start, units[u].End );
		}

		foreach ( var included in includes ?? [] )
		{
			if ( included.Kept ) continue;
			blanked ??= text.ToCharArray();
			Blank( text, blanked, included.Start, included.End );
		}

		return blanked is null ? text : new string( blanked );
	}

	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<string, Tuple<List<Token>, HashSet<string>, bool, List<Unit>>> reads = new();

	/// <summary>A module text's tokens, directive names, whether it's flat and its top-level declarations: read once for all its stages.</summary>
	static (List<Token> Tokens, HashSet<string> Directives, bool Flat, List<Unit> Units) Read( string text )
	{
		var read = reads.GetValue( text, t =>
		{
			var (tokens, directives, _, flat) = Tokenize( t );
			return Tuple.Create( tokens, directives, flat, Units( t, tokens ) );
		} );
		return (read.Item1, read.Item2, read.Item3, read.Item4);
	}

	/// <summary>A top-level include of the module: its line, and what the headers it first brings in name, declare and provide.</summary>
	sealed class Included( int start, int end )
	{
		public int Start { get; } = start;
		public int End { get; } = end;
		public HashSet<string> Named { get; } = new( StringComparer.Ordinal );
		public HashSet<string> Declared { get; } = new( StringComparer.Ordinal );
		public HashSet<string> Provided { get; } = new( StringComparer.Ordinal );
		public bool Kept { get; set; }

		/// <summary>Whether a header it brings in declares render states, attributes or features: read from its lines, so always kept.</summary>
		public bool Effects { get; set; }
	}

	/// <summary>
	/// The module's includes outside its declarations (not a struct's member list), in order, each with the headers it's the
	/// first to bring in, read as the stage compiles them: a region under a <c>PROGRAM</c> conditional counts only for the
	/// stage it's for, any other for every stage.
	/// </summary>
	static List<Included> Includes( string path, string text, List<Unit> units, StageKind stage, PassPreprocessor.Includer include )
	{
		var found = new List<Included>();
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		var provided = new HashSet<string>( StringComparer.Ordinal );
		var program = PassModule.ProgramValues( stage );

		// A pass module's stage headers leave the other stage out (sbox/vertex_processing.slangh); a surface's don't
		if ( PassInclude().IsMatch( text ) ) program["SBOX_PASS_SLANGH"] = 1;
		void Walk( Included into, string from, string name )
		{
			if ( include( from, name ) is not { } header || !seen.Add( header.Path ) ) return;
			var read = Header( header.Text, stage, program );
			into.Named.UnionWith( read.Named );
			into.Declared.UnionWith( read.Declared );
			into.Provided.UnionWith( read.Provided );
			into.Effects |= read.Effects;
			foreach ( Match m in IncludeLine().Matches( read.Active ) ) Walk( into, header.Path, m.Groups["name"].Value );
		}

		foreach ( Match m in IncludeLine().Matches( text ) )
		{
			if ( units.Exists( u => u.Start < m.Index && m.Index < u.End ) ) continue;
			var line = new Included( m.Index, m.Index + m.Length );
			Walk( line, path, m.Groups["name"].Value );

			// A name an earlier include provides is that one's (a macro several headers define under #ifndef)
			line.Provided.ExceptWith( provided );
			provided.UnionWith( line.Provided );
			found.Add( line );
		}

		return found;
	}

	/// <summary>
	/// A header as a stage compiles it: its active text, the names in it (code and directives), the functions with bodies and
	/// globals it declares, and every name it provides (those, prototypes, types, macros and combos).
	/// </summary>
	sealed record HeaderRead( string Active, HashSet<string> Named, HashSet<string> Declared, HashSet<string> Provided, bool Effects );

	/// <summary>Each header's reading per stage, made once: by its text, which the include cache keeps while the file is unchanged.</summary>
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<string, HeaderRead[]> headers = new();

	static HeaderRead Header( string text, StageKind stage, IReadOnlyDictionary<string, int> program )
	{
		var reads = headers.GetValue( text, _ => new HeaderRead[2 * (Enum.GetValues<StageKind>().Length + 1)] );
		var index = (int)stage * 2 + (program.ContainsKey( "SBOX_PASS_SLANGH" ) ? 1 : 0);
		lock ( reads )
		{
			if ( reads[index] is { } known ) return known;
		}

		var active = ActiveFor( text, program );
		var (tokens, defines, macros, _) = Tokenize( active );
		var named = new HashSet<string>( defines, StringComparer.Ordinal );
		foreach ( var token in tokens )
		{
			if ( token.Identifier ) named.Add( Word( active, token ) );
		}

		var declared = new HashSet<string>( StringComparer.Ordinal );
		var provided = new HashSet<string>( macros, StringComparer.Ordinal );
		foreach ( var unit in Units( active, tokens ) )
		{
			if ( unit.Kind == Kind.Global || unit.Kind == Kind.Function && unit.Body ) declared.Add( unit.Name );
			if ( unit.Name is not null ) provided.Add( unit.Name );
			if ( unit.Kind == Kind.Other ) BufferMembers( active, tokens, unit, declared );
		}

		provided.UnionWith( declared );
		foreach ( Match m in ComboName().Matches( active ) ) provided.Add( m.Groups["name"].Value );
		var read = new HeaderRead( active, named, declared, provided, EffectLine().IsMatch( active ) );
		lock ( reads ) return reads[index] ??= read;
	}

	/// <summary>
	/// The text with the lines under a <c>PROGRAM</c> conditional that's false for these values blanked; every branch of any
	/// other conditional kept.
	/// </summary>
	static string ActiveFor( string text, IReadOnlyDictionary<string, int> program )
	{
		if ( !text.Contains( "PROGRAM", StringComparison.Ordinal ) ) return text;
		var lines = text.Split( '\n' );
		var frames = new List<(bool Program, bool Active, bool Taken)>();
		for ( var i = 0; i < lines.Length; i++ )
		{
			var line = lines[i].TrimStart();
			var outer = frames.TrueForAll( f => f.Active );
			if ( line.StartsWith( '#' ) )
			{
				var directive = line[1..].TrimStart();
				var word = Identifier().Match( directive ).Value;
				var condition = directive[word.Length..];
				var comment = condition.IndexOf( "//", StringComparison.Ordinal );
				if ( comment >= 0 ) condition = condition[..comment];
				if ( word is "if" or "ifdef" or "ifndef" )
				{
					if ( word == "if" && ProgramWord().IsMatch( condition ) )
					{
						var holds = Holds( condition, program );
						frames.Add( (true, holds, holds) );
					}
					else frames.Add( (false, true, true) );

					continue;
				}

				if ( word is "elif" or "else" && frames.Count > 0 )
				{
					var frame = frames[^1];
					if ( frame.Program || word == "elif" && ProgramWord().IsMatch( condition ) )
					{
						var holds = word == "else" || Holds( condition, program );
						frames[^1] = (true, !frame.Taken && holds, frame.Taken || holds);
					}

					continue;
				}

				if ( word == "endif" && frames.Count > 0 )
				{
					frames.RemoveAt( frames.Count - 1 );
					continue;
				}
			}

			if ( !outer ) lines[i] = lines[i].EndsWith( '\r' ) ? "\r" : "";
		}

		return string.Join( '\n', lines );
	}

	/// <summary>Whether a <c>PROGRAM</c> condition holds for the stage; true when it can't be read.</summary>
	static bool Holds( string condition, IReadOnlyDictionary<string, int> program ) => PassPreprocessor.Evaluate( condition, program ) is not { } value || value != "0";

	/// <summary>
	/// The text's tokens (identifiers, strings, punctuation; comments and directive lines left out), the identifiers its
	/// <c>#define</c>s name, and whether no directive names <c>PROGRAM</c>.
	/// </summary>
	static (List<Token> Tokens, HashSet<string> Directives, HashSet<string> Macros, bool Flat) Tokenize( string text )
	{
		var tokens = new List<Token>( text.Length / 4 );
		var defines = new HashSet<string>( StringComparer.Ordinal );
		var macros = new HashSet<string>( StringComparer.Ordinal );
		var flat = true;
		var lineStart = true;
		for ( var i = 0; i < text.Length; )
		{
			var c = text[i];
			if ( c == '\n' )
			{
				lineStart = true;
				i++;
				continue;
			}

			if ( char.IsWhiteSpace( c ) )
			{
				i++;
				continue;
			}

			if ( lineStart && c == '#' )
			{
				var end = DirectiveEnd( text, i );
				var directive = text[i..end];
				if ( ProgramWord().IsMatch( directive ) ) flat = false;
				if ( !IncludeDirective().IsMatch( directive ) )
				{
					foreach ( Match m in Identifier().Matches( directive ) ) defines.Add( m.Value );
					// A macro with a value or parameters; an empty one is an include guard or a switch, provided to no one
					if ( DefineLine().Match( directive ) is { Success: true } define && define.Groups["rest"].Value.Trim().Length > 0 ) macros.Add( define.Groups["name"].Value );
				}

				i = end;
				continue;
			}

			lineStart = false;
			if ( c == '/' && i + 1 < text.Length && text[i + 1] == '/' )
			{
				var end = text.IndexOf( '\n', i );
				i = end < 0 ? text.Length : end;
				continue;
			}

			if ( c == '/' && i + 1 < text.Length && text[i + 1] == '*' )
			{
				var end = text.IndexOf( "*/", i + 2, StringComparison.Ordinal );
				i = end < 0 ? text.Length : end + 2;
				continue;
			}

			if ( c == '"' )
			{
				var k = i + 1;
				while ( k < text.Length && text[k] != '"' && text[k] != '\n' ) k += text[k] == '\\' ? 2 : 1;
				k = Math.Min( k + 1, text.Length );
				tokens.Add( new Token( i, k, false ) );
				i = k;
				continue;
			}

			if ( char.IsLetter( c ) || c == '_' )
			{
				var k = i + 1;
				while ( k < text.Length && (char.IsLetterOrDigit( text[k] ) || text[k] == '_') ) k++;
				tokens.Add( new Token( i, k, true ) );
				i = k;
				continue;
			}

			if ( char.IsDigit( c ) )
			{
				var k = i + 1;
				while ( k < text.Length && (char.IsLetterOrDigit( text[k] ) || text[k] == '.' || text[k] == '_') ) k++;
				tokens.Add( new Token( i, k, false ) );
				i = k;
				continue;
			}

			tokens.Add( new Token( i, i + 1, false ) );
			i++;
		}

		return (tokens, defines, macros, flat);
	}

	/// <summary>
	/// The top-level declarations: each runs to its <c>;</c>, or to the brace that closes its body (and a <c>;</c> after it),
	/// with brackets, parentheses and a declaration's <c>&lt; ... &gt;</c> annotation or template arguments counted.
	/// </summary>
	static List<Unit> Units( string text, List<Token> tokens )
	{
		var units = new List<Unit>();
		for ( var i = 0; i < tokens.Count; )
		{
			var start = i;
			int parens = 0, brackets = 0, braces = 0;
			var initialised = false;
			var end = tokens.Count;
			for ( var j = i; j < tokens.Count; j++ )
			{
				var c = Char( text, tokens[j] );
				if ( c == '(' ) parens++;
				else if ( c == ')' ) parens--;
				else if ( c == '[' ) brackets++;
				else if ( c == ']' ) brackets--;
				else if ( c == '{' ) braces++;
				else if ( c == '}' )
				{
					if ( --braces == 0 && parens == 0 && brackets == 0 )
					{
						end = j + 1 < tokens.Count && Char( text, tokens[j + 1] ) == ';' ? j + 2 : j + 1;
						break;
					}
				}
				else if ( parens == 0 && brackets == 0 && braces == 0 )
				{
					if ( c == '=' ) initialised = true;
					else if ( c == ';' )
					{
						end = j + 1;
						break;
					}
					else if ( c == '<' && !initialised ) j = Angle( text, tokens, j );
				}
			}

			units.Add( Classify( text, tokens, start, end ) );
			i = end;
		}

		return units;
	}

	/// <summary>The token closing the <c>&lt;</c> at <paramref name="open"/> (parentheses inside counted); the last token if none does.</summary>
	static int Angle( string text, List<Token> tokens, int open )
	{
		int depth = 0, parens = 0;
		for ( var j = open; j < tokens.Count; j++ )
		{
			var c = Char( text, tokens[j] );
			if ( c == '(' ) parens++;
			else if ( c == ')' ) parens--;
			else if ( parens == 0 && c == '<' ) depth++;
			else if ( parens == 0 && c == '>' && --depth == 0 ) return j;
			else if ( parens == 0 && (c == '{' || c == '}') ) return j - 1;
		}

		return tokens.Count - 1;
	}

	/// <summary>What starts a declaration every stage keeps: types, buffers, imports.</summary>
	static readonly HashSet<string> KeptWords = new( StringComparer.Ordinal )
	{
		"struct", "class", "enum", "interface", "typedef", "typealias", "namespace", "extension", "cbuffer", "tbuffer",
		"import", "using", "groupshared", "__exported", "module", "implementing",
	};

	/// <summary>What can come before a function's or global's type.</summary>
	static readonly HashSet<string> Modifiers = new( StringComparer.Ordinal )
	{
		"static", "inline", "const", "precise", "uniform", "extern", "export", "public", "internal", "row_major", "column_major",
	};

	static Unit Classify( string text, List<Token> tokens, int first, int end )
	{
		var start = tokens[first].Start;
		var stop = tokens[end - 1].End;

		// Its attributes first: [shader( "pixel" )], [numthreads( ... )]
		var i = first;
		StageKind? stage = null;
		var entry = false;
		while ( i < end && Char( text, tokens[i] ) == '[' )
		{
			var close = i;
			for ( var depth = 0; close < end; close++ )
			{
				var c = Char( text, tokens[close] );
				if ( c == '[' ) depth++;
				else if ( c == ']' && --depth == 0 ) break;
			}

			if ( Shader( text.AsSpan( tokens[i].End, Math.Max( 0, tokens[Math.Min( close, end - 1 )].Start - tokens[i].End ) ) ) is { } name )
			{
				entry = true;
				stage = name switch
				{
					"vertex" => StageKind.Vertex,
					"pixel" or "fragment" => StageKind.Pixel,
					"compute" => StageKind.Compute,
					"amplification" => StageKind.Task,
					"mesh" => StageKind.Mesh,
					_ => null,
				};
			}

			i = close + 1;
		}

		if ( entry ) return new Unit( start, stop, Kind.Entry, stage, EntryName( text, tokens, i, end ), first, end );

		// A static global is the module's own, laid out nowhere: kept, as types are
		var isStatic = false;
		while ( i < end && tokens[i].Identifier && Modifiers.Contains( Word( text, tokens[i] ) ) )
		{
			isStatic |= Word( text, tokens[i] ) == "static";
			i++;
		}

		if ( i >= end || !tokens[i].Identifier ) return new Unit( start, stop, Kind.Other, null, null, first, end );
		if ( KeptWords.Contains( Word( text, tokens[i] ) ) ) return new Unit( start, stop, Kind.Other, null, TypeName( text, tokens, i, end ), first, end );

		// A macro's declaration: Name( ... ) ...; a texture declared through one is a global named by its first argument
		var head = Word( text, tokens[i] );

		// ExternalDescriptorSet name Slot n; names a descriptor set
		if ( head == "ExternalDescriptorSet" ) return new Unit( start, stop, Kind.Other, null, i + 1 < end && tokens[i + 1].Identifier ? Word( text, tokens[i + 1] ) : null, first, end );
		if ( i + 1 < end && Char( text, tokens[i + 1] ) == '(' )
		{
			if ( TextureMacro().IsMatch( head ) && i + 2 < end && tokens[i + 2].Identifier ) return new Unit( start, stop, Kind.Global, null, Word( text, tokens[i + 2] ), first, end );
			if ( InputMacro().IsMatch( head ) && i + 2 < end && tokens[i + 2].Identifier ) return new Unit( start, stop, Kind.Global, null, Word( text, tokens[i + 2] ), first, end, Input: true );
			return new Unit( start, stop, Kind.Other, null, null, first, end );
		}

		// A function (its name before its parameters) or a global (its name before its annotation, semantic, initialiser or array size)
		string last = null;
		var previousName = false;
		for ( var j = i; j < end; j++ )
		{
			var token = tokens[j];
			if ( token.Identifier )
			{
				last = Word( text, token );
				previousName = true;
				continue;
			}

			var c = Char( text, token );
			if ( c == '(' ) return last is null ? new Unit( start, stop, Kind.Other, null, null, first, end ) : new Unit( start, stop, Kind.Function, null, last, first, end, HasBody( text, tokens, j, end ) );
			if ( c == '<' )
			{
				// Template arguments follow a type (the first word, or one after another type's arguments); an annotation follows a name
				var annotation = previousName && j - 2 >= i && (tokens[j - 2].Identifier || Char( text, tokens[j - 2] ) == '>');
				if ( annotation ) break;
				j = Angle( text, tokens, j );
				previousName = false;
				continue;
			}

			if ( c is ':' or '=' or ';' or '[' ) break;
			previousName = false;
		}

		return last is null || isStatic ? new Unit( start, stop, Kind.Other, null, last, first, end ) : new Unit( start, stop, Kind.Global, null, last, first, end );
	}

	/// <summary>
	/// The name a type, buffer or namespace declaration gives (the word after <c>struct</c>, <c>cbuffer</c>, ...; a typedef's
	/// last word); null for an import or anything else.
	/// </summary>
	static string TypeName( string text, List<Token> tokens, int keyword, int end )
	{
		var word = Word( text, tokens[keyword] );
		if ( word == "typedef" )
		{
			string last = null;
			for ( var j = keyword + 1; j < end; j++ )
			{
				if ( tokens[j].Identifier ) last = Word( text, tokens[j] );
				else if ( Char( text, tokens[j] ) is '=' or ';' ) break;
			}

			return last;
		}

		return word is "import" or "module" or "implementing" or "__exported" || keyword + 1 >= end || !tokens[keyword + 1].Identifier ? null : Word( text, tokens[keyword + 1] );
	}

	/// <summary>A constant buffer's members, which code names as globals: each name before its <c>;</c>, semantic, array size, annotation or initialiser.</summary>
	static void BufferMembers( string text, List<Token> tokens, Unit unit, HashSet<string> names )
	{
		var j = unit.FirstToken;
		while ( j < unit.EndToken && tokens[j].Identifier && Modifiers.Contains( Word( text, tokens[j] ) ) ) j++;
		if ( j >= unit.EndToken || Word( text, tokens[j] ) is not ("cbuffer" or "tbuffer") ) return;
		var depth = 0;
		for ( ; j < unit.EndToken; j++ )
		{
			var c = Char( text, tokens[j] );
			if ( c == '{' ) depth++;
			else if ( c == '}' ) depth--;
			else if ( depth == 1 && c is ';' or ':' or '[' or '<' or '=' && j > 0 && tokens[j - 1].Identifier ) names.Add( Word( text, tokens[j - 1] ) );
		}
	}

	/// <summary>An entry function's name: the word before its parameters.</summary>
	static string EntryName( string text, List<Token> tokens, int from, int end )
	{
		for ( var j = from + 1; j < end; j++ )
		{
			if ( Char( text, tokens[j] ) == '(' ) return tokens[j - 1].Identifier ? Word( text, tokens[j - 1] ) : null;
		}

		return null;
	}

	/// <summary>Whether a function's declaration from its parameters on has a body: a brace outside its parentheses.</summary>
	static bool HasBody( string text, List<Token> tokens, int parameters, int end )
	{
		var parens = 0;
		for ( var j = parameters; j < end; j++ )
		{
			var c = Char( text, tokens[j] );
			if ( c == '(' ) parens++;
			else if ( c == ')' ) parens--;
			else if ( c == '{' && parens == 0 ) return true;
		}

		return false;
	}

	/// <summary>Every identifier a declaration names, into <paramref name="names"/>.</summary>
	/// <remarks>Not a member's name after a <c>.</c>, nor a <c>Mode( ... )</c> declaration's names (a mode, not a global).</remarks>
	static void Names( string text, List<Token> tokens, Unit unit, HashSet<string> names )
	{
		if ( unit.Kind == Kind.Other && tokens[unit.FirstToken].Identifier && Word( text, tokens[unit.FirstToken] ) == "Mode" )
		{
			names.Add( "Mode" );
			return;
		}

		for ( var j = unit.FirstToken; j < unit.EndToken; j++ )
		{
			if ( tokens[j].Identifier && (j == unit.FirstToken || Char( text, tokens[j - 1] ) != '.') ) names.Add( Word( text, tokens[j] ) );
		}
	}

	static char Char( string text, Token token ) => token.Identifier || token.End - token.Start != 1 ? '\0' : text[token.Start];

	static string Word( string text, Token token ) => text[token.Start..token.End];

	/// <summary>
	/// Spaces over <paramref name="start"/> to <paramref name="end"/>, newlines kept, and the conditional directives in it
	/// (<c>#if</c> to <c>#endif</c>): an entry can have two signatures in <c>#if</c> branches, and the branches have to stay
	/// balanced round what's left.
	/// </summary>
	static void Blank( string text, char[] blanked, int start, int end )
	{
		for ( var k = start; k < end; )
		{
			var lineEnd = text.IndexOf( '\n', k );
			if ( lineEnd < 0 || lineEnd > end ) lineEnd = end;
			if ( !Conditional( text.AsSpan( k, lineEnd - k ) ) )
			{
				for ( var c = k; c < lineEnd; c++ )
				{
					if ( blanked[c] != '\r' ) blanked[c] = ' ';
				}
			}

			k = lineEnd + 1;
		}
	}

	/// <summary>Whether a line is a conditional directive: <c>#if</c>, <c>#ifdef</c>, <c>#ifndef</c>, <c>#elif</c>, <c>#else</c> or <c>#endif</c>.</summary>
	static bool Conditional( ReadOnlySpan<char> line )
	{
		line = line.TrimStart();
		if ( line.Length == 0 || line[0] != '#' ) return false;
		line = line[1..].TrimStart();
		return line.StartsWith( "if" ) || line.StartsWith( "elif" ) || line.StartsWith( "else" ) || line.StartsWith( "endif" );
	}

	/// <summary>The stage an attribute's text names when it's <c>shader( "name" )</c>, else null.</summary>
	static string Shader( ReadOnlySpan<char> attribute )
	{
		attribute = attribute.Trim();
		if ( !attribute.StartsWith( "shader" ) ) return null;
		attribute = attribute["shader".Length..].TrimStart();
		if ( attribute.Length < 2 || attribute[0] != '(' || attribute[^1] != ')' ) return null;
		attribute = attribute[1..^1].Trim();
		if ( attribute.Length < 2 || attribute[0] != '"' || attribute[^1] != '"' ) return null;
		return attribute[1..^1].Trim().ToString();
	}

	/// <summary>The end of the preprocessor line starting at <paramref name="i"/> (its continuations too), at its newline.</summary>
	static int DirectiveEnd( string text, int i )
	{
		while ( true )
		{
			var end = text.IndexOf( '\n', i );
			if ( end < 0 ) return text.Length;
			var last = end - 1;
			if ( last >= 0 && text[last] == '\r' ) last--;
			if ( last < 0 || text[last] != '\\' ) return end;
			i = end + 1;
		}
	}

	[GeneratedRegex( @"\bPROGRAM\b" )]
	private static partial Regex ProgramWord();

	[GeneratedRegex( @"^[ \t]*#[ \t]*include[ \t]*""(?<name>[^""]+)""", RegexOptions.Multiline )]
	private static partial Regex IncludeLine();

	[GeneratedRegex( @"^[ \t]*#[ \t]*include[ \t]*""sbox/pass\.slangh""", RegexOptions.Multiline )]
	private static partial Regex PassInclude();

	[GeneratedRegex( @"^\s*#\s*include\b" )]
	private static partial Regex IncludeDirective();

	[GeneratedRegex( @"\b(?:Static|Dynamic)Combo\s*\(\s*(?<name>[A-Za-z_]\w*)" )]
	private static partial Regex ComboName();

	[GeneratedRegex( @"^[ \t]*(?:RenderState|Feature|\w*Attribute)[ \t]*\(", RegexOptions.Multiline )]
	private static partial Regex EffectLine();

	[GeneratedRegex( @"^\s*#\s*define\s+(?<name>[A-Za-z_]\w*)(?<rest>(?:(?!//).)*)" )]
	private static partial Regex DefineLine();

	[GeneratedRegex( @"[A-Za-z_]\w*" )]
	private static partial Regex Identifier();

	[GeneratedRegex( @"^Create(?!Input)\w*Texture\w*$" )]
	private static partial Regex TextureMacro();

	[GeneratedRegex( @"^CreateInput\w*$" )]
	private static partial Regex InputMacro();
}
