using Sandbox.UI;
using System;
using System.Text;

namespace Editor;

/// <summary>
/// Text in paragraphs, and where they go once it's laid out. Only what changed is laid out again, so adding a line to a
/// long one costs that line. Positions are UTF-16 characters from the start, with one between paragraphs.
/// </summary>
internal sealed class TextDocument
{
	readonly List<TextParagraph> _paragraphs = [new()];

	TextLook _look;

	// How many paragraphs from the start are laid out
	int _ready;

	/// <summary>
	/// There's always at least one.
	/// </summary>
	public IReadOnlyList<TextParagraph> Paragraphs => _paragraphs;

	/// <summary>
	/// The last position.
	/// </summary>
	public int Length
	{
		get
		{
			var length = _paragraphs.Count - 1;
			foreach ( var paragraph in _paragraphs ) length += paragraph.Length;
			return length;
		}
	}

	public bool IsEmpty => _paragraphs.Count == 1 && _paragraphs[0].Length == 0 && !_paragraphs[0].Style.IsRule;

	//
	// Positions
	//

	/// <summary>
	/// The paragraph a position is in, and the column there.
	/// </summary>
	public (int Block, int Column) Locate( int position )
	{
		position = Math.Max( position, 0 );

		for ( var i = 0; i < _paragraphs.Count; i++ )
		{
			var length = _paragraphs[i].Length;
			if ( position <= length ) return (i, position);
			position -= length + 1;
		}

		return (_paragraphs.Count - 1, _paragraphs[^1].Length);
	}

	/// <summary>
	/// The position a paragraph starts at.
	/// </summary>
	public int StartOf( int block )
	{
		var position = 0;
		for ( var i = 0; i < block; i++ ) position += _paragraphs[i].Length + 1;
		return position;
	}

	//
	// Contents
	//

	/// <summary>
	/// The text between two positions, with a new line between paragraphs.
	/// </summary>
	public string GetText( int start, int end )
	{
		if ( end <= start ) return "";
		if ( _paragraphs.Count == 1 ) return _paragraphs[0].Text[start..end].Replace( TextParagraph.LineBreak, '\n' );

		var text = new StringBuilder( end - start );
		var at = 0;

		foreach ( var paragraph in _paragraphs )
		{
			if ( at > end ) break;

			var from = Math.Max( start - at, 0 );
			var to = Math.Min( end - at, paragraph.Length );
			if ( to > from ) text.Append( paragraph.Text, from, to - from );
			if ( start <= at + paragraph.Length && end > at + paragraph.Length ) text.Append( '\n' );
			at += paragraph.Length + 1;
		}

		return text.Replace( TextParagraph.LineBreak, '\n' ).ToString();
	}

	public string Text
	{
		get => GetText( 0, Length );
		set => SetContents( FromText( value ) );
	}

	/// <summary>
	/// Paragraphs of plain text, one for each line. There's always at least one.
	/// </summary>
	public static List<TextParagraph> FromText( string text, in TextFormat format = default )
	{
		var paragraphs = new List<TextParagraph>();
		foreach ( var line in (text ?? "").AsSpan().EnumerateLines() )
			paragraphs.Add( new TextParagraph( line.ToString(), format ) );

		if ( paragraphs.Count == 0 ) paragraphs.Add( new TextParagraph() );
		return paragraphs;
	}

	/// <summary>
	/// Replace everything. The paragraphs belong to the document from here on.
	/// </summary>
	public void SetContents( List<TextParagraph> paragraphs )
	{
		_paragraphs.Clear();
		_paragraphs.AddRange( paragraphs );
		if ( _paragraphs.Count == 0 ) _paragraphs.Add( new TextParagraph() );
		_ready = 0;
	}

	/// <summary>
	/// Add paragraphs after the last, or in its place if there's nothing yet. They belong to the document from here on.
	/// </summary>
	public void Append( List<TextParagraph> paragraphs )
	{
		if ( paragraphs.Count == 0 ) return;

		if ( IsEmpty ) SetContents( paragraphs );
		else _paragraphs.AddRange( paragraphs );
	}

	/// <summary>
	/// Drop paragraphs from the start. The rest stay as they were laid out.
	/// </summary>
	/// <returns>How many positions that was.</returns>
	public int RemoveFirst( int count )
	{
		count = Math.Min( count, _paragraphs.Count - 1 );
		if ( count <= 0 ) return 0;

		var removed = StartOf( count );
		_paragraphs.RemoveRange( 0, count );
		_ready = Math.Max( _ready - count, 0 );
		return removed;
	}

	/// <summary>
	/// A copy of what's between two positions.
	/// </summary>
	public List<TextParagraph> Copy( int start, int end )
	{
		var (firstBlock, firstColumn) = Locate( start );
		var (lastBlock, lastColumn) = Locate( end );

		var copy = new List<TextParagraph>( lastBlock - firstBlock + 1 );
		for ( var i = firstBlock; i <= lastBlock; i++ )
		{
			var paragraph = _paragraphs[i];
			copy.Add( paragraph.Copy( i == firstBlock ? firstColumn : 0, i == lastBlock ? lastColumn : paragraph.Length ) );
		}

		return copy;
	}

	/// <summary>
	/// Replace what's between two positions. The first and last paragraphs join onto the text around them.
	/// </summary>
	public void Replace( int start, int end, List<TextParagraph> insert )
	{
		var (firstBlock, firstColumn) = Locate( start );
		var (lastBlock, lastColumn) = Locate( end );
		var first = _paragraphs[firstBlock];

		if ( firstBlock == lastBlock && insert.Count == 1 )
		{
			first.Splice( firstColumn, lastColumn, insert[0] );
		}
		else
		{
			var last = _paragraphs[lastBlock];
			var rest = last.Copy( lastColumn, last.Length );

			first.Splice( firstColumn, first.Length, insert[0] );
			_paragraphs.RemoveRange( firstBlock + 1, lastBlock - firstBlock );

			for ( var i = 1; i < insert.Count; i++ )
				_paragraphs.Insert( firstBlock + i, insert[i].Copy( 0, insert[i].Length ) );

			var joined = _paragraphs[firstBlock + insert.Count - 1];
			var style = joined.Style;
			joined.Splice( joined.Length, joined.Length, rest );
			if ( insert.Count > 1 ) joined.Style = style;
		}

		_ready = Math.Min( _ready, firstBlock );
	}

	/// <summary>
	/// Show what an input method is composing at a position. Null for nothing.
	/// </summary>
	public void SetComposition( int position, string text )
	{
		var (block, column) = Locate( position );

		for ( var i = 0; i < _paragraphs.Count; i++ )
			_paragraphs[i].SetComposition( i == block ? column : 0, i == block ? text : null );

		_ready = 0;
	}

	//
	// Lines
	//

	public TextLook Look => _look;

	/// <summary>
	/// How high it is altogether.
	/// </summary>
	public float Height { get; private set; }

	/// <summary>
	/// How far the longest line reaches.
	/// </summary>
	public int Width
	{
		get
		{
			var width = 0;
			foreach ( var paragraph in _paragraphs ) width = Math.Max( width, paragraph.Width );
			return width;
		}
	}

	/// <summary>
	/// Lay out whatever isn't already.
	/// </summary>
	public void Layout( in TextLook look )
	{
		if ( _look != look )
		{
			_look = look;
			_ready = 0;
		}

		if ( _ready == _paragraphs.Count ) return;

		for ( ; _ready < _paragraphs.Count; _ready++ )
		{
			var paragraph = _paragraphs[_ready];
			paragraph.Layout( look );

			if ( _ready == 0 )
			{
				paragraph.Top = 0;
				continue;
			}

			var above = _paragraphs[_ready - 1];
			paragraph.Top = above.Top + above.Height + Math.Max( above.Style.After, paragraph.Style.Before );
		}

		Height = _paragraphs[^1].Top + _paragraphs[^1].Height - _paragraphs[0].Top;
	}

	/// <summary>
	/// Where a paragraph is, down from the top. The first is at zero, however many have been dropped from before it.
	/// </summary>
	public float TopOf( int block ) => _paragraphs[block].Top - _paragraphs[0].Top;

	/// <summary>
	/// The paragraph at a height, or the nearest.
	/// </summary>
	public int BlockAt( float y )
	{
		var low = 0;
		var high = _paragraphs.Count - 1;

		while ( low < high )
		{
			var middle = (low + high + 1) / 2;
			if ( TopOf( middle ) <= y ) low = middle;
			else high = middle - 1;
		}

		return low;
	}

	/// <summary>
	/// The position nearest a point.
	/// </summary>
	public int HitTest( Vector2 point, out bool atLineEnd )
	{
		var block = BlockAt( point.y );
		return StartOf( block ) + _paragraphs[block].HitTest( point - new Vector2( 0, TopOf( block ) ), out atLineEnd );
	}

	/// <summary>
	/// The link at a point, or null.
	/// </summary>
	public string LinkAt( Vector2 point )
	{
		if ( point.y < 0 || point.y >= Height ) return null;

		var block = BlockAt( point.y );
		return _paragraphs[block].LinkAt( point - new Vector2( 0, TopOf( block ) ) );
	}

	/// <summary>
	/// Where a caret at a position goes. It has no width.
	/// </summary>
	public Rect CaretRect( int position, bool atLineEnd = false )
	{
		var (block, column) = Locate( position );
		var rect = _paragraphs[block].CaretRect( column, atLineEnd );
		rect.Position += new Vector2( 0, TopOf( block ) );
		return rect;
	}

	/// <summary>
	/// Draw what's in an area with <see cref="Paint"/>.
	/// </summary>
	/// <param name="origin">Where the top left of the document goes.</param>
	/// <param name="area">What can be seen.</param>
	/// <param name="selectionStart">Position where the selection starts.</param>
	/// <param name="selectionEnd">Position where it ends. The same is no selection.</param>
	/// <param name="selectionColor">What's behind what's selected.</param>
	public void Draw( Vector2 origin, Rect area, int selectionStart = 0, int selectionEnd = 0, Color selectionColor = default )
	{
		var first = BlockAt( area.Top - origin.y );
		var start = selectionEnd > selectionStart ? StartOf( first ) : 0;

		for ( var i = first; i < _paragraphs.Count; i++ )
		{
			var paragraph = _paragraphs[i];
			var top = origin.y + TopOf( i );
			if ( top >= area.Bottom ) break;

			var from = 0;
			var to = 0;
			var length = paragraph.Length;

			if ( selectionEnd > start && selectionStart <= start + length )
			{
				from = Math.Clamp( selectionStart - start, 0, length );
				to = Math.Clamp( selectionEnd - start, 0, length );

				// The end of the paragraph is selected too, which shows as a space
				if ( selectionEnd > start + length )
				{
					var end = paragraph.CaretRect( length );
					Paint.ClearPen();
					Paint.SetBrush( selectionColor );
					Paint.DrawRect( new Rect( origin.x + end.Left, top + end.Top, 4, end.Height ) );
				}
			}

			paragraph.Draw( new Vector2( origin.x, top ), from, to, selectionColor );
			start += length + 1;
		}
	}
}
