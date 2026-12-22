using System.Text;

namespace Borealis.Slang;

/// <summary>
/// A <c>.vmat</c>'s text, kept exactly as written: reading it never changes a byte, and an edit changes only the
/// characters of what it sets, adds or removes, in the file's own style (quoting, indentation, line endings). Read as
/// <see cref="VmatSource"/> reads it: the material's block is <c>Layer0 { }</c> (or a bare <c>{ }</c>), holding values and
/// blocks such as <c>Attributes { }</c> and <c>SystemAttributes { }</c>. Immutable: each edit returns a new text.
/// </summary>
public sealed class VmatText
{
	/// <summary>A key and its value, or the block it opens.</summary>
	public sealed class Entry
	{
		/// <summary>The key, unquoted.</summary>
		public string Key { get; init; }

		/// <summary>The value, unquoted; null for a block.</summary>
		public string Value { get; init; }

		/// <summary>The block it opens; null for a value.</summary>
		public Block Block { get; init; }

		internal Token KeyToken { get; init; }
		internal Token ValueToken { get; init; }

		/// <summary>Where the entry ends in the text: after its value, or after its block's closing brace.</summary>
		internal int End => Block is { } block ? block.CloseEnd : ValueToken.End;
	}

	/// <summary>The entries between a pair of braces (or of the whole file, where it has no block).</summary>
	public sealed class Block
	{
		/// <summary>Its entries, in order.</summary>
		public IReadOnlyList<Entry> Entries { get; init; }

		/// <summary>Where its <c>{</c> is; -1 for the file.</summary>
		internal int Open { get; init; }

		/// <summary>Where its <c>}</c> is; the text's length when it has none.</summary>
		internal int Close { get; init; }

		internal int CloseEnd => Close < Text.Length ? Close + 1 : Close;

		internal string Text { get; init; }

		/// <summary>An entry by key (case-insensitive), or null.</summary>
		public Entry Find( string key ) => Entries.FirstOrDefault( e => e.Key.Equals( key, StringComparison.OrdinalIgnoreCase ) );
	}

	internal enum TokenKind { Open, Close, Quoted, Bare }

	internal readonly record struct Token( TokenKind Kind, int Start, int End )
	{
		/// <summary>The token's text, without its quotes.</summary>
		public string Value( string text ) => Kind == TokenKind.Quoted
			? text[(Start + 1)..(End > Start + 1 && End <= text.Length && text[End - 1] == '"' ? End - 1 : End)]
			: text[Start..End];
	}

	/// <summary>The text, as read or as the last edit left it.</summary>
	public string Text { get; }

	/// <summary>The material's block: <c>Layer0 { }</c>, a bare <c>{ }</c>, or the file where it has neither.</summary>
	public Block Material { get; }

	/// <summary>The line ending the text uses: <c>\r\n</c> where it has one, else <c>\n</c>.</summary>
	public string NewLine { get; }

	VmatText( string text )
	{
		Text = text;
		NewLine = text.Contains( "\r\n", StringComparison.Ordinal ) ? "\r\n" : "\n";
		Material = ReadMaterial( text );
	}

	/// <summary>Read a material's text.</summary>
	public static VmatText Parse( string text ) => new( text ?? "" );

	/// <inheritdoc/>
	public override string ToString() => Text;

	/// <summary>The material's values (not its blocks), in order.</summary>
	public IEnumerable<(string Key, string Value)> Values => Material.Entries.Where( e => e.Block is null ).Select( e => (e.Key, e.Value) );

	/// <summary>A block in the material's block by name (<c>Attributes</c>), or null.</summary>
	public Block FindBlock( string name ) => Material.Entries.FirstOrDefault( e => e.Block is not null && e.Key.Equals( name, StringComparison.OrdinalIgnoreCase ) )?.Block;

	/// <summary>
	/// A value by key (case-insensitive): of the material's block, or of the block in it named <paramref name="block"/>
	/// (<c>Attributes</c>). Null when it isn't set.
	/// </summary>
	public string Get( string key, string block = null )
	{
		// Indexed, not a query or foreach over the interface: an editor's controls read their values every frame
		var within = block is null ? Material : FindBlock( block );
		if ( within is null ) return null;
		var entries = within.Entries;
		for ( int i = 0; i < entries.Count; i++ )
		{
			var entry = entries[i];
			if ( entry.Block is null && entry.Key.Equals( key, StringComparison.OrdinalIgnoreCase ) ) return entry.Value;
		}

		return null;
	}

	/// <summary>
	/// The text with <paramref name="key"/> set to <paramref name="value"/>: its value replaced where it's set (later
	/// duplicates of it removed), else added after the block's last value, the block made where it's missing. Setting it to
	/// what it is already returns this text.
	/// </summary>
	public VmatText Set( string key, string value, string block = null )
	{
		ArgumentException.ThrowIfNullOrEmpty( key );
		value ??= "";

		if ( block is not null && FindBlock( block ) is null ) return AddBlock( block ).Set( key, value, block );

		var within = block is null ? Material : FindBlock( block );
		var matches = within.Entries.Where( e => e.Block is null && e.Key.Equals( key, StringComparison.OrdinalIgnoreCase ) ).ToList();
		if ( matches.Count == 0 ) return Insert( within, key, value );

		var first = matches[0];
		var text = this;
		if ( matches.Count > 1 )
		{
			// Later duplicates go first, last to first, so the first's place doesn't move
			for ( int i = matches.Count - 1; i >= 1; i-- ) text = new VmatText( text.Without( matches[i] ) );
			return text.Set( key, value, block );
		}

		if ( first.Value == value ) return this;
		var token = first.ValueToken;
		var quoted = token.Kind == TokenKind.Quoted || NeedsQuotes( value );
		return new VmatText( string.Concat( Text.AsSpan( 0, token.Start ), quoted ? Quote( value ) : value, Text.AsSpan( token.End ) ) );
	}

	/// <summary>The text without <paramref name="key"/> (every one of it) in the material's block or <paramref name="block"/>; this text when it isn't set.</summary>
	public VmatText Remove( string key, string block = null )
	{
		var within = block is null ? Material : FindBlock( block );
		if ( within is null ) return this;
		var matches = within.Entries.Where( e => e.Block is null && e.Key.Equals( key, StringComparison.OrdinalIgnoreCase ) ).ToList();
		if ( matches.Count == 0 ) return this;

		var text = Text;
		for ( int i = matches.Count - 1; i >= 0; i-- ) text = WithoutSpan( text, matches[i].KeyToken.Start, matches[i].End );
		return new VmatText( text );
	}

	/// <summary>The text with <paramref name="entry"/> taken out.</summary>
	string Without( Entry entry ) => WithoutSpan( Text, entry.KeyToken.Start, entry.End );

	/// <summary>
	/// <paramref name="text"/> without the characters from <paramref name="start"/> to <paramref name="end"/>: the whole line
	/// where nothing else is on it, else the span and the spaces after it.
	/// </summary>
	static string WithoutSpan( string text, int start, int end )
	{
		var lineStart = start;
		while ( lineStart > 0 && text[lineStart - 1] is ' ' or '\t' ) lineStart--;
		var lineEnd = end;
		while ( lineEnd < text.Length && text[lineEnd] is ' ' or '\t' ) lineEnd++;

		var ownLine = (lineStart == 0 || text[lineStart - 1] == '\n') && (lineEnd == text.Length || text[lineEnd] is '\r' or '\n');
		if ( ownLine )
		{
			if ( lineEnd < text.Length && text[lineEnd] == '\r' ) lineEnd++;
			if ( lineEnd < text.Length && text[lineEnd] == '\n' ) lineEnd++;
			return text.Remove( lineStart, lineEnd - lineStart );
		}

		return text.Remove( start, lineEnd - start );
	}

	/// <summary>The text with an entry added to <paramref name="block"/>, in the block's style.</summary>
	VmatText Insert( Block block, string key, string value )
	{
		var style = Style( block );

		// A feature's value is bare where keys are, as the material editor writes them (F_TRANSLUCENT 1); everything else quoted
		var bare = !style.QuotedKeys && key.StartsWith( "F_", StringComparison.Ordinal ) && int.TryParse( value, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out _ );
		var entry = Key( key, style.QuotedKeys ) + style.Separator + (bare ? value : Quote( value ));

		// One line: before the closing brace, a space either side
		if ( block.Open >= 0 && Text.IndexOf( '\n', block.Open, block.Close - block.Open ) < 0 )
		{
			var before = Text[block.Close - 1] is ' ' or '\t' ? "" : " ";
			return new VmatText( Text.Insert( block.Close, before + entry + " " ) );
		}

		// After the last value's line, or the opening brace's line; the file's end when it has no block
		var last = block.Entries.LastOrDefault( e => e.Block is null );
		var after = last is not null ? LineEnd( last.End ) : block.Open >= 0 ? LineEnd( block.Open + 1 ) : Text.Length;
		var line = style.Indent + entry + NewLine;
		if ( after == Text.Length && Text.Length > 0 && Text[^1] != '\n' ) line = NewLine + line;
		return new VmatText( Text.Insert( after, line ) );
	}

	/// <summary>The text with an empty block named <paramref name="name"/> at the end of the material's block.</summary>
	VmatText AddBlock( string name )
	{
		var block = Material;
		var style = Style( block );
		var key = Key( name, style.QuotedKeys );
		if ( block.Open >= 0 && Text.IndexOf( '\n', block.Open, block.Close - block.Open ) < 0 )
		{
			var before = Text[block.Close - 1] is ' ' or '\t' ? "" : " ";
			return new VmatText( Text.Insert( block.Close, before + key + " { } " ) );
		}

		var indent = style.Indent;
		var text = NewLine + indent + key + NewLine + indent + "{" + NewLine + indent + "}" + NewLine;

		// Before the closing brace's line, after a blank line; at the file's end when it has no block
		var at = block.Open >= 0 ? LineStart( block.Close ) : Text.Length;
		if ( at == Text.Length && Text.Length > 0 && Text[^1] != '\n' ) text = NewLine + text;
		return new VmatText( Text.Insert( at, text ) );
	}

	/// <summary>How a block's entries are written: whether keys are quoted, what separates a key from its value, and the indent.</summary>
	(bool QuotedKeys, string Separator, string Indent) Style( Block block )
	{
		var sample = block.Entries.FirstOrDefault( e => e.Block is null ) ?? block.Entries.FirstOrDefault();

		// An empty block takes the material's keys and separator
		var (quoted, separator) = sample is null && block != Material ? KeyStyle( Material ) : KeyStyle( block );

		string indent;
		if ( sample is not null && LineIndent( sample.KeyToken.Start ) is { } own ) indent = own;
		else if ( block.Open >= 0 ) indent = (LineIndent( block.Open ) ?? "") + "\t";
		else indent = "";
		return (quoted, separator, indent);
	}

	/// <summary>Whether a block's keys are quoted, and what separates its first value from its key (a space when it has none).</summary>
	(bool Quoted, string Separator) KeyStyle( Block block )
	{
		var sample = block.Entries.FirstOrDefault( e => e.Block is null ) ?? block.Entries.FirstOrDefault();
		var quoted = sample?.KeyToken.Kind == TokenKind.Quoted;
		var separator = " ";
		if ( sample is { Block: null } )
		{
			var between = Text[sample.KeyToken.End..sample.ValueToken.Start];
			if ( between.Length > 0 && between.All( c => c is ' ' or '\t' ) ) separator = between;
		}

		return (quoted, separator);
	}

	/// <summary>The spaces and tabs before <paramref name="at"/> on its line, when nothing else is; else null.</summary>
	string LineIndent( int at )
	{
		var start = LineStart( at );
		var indent = Text[start..at];
		return indent.All( c => c is ' ' or '\t' ) ? indent : null;
	}

	int LineStart( int at )
	{
		var newline = at > 0 ? Text.LastIndexOf( '\n', at - 1 ) : -1;
		return newline + 1;
	}

	/// <summary>Where the line holding <paramref name="at"/> ends, after its line ending.</summary>
	int LineEnd( int at )
	{
		var newline = at < Text.Length ? Text.IndexOf( '\n', at ) : -1;
		return newline < 0 ? Text.Length : newline + 1;
	}

	static string Key( string key, bool quoted ) => quoted || NeedsQuotes( key ) ? Quote( key ) : key;

	static string Quote( string value ) => "\"" + value + "\"";

	/// <summary>Whether a value can't be written bare: empty, or holding a space, brace, quote or comment.</summary>
	static bool NeedsQuotes( string value ) => value.Length == 0 || value.Any( c => char.IsWhiteSpace( c ) || c is '{' or '}' or '"' ) || value.Contains( "//", StringComparison.Ordinal );

	/// <summary>The material's block, as <see cref="VmatSource.Parse"/> finds it: the first key's block, a bare block, or the file.</summary>
	static Block ReadMaterial( string text )
	{
		var tokens = Tokens( text ).ToList();
		var at = 0;
		if ( tokens.Count >= 2 && tokens[0].Kind != TokenKind.Open && tokens[1].Kind == TokenKind.Open )
		{
			at = 2;
			return ReadBlock( text, tokens, ref at, tokens[1].Start );
		}

		if ( tokens.Count >= 1 && tokens[0].Kind == TokenKind.Open )
		{
			at = 1;
			return ReadBlock( text, tokens, ref at, tokens[0].Start );
		}

		return ReadBlock( text, tokens, ref at, -1 );
	}

	/// <summary>A block's entries from <paramref name="at"/> to its closing brace (taken), or to the end.</summary>
	static Block ReadBlock( string text, List<Token> tokens, ref int at, int open )
	{
		var entries = new List<Entry>();
		while ( at < tokens.Count && tokens[at].Kind != TokenKind.Close )
		{
			var key = tokens[at++];
			if ( key.Kind == TokenKind.Open )
			{
				// A block with no key: read past it
				ReadBlock( text, tokens, ref at, key.Start );
				continue;
			}

			if ( at >= tokens.Count ) break;
			if ( tokens[at].Kind == TokenKind.Open )
			{
				var start = tokens[at++].Start;
				entries.Add( new Entry { Key = key.Value( text ), KeyToken = key, Block = ReadBlock( text, tokens, ref at, start ) } );
				continue;
			}

			if ( tokens[at].Kind == TokenKind.Close ) break;
			var value = tokens[at++];
			entries.Add( new Entry { Key = key.Value( text ), KeyToken = key, Value = value.Value( text ), ValueToken = value } );
		}

		var close = text.Length;
		if ( at < tokens.Count && tokens[at].Kind == TokenKind.Close ) close = tokens[at++].Start;
		return new Block { Entries = entries, Open = open, Close = close, Text = text };
	}

	/// <summary>KeyValues tokens, as <see cref="VmatSource"/> reads them: quoted strings, bare words and braces; <c>//</c> comments and a byte order mark skipped.</summary>
	static IEnumerable<Token> Tokens( string text )
	{
		var i = 0;
		while ( i < text.Length )
		{
			var c = text[i];
			if ( char.IsWhiteSpace( c ) || c == '\uFEFF' ) { i++; continue; }
			if ( c == '/' && i + 1 < text.Length && text[i + 1] == '/' )
			{
				while ( i < text.Length && text[i] != '\n' ) i++;
				continue;
			}

			if ( c is '{' or '}' )
			{
				yield return new Token( c == '{' ? TokenKind.Open : TokenKind.Close, i, i + 1 );
				i++;
				continue;
			}

			if ( c == '"' )
			{
				var end = text.IndexOf( '"', i + 1 );
				end = end < 0 ? text.Length : end + 1;
				yield return new Token( TokenKind.Quoted, i, end );
				i = end;
				continue;
			}

			var start = i;
			while ( i < text.Length && !char.IsWhiteSpace( text[i] ) && text[i] is not ('{' or '}' or '"') ) i++;
			yield return new Token( TokenKind.Bare, start, i );
		}
	}
}
