using System;
using System.Globalization;

namespace Editor;

/// <summary>
/// A caret and selection in a <see cref="TextDocument"/>, and what the mouse, keyboard, clipboard and input methods do with
/// them. The widget it's for draws it, and passes on what happens.
/// </summary>
internal sealed class TextInput( Widget owner, TextDocument document )
{
	public TextDocument Document { get; } = document;

	/// <summary>
	/// Text can be changed by typing.
	/// </summary>
	public bool Editable { get; set; } = true;

	/// <summary>
	/// Text can be selected and copied.
	/// </summary>
	public bool Selectable { get; set; } = true;

	/// <summary>
	/// It's all on one line: Return and Tab aren't typed, and up and down do nothing.
	/// </summary>
	public bool SingleLine { get; init; }

	/// <summary>
	/// Keep undo steps.
	/// </summary>
	public bool Undoes { get; set; } = true;

	/// <summary>
	/// How far Page Up and Page Down go.
	/// </summary>
	public Func<float> PageHeight { get; init; }

	/// <summary>
	/// Decides what text replaces what's between two positions when the user, or an edit like one, changes it. Null refuses.
	/// </summary>
	public Func<int, int, string, string> Filter { get; init; }

	/// <summary>
	/// The text changed. True if it was the user.
	/// </summary>
	public Action<bool> Changed { get; init; }

	/// <summary>
	/// The caret or the selection moved.
	/// </summary>
	public Action Moved { get; init; }

	//
	// Selection
	//

	/// <summary>
	/// Where typing goes, and the end of the selection that moves.
	/// </summary>
	public int Cursor { get; private set; }

	/// <summary>
	/// The other end of the selection.
	/// </summary>
	public int Anchor { get; private set; }

	/// <summary>
	/// The caret is where a line was wrapped, at the end of the first rather than the start of the next.
	/// </summary>
	public bool AtLineEnd { get; private set; }

	public int SelectionStart => Math.Min( Cursor, Anchor );
	public int SelectionEnd => Math.Max( Cursor, Anchor );
	public bool HasSelection => Cursor != Anchor;
	public string SelectedText => Document.GetText( SelectionStart, SelectionEnd );

	// Across the document, where going up and down stays
	float? _column;

	public void MoveTo( int position, bool select = false, bool atLineEnd = false )
	{
		Select( select ? Anchor : position, position, atLineEnd );
	}

	public void Select( int anchor, int cursor, bool atLineEnd = false )
	{
		var length = Document.Length;
		cursor = Math.Clamp( cursor, 0, length );
		anchor = Math.Clamp( anchor, 0, length );

		_column = null;
		_sinceMoved = 0;
		_joins = false;
		if ( Cursor == cursor && Anchor == anchor && AtLineEnd == atLineEnd ) return;

		Cursor = cursor;
		Anchor = anchor;
		AtLineEnd = atLineEnd;
		owner.Update();
		Moved?.Invoke();
	}

	public void SelectAll() => Select( 0, Document.Length );

	/// <summary>
	/// Everything was replaced: there's nothing to undo or select any more.
	/// </summary>
	public void Reset( int cursor )
	{
		ClearUndo();
		_composition = null;
		Cursor = Anchor = Math.Clamp( cursor, 0, Document.Length );
		AtLineEnd = false;
		_column = null;
		_sinceMoved = 0;
		owner.Update();
	}

	/// <summary>
	/// The start of the document is gone.
	/// </summary>
	public void OnRemovedFirst( int length )
	{
		Cursor = Math.Max( Cursor - length, 0 );
		Anchor = Math.Max( Anchor - length, 0 );
	}

	//
	// Caret
	//

	const float BlinkTime = 0.5f;

	RealTimeSince _sinceMoved;
	bool _wasShown;

	public bool CaretShown => (int)(_sinceMoved / BlinkTime) % 2 == 0;

	/// <summary>
	/// Every frame while it has the keyboard: redraw when the caret comes or goes.
	/// </summary>
	public void Frame()
	{
		if ( !Editable || _wasShown == CaretShown ) return;
		_wasShown = CaretShown;
		owner.Update();
	}

	public void RestartBlink() => _sinceMoved = 0;

	public Rect CaretRect
	{
		get
		{
			var rect = Document.CaretRect( Cursor, AtLineEnd );
			rect.Left = MathF.Floor( rect.Left );
			rect.Width = 1;
			return rect;
		}
	}

	//
	// Changes
	//

	sealed record Step
	{
		public int Start { get; init; }
		public List<TextParagraph> Removed { get; set; }
		public int RemovedLength { get; set; }
		public List<TextParagraph> Inserted { get; set; }
		public int InsertedLength { get; set; }
		public int Cursor { get; init; }
		public int Anchor { get; init; }
		public bool Typed { get; init; }
	}

	readonly List<Step> _undo = new();
	readonly List<Step> _redo = new();

	// What's typed next is undone along with the last step
	bool _joins;

	public bool CanUndo => _undo.Count > 0;
	public bool CanRedo => _redo.Count > 0;

	public void ClearUndo()
	{
		_undo.Clear();
		_redo.Clear();
		_joins = false;
	}

	static int LengthOf( List<TextParagraph> paragraphs )
	{
		var length = paragraphs.Count - 1;
		foreach ( var paragraph in paragraphs ) length += paragraph.Length;
		return length;
	}

	/// <summary>
	/// Replace what's between two positions, leaving the caret after it.
	/// </summary>
	public void Replace( int start, int end, List<TextParagraph> insert, bool typed = false, bool byUser = false )
	{
		var length = LengthOf( insert );
		if ( length == 0 && start == end ) return;

		if ( Undoes ) Remember( start, end, insert, length, typed );

		Document.Replace( start, end, insert );
		Cursor = Anchor = start + length;
		OnReplaced( byUser );
		_joins = typed;
	}

	void Remember( int start, int end, List<TextParagraph> insert, int length, bool typed )
	{
		_redo.Clear();

		var removed = Document.Copy( start, end );

		if ( _joins && typed && _undo.Count > 0 && _undo[^1] is { Typed: true } last )
		{
			// Typed straight after what was typed before
			if ( start == end && last.InsertedLength > 0 && start == last.Start + last.InsertedLength )
			{
				last.Inserted = Join( last.Inserted, insert );
				last.InsertedLength += length;
				return;
			}

			// Another character deleted, going back or forwards
			if ( length == 0 && last.InsertedLength == 0 && (end == last.Start || start == last.Start) )
			{
				_undo[^1] = last with
				{
					Start = start,
					Removed = end == last.Start ? Join( removed, last.Removed ) : Join( last.Removed, removed ),
					RemovedLength = last.RemovedLength + end - start
				};
				return;
			}
		}

		_undo.Add( new Step
		{
			Start = start,
			Removed = removed,
			RemovedLength = end - start,
			Inserted = Join( insert, null ),
			InsertedLength = length,
			Cursor = Cursor,
			Anchor = Anchor,
			Typed = typed
		} );
	}

	static List<TextParagraph> Join( List<TextParagraph> first, List<TextParagraph> second )
	{
		var joined = new List<TextParagraph>();
		foreach ( var paragraph in first ) joined.Add( paragraph.Copy( 0, paragraph.Length ) );
		if ( second is null ) return joined;

		joined[^1].Splice( joined[^1].Length, joined[^1].Length, second[0] );
		for ( var i = 1; i < second.Count; i++ ) joined.Add( second[i].Copy( 0, second[i].Length ) );
		return joined;
	}

	void OnReplaced( bool byUser )
	{
		AtLineEnd = false;
		_column = null;
		_sinceMoved = 0;
		owner.Update();
		Changed?.Invoke( byUser );
		Moved?.Invoke();
	}

	public void Undo()
	{
		if ( _undo.Count == 0 ) return;

		var step = _undo[^1];
		_undo.RemoveAt( _undo.Count - 1 );
		_redo.Add( step );
		_joins = false;

		Document.Replace( step.Start, step.Start + step.InsertedLength, step.Removed );
		Cursor = step.Cursor;
		Anchor = step.Anchor;
		OnReplaced( true );
	}

	public void Redo()
	{
		if ( _redo.Count == 0 ) return;

		var step = _redo[^1];
		_redo.RemoveAt( _redo.Count - 1 );
		_undo.Add( step );
		_joins = false;

		Document.Replace( step.Start, step.Start + step.RemovedLength, step.Inserted );
		Cursor = Anchor = step.Start + step.InsertedLength;
		OnReplaced( true );
	}

	/// <summary>
	/// Put text in place of the selection, if it's allowed.
	/// </summary>
	public void Insert( string text, bool typed = false ) => Edit( SelectionStart, SelectionEnd, text ?? "", typed );

	void Edit( int start, int end, string text, bool typed )
	{
		if ( Filter is not null ) text = Filter( start, end, text );
		if ( text is null ) return;

		// It looks like what it's typed after
		var (block, column) = Document.Locate( start );
		var format = column > 0 ? Document.Paragraphs[block].FormatAt( column - 1 ) with { Link = null } : default;
		Replace( start, end, TextDocument.FromText( text, format ), typed, byUser: true );
	}

	/// <summary>
	/// Delete the selection, or up to a position if there isn't one.
	/// </summary>
	public void Delete( int to )
	{
		if ( HasSelection ) Edit( SelectionStart, SelectionEnd, "", false );
		else if ( to != Cursor ) Edit( Math.Min( Cursor, to ), Math.Max( Cursor, to ), "", true );
	}

	//
	// Clipboard
	//

	public void Copy()
	{
		if ( HasSelection && Selectable ) EditorUtility.Clipboard.Copy( SelectedText.Replace( '\u00a0', ' ' ) );
	}

	public void Cut()
	{
		if ( !Editable || !HasSelection ) return;
		Copy();
		Delete( Cursor );
	}

	public void Paste()
	{
		if ( !Editable ) return;

		var text = EditorUtility.Clipboard.Paste();
		if ( !string.IsNullOrEmpty( text ) ) Insert( text );
	}

	//
	// Input methods
	//

	string _composition;

	/// <summary>
	/// What an input method is composing, which is only shown. What's settled on arrives as typing.
	/// </summary>
	public void Compose( string text )
	{
		if ( !Editable ) return;
		if ( string.IsNullOrEmpty( text ) ) text = null;
		if ( text == _composition ) return;

		if ( _composition is null && HasSelection ) Delete( Cursor );

		_composition = text;
		Document.SetComposition( Cursor, text );
		_sinceMoved = 0;
		owner.Update();
		Moved?.Invoke();
	}

	//
	// Moving about
	//

	string BlockText( int position, out int start, out int column )
	{
		var (block, at) = Document.Locate( position );
		start = position - at;
		column = at;
		return Document.Paragraphs[block].Text;
	}

	int NextCharacter( int position )
	{
		var text = BlockText( position, out _, out var column );
		if ( column >= text.Length ) return Math.Min( position + 1, Document.Length );
		return position + StringInfo.GetNextTextElementLength( text.AsSpan( column ) );
	}

	int PreviousCharacter( int position )
	{
		var text = BlockText( position, out var start, out var column );
		if ( column == 0 ) return Math.Max( position - 1, 0 );

		// Plain text needs no looking for where characters start
		if ( text[column - 1] < 0x300 ) return position - 1;

		var starts = StringInfo.ParseCombiningCharacters( text );
		for ( var i = starts.Length - 1; i >= 0; i-- )
		{
			if ( starts[i] < column ) return start + starts[i];
		}

		return start;
	}

	static int Kind( char c ) => char.IsWhiteSpace( c ) ? 0 : char.IsLetterOrDigit( c ) || c == '_' || char.IsSurrogate( c ) ? 1 : 2;

	int NextWord( int position )
	{
		var text = BlockText( position, out var start, out var column );
		if ( column >= text.Length ) return Math.Min( position + 1, Document.Length );

		var kind = Kind( text[column] );
		while ( column < text.Length && Kind( text[column] ) == kind ) column++;
		if ( kind != 0 ) while ( column < text.Length && Kind( text[column] ) == 0 ) column++;
		return start + column;
	}

	int PreviousWord( int position )
	{
		var text = BlockText( position, out var start, out var column );
		if ( column == 0 ) return Math.Max( position - 1, 0 );

		while ( column > 0 && Kind( text[column - 1] ) == 0 ) column--;
		if ( column == 0 ) return start;

		var kind = Kind( text[column - 1] );
		while ( column > 0 && Kind( text[column - 1] ) == kind ) column--;
		return start + column;
	}

	(int Start, int End) WordAt( int position )
	{
		var text = BlockText( position, out var start, out var column );
		if ( text.Length == 0 ) return (position, position);

		var at = Math.Min( column, text.Length - 1 );
		if ( column > 0 && Kind( text[at] ) != 1 && Kind( text[column - 1] ) == 1 ) at = column - 1;

		var kind = Kind( text[at] );
		var from = at;
		var to = at + 1;
		while ( from > 0 && Kind( text[from - 1] ) == kind ) from--;
		while ( to < text.Length && Kind( text[to] ) == kind ) to++;
		return (start + from, start + to);
	}

	(int Start, int End) ParagraphAt( int position )
	{
		var text = BlockText( position, out var start, out _ );
		return (start, start + text.Length);
	}

	/// <summary>
	/// The start or end of the line the caret is on.
	/// </summary>
	void MoveToLineEdge( bool end, bool select )
	{
		if ( SingleLine )
		{
			MoveTo( end ? Document.Length : 0, select );
			return;
		}

		var caret = CaretRect;
		var position = Document.HitTest( new Vector2( end ? 1000000 : -1, caret.Center.y ), out var atLineEnd );
		MoveTo( position, select, atLineEnd );
	}

	/// <summary>
	/// Up or down some distance, staying as far across as it was before the first of them.
	/// </summary>
	void MoveVertically( float distance, bool select )
	{
		var caret = CaretRect;
		var column = _column ?? caret.Left;
		var y = caret.Center.y + distance;

		if ( y < 0 ) MoveTo( 0, select );
		else if ( y >= Document.Height ) MoveTo( Document.Length, select );
		else MoveTo( Document.HitTest( new Vector2( column, y ), out var atLineEnd ), select, atLineEnd );

		_column = column;
	}

	void MoveLine( int direction, bool select )
	{
		var caret = CaretRect;
		MoveVertically( direction * (caret.Height * 0.5f + 2 + Document.Look.Font.LineHeight * 0.25f), select );
	}

	//
	// Keyboard
	//

	/// <summary>
	/// A key was pressed, or something typed. Returns whether it meant anything here.
	/// </summary>
	public bool KeyPress( in KeyPress press )
	{
		var shift = press.Modifiers.Contains( KeyboardModifiers.Shift );
		var ctrl = press.Modifiers.Contains( KeyboardModifiers.Ctrl );
		var alt = press.Modifiers.Contains( KeyboardModifiers.Alt );

		if ( ctrl && !alt && Command( press.Key, shift ) ) return true;
		if ( !alt && Navigate( press.Key, shift, ctrl ) ) return true;
		if ( !Editable ) return false;

		if ( !alt )
		{
			switch ( press.Key )
			{
				case KeyCode.Backspace when !shift || !ctrl:
					Delete( ctrl ? PreviousWord( Cursor ) : PreviousCharacter( Cursor ) );
					return true;

				case KeyCode.Delete when shift:
					Cut();
					return true;

				case KeyCode.Delete:
					Delete( ctrl ? NextWord( Cursor ) : NextCharacter( Cursor ) );
					return true;

				case KeyCode.Insert when shift:
					Paste();
					return true;

				case KeyCode.Return or KeyCode.Enter when !SingleLine && !ctrl:
					Insert( "\n" );
					return true;

				case KeyCode.Tab when !SingleLine && !ctrl:
					Insert( "\t", typed: true );
					return true;
			}
		}

		// Together they're AltGr
		if ( ctrl != alt || string.IsNullOrEmpty( press.Text ) || char.IsControl( press.Text[0] ) ) return false;

		Insert( press.Text, typed: true );
		return true;
	}

	bool Command( KeyCode key, bool shift )
	{
		switch ( key )
		{
			case KeyCode.A when Selectable: SelectAll(); return true;
			case KeyCode.C or KeyCode.Insert when Selectable: Copy(); return true;
			case KeyCode.X when Editable: Cut(); return true;
			case KeyCode.V when Editable: Paste(); return true;
			case KeyCode.Z when Editable && shift: Redo(); return true;
			case KeyCode.Z when Editable: Undo(); return true;
			case KeyCode.Y when Editable: Redo(); return true;
			default: return false;
		}
	}

	bool Navigate( KeyCode key, bool select, bool word )
	{
		if ( !Editable && (!Selectable || !select) ) return false;

		switch ( key )
		{
			case KeyCode.Left when HasSelection && !select && !word: MoveTo( SelectionStart ); return true;
			case KeyCode.Right when HasSelection && !select && !word: MoveTo( SelectionEnd ); return true;
			case KeyCode.Left: MoveTo( word ? PreviousWord( Cursor ) : PreviousCharacter( Cursor ), select ); return true;
			case KeyCode.Right: MoveTo( word ? NextWord( Cursor ) : NextCharacter( Cursor ), select ); return true;
			case KeyCode.Home when word: MoveTo( 0, select ); return true;
			case KeyCode.End when word: MoveTo( Document.Length, select ); return true;
			case KeyCode.Home: MoveToLineEdge( false, select ); return true;
			case KeyCode.End: MoveToLineEdge( true, select ); return true;
		}

		if ( SingleLine || word ) return false;

		switch ( key )
		{
			case KeyCode.Up: MoveLine( -1, select ); return true;
			case KeyCode.Down: MoveLine( 1, select ); return true;
			case KeyCode.PageUp: MoveVertically( -(PageHeight?.Invoke() ?? 100), select ); return true;
			case KeyCode.PageDown: MoveVertically( PageHeight?.Invoke() ?? 100, select ); return true;
			default: return false;
		}
	}

	//
	// Mouse
	//

	enum Unit { Character, Word, Paragraph }

	const float MultiClickTime = 0.5f;

	bool _dragging;
	Unit _dragUnit;
	(int Start, int End) _dragFrom;
	Vector2 _pressedAt;
	RealTimeSince _sinceDoubleClick = 1000;

	public bool IsDragging => _dragging;

	/// <summary>
	/// The left button went down at a point in the document.
	/// </summary>
	public void Press( Vector2 point, bool extend, bool doubleClick = false )
	{
		if ( !Selectable && !Editable ) return;

		var position = Document.HitTest( point, out var atLineEnd );
		_dragging = true;

		if ( doubleClick )
		{
			_sinceDoubleClick = 0;
			_dragUnit = Unit.Word;
			_dragFrom = WordAt( position );
			Select( _dragFrom.Start, _dragFrom.End );
		}
		else if ( _sinceDoubleClick < MultiClickTime && point.Distance( _pressedAt ) < 5 )
		{
			_sinceDoubleClick = 1000;
			_dragUnit = Unit.Paragraph;
			_dragFrom = ParagraphAt( position );
			Select( _dragFrom.Start, _dragFrom.End );
		}
		else
		{
			_dragUnit = Unit.Character;
			MoveTo( position, extend && Selectable, atLineEnd );
			_dragFrom = (Anchor, Anchor);
		}

		_pressedAt = point;
	}

	/// <summary>
	/// The mouse moved to a point in the document, or past it, with the button down.
	/// </summary>
	public void Drag( Vector2 point )
	{
		if ( !_dragging || !Selectable ) return;

		var position = Document.HitTest( point, out var atLineEnd );

		if ( _dragUnit == Unit.Character )
		{
			Select( _dragFrom.Start, position, atLineEnd );
			return;
		}

		var to = _dragUnit == Unit.Word ? WordAt( position ) : ParagraphAt( position );
		if ( position < _dragFrom.Start ) Select( _dragFrom.End, to.Start );
		else Select( _dragFrom.Start, Math.Max( to.End, _dragFrom.End ) );
	}

	public void Release() => _dragging = false;

	/// <summary>
	/// The menu that text has by itself.
	/// </summary>
	public void OpenMenu( Vector2 screenPosition )
	{
		var menu = new ContextMenu( owner );

		void Add( string name, Action action, bool enabled ) => menu.AddOption( name, null, action ).Enabled = enabled;

		if ( Editable )
		{
			Add( "&Undo\tCtrl+Z", Undo, CanUndo );
			Add( "&Redo\tCtrl+Y", Redo, CanRedo );
			menu.AddSeparator();
			Add( "Cut\tCtrl+X", Cut, HasSelection );
		}

		Add( "&Copy\tCtrl+C", Copy, HasSelection );

		if ( Editable )
		{
			Add( "&Paste\tCtrl+V", Paste, !string.IsNullOrEmpty( EditorUtility.Clipboard.Paste() ) );
			Add( "Delete", () => Delete( Cursor ), HasSelection );
		}

		menu.AddSeparator();
		Add( "Select All\tCtrl+A", SelectAll, Document.Length > 0 );
		menu.OpenAt( screenPosition );
	}
}
