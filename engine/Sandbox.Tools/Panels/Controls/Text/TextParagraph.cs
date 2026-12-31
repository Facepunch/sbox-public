using Sandbox.UI;
using System;
using Topten.RichTextKit;
using TextBlock = Topten.RichTextKit.TextBlock;

namespace Editor;

/// <summary>
/// What a document's text is laid out for.
/// </summary>
/// <param name="Font">The font of text that doesn't have its own.</param>
/// <param name="Color">The colour of text that doesn't have its own.</param>
/// <param name="LinkColor">The colour of links that don't have their own.</param>
/// <param name="Width">How much room there is across. Negative is as much as it takes.</param>
/// <param name="Wrap">Start a new line when there's no more room.</param>
/// <param name="Align">Where lines go across.</param>
/// <param name="Fonts">Which fonts were loaded.</param>
internal readonly record struct TextLook( TextFont Font, Color Color, Color LinkColor, int Width, bool Wrap, TextFlag Align, int Fonts );

/// <summary>
/// Where a paragraph goes, beside its text.
/// </summary>
/// <param name="Indent">From the left, in units.</param>
/// <param name="Bullet">What's drawn in front of it.</param>
/// <param name="Before">Space above it. The larger of this and what's after the one before counts.</param>
/// <param name="After">Space below it.</param>
/// <param name="IsRule">It's a line across, with no text.</param>
/// <param name="Align">Where its lines go across, if that's not like the rest.</param>
internal readonly record struct ParagraphStyle( int Indent = 0, string Bullet = null, int Before = 0, int After = 0, bool IsRule = false, TextFlag? Align = null );

/// <summary>
/// A paragraph of a <see cref="TextDocument"/>: its text, how parts of that look, and its lines once they're laid out.
/// Columns are UTF-16 characters from its start.
/// </summary>
internal sealed class TextParagraph
{
	/// <summary>
	/// Starts another line in the same paragraph.
	/// </summary>
	public const char LineBreak = '\u2028';

	readonly record struct Span( int Length, TextFormat Format );

	// Null while all of it looks like the rest. Otherwise they cover the whole text.
	List<Span> _spans;

	public TextParagraph( string text = "", in TextFormat format = default )
	{
		Append( text, format );
	}

	public string Text { get; private set; } = "";
	public int Length => Text.Length;
	public ParagraphStyle Style { get; set; }

	//
	// Contents
	//

	public void Append( string text, in TextFormat format )
	{
		if ( string.IsNullOrEmpty( text ) ) return;

		if ( _spans is null && format != default )
		{
			_spans = new();
			if ( Length > 0 ) _spans.Add( new Span( Length, default ) );
		}

		Text += text;
		if ( _spans is not null ) AddSpan( _spans, new Span( text.Length, format ) );
		_block = null;
	}

	static void AddSpan( List<Span> spans, Span span )
	{
		if ( span.Length <= 0 ) return;
		if ( spans.Count > 0 && spans[^1].Format == span.Format ) spans[^1] = span with { Length = spans[^1].Length + span.Length };
		else spans.Add( span );
	}

	/// <summary>
	/// A new paragraph with part of this one.
	/// </summary>
	public TextParagraph Copy( int start, int end )
	{
		var copy = new TextParagraph { Style = Style, Text = Text[start..end] };
		CopySpans( start, end, ref copy._spans, 0 );
		return copy;
	}

	/// <param name="start">Where to copy from.</param>
	/// <param name="end">Where to copy to.</param>
	/// <param name="to">The list to add them to, made when it's needed.</param>
	/// <param name="before">How much plain text the list left out, if it's null.</param>
	void CopySpans( int start, int end, ref List<Span> to, int before )
	{
		if ( end <= start ) return;

		if ( _spans is null )
		{
			if ( to is not null ) AddSpan( to, new Span( end - start, default ) );
			return;
		}

		if ( to is null )
		{
			to = new();
			AddSpan( to, new Span( before, default ) );
		}

		var at = 0;
		foreach ( var span in _spans )
		{
			var from = Math.Max( at, start );
			var until = Math.Min( at + span.Length, end );
			if ( until > from ) AddSpan( to, span with { Length = until - from } );
			at += span.Length;
		}
	}

	/// <summary>
	/// Replace part of the text with another paragraph's.
	/// </summary>
	public void Splice( int start, int end, TextParagraph insert )
	{
		if ( start == 0 && end == Length && insert.Style != default ) Style = insert.Style;

		List<Span> spans = null;
		CopySpans( 0, start, ref spans, 0 );
		insert.CopySpans( 0, insert.Length, ref spans, start );
		CopySpans( end, Length, ref spans, start + insert.Length );

		Text = string.Concat( Text.AsSpan( 0, start ), insert.Text, Text.AsSpan( end ) );
		_spans = spans;
		_block = null;
	}

	/// <summary>
	/// How the character after a column looks. Typing carries on with how the one before does.
	/// </summary>
	public TextFormat FormatAt( int column )
	{
		if ( _spans is null || _spans.Count == 0 ) return default;

		foreach ( var span in _spans )
		{
			if ( column < span.Length ) return span.Format;
			column -= span.Length;
		}

		return _spans[^1].Format;
	}

	/// <summary>
	/// Each run of text that looks the same.
	/// </summary>
	public IEnumerable<(string Text, TextFormat Format)> Runs
	{
		get
		{
			if ( _spans is null )
			{
				if ( Length > 0 ) yield return (Text, default);
				yield break;
			}

			var at = 0;
			foreach ( var span in _spans )
			{
				yield return (Text.Substring( at, span.Length ), span.Format);
				at += span.Length;
			}
		}
	}

	//
	// Lines
	//

	TextBlock _block;
	TextLook _look;
	Vector2 _origin;
	float _baseline;
	bool _wrapped;

	string _composition;
	int _compositionAt;

	/// <summary>
	/// Down from the top of the document. Set by it.
	/// </summary>
	public float Top { get; set; }

	/// <summary>
	/// How high its lines are together.
	/// </summary>
	public int Height { get; private set; }

	/// <summary>
	/// How far the longest line reaches, with the indent.
	/// </summary>
	public int Width { get; private set; }

	public int LineCount => Math.Max( _block?.Lines.Count ?? 1, 1 );

	/// <summary>
	/// Show what an input method is still composing, as if it had been typed at a column.
	/// </summary>
	public void SetComposition( int column, string text )
	{
		if ( string.IsNullOrEmpty( text ) ) text = null;
		if ( _composition == text && _compositionAt == column ) return;

		_composition = text;
		_compositionAt = column;
		_block = null;
	}

	public void Layout( in TextLook look )
	{
		if ( _block is not null )
		{
			if ( _look == look ) return;

			// Another width makes no difference to lines that fit both
			if ( !_wrapped && _look with { Width = look.Width } == look && (look.Width < 0 || (!NeedsWidth( look ) && Width <= look.Width)) )
			{
				_look = look;
				return;
			}
		}

		_look = look;

		var block = new TextBlock { FontMapper = FontManager.Instance };
		var at = 0;
		var ownFonts = false;

		if ( _spans is null )
		{
			Add( block, 0, Length, default, look );
		}
		else
		{
			foreach ( var span in _spans )
			{
				Add( block, at, span.Length, span.Format, look );
				at += span.Length;
				ownFonts |= look.Font.With( span.Format ) != look.Font;
			}
		}

		// Text composed at the very start of nothing hasn't got a run to go in
		if ( Length == 0 && _composition is not null ) block.AddText( _composition, CreateStyle( new TextFormat { Underline = true }, look ) );

		var room = Math.Max( look.Width - Style.Indent, 1 );
		if ( look.Width >= 0 && (look.Wrap || NeedsWidth( look )) )
		{
			block.MaxWidth = room;
			block.NoWrap = !look.Wrap;
		}

		if ( Align.Contains( TextFlag.Right ) ) block.Alignment = TextAlignment.Right;
		else if ( Align.Contains( TextFlag.CenterHorizontally ) ) block.Alignment = TextAlignment.Center;

		block.Layout();
		_block = block;

		if ( block.Length == 0 )
		{
			Height = Style.IsRule ? 5 : look.Font.LineHeight;
			Width = Style.Indent;
			_origin = new Vector2( Style.Indent, 0 );
			_wrapped = false;
			return;
		}

		_baseline = block.Lines[0].BaseLine;
		_origin = new Vector2( Style.Indent, (ownFonts ? MathF.Ceiling( _baseline - 0.01f ) : Paint.GetAscent( look.Font )) - _baseline );
		Height = (int)MathF.Ceiling( block.MeasuredHeight - 0.01f );
		Width = Style.Indent + (int)MathF.Ceiling( block.MeasuredWidth - 0.01f );
		_wrapped = look.Wrap && block.Lines.Count > 1 + Text.Count( LineBreak );
	}

	TextFlag Align => Style.Align ?? _look.Align;

	/// <summary>
	/// Lines on the left are where they are however much room there is.
	/// </summary>
	bool NeedsWidth( in TextLook look ) => ((Style.Align ?? look.Align) & (TextFlag.Right | TextFlag.CenterHorizontally)) != 0;

	void Add( TextBlock block, int start, int length, in TextFormat format, in TextLook look )
	{
		if ( length == 0 ) return;

		var style = CreateStyle( format, look );
		var text = Printable( Text.AsSpan( start, length ) );

		if ( _composition is null || _compositionAt < start || _compositionAt > start + length || (_compositionAt == start && start > 0) )
		{
			block.AddText( text, style );
			return;
		}

		var split = _compositionAt - start;
		block.AddText( text[..split], style );
		block.AddText( _composition, CreateStyle( format with { Underline = true }, look ) );
		block.AddText( text[split..], style );
	}

	/// <summary>
	/// Control characters would draw as boxes, or start lines.
	/// </summary>
	static ReadOnlySpan<char> Printable( ReadOnlySpan<char> text )
	{
		var bad = false;
		foreach ( var c in text ) bad |= char.IsControl( c ) && c != '\t';
		if ( !bad ) return text;

		var clean = text.ToArray();
		for ( var i = 0; i < clean.Length; i++ )
		{
			if ( char.IsControl( clean[i] ) && clean[i] != '\t' ) clean[i] = ' ';
		}

		return clean;
	}

	static Style CreateStyle( in TextFormat format, in TextLook look )
	{
		var style = Paint.CreateTextStyle( look.Font.With( format ) );
		style.TextColor = (format.Color ?? (format.Link is null ? look.Color : look.LinkColor)).ToSkF();
		if ( format.Background is { } background ) style.BackgroundColor = background.ToSkF();
		if ( format.Underline || format.Link is not null ) style.Underline = UnderlineStyle.Solid;
		if ( format.LineThrough ) style.StrikeThrough = StrikeThroughStyle.Solid;
		return style;
	}

	int ToBlock( int column )
	{
		if ( _composition is not null && column >= _compositionAt ) column += _composition.Length;
		return _block.CharacterToCodePointIndex( column );
	}

	int FromBlock( int codePoint )
	{
		var column = _block.CodePointToCharacterIndex( codePoint );
		if ( _composition is null || column <= _compositionAt ) return Math.Clamp( column, 0, Length );
		return Math.Clamp( Math.Max( column - _composition.Length, _compositionAt ), 0, Length );
	}

	/// <summary>
	/// The line a column is on, down from the top of the paragraph, and how far across. A column where a line was wrapped is
	/// at the start of the next one, unless the end of the first is asked for.
	/// </summary>
	public Rect CaretRect( int column, bool atLineEnd = false )
	{
		if ( _block is { Length: > 0 } )
		{
			var info = _block.GetCaretInfo( new CaretPosition( ToBlock( column ), atLineEnd ) );
			if ( !info.IsNone && info.LineIndex >= 0 )
			{
				var line = _block.Lines[info.LineIndex];
				return new Rect( _origin.x + info.CaretXCoord, MathF.Round( line.YCoord ), 0, MathF.Round( line.Height ) );
			}
		}

		var x = Style.Indent;
		if ( _look.Width >= 0 && Align.Contains( TextFlag.Right ) ) x = _look.Width;
		else if ( _look.Width >= 0 && Align.Contains( TextFlag.CenterHorizontally ) ) x = _look.Width / 2;
		return new Rect( x, 0, 0, _look.Font.LineHeight );
	}

	/// <summary>
	/// The column nearest a position in the paragraph.
	/// </summary>
	public int HitTest( Vector2 position, out bool atLineEnd )
	{
		atLineEnd = false;
		if ( _block is not { Length: > 0 } ) return 0;

		var hit = _block.HitTest( position.x - _origin.x, Math.Clamp( position.y, 0, Math.Max( Height - 1, 0 ) ) );
		atLineEnd = hit.AltCaretPosition;

		// Clicking past a line that was broken is before the break
		var column = FromBlock( hit.ClosestCodePointIndex );
		if ( column > 0 && Text[column - 1] == LineBreak && hit.ClosestLine >= 0 && column > FromBlock( _block.Lines[hit.ClosestLine].Start ) ) column--;
		return column;
	}

	/// <summary>
	/// The link at a position in the paragraph, or null.
	/// </summary>
	public string LinkAt( Vector2 position )
	{
		if ( _spans is null || _block is not { Length: > 0 } ) return null;

		var hit = _block.HitTest( position.x - _origin.x, position.y );
		return hit.OverCodePointIndex < 0 ? null : FormatAt( FromBlock( hit.OverCodePointIndex ) ).Link;
	}

	/// <summary>
	/// Draw it with <see cref="Paint"/>, with part of it selected.
	/// </summary>
	/// <param name="position">Its top left.</param>
	/// <param name="selectionStart">Column where the selection starts.</param>
	/// <param name="selectionEnd">Column where it ends. The same is no selection.</param>
	/// <param name="selectionColor">What's behind what's selected.</param>
	public void Draw( Vector2 position, int selectionStart, int selectionEnd, Color selectionColor )
	{
		if ( Style.IsRule )
		{
			Paint.SetPen( _look.Color.WithAlphaMultiplied( 0.3f ) );
			Paint.DrawLine( position + new Vector2( 0, 2 ), position + new Vector2( Math.Max( _look.Width, Width ), 2 ) );
			return;
		}

		if ( Style.Bullet is not null )
		{
			var font = _look.Font;
			Paint.SetPen( _look.Color );
			Paint.SetFont( font.Family, font.Pixels, font.Weight, font.Italic, sizeInPixels: true );
			Paint.DrawText( new Rect( position.x, position.y, Style.Indent - 6, font.LineHeight ), Style.Bullet, TextFlag.RightTop | TextFlag.DontClip );
		}

		if ( _block is not { Length: > 0 } ) return;

		var selected = selectionEnd > selectionStart;
		Paint.DrawBlock( _block, position + _origin, _baseline, _spans is null && _composition is null ? _look.Color : (Color?)null,
			selected ? ToBlock( selectionStart ) : -1, selected ? ToBlock( selectionEnd ) : -1, selectionColor );
	}
}
