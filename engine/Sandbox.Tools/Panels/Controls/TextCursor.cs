using System;

namespace Editor;

/// <summary>
/// A place in a <see cref="TextEdit"/>'s text, and maybe a selection from it. It isn't the caret, so it can be used to
/// change text elsewhere.
/// </summary>
public partial class TextCursor : IDisposable
{
	readonly TextEdit _edit;

	// From the first character there ever was
	long _position;
	long _anchor;

	internal TextCursor( TextEdit edit, int position ) : this( edit, position, position ) { }

	internal TextCursor( TextEdit edit, int position, int anchor )
	{
		_edit = edit;
		Position = position;
		Anchor = anchor;
	}

	/// <summary>
	/// Does nothing: a cursor holds nothing that needs letting go of.
	/// </summary>
	public void Dispose() { }

	TextDocument Document => _edit.Document;

	int Read( long position ) => (int)Math.Clamp( position - _edit.Dropped, 0, Document.Length );

	/// <summary>
	/// Characters from the start of the text. Setting it drops the selection.
	/// </summary>
	public int Position
	{
		get => Read( _position );
		set => _position = _anchor = Math.Clamp( value, 0, Document.Length ) + _edit.Dropped;
	}

	/// <summary>
	/// The other end of the selection.
	/// </summary>
	internal int Anchor
	{
		get => Read( _anchor );
		private set => _anchor = Math.Clamp( value, 0, Document.Length ) + _edit.Dropped;
	}

	/// <summary>
	/// The paragraph it's in, from 0.
	/// </summary>
	public int BlockNumber => Document.Locate( Position ).Block;

	/// <summary>
	/// Characters from the start of the paragraph.
	/// </summary>
	public int ColumnNumber => Document.Locate( Position ).Column;

	/// <summary>
	/// What's selected, with U+2029 between paragraphs.
	/// </summary>
	public string SelectedText => Document.GetText( SelectionStart, SelectionEnd ).Replace( '\n', '\u2029' );

	/// <summary>
	/// Put marked up text in place of the selection.
	/// </summary>
	public void InsertHtml( string str ) => Insert( TextMarkup.Parse( str, TextFont.Of( _edit.ComputedStyle ) ) );

	/// <summary>
	/// Put text in place of the selection.
	/// </summary>
	public void InsertText( string str ) => Insert( TextDocument.FromText( str ) );

	void Insert( List<TextParagraph> paragraphs )
	{
		var start = SelectionStart + _edit.Dropped;
		var length = paragraphs.Count - 1;
		foreach ( var paragraph in paragraphs ) length += paragraph.Length;

		_edit.Replace( SelectionStart, SelectionEnd, paragraphs );
		_position = _anchor = start + length;
	}

	public bool HasSelection => Position != Anchor;

	/// <summary>
	/// Remove what's selected, if anything.
	/// </summary>
	public void RemoveSelectedText()
	{
		if ( HasSelection ) Insert( TextDocument.FromText( "" ) );
	}

	/// <summary>
	/// Remove what's selected, or the character after it. At the end of a paragraph that joins it to the next.
	/// </summary>
	public void DeleteChar()
	{
		if ( !HasSelection )
		{
			if ( Position == Document.Length ) return;
			_anchor = _position + 1;
		}

		RemoveSelectedText();
	}

	public void ClearSelection() => _anchor = _position;

	public int SelectionStart => Math.Min( Position, Anchor );
	public int SelectionEnd => Math.Max( Position, Anchor );

	/// <summary>
	/// Select the whole paragraph, and the break before it if there is one.
	/// </summary>
	public void SelectBlockUnderCursor()
	{
		var block = BlockNumber;
		var start = Document.StartOf( block );
		Position = start + Document.Paragraphs[block].Length;
		Anchor = block > 0 ? start - 1 : start;
	}
}
