using Sandbox.UI;
using System;
using System.Reflection;

namespace Editor;

/// <summary>
/// A multi-line text entry. See <see cref="LineEdit"/> for a single line version.
/// </summary>
public partial class TextEdit : Widget
{
	// Between the edge and the text
	const int DocumentMargin = 4;

	readonly TextDocument _document = new();
	readonly TextInput _input;
	readonly ScrollBarPair _bars;

	// Contents changed while there was nothing to see
	bool _arrangePending = true;

	// It was scrolled to the end when something was added there, so that's where it stays
	bool _followEnd;

	// The caret moved, but not because somebody moved it
	bool _staysPut;

	Vector2 _mouse;

	/// <inheritdoc cref="OnTextChanged"/>
	public Action<string> TextChanged;

	/// <summary>
	/// The text entry received keyboard focus.
	/// </summary>
	public event Action OnEditingStarted;

	/// <summary>
	/// The text entry lost keyboard focus.
	/// </summary>
	public event Action OnEditingFinished;

	public TextEdit( Widget parent = null ) : base( parent )
	{
		_input = new TextInput( this, _document )
		{
			PageHeight = () => Viewport.Height,
			Changed = _ => OnContentsChanged(),
			Moved = OnCaretMoved
		};

		SetSizeMode( SizeMode.Flexible, SizeMode.Flexible );
		FocusMode = FocusMode.TabOrClickOrWheel;
		MouseTracking = true;
		Cursor = CursorShape.IBeam;

		_bars = new ScrollBarPair( this, () => Arrange() );
		VerticalScrollbar = _bars.Vertical;
		HorizontalScrollbar = _bars.Horizontal;
		VerticalScrollbar.Maximum = HorizontalScrollbar.Maximum = 0;
		VerticalScrollbar.ValueChanged = HorizontalScrollbar.ValueChanged = Update;
	}

	/// <summary>
	/// The text can be selected and copied.
	/// </summary>
	public bool TextSelectable
	{
		get => _input.Selectable;
		set => _input.Selectable = value;
	}

	/// <summary>
	/// The cursor shows when it's over a link. Use <see cref="GetAnchorAt"/> to act on one.
	/// </summary>
	public bool LinksClickable { get; set; }

	/// <summary>
	/// The text can be changed by typing.
	/// </summary>
	public bool Editable
	{
		get => _input.Editable;
		set
		{
			if ( _input.Editable == value ) return;
			_input.Editable = value;
			base.ReadOnly = !value;
			Update();
		}
	}

	/// <summary>
	/// The text can't be changed by typing.
	/// </summary>
	private protected override bool IsField => !ReadOnly;

	public override bool ReadOnly
	{
		get => _input is { Editable: false };
		set => Editable = !value;
	}

	public ScrollBar VerticalScrollbar { get; init; }
	public ScrollBar HorizontalScrollbar { get; init; }

	/// <summary>
	/// Whether <see cref="HorizontalScrollbar"/> is there.
	/// </summary>
	public ScrollbarMode HorizontalScrollbarMode
	{
		get => _bars.HorizontalMode;
		set => _bars.HorizontalMode = value;
	}

	/// <summary>
	/// Whether <see cref="VerticalScrollbar"/> is there.
	/// </summary>
	public ScrollbarMode VerticalScrollbarMode
	{
		get => _bars.VerticalMode;
		set => _bars.VerticalMode = value;
	}

	/// <summary>
	/// Scroll down to the last line.
	/// </summary>
	public void ScrollToBottom()
	{
		EnsureArranged();
		VerticalScrollbar.SliderPosition = VerticalScrollbar.Maximum;
	}

	//
	// Contents
	//

	/// <summary>
	/// All of the text. Setting it forgets what could be undone.
	/// </summary>
	public string PlainText
	{
		get => _document.Text;
		set => SetContents( TextDocument.FromText( value ) );
	}

	/// <summary>
	/// All of the text, with how it looks.
	/// </summary>
	public string Html
	{
		get => TextMarkup.Write( _document.Paragraphs );
		set => SetContents( TextMarkup.Parse( value, TextFont.Of( ComputedStyle ) ) );
	}

	/// <summary>
	/// Shown while there's no text.
	/// </summary>
	public string PlaceholderText
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			Update();
		}
	} = "";

	void SetContents( List<TextParagraph> paragraphs )
	{
		_document.SetContents( paragraphs );
		_input.Reset( 0 );
		DropFirstBlocks();
		_followEnd = false;
		OnContentsChanged();
		VerticalScrollbar.Value = 0;
	}

	/// <summary>
	/// Add text that's marked up to the end, in paragraphs of its own.
	/// </summary>
	public void AppendHtml( string html ) => Append( TextMarkup.Parse( html, TextFont.Of( ComputedStyle ) ) );

	/// <summary>
	/// Add text to the end, in paragraphs of its own.
	/// </summary>
	public void AppendPlainText( string text ) => Append( TextDocument.FromText( text ) );

	void Append( List<TextParagraph> paragraphs )
	{
		// Emptied while hidden, the scroll bar is still as long as what was there
		_followEnd |= _document.IsEmpty || VerticalScrollbar.Value >= VerticalScrollbar.Maximum;

		_input.ClearUndo();
		_document.Append( paragraphs );
		DropFirstBlocks();
		OnContentsChanged();
	}

	/// <summary>
	/// Remove all of the text.
	/// </summary>
	public virtual void Clear() => PlainText = "";

	public void SelectAll() => _input.SelectAll();

	/// <summary>
	/// The most paragraphs there can be: after that the first ones go to make room, and nothing can be undone. 0 is no limit.
	/// </summary>
	public int MaximumBlockCount
	{
		get;
		set
		{
			field = value;
			_input.Undoes = value <= 0;
			if ( value <= 0 ) return;

			_input.ClearUndo();
			if ( _document.Paragraphs.Count > value ) OnContentsChanged();
		}
	}

	/// <summary>
	/// How many characters <see cref="MaximumBlockCount"/> has dropped. Cursors count from the first there ever was, so
	/// they stay on their text.
	/// </summary>
	internal long Dropped { get; private set; }

	void DropFirstBlocks()
	{
		if ( MaximumBlockCount <= 0 || _document.Paragraphs.Count <= MaximumBlockCount ) return;

		// What's in view stays where it is
		var count = _document.Paragraphs.Count - MaximumBlockCount;
		if ( !_arrangePending ) VerticalScrollbar.Value -= (int)_document.TopOf( count );

		var dropped = _document.RemoveFirst( count );
		Dropped += dropped;
		_input.OnRemovedFirst( dropped );
	}

	void OnContentsChanged()
	{
		DropFirstBlocks();

		if ( Visible ) Arrange();
		else _arrangePending = true;

		Update();

		// The whole document is a new string, which for a long one (the console's thousand lines, a change per message) costs
		// far more than the change. Only make it for a listener or a subclass that overrides the handler.
		if ( TextChanged is null && !OverridesOnTextChanged ) return;
		OnTextChanged( PlainText );
	}

	bool OverridesOnTextChanged => overridesOnTextChanged ??= GetType().GetMethod( nameof( OnTextChanged ), BindingFlags.Instance | BindingFlags.NonPublic, [typeof( string )] )?.DeclaringType != typeof( TextEdit );
	bool? overridesOnTextChanged;

	/// <summary>
	/// Called when text changed.
	/// </summary>
	/// <param name="value"></param>
	protected virtual void OnTextChanged( string value )
	{
		TextChanged?.Invoke( value );
	}

	//
	// Lines and scrolling
	//

	/// <summary>
	/// The part of the widget the text is seen through.
	/// </summary>
	Rect Viewport
	{
		get
		{
			var area = _bars.Area;
			return ComputedStyle.ContentRect( new Rect( 0, 0, area.Width, area.Height ) );
		}
	}

	/// <summary>
	/// Where the top left of the text is in the widget.
	/// </summary>
	Vector2 Origin => Viewport.Position + new Vector2( DocumentMargin - HorizontalScrollbar.Value, DocumentMargin - VerticalScrollbar.Value );

	private protected override void ArrangeParts( bool contentsChanged ) => Arrange();

	private protected override void OnStyleChanged()
	{
		if ( Visible ) Arrange();
		else _arrangePending = true;
	}

	private protected override LayoutSize BaseSizeHint() => new( 256, 192 );
	private protected override LayoutSize BaseMinimumSizeHint() => _bars.MinimumSize;

	void EnsureArranged()
	{
		if ( _arrangePending ) Arrange();
	}

	void Arrange()
	{
		if ( _bars is null ) return;
		_arrangePending = false;

		// A bar coming or going leaves another width, which could be another number of lines, once
		for ( var i = 0; i < 2; i++ )
		{
			LayOutText();

			var page = Viewport.Height;
			VerticalScrollbar.PageStep = Math.Max( (int)page, 1 );
			VerticalScrollbar.SingleStep = TextFont.Of( ComputedStyle ).LineHeight;
			VerticalScrollbar.Maximum = Math.Max( (int)MathF.Ceiling( _document.Height + DocumentMargin * 2 - page ), 0 );

			if ( !_bars.Arrange() ) break;
		}

		if ( _followEnd ) VerticalScrollbar.Value = VerticalScrollbar.Maximum;
		_followEnd = false;
	}

	void LayOutText()
	{
		var style = ComputedStyle;
		var color = style.Color ?? Theme.Text;
		if ( !Enabled ) color = color.WithAlphaMultiplied( 0.5f );

		var width = Math.Max( (int)Viewport.Width - DocumentMargin * 2, 1 );
		_document.Layout( new TextLook( TextFont.Of( style ), color, Theme.TextLink, width, true, TextFlag.Left, FontManager.Instance.Version ) );
	}

	void OnCaretMoved()
	{
		if ( !_staysPut && Visible ) ShowCaret( CenterOnScroll );
	}

	void ShowCaret( bool center )
	{
		EnsureArranged();
		LayOutText();

		var caret = _input.CaretRect;
		var page = Viewport.Height;
		var top = caret.Top;
		var bottom = caret.Bottom + DocumentMargin * 2;
		var value = VerticalScrollbar.Value;

		if ( top >= value && bottom <= value + page && !center ) return;

		if ( center ) value = (int)(caret.Center.y + DocumentMargin - page * 0.5f);
		else if ( top < value ) value = (int)top;
		else value = (int)MathF.Ceiling( bottom - page );

		VerticalScrollbar.Value = value;
	}

	/// <summary>
	/// Scroll so that the caret is in the middle.
	/// </summary>
	public void CenterOnCursor() => ShowCaret( true );

	/// <summary>
	/// Keep the caret in the middle as it moves.
	/// </summary>
	public bool CenterOnScroll { get; set; }

	/// <summary>
	/// Whether there's a background past the end of the text. It's the same one, so this makes no difference.
	/// </summary>
	public bool BackgroundVisible { get; set; }

	/// <summary>
	/// How far apart tab stops are. Tabs are always four spaces, so this makes no difference.
	/// </summary>
	public float TabSize { get; set; } = 80;

	private protected override void PaintBase()
	{
		EnsureArranged();

		// The colour can change without the size doing
		LayOutText();

		var style = ComputedStyle;
		var viewport = Viewport;
		var origin = Origin;
		var clip = Paint.BeginClip( viewport );

		if ( _document.IsEmpty && !string.IsNullOrEmpty( PlaceholderText ) )
		{
			var font = TextFont.Of( style );
			Paint.SetPen( PartStyle( "placeholder", StyleState ).Color ?? Theme.TextLight );
			Paint.SetFont( font.Family, font.Pixels, font.Weight, font.Italic, sizeInPixels: true );
			Paint.DrawText( viewport.Shrink( DocumentMargin ), PlaceholderText, TextFlag.LeftTop | TextFlag.WordWrap );
		}

		_document.Draw( origin, viewport, _input.SelectionStart, _input.SelectionEnd, style.SelectionBackgroundColor ?? Theme.Highlight );

		if ( _input.Editable && IsFocused && _input.CaretShown )
		{
			var caret = _input.CaretRect;
			caret.Position += origin;
			Paint.ClearPen();
			Paint.SetBrush( style.Color ?? Theme.Text );
			Paint.DrawRect( caret );
		}

		Paint.EndClip( clip );
	}

	//
	// Cursors
	//

	/// <summary>
	/// Take on the position and selection of a cursor.
	/// </summary>
	public void SetTextCursor( TextCursor cursor ) => _input.Select( cursor.Anchor, cursor.Position );

	/// <summary>
	/// A cursor at the character nearest a position in this widget.
	/// </summary>
	public TextCursor GetCursorAtPosition( Vector2 position )
	{
		EnsureArranged();
		return new TextCursor( this, _document.HitTest( position - Origin, out _ ) );
	}

	/// <summary>
	/// A cursor where the caret is, with what's selected.
	/// </summary>
	public TextCursor GetTextCursor() => new( this, _input.Cursor, _input.Anchor );

	/// <summary>
	/// Where a cursor is in this widget.
	/// </summary>
	public Rect GetCursorRect( TextCursor cursor )
	{
		EnsureArranged();
		var rect = _document.CaretRect( cursor.Position );
		rect.Position += Origin;
		rect.Width = 1;
		return rect;
	}

	/// <summary>
	/// Where the link at a position in this widget goes, or an empty string.
	/// </summary>
	public string GetAnchorAt( Vector2 point )
	{
		EnsureArranged();
		return Viewport.IsInside( point ) ? _document.LinkAt( point - Origin ) ?? "" : "";
	}

	/// <summary>
	/// A cursor at the start of a paragraph.
	/// </summary>
	public TextCursor GetCursorAtBlock( int block ) => new( this, _document.StartOf( Math.Clamp( block, 0, _document.Paragraphs.Count - 1 ) ) );

	internal TextDocument Document => _document;

	/// <summary>
	/// Replace what's between two positions without moving the caret off the text it's at, or scrolling to it.
	/// </summary>
	internal void Replace( int start, int end, List<TextParagraph> insert )
	{
		_followEnd |= VerticalScrollbar.Value >= VerticalScrollbar.Maximum;

		var dropped = Dropped;
		var before = _document.Length;
		var (anchor, cursor) = (_input.Anchor, _input.Cursor);

		_staysPut = true;
		_input.Replace( start, end, insert );

		dropped = Dropped - dropped;
		var added = _document.Length + (int)dropped - before;
		int Follow( int position ) => (position <= start ? position : Math.Max( position + added, start )) - (int)dropped;
		_input.Select( Follow( anchor ), Follow( cursor ) );
		_staysPut = false;
	}

	//
	// Input
	//

	internal override bool IsTextInput => _input.Editable;

	bool OverText( Vector2 position )
	{
		var area = _bars.Area;
		return new Rect( 0, 0, area.Width, area.Height ).IsInside( position );
	}

	private protected override CursorShape OwnCursor => LinksClickable && !_input.IsDragging && GetAnchorAt( _mouse ).Length > 0 ? CursorShape.Finger : base.OwnCursor;

	private protected override bool PressBase( in PointerState pointer, MouseButtons button, Vector2 position )
	{
		if ( button != MouseButtons.Left || !OverText( position ) ) return false;

		EnsureArranged();
		_mouse = position;
		_input.Press( position - Origin, pointer.Modifiers.Contains( KeyboardModifiers.Shift ) );
		return true;
	}

	private protected override bool DoubleClickBase( in PointerState pointer, MouseButtons button, Vector2 position )
	{
		if ( button != MouseButtons.Left || !OverText( position ) ) return base.DoubleClickBase( pointer, button, position );

		EnsureArranged();
		_input.Press( position - Origin, false, doubleClick: true );
		return true;
	}

	private protected override void MoveBase( in PointerState pointer, Vector2 position )
	{
		_mouse = position;
		if ( !_input.IsDragging ) return;

		// A subclass can keep the release to itself
		if ( !pointer.Buttons.Contains( MouseButtons.Left ) ) _input.Release();
		else _input.Drag( position - Origin );
	}

	private protected override bool ReleaseBase( in PointerState pointer, MouseButtons button, Vector2 position )
	{
		if ( button != MouseButtons.Left ) return false;
		_input.Release();
		return true;
	}

	RealTimeUntil _nextDragScroll;

	/// <summary>
	/// Keep selecting while the mouse is held past the top or bottom.
	/// </summary>
	internal override void OnHeld()
	{
		if ( !_input.IsDragging || _nextDragScroll > 0 ) return;
		_nextDragScroll = 0.03f;

		var viewport = Viewport;
		var past = _mouse.y < viewport.Top ? _mouse.y - viewport.Top : _mouse.y > viewport.Bottom ? _mouse.y - viewport.Bottom : 0;
		if ( past == 0 ) return;

		VerticalScrollbar.Value += (int)Math.Clamp( past, -60, 60 );
		_input.Drag( _mouse - Origin );
	}

	private protected override bool WheelBase( Vector2 delta, in PointerState pointer, Vector2 position ) => VerticalScrollbar.Scroll( delta.y );

	private protected override bool ContextMenuBase( Vector2 position, Vector2 screenPosition )
	{
		if ( !_input.Editable && !_input.Selectable ) return false;
		_input.OpenMenu( screenPosition );
		return true;
	}

	private protected override bool KeyBase( in KeyPress press, bool down )
	{
		if ( !down ) return false;
		EnsureArranged();
		if ( _input.KeyPress( press ) ) return true;
		if ( _input.Editable || press.Modifiers != KeyboardModifiers.None ) return false;

		// There's no caret to move, so what moves is the text
		var bar = VerticalScrollbar;
		int? value = press.Key switch
		{
			KeyCode.Up => bar.Value - bar.SingleStep,
			KeyCode.Down => bar.Value + bar.SingleStep,
			KeyCode.PageUp => bar.Value - bar.PageStep,
			KeyCode.PageDown => bar.Value + bar.PageStep,
			KeyCode.Home => bar.Minimum,
			KeyCode.End => bar.Maximum,
			_ => null
		};

		if ( value is null ) return false;
		bar.Value = value.Value;
		return true;
	}

	/// <summary>
	/// Tab is typed into text that can be changed.
	/// </summary>
	protected override bool FocusNext() => _input.Editable;

	/// <inheritdoc cref="FocusNext"/>
	protected override bool FocusPrevious() => _input.Editable;

	internal override void OnFocusedFrame() => _input.Frame();

	internal override bool OnComposition( string text )
	{
		if ( !_input.Editable ) return false;
		_input.Compose( text );
		return true;
	}

	internal override Rect? CompositionRect
	{
		get
		{
			if ( !_input.Editable ) return null;

			EnsureArranged();
			LayOutText();
			var caret = _input.CaretRect;
			caret.Position += Origin;
			return caret;
		}
	}

	private protected override void FocusBase( bool focused, FocusChangeReason reason )
	{
		_input.RestartBlink();
		if ( !focused ) _input.Compose( null );
	}

	protected override void OnFocus( FocusChangeReason reason )
	{
		base.OnFocus( reason );

		OnEditingStarted?.Invoke();
	}

	protected override void OnBlur( FocusChangeReason reason )
	{
		base.OnBlur( reason );

		OnEditingFinished?.Invoke();
	}
}
