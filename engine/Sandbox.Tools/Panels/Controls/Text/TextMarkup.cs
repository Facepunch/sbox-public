using System;
using System.Globalization;
using System.Net;
using System.Text;

namespace Editor;

/// <summary>
/// The HTML that labels, tooltips and the console are written in: bold, italic, underline, links, spans and fonts with
/// colours and sizes, headings, lists, rules and preformatted text. A table comes out as a line for each row.
/// </summary>
internal static class TextMarkup
{
	/// <summary>
	/// Whether text looks like it's HTML: the first line has a tag in it that we know.
	/// </summary>
	public static bool IsMarkup( string text )
	{
		if ( string.IsNullOrEmpty( text ) ) return false;

		var start = text.AsSpan().TrimStart();
		if ( start.StartsWith( "<!doc", StringComparison.OrdinalIgnoreCase ) || start.StartsWith( "<?xml" ) ) return true;

		var open = start.IndexOfAny( '<', '\n' );
		var before = open < 0 ? start : start[..open];
		if ( before.Contains( "&lt;", StringComparison.Ordinal ) ) return true;
		if ( open < 0 || start[open] != '<' ) return false;

		var close = start[open..].IndexOf( '>' );
		if ( close < 0 ) return false;

		var tag = start.Slice( open + 1, close - 1 );
		if ( tag.Length > 0 && tag[0] == '!' ) tag = tag[1..];

		var length = 0;
		while ( length < tag.Length && char.IsLetterOrDigit( tag[length] ) ) length++;
		if ( length == 0 ) return false;

		var rest = tag[length..];
		if ( rest.Length > 0 && !char.IsWhiteSpace( rest[0] ) && rest is not "/" ) return false;

		return _tags.Contains( tag[..length].ToString().ToLowerInvariant() );
	}

	static readonly HashSet<string> _tags =
	[
		"a", "address", "b", "big", "blockquote", "body", "br", "center", "cite", "code", "dd", "del", "dfn", "div", "dl", "dt", "em", "font",
		"h1", "h2", "h3", "h4", "h5", "h6", "head", "hr", "html", "i", "img", "kbd", "li", "meta", "nobr", "ol", "p", "pre", "qt", "s", "samp",
		"script", "small", "span", "strike", "strong", "style", "sub", "sup", "table", "tbody", "td", "tfoot", "th", "thead", "title", "tr",
		"tt", "u", "ul", "var"
	];

	public static List<TextParagraph> Parse( string html, in TextFont font ) => new Parser( html ?? "", font ).Parse();

	readonly record struct Element( string Tag, TextFormat Format, bool Preformatted, TextFlag? Align );

	sealed class Parser( string html, TextFont font )
	{
		readonly List<TextParagraph> _paragraphs = new();
		readonly List<Element> _open = new();
		readonly List<int?> _lists = new();
		readonly StringBuilder _text = new();

		TextParagraph _paragraph;
		TextFormat _format;
		TextFlag? _align;
		bool _preformatted;

		// Space there was between words, which only counts if there's something on both sides
		bool _space;
		TextFormat _spaceFormat;

		public List<TextParagraph> Parse()
		{
			var at = 0;

			while ( at < html.Length )
			{
				var open = html.IndexOf( '<', at );
				if ( open < 0 || open + 1 >= html.Length ) open = html.Length;

				if ( open > at )
				{
					AddText( html[at..open] );
					at = open;
					continue;
				}

				if ( open == html.Length ) break;

				if ( string.CompareOrdinal( html, open, "<!--", 0, 4 ) == 0 )
				{
					var end = html.IndexOf( "-->", open, StringComparison.Ordinal );
					at = end < 0 ? html.Length : end + 3;
					continue;
				}

				var close = html.IndexOf( '>', open );

				// Not a tag at all, just less than something
				if ( close < 0 || !(char.IsLetter( html[open + 1] ) || html[open + 1] is '/' or '!' or '?') )
				{
					AddText( "<" );
					at = open + 1;
					continue;
				}

				at = close + 1;
				var skip = Tag( html[(open + 1)..close] );
				if ( skip is null ) continue;

				// What's in these isn't for reading
				var skipTo = html.IndexOf( $"</{skip}", at, StringComparison.OrdinalIgnoreCase );
				at = skipTo < 0 ? html.Length : skipTo;
			}

			FinishParagraph();
			if ( _paragraphs.Count == 0 ) _paragraphs.Add( new TextParagraph() );

			// Space around the whole thing isn't between anything
			_paragraphs[0].Style = _paragraphs[0].Style with { Before = 0 };
			_paragraphs[^1].Style = _paragraphs[^1].Style with { After = 0 };
			return _paragraphs;
		}

		void AddText( string source )
		{
			var text = WebUtility.HtmlDecode( source );

			if ( _preformatted )
			{
				var lines = text.ReplaceLineEndings( "\n" );
				if ( _paragraph is null && lines.StartsWith( '\n' ) ) lines = lines[1..];
				if ( lines.Length > 0 ) Current().Append( lines.Replace( '\n', TextParagraph.LineBreak ), _format );
				return;
			}

			_text.Clear();
			foreach ( var c in text )
			{
				if ( c is ' ' or '\t' or '\n' or '\r' or '\f' )
				{
					// A run of space is drawn like the first of it, so one before a link isn't underlined
					if ( !_space ) _spaceFormat = _format;
					_space = true;
					continue;
				}

				if ( _space && _text.Length > 0 ) _text.Append( ' ' );
				else if ( _space && _paragraph is { Length: > 0 } && !AtLineStart ) _paragraph.Append( " ", _spaceFormat );
				_space = false;
				_text.Append( c );
			}

			if ( _text.Length > 0 ) Current().Append( _text.ToString(), _format );
		}

		bool AtLineStart => _text.Length == 0 && _paragraph is { Length: > 0 } && _paragraph.Text[^1] == TextParagraph.LineBreak;

		TextParagraph Current()
		{
			if ( _paragraph is not null ) return _paragraph;

			_paragraph = new TextParagraph { Style = new ParagraphStyle( Indent: _lists.Count * 24, Align: _align ) };
			return _paragraph;
		}

		void FinishParagraph()
		{
			_space = false;
			if ( _paragraph is null ) return;

			_paragraphs.Add( _paragraph );
			_paragraph = null;
		}

		/// <summary>
		/// Start on a new line, at least some space below what's above.
		/// </summary>
		void Break( int space )
		{
			FinishParagraph();
			if ( space > 0 && _paragraphs.Count > 0 )
			{
				var above = _paragraphs[^1];
				above.Style = above.Style with { After = Math.Max( above.Style.After, space ) };
			}
		}

		/// <summary>
		/// Handle a tag. Returns its name if its contents should be skipped.
		/// </summary>
		string Tag( string source )
		{
			var closing = source.StartsWith( '/' );
			if ( closing ) source = source[1..];

			var length = 0;
			while ( length < source.Length && char.IsLetterOrDigit( source[length] ) ) length++;

			var tag = source[..length].ToLowerInvariant();
			if ( closing ) Close( tag );
			else if ( tag is "script" or "style" or "head" or "title" ) return tag;
			else Open( tag, source[length..].TrimEnd( '/' ) );

			return null;
		}

		void Open( string tag, string attributes )
		{
			switch ( tag )
			{
				case "br":
					Current().Append( TextParagraph.LineBreak.ToString(), _format );
					_space = false;
					return;

				case "hr":
					Break( 4 );
					_paragraphs.Add( new TextParagraph { Style = new ParagraphStyle( After: 4, IsRule: true ) } );
					return;

				case "img" or "meta" or "link" or "input" or "":
					return;
			}

			_open.Add( new Element( tag, _format, _preformatted, _align ) );

			switch ( tag )
			{
				case "p" or "dl" or "blockquote" or "pre": Break( 12 ); break;
				case "div" or "center" or "tr" or "table" or "dt" or "dd" or "body" or "html" or "address": Break( 0 ); break;
				case "h1" or "h2" or "h3" or "h4" or "h5" or "h6": Break( 12 ); break;

				case "ul" or "ol":
					Break( _lists.Count == 0 ? 12 : 0 );
					_lists.Add( tag == "ol" ? 0 : null );
					break;

				case "li":
					Break( 0 );
					CloseItem();
					var bullet = "\u2022";
					if ( _lists.Count > 0 && _lists[^1] is { } number )
					{
						_lists[^1] = ++number;
						bullet = $"{number}.";
					}

					var item = Current();
					item.Style = item.Style with { Bullet = bullet, Indent = Math.Max( item.Style.Indent, 24 ) };
					break;

				case "td" or "th":
					if ( _paragraph is { Length: > 0 } ) _paragraph.Append( "\u00a0\u00a0\u00a0", _format );
					_space = false;
					break;
			}

			_format = tag switch
			{
				"b" or "strong" or "th" => _format with { FontWeight = Bold },
				"i" or "em" or "cite" or "var" or "dfn" => _format with { Italic = true },
				"u" => _format with { Underline = true },
				"s" or "strike" or "del" => _format with { LineThrough = true },
				"code" or "tt" or "kbd" or "samp" or "pre" => _format with { FontFamily = Theme.MonospaceFont },
				"small" => _format with { FontSize = Scale( 0.8f ) },
				"big" => _format with { FontSize = Scale( 1.2f ) },
				"h1" => _format with { FontWeight = Bold, FontSize = Scale( 2.0f ) },
				"h2" => _format with { FontWeight = Bold, FontSize = Scale( 1.5f ) },
				"h3" => _format with { FontWeight = Bold, FontSize = Scale( 1.2f ) },
				"h4" => _format with { FontWeight = Bold },
				"h5" => _format with { FontWeight = Bold, FontSize = Scale( 0.8f ) },
				"h6" => _format with { FontWeight = Bold, FontSize = Scale( 0.7f ) },
				_ => _format
			};

			if ( tag == "pre" ) _preformatted = true;
			if ( tag == "center" ) _align = TextFlag.CenterHorizontally;

			Attributes( attributes );
		}

		// As stylesheets have it
		static readonly int Bold = TextFont.FromCssWeight( 700 );

		int Scale( float scale ) => Math.Max( (int)MathF.Round( font.Pixels * scale ), 1 );

		/// <summary>
		/// Close the item before the one that's starting, if nobody has. The one that's starting is the last thing open.
		/// </summary>
		void CloseItem()
		{
			for ( var i = _open.Count - 2; i >= 0 && _open[i].Tag is not ("ul" or "ol"); i-- )
			{
				if ( _open[i].Tag != "li" ) continue;

				Restore( _open[i] );
				_open[^1] = new Element( "li", _format, _preformatted, _align );
				_open.RemoveRange( i, _open.Count - 1 - i );
				return;
			}
		}

		void Restore( in Element element )
		{
			_format = element.Format;
			_preformatted = element.Preformatted;
			_align = element.Align;
		}

		void Close( string tag )
		{
			var index = _open.FindLastIndex( x => x.Tag == tag );
			if ( index < 0 ) return;

			Restore( _open[index] );
			_open.RemoveRange( index, _open.Count - index );

			switch ( tag )
			{
				case "p" or "dl" or "blockquote" or "pre" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6": Break( 12 ); break;
				case "div" or "center" or "tr" or "table" or "dt" or "dd" or "li" or "address": Break( 0 ); break;

				case "ul" or "ol":
					if ( _lists.Count > 0 ) _lists.RemoveAt( _lists.Count - 1 );
					Break( _lists.Count == 0 ? 12 : 0 );
					break;
			}
		}

		void Attributes( string source )
		{
			var at = 0;

			while ( at < source.Length )
			{
				while ( at < source.Length && !char.IsLetter( source[at] ) ) at++;
				var start = at;
				while ( at < source.Length && (char.IsLetterOrDigit( source[at] ) || source[at] is '-' or '_') ) at++;
				if ( at == start ) return;

				var name = source[start..at].ToLowerInvariant();
				while ( at < source.Length && char.IsWhiteSpace( source[at] ) ) at++;
				if ( at >= source.Length || source[at] != '=' ) continue;

				at++;
				while ( at < source.Length && char.IsWhiteSpace( source[at] ) ) at++;
				if ( at >= source.Length ) return;

				string value;
				if ( source[at] is '"' or '\'' )
				{
					var end = source.IndexOf( source[at], at + 1 );
					if ( end < 0 ) end = source.Length;
					value = source[(at + 1)..end];
					at = Math.Min( end + 1, source.Length );
				}
				else
				{
					start = at;
					while ( at < source.Length && !char.IsWhiteSpace( source[at] ) ) at++;
					value = source[start..at];
				}

				Attribute( name, WebUtility.HtmlDecode( value ) );
			}
		}

		void Attribute( string name, string value )
		{
			switch ( name )
			{
				case "href": _format = _format with { Link = value }; break;
				case "color": _format = _format with { Color = Color.Parse( value ) ?? _format.Color }; break;
				case "bgcolor": _format = _format with { Background = Color.Parse( value ) ?? _format.Background }; break;
				case "face": _format = _format with { FontFamily = value }; break;
				case "align": Declaration( "text-align", value ); break;

				case "style":
					foreach ( var declaration in value.Split( ';' ) )
					{
						var colon = declaration.IndexOf( ':' );
						if ( colon > 0 ) Declaration( declaration[..colon].Trim().ToLowerInvariant(), declaration[(colon + 1)..].Trim() );
					}
					break;
			}
		}

		void Declaration( string name, string value )
		{
			switch ( name )
			{
				case "color": _format = _format with { Color = Color.Parse( value ) ?? _format.Color }; break;
				case "background-color" or "background": _format = _format with { Background = Color.Parse( value ) ?? _format.Background }; break;
				case "font-family": _format = _format with { FontFamily = value.Split( ',' )[0].Trim( ' ', '"', '\'' ) }; break;
				case "font-style": _format = _format with { Italic = value is "italic" or "oblique" }; break;
				case "font-size": _format = _format with { FontSize = ParseSize( value ) ?? _format.FontSize }; break;

				case "font-weight":
					if ( value is "bold" or "bolder" ) _format = _format with { FontWeight = Bold };
					else if ( value is "normal" ) _format = _format with { FontWeight = TextFont.FromCssWeight( 400 ) };
					else if ( int.TryParse( value, out var weight ) ) _format = _format with { FontWeight = TextFont.FromCssWeight( weight ) };
					break;

				case "text-decoration":
					_format = _format with { Underline = value.Contains( "underline" ), LineThrough = value.Contains( "line-through" ) };
					break;

				case "text-align":
					_align = value.ToLowerInvariant() switch
					{
						"center" => TextFlag.CenterHorizontally,
						"right" => TextFlag.Right,
						_ => TextFlag.Left
					};
					break;

				case "white-space":
					if ( value is "pre" or "pre-wrap" ) _preformatted = true;
					break;
			}
		}

		int? ParseSize( string value )
		{
			var number = value.AsSpan().TrimEnd( "abcdefghijklmnopqrstuvwxyz% " );
			if ( !float.TryParse( number, CultureInfo.InvariantCulture, out var size ) )
			{
				return value switch
				{
					"small" => Scale( 0.8f ),
					"large" => Scale( 1.2f ),
					"x-large" => Scale( 1.5f ),
					"xx-large" => Scale( 2.0f ),
					_ => null
				};
			}

			if ( value.EndsWith( "pt" ) ) size = size * 96 / 72;
			else if ( value.EndsWith( "em" ) ) size *= font.Pixels;
			else if ( value.EndsWith( '%' ) ) size *= font.Pixels / 100.0f;

			return Math.Max( (int)MathF.Round( size ), 1 );
		}
	}

	/// <summary>
	/// Write paragraphs as HTML that <see cref="Parse"/> reads back the same.
	/// </summary>
	public static string Write( IEnumerable<TextParagraph> paragraphs )
	{
		var html = new StringBuilder();

		foreach ( var paragraph in paragraphs )
		{
			if ( paragraph.Style.IsRule )
			{
				html.Append( "<hr/>" );
				continue;
			}

			html.Append( paragraph.Style.Bullet is null ? "<div>" : "<li>" );

			foreach ( var (text, format) in paragraph.Runs )
			{
				var style = new StringBuilder();
				if ( format.Color is { } color ) style.Append( $"color:{color.Hex};" );
				if ( format.Background is { } background ) style.Append( $"background-color:{background.Hex};" );
				if ( format.FontFamily is not null ) style.Append( $"font-family:{format.FontFamily};" );
				if ( format.FontSize is { } size ) style.Append( $"font-size:{size}px;" );
				if ( format.FontWeight is { } weight ) style.Append( weight >= Heavy ? "font-weight:bold;" : "font-weight:normal;" );
				if ( format.Italic ) style.Append( "font-style:italic;" );
				if ( format.Underline || format.LineThrough )
					style.Append( $"text-decoration:{(format.Underline ? "underline" : "")} {(format.LineThrough ? "line-through" : "")};" );

				var encoded = WebUtility.HtmlEncode( text ).Replace( TextParagraph.LineBreak.ToString(), "<br/>" );
				var tag = format.Link is null ? "span" : "a";
				var link = format.Link is null ? "" : $" href=\"{WebUtility.HtmlEncode( format.Link )}\"";

				if ( style.Length > 0 || format.Link is not null ) html.Append( $"<{tag}{link} style=\"{style}\">{encoded}</{tag}>" );
				else html.Append( encoded );
			}

			html.Append( paragraph.Style.Bullet is null ? "</div>" : "</li>" );
		}

		return html.ToString();
	}

	static int Heavy => TextFont.FromCssWeight( 700 );
}
