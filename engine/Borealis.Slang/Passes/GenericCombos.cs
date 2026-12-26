using System.Text;
using System.Text.RegularExpressions;

namespace Borealis.Slang;

/// <summary>
/// A pass module's generic form: its text with dynamic combos read at run time rather than compiled in, so one compile of
/// a stage serves every value of those combos. Each <c>#if</c> on such a combo becomes, in a function, a branch on a
/// <c>$Globals</c> member bound from the combo (<see cref="Member"/>); at file or struct scope, a block of render states and
/// combo declarations is dropped (render states are read from the text per combo, as for any variant) and a block of
/// declarations with no <c>#else</c> is kept whatever the value. In code, a combo's name reads the member. A combo the form
/// can't read at run time (one an include tests, one whose block defines a macro, has an <c>#else</c> of declarations, or
/// doesn't balance its braces) stays a define and keys the form, as static combos do.
/// </summary>
public static partial class GenericCombos
{
	/// <summary>The prefix of the <c>$Globals</c> member a combo read at run time is bound to (its attribute is the combo's name).</summary>
	public const string Prefix = "__combo_";

	/// <summary>The member a combo read at run time is held in.</summary>
	public static string Member( string combo ) => Prefix + combo;

	/// <summary>Whether a <c>$Globals</c> member is a combo read at run time, and which.</summary>
	public static bool IsMember( string name, out string combo )
	{
		combo = name is not null && name.StartsWith( Prefix, StringComparison.Ordinal ) ? name[Prefix.Length..] : null;
		return combo is not null;
	}

	/// <summary>
	/// The generic form of <paramref name="text"/> for <paramref name="candidates"/> (the stage's dynamic combos the module
	/// declares), given the text of every file it can include: the text (each line where it was, so diagnostics point at the
	/// module's lines) and the combos it reads at run time. With <paramref name="coverage"/> (a pixel stage that discards), its
	/// entry also drops a pixel by its coverage rather than discarding it (<see cref="Coverage"/>). Null when it would be the
	/// module itself.
	/// </summary>
	public static (string Text, IReadOnlyList<string> Runtime)? Transform( string text, IEnumerable<string> candidates, IEnumerable<string> includeTexts, bool coverage = false )
	{
		var runtime = new HashSet<string>( candidates, StringComparer.Ordinal );
		foreach ( var include in includeTexts ?? [] )
		{
			if ( runtime.Count == 0 ) break;
			runtime.RemoveWhere( c => Regex.IsMatch( include, $@"\b{Regex.Escape( c )}\b" ) );
		}

		var body = text.Replace( "\r\n", "\n" );
		var lines = body.Split( '\n' );
		List<string> read = [];
		while ( runtime.Count > 0 )
		{
			var form = new Form( lines, runtime );
			if ( form.Run() is { } done )
			{
				// Every combo left is read at run time, whether or not a block tests it: code may read its name, and a value only
				// its render states read draws the same code
				if ( done.Read.Count == 0 ) break;
				read = runtime.OrderBy( c => c, StringComparer.Ordinal ).ToList();
				body = done.Text;
				break;
			}

			// A block that can't be read at run time: its combos stay defines, and the rest are tried again
			runtime.ExceptWith( form.Refused );
			if ( form.Refused.Count == 0 ) break;
		}

		var covered = coverage ? Coverage( body ) : null;
		if ( read.Count == 0 && covered is null ) return null;
		return (Header( read, covered is not null ) + (covered ?? body), read);
	}

	/// <summary>
	/// The members and the defines that read them, the coverage's discard (<see cref="Coverage"/>), then the module's first
	/// line (<c>#line</c>), so its line numbers stay its own.
	/// </summary>
	static string Header( IReadOnlyList<string> runtime, bool coverage )
	{
		var header = new StringBuilder();
		foreach ( var combo in runtime ) header.Append( $"int {Member( combo )} < Attribute( \"{combo}\" ); Default( 0 ); >;\n" );
		foreach ( var combo in runtime ) header.Append( $"#define {combo} {Member( combo )}\n" );
		if ( coverage )
		{
			header.Append( $"static bool {Killed} = false;\n" );
			foreach ( var type in (string[])["float", "float2", "float3", "float4"] ) header.Append( $"void __StandInClip( {type} x ) {{ if ( any( x < 0 ) ) {Killed} = true; }}\n" );
			header.Append( "#define clip( x ) __StandInClip( x )\n" );
			header.Append( $"#define discard {Killed} = true\n" );
		}

		header.Append( "#line 1\n" );
		return header.ToString();
	}

	const string Killed = "__standInKilled";

	/// <summary>
	/// A pixel stage that drops the pixels it discards by writing no coverage (<c>SV_Coverage</c>) rather than discarding
	/// them: its one entry is renamed and called from one that writes the coverage, and <c>discard</c> and <c>clip</c> only
	/// note the pixel is dropped (the header's defines), so the shader runs on to its end. What it writes is the same, and
	/// it has no kill or demote, which AMD's drivers ignore in a fast-linked pipeline. Null for a text with no entry, more
	/// than one, or one that writes its coverage already.
	/// </summary>
	static string Coverage( string text )
	{
		var entries = PixelEntry().Matches( text );
		if ( entries.Count != 1 || text.Contains( "SV_Coverage", StringComparison.Ordinal ) ) return null;
		var entry = entries[0];
		var parameters = entry.Groups["parameters"].Value.Trim();
		var arguments = ShaderDeclaration.ParameterNames( parameters );
		if ( arguments is null ) return null;
		var bodyEnd = FindBodyEnd( text, entry.Index + entry.Length );
		if ( bodyEnd < 0 ) return null;

		// The entry keeps its line (its attribute goes, its name gains a suffix); the one that calls it follows the body's
		// closing brace on the same line so it stays under the same preprocessor conditionals without shifting later lines
		var type = entry.Groups["type"].Value;
		var entryName = entry.Groups["name"].Value;
		var nameEnd = entry.Groups["name"].Index + entry.Groups["name"].Length;
		var call = $"{entryName}StandIn( {string.Join( ", ", arguments )} )";
		var with = parameters.Length == 0 ? "out uint standInCoverage : SV_Coverage" : $"{parameters}, out uint standInCoverage : SV_Coverage";
		var result = type == "void" ? $"{call};" : $"{type} result = {call};";
		var returned = type == "void" ? "" : " return result;";
		var wrapper = $" [shader( \"pixel\" )] {type} {entryName}( {with} ){entry.Groups["semantic"].Value} {{ {Killed} = false; {result} standInCoverage = {Killed} ? 0u : 0xFFFFFFFFu;{returned} }}";
		return text[..entry.Index] + $"{type} {entryName}StandIn" + text[nameEnd..(bodyEnd + 1)] + wrapper + text[(bodyEnd + 1)..];
	}

	/// <summary>
	/// The index of the closing brace matching the entry's opening brace at <paramref name="openBrace"/>, skipping comments,
	/// literals and preprocessor directives; -1 if an enclosing conditional ends inside the body or a branch's braces diverge.
	/// </summary>
	static int FindBodyEnd( string text, int openBrace )
	{
		if ( openBrace >= text.Length || text[openBrace] != '{' ) return -1;

		var depth = 0;
		var inComment = false;
		var lineStart = false;
		var branches = new Stack<(int Before, int? After, bool HasElse)>();

		for ( int i = openBrace; i < text.Length; i++ )
		{
			var ch = text[i];
			if ( inComment )
			{
				if ( ch == '*' && i + 1 < text.Length && text[i + 1] == '/' )
				{
					inComment = false;
					i++;
				}

				continue;
			}

			if ( ch == '\n' )
			{
				lineStart = true;
				continue;
			}

			if ( lineStart && ch is ' ' or '\t' ) continue;

			if ( lineStart && ch == '#' )
			{
				var end = i;
				while ( end < text.Length )
				{
					var nl = text.IndexOf( '\n', end );
					if ( nl < 0 )
					{
						end = text.Length;
						break;
					}

					end = nl;
					if ( nl == 0 || text[nl - 1] != '\\' ) break;
					end = nl + 1;
				}

				var directiveMatch = Directive().Match( text[i..end] );
				if ( directiveMatch.Success )
				{
					switch ( directiveMatch.Groups["directive"].Value )
					{
						case "if":
						case "ifdef":
						case "ifndef":
							branches.Push( (depth, null, false) );
							break;
						case "elif":
						case "else":
							if ( branches.Count == 0 ) return -1;
							var current = branches.Pop();
							if ( current.After is { } expected && expected != depth ) return -1;
							branches.Push( (current.Before, depth, current.HasElse || directiveMatch.Groups["directive"].Value == "else") );
							depth = current.Before;
							break;
						case "endif":
							if ( branches.Count == 0 ) return -1;
							var finished = branches.Pop();
							if ( finished.HasElse )
							{
								if ( finished.After is { } expectedElse && expectedElse != depth ) return -1;
							}
							else if ( depth != finished.Before || (finished.After is { } expectedIf && expectedIf != finished.Before) )
							{
								return -1;
							}
							break;
					}
				}

				i = end - 1;
				lineStart = false;
				continue;
			}

			lineStart = false;

			if ( ch == '/' && i + 1 < text.Length && text[i + 1] == '/' )
			{
				var nl = text.IndexOf( '\n', i + 2 );
				if ( nl < 0 ) break;
				i = nl - 1;
				continue;
			}

			if ( ch == '/' && i + 1 < text.Length && text[i + 1] == '*' )
			{
				inComment = true;
				i++;
				continue;
			}

			if ( ch is '"' or '\'' )
			{
				for ( i++; i < text.Length && text[i] != ch && text[i] != '\n'; i++ )
				{
					if ( text[i] == '\\' && i + 1 < text.Length ) i++;
				}

				continue;
			}

			if ( ch == '{' )
			{
				depth++;
			}
			else if ( ch == '}' )
			{
				if ( --depth == 0 ) return branches.Count == 0 ? i : -1;
			}
		}

		return -1;
	}

	// A pixel entry: its [shader] attribute, return type, name, parameters on any lines and return semantic
	[GeneratedRegex( @"\[\s*shader\s*\(\s*""pixel""\s*\)\s*\]\s*(?<type>[A-Za-z_][\w:]*)\s+(?<name>[A-Za-z_]\w*)\s*\((?<parameters>[^()]*)\)(?<semantic>\s*:\s*\w+)?\s*(?=\{)" )]
	private static partial Regex PixelEntry();

	/// <summary>Whether a text discards a pixel (<c>discard</c>, <c>clip( ... )</c>).</summary>
	public static bool Discards( string text ) => DiscardWord().IsMatch( text );

	[GeneratedRegex( @"\bdiscard\b|\bclip\s*\(" )]
	private static partial Regex DiscardWord();

	[GeneratedRegex( @"^\s*#\s*(?<directive>if|ifdef|ifndef|elif|else|endif)\b(?<rest>.*)$" )]
	private static partial Regex Directive();

	[GeneratedRegex( @"^\s*#\s*(define|undef)\b" )]
	private static partial Regex Defines();

	[GeneratedRegex( @"^\s*((RenderState|DynamicCombo|DynamicComboRule|StaticCombo|StaticComboRule|Feature|FeatureRule)\s*\(.*\)\s*;?\s*)?(//.*)?$" )]
	private static partial Regex Declarative();

	[GeneratedRegex( @"\b(struct|class|cbuffer|interface|enum|namespace)\b" )]
	private static partial Regex TypeScope();

	[GeneratedRegex( @"\bdefined\s*(\(\s*(?<name>\w+)\s*\)|(?<name>\w+))" )]
	private static partial Regex DefinedTest();

	// A local's declaration starting a line: "Type name = ...", "const Type name;", "Ns::Type<T> name = ..."
	[GeneratedRegex( @"^\s*(?<head>(?<static>static\s+)?(?:(?:const|precise|uniform)\s+)*(?<type>[A-Za-z_]\w*(?:::[A-Za-z_]\w*)*(?:\s*<[^<>;=()]*>)?)\s+(?<name>[A-Za-z_]\w*))\s*(?<rest>[=;\[,].*)$" )]
	private static partial Regex Declaration();

	// Locals that can't be declared apart from their initializer
	[GeneratedRegex( @"^(RW|RasterizerOrdered)?(Texture|Buffer|StructuredBuffer|ByteAddressBuffer|Sampler|ConstantBuffer|AppendStructuredBuffer|ConsumeStructuredBuffer|RaytracingAccelerationStructure)" )]
	private static partial Regex Resource();

	[GeneratedRegex( @"\belse$" )]
	private static partial Regex ElseEnd();

	// Words a declaration's type can't be: statements that look like one ("return x;")
	static readonly HashSet<string> Statements = new( StringComparer.Ordinal ) { "return", "else", "if", "for", "while", "do", "switch", "case", "goto", "discard", "break", "continue", "default", "typedef", "struct", "class", "using", "namespace", "throw", "let", "var" };

	sealed class Branch
	{
		public int Line;
		public string Directive, Condition;
		public int First, End;
	}

	sealed class Form( string[] lines, HashSet<string> runtime )
	{
		readonly string[] output = (string[])lines.Clone();
		public readonly HashSet<string> Refused = new( StringComparer.Ordinal );
		public readonly HashSet<string> Read = new( StringComparer.Ordinal );

		// Scope kinds open at each point, innermost last: true for code (a function body or a block in one)
		readonly List<bool> scopes = new();
		bool inComment;

		public (string Text, HashSet<string> Read)? Run()
		{
			Walk( 0, lines.Length );
			if ( Refused.Count > 0 ) return null;
			return (string.Join( "\n", output ), Read);
		}

		bool InCode => scopes.Count > 0 && scopes[^1];

		IEnumerable<string> Mentioned( string condition ) => runtime.Where( c => Regex.IsMatch( condition, $@"\b{Regex.Escape( c )}\b" ) );

		void Walk( int start, int end )
		{
			for ( int i = start; i < end; i++ )
			{
				var match = Directive().Match( lines[i] );
				if ( !match.Success )
				{
					Scan( lines[i] );
					continue;
				}

				if ( match.Groups["directive"].Value is not ("if" or "ifdef" or "ifndef") ) continue;
				var branches = Group( i, out var endif );
				if ( endif < 0 )
				{
					// Unbalanced: nothing can be said of the rest
					Refused.UnionWith( runtime );
					return;
				}

				var mentioned = branches.SelectMany( b => Mentioned( b.Condition ) ).ToHashSet();
				if ( mentioned.Count == 0 ) WalkPlain( branches );
				else Rewrite( branches, endif, mentioned );
				i = endif;
			}
		}

		// A group on other macros: as it is, each branch from the scopes at its start (the first's end scopes hold after it)
		void WalkPlain( List<Branch> branches )
		{
			var before = scopes.ToList();
			List<bool> after = null;
			foreach ( var branch in branches )
			{
				scopes.Clear();
				scopes.AddRange( before );
				Walk( branch.First, branch.End );
				after ??= scopes.ToList();
			}

			scopes.Clear();
			scopes.AddRange( after ?? before );
		}

		void Rewrite( List<Branch> branches, int endif, HashSet<string> mentioned )
		{
			var code = InCode;
			var depth = scopes.Count;
			var allDeclarative = true;
			foreach ( var branch in branches )
			{
				for ( int l = branch.First; l < branch.End; l++ )
				{
					if ( Defines().IsMatch( lines[l] ) || lines[l].TrimEnd().EndsWith( '\\' ) )
					{
						Refused.UnionWith( mentioned );
						return;
					}

					if ( !Directive().IsMatch( lines[l] ) && !Declarative().IsMatch( lines[l] ) ) allDeclarative = false;
				}
			}

			if ( !code && allDeclarative )
			{
				// Render states and declarations of combos: read from the text per combo, not compiled
				for ( int l = branches[0].Line; l <= endif; l++ ) output[l] = "";
				return;
			}

			if ( !code && branches.Count > 1 )
			{
				Refused.UnionWith( mentioned );
				return;
			}

			var before = scopes.ToList();
			var hoisted = new Dictionary<string, string>( StringComparer.Ordinal );
			foreach ( var branch in branches )
			{
				scopes.Clear();
				scopes.AddRange( before );
				Walk( branch.First, branch.End );
				if ( scopes.Count != depth || !scopes.SequenceEqual( before ) )
				{
					Refused.UnionWith( mentioned );
					return;
				}

				if ( !code )
				{
					output[branch.Line] = "";
					continue;
				}

				// In a function, a branch becomes a block: what it declares at its own level is declared before the block, so
				// code after the group still reads it, and a branch that ends a statement the group's end continues can't be one
				if ( Condition( branch ) is not { } condition || !Hoist( branch, hoisted ) )
				{
					Refused.UnionWith( mentioned );
					return;
				}

				output[branch.Line] = branch.Directive switch
				{
					"elif" => $"}} else if ( {condition} ) {{",
					"else" => "} else {",
					_ => $"if ( {condition} ) {{",
				};
			}

			// Declared on the group's first line, before its block, so its lines keep their numbers
			if ( hoisted.Count > 0 ) output[branches[0].Line] = string.Concat( hoisted.Select( h => $"{h.Value} {h.Key}; " ) ) + output[branches[0].Line];
			output[endif] = code ? "}" : "";
			Read.UnionWith( mentioned );
			scopes.Clear();
			scopes.AddRange( before );
		}

		// A branch's declarations at its own level (not in a block of its own) as assignments, each name and type added to
		// hoisted; false when one can't be moved before the block (several names, an array, a resource, an initializer list,
		// a static, another type of the same name) or the branch ends in a statement the code after the group finishes
		bool Hoist( Branch branch, Dictionary<string, string> hoisted )
		{
			var level = 0;
			var comment = false;
			string last = null;
			for ( int l = branch.First; l < branch.End; l++ )
			{
				if ( Directive().IsMatch( lines[l] ) ) continue;
				var lineComment = comment;
				var text = Code( output[l], ref comment );
				if ( text.Trim().Length > 0 ) last = text.Trim();
				if ( level == 0 && Declaration().Match( text ) is { Success: true } declaration && !Statements.Contains( declaration.Groups["type"].Value ) )
				{
					var type = declaration.Groups["type"].Value;
					var name = declaration.Groups["name"].Value;
					var rest = declaration.Groups["rest"].Value;
					if ( declaration.Groups["static"].Success || rest.StartsWith( ',' ) || rest.StartsWith( '[' ) || Resource().IsMatch( type ) || rest.TrimStart( '=', ' ', '\t' ).StartsWith( '{' ) ) return false;
					if ( hoisted.TryGetValue( name, out var known ) && known != type ) return false;
					hoisted[name] = type;

					// The original line, from where the declaration starts: its initializer as an assignment, or what follows it
					var at = output[l].IndexOf( declaration.Groups["head"].Value, StringComparison.Ordinal );
					if ( at < 0 ) return false;
					if ( rest.StartsWith( '=' ) )
					{
						// A statement after the initializer would stay in the block, and it may declare
						var semicolon = rest.IndexOf( ';' );
						if ( semicolon >= 0 && rest[(semicolon + 1)..].Trim().Length > 0 ) return false;
						output[l] = output[l][..at] + name + " " + output[l][(at + declaration.Groups["head"].Value.Length)..].TrimStart();
					}
					else
					{
						// "float a; float2 b;": the next statement on the line is read again, as a line of its own
						var end = output[l].IndexOf( ';', at + declaration.Groups["head"].Value.Length );
						if ( end < 0 ) return false;
						var after = output[l][(end + 1)..];
						output[l] = output[l][..at] + after.TrimStart();
						if ( after.Trim().Length > 0 )
						{
							comment = lineComment;
							l--;
							continue;
						}
					}
				}

				foreach ( var ch in text )
				{
					if ( ch == '{' ) level++;
					else if ( ch == '}' ) level--;
				}
			}

			// "if ( x ) { ... } else" closed by the block after the group
			return last is null || !ElseEnd().IsMatch( last );
		}

		// A line's code without its comments and strings, following a block comment across lines
		static string Code( string line, ref bool comment )
		{
			var code = new StringBuilder( line.Length );
			PassPreprocessor.Code( line, ref comment, code );
			return code.ToString();
		}

		// A branch's condition as code: a test of whether a combo is defined holds (every combo is); one of another macro can't be read
		string Condition( Branch branch )
		{
			switch ( branch.Directive )
			{
				case "else": return "true";
				case "ifdef": return runtime.Contains( branch.Condition.Trim() ) ? "true" : null;
				case "ifndef": return runtime.Contains( branch.Condition.Trim() ) ? "false" : null;
			}

			var condition = StripComment( branch.Condition ).Trim();
			var unknown = false;
			condition = DefinedTest().Replace( condition, m =>
			{
				if ( runtime.Contains( m.Groups["name"].Value ) ) return "true";
				unknown = true;
				return m.Value;
			} );

			return unknown || condition.Length == 0 ? null : $"bool( {condition} )";
		}

		static string StripComment( string text )
		{
			var comment = text.IndexOf( "//", StringComparison.Ordinal );
			if ( comment >= 0 ) text = text[..comment];
			var block = text.IndexOf( "/*", StringComparison.Ordinal );
			return block >= 0 ? text[..block] : text;
		}

		// The branches of the group opened at line start, and its #endif (-1 when it has none)
		List<Branch> Group( int start, out int endif )
		{
			var branches = new List<Branch>();
			var nested = 0;
			Branch current = null;
			for ( int l = start; l < lines.Length; l++ )
			{
				var match = Directive().Match( lines[l] );
				if ( !match.Success ) continue;
				var directive = match.Groups["directive"].Value;
				if ( l > start && directive is "if" or "ifdef" or "ifndef" )
				{
					nested++;
					continue;
				}

				if ( nested > 0 )
				{
					if ( directive == "endif" ) nested--;
					continue;
				}

				if ( current is not null ) current.End = l;
				if ( directive == "endif" )
				{
					endif = l;
					return branches;
				}

				current = new Branch { Line = l, Directive = directive, Condition = match.Groups["rest"].Value, First = l + 1 };
				branches.Add( current );
			}

			endif = -1;
			return branches;
		}

		// Follow a line's braces, outside comments and strings, telling code scopes from type scopes by what opened them
		readonly StringBuilder header = new();

		void Scan( string line )
		{
			for ( int c = 0; c < line.Length; c++ )
			{
				var ch = line[c];
				if ( inComment )
				{
					if ( ch == '*' && c + 1 < line.Length && line[c + 1] == '/' )
					{
						inComment = false;
						c++;
					}

					continue;
				}

				if ( ch == '/' && c + 1 < line.Length && line[c + 1] == '/' ) break;
				if ( ch == '/' && c + 1 < line.Length && line[c + 1] == '*' )
				{
					inComment = true;
					c++;
					continue;
				}

				if ( ch == '"' )
				{
					var close = line.IndexOf( '"', c + 1 );
					c = close < 0 ? line.Length : close;
					continue;
				}

				switch ( ch )
				{
					case '{':
						scopes.Add( InCode || !TypeScope().IsMatch( header.ToString() ) && Regex.IsMatch( header.ToString(), @"\)\s*(:\s*\w+\s*)?$" ) );
						header.Clear();
						break;
					case '}':
						if ( scopes.Count > 0 ) scopes.RemoveAt( scopes.Count - 1 );
						header.Clear();
						break;
					case ';':
						header.Clear();
						break;
					default:
						header.Append( ch );
						break;
				}
			}

			header.Append( ' ' );
		}
	}
}
