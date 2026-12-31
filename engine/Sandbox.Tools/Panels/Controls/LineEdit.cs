using Sandbox.UI;
using System;
using System.Text.RegularExpressions;

namespace Editor;

/// <summary>
/// A single line text entry. See <see cref="TextEdit"/> for multi line version.
/// </summary>
public partial class LineEdit : Widget
{
	// Between the padding and the text
	const int TextMargin = 2;

	readonly TextDocument _document = new();
	readonly TextInput _input;

	readonly List<SideButton> _front = new();
	readonly List<SideButton> _end = new();
	SideButton _clearButton;

	bool _readOnly;

	// How far the text has gone to the left to show the caret
	float _scroll;

	/// <inheritdoc cref="OnTextChanged"/>
	public event Action<string> TextChanged;

	/// <inheritdoc cref="OnTextEdited"/>
	public event Action<string> TextEdited;

	/// <inheritdoc cref="OnReturnPressed"/>
	public event Action ReturnPressed;

	/// <inheritdoc cref="OnEditingFinished"/>
	public event Action EditingFinished;

	/// <summary>
	/// The first change since the text entry received keyboard focus.
	/// </summary>
	public event Action EditingStarted;

	/// <summary>
	/// Forward up, down and enter keys to this control. This is useful if you have a
	/// search box that you want to also allow to navigate a list of items.
	/// </summary>
	public Widget ForwardNavigationEvents { get; set; }

	public LineEdit( Widget parent = null ) : base( parent )
	{
		_input = new TextInput( this, _document )
		{
			SingleLine = true,
			Filter = Allow,
			Changed = OnChanged
		};

		SetSizeMode( SizeMode.Flexible, 0 );
		FocusMode = FocusMode.TabOrClick;
		Cursor = CursorShape.IBeam;
		MouseTracking = true;
	}

	public LineEdit( string title, Widget parent = null ) : this( parent )
	{
		Text = title;
	}

	//
	// Text
	//

	/// <summary>
	/// Alias of <see cref="Text"/>, except disallows setting text when <see cref="Widget.IsFocused"/> is <see langword="true"/>.
	/// </summary>
	public virtual string Value
	{
		get => Text;
		set
		{
			if ( IsFocused )
				return;

			Text = value;
		}
	}

	/// <summary>
	/// The text of this text entry. Setting it forgets what could be undone.
	/// </summary>
	public string Text
	{
		// Always one paragraph, whatever is in it
		get => _document.Paragraphs[0].Text;
		set
		{
			value ??= "";
			if ( value.Length > MaxLength ) value = value[..MaxLength];

			var changed = Text != value;
			if ( changed ) _document.SetContents( [new TextParagraph( value )] );
			_input.Reset( value.Length );

			if ( changed ) OnChanged( byUser: false );
		}
	}

	/// <summary>
	/// The text as it's shown.
	/// </summary>
	public string DisplayText => Text;

	/// <summary>
	/// The placeholder text, it will be displayed only when the text entry is empty.
	/// Typically used to as a short description of the expected input, or as an example input.
	/// </summary>
	public string PlaceholderText
	{
		get;
		set
		{
			value ??= "";
			if ( field == value ) return;
			field = value;
			Update();
		}
	} = "";

	/// <summary>
	/// User entered text can never be longer than this many characters (not bytes).
	/// </summary>
	public int MaxLength
	{
		get;
		set
		{
			field = Math.Max( value, 0 );
			if ( Text.Length > field ) Text = Text[..field];
		}
	} = 32767;

	/// <summary>
	/// Whether the text can only be read, selected and copied.
	/// </summary>
	public override bool ReadOnly
	{
		get => _readOnly;
		set
		{
			if ( _readOnly == value ) return;
			_readOnly = value;
			_input.Editable = !value;
			base.ReadOnly = value;
			ShowClearButton();
			Update();
		}
	}

	/// <summary>
	/// Clear the text.
	/// </summary>
	public void Clear() => Replace( 0, Text.Length, "" );

	public void Undo() => _input.Undo();
	public void Redo() => _input.Redo();
	public void Cut() => _input.Cut();
	public void Copy() => _input.Copy();
	public void Paste() => _input.Paste();

	/// <summary>
	/// Put text in place of the selection, as if it had been typed.
	/// </summary>
	public void Insert( string val ) => Replace( _input.SelectionStart, _input.SelectionEnd, val );

	void Replace( int start, int end, string text )
	{
		if ( Allow( start, end, text ?? "" ) is { } allowed )
			_input.Replace( start, end, [new TextParagraph( allowed )], byUser: true );
	}

	void OnChanged( bool byUser )
	{
		ShowClearButton();
		Update();

		if ( byUser ) OnTextEdited( Text );
		if ( IsValid ) OnTextChanged( Text );
	}

	/// <summary>
	/// Called when the input text changes.
	/// </summary>
	protected virtual void OnTextChanged( string value )
	{
		AutoComplete?.OnAutoComplete( value, ScreenPosition );
		TextChanged?.Invoke( value );
	}

	/// <summary>
	/// Called when the text was edited.
	/// </summary>
	protected virtual void OnTextEdited( string value )
	{
		if ( _focusedButNotEdited )
		{
			EditingStarted?.Invoke();
			_focusedButNotEdited = false;
		}
		TextEdited?.Invoke( value );

		SignalValuesChanged();
	}

	/// <summary>
	/// Called when the user presses the return (Enter) key.
	/// </summary>
	protected virtual void OnReturnPressed()
	{
		ReturnPressed?.Invoke();
	}

	/// <summary>
	/// The text entry lost keyboard focus, or return was pressed.
	/// </summary>
	protected virtual void OnEditingFinished()
	{
		EditingFinished?.Invoke();
	}

	//
	// What's allowed
	//

	Regex _validator;

	/// <summary>
	/// Only let text be typed that this regular expression matches all of. Text can always be made shorter.
	/// </summary>
	public void SetValidator( string str ) => _validator = string.IsNullOrEmpty( str ) ? null : new Regex( $@"\A(?:{str})\z", RegexOptions.CultureInvariant );

	/// <inheritdoc cref="SetValidator"/>
	public string RegexValidator
	{
		set => SetValidator( value );
	}

	bool IsAcceptable => _validator?.IsMatch( Text ) ?? true;

	/// <summary>
	/// As much of some text as can go between two positions. Null if none of it can.
	/// </summary>
	string Allow( int start, int end, string text )
	{
		if ( text.Length == 0 ) return text;

		text = text.ReplaceLineEndings( " " );

		var room = Math.Max( MaxLength - (Text.Length - (end - start)), 0 );
		if ( text.Length > room )
		{
			if ( room > 0 && char.IsHighSurrogate( text[room - 1] ) ) room--;
			if ( room == 0 ) return null;
			text = text[..room];
		}

		// Text that was already wrong has to be put right a step at a time
		if ( _validator is not null && (Text.Length == 0 || IsAcceptable) )
		{
			if ( !_validator.IsMatch( string.Concat( Text.AsSpan( 0, start ), text, Text.AsSpan( end ) ) ) ) return null;
		}

		return text;
	}

	//
	// Selection
	//

	/// <summary>
	/// Whether the user has any text selected within this text entry.
	/// </summary>
	public bool HasSelectedText => _input.HasSelection;

	/// <summary>
	/// Character at which the text selection begins, or -1 if there is no selection.
	/// </summary>
	public int SelectionStart => HasSelectedText ? _input.SelectionStart : -1;

	/// <summary>
	/// Character at which the text selection ends, or -1 if there is no selection.
	/// </summary>
	public int SelectionEnd => HasSelectedText ? _input.SelectionEnd : -1;

	/// <summary>
	/// The selected text, if any.
	/// </summary>
	public string SelectedText => _input.SelectedText;

	/// <summary>
	/// Position of the text cursor, at which newly typed letters will be inserted.
	/// </summary>
	public int CursorPosition
	{
		get => _input.Cursor;
		set => _input.MoveTo( value );
	}

	/// <summary>
	/// Select all of the text.
	/// </summary>
	public void SelectAll() => _input.SelectAll();

	/// <summary>
	/// Set the selected text region. The cursor goes to its end, or its start if the length is negative.
	/// </summary>
	public void SetSelection( int start, int length )
	{
		if ( start < 0 || start > Text.Length ) return;
		_input.Select( start, start + length );
	}

	/// <summary>
	/// De-select all of the text.
	/// </summary>
	public void Deselect() => _input.MoveTo( _input.Cursor );

	//
	// Menus
	//

	public void SetAutoComplete( Action<Menu, string> func )
	{
		AutoComplete = new AutoComplete( this );
		AutoComplete.OnOptionSelected = ( o ) => Text = o;
		AutoComplete.OnBuildOptions = func;
	}

	public AutoComplete AutoComplete { get; set; }

	/// <summary>
	/// Whether the <see cref="AutoComplete">auto complete</see> <see cref="Menu"/> is visible or not.
	/// </summary>
	public bool AutoCompleteVisible => AutoComplete?.Visible ?? false;

	/// <summary>
	/// If we have our menus open, let use tab/shift tab to navigate instead of switching to next control
	/// </summary>
	protected override bool FocusNext() => HistoryVisible || AutoCompleteVisible;

	/// <summary>
	/// If we have our menus open, let use tab/shift tab to navigate instead of switching to next control
	/// </summary>
	protected override bool FocusPrevious() => HistoryVisible || AutoCompleteVisible;

	//
	// Buttons in the entry
	//

	/// <summary>
	/// Show a button to clear the text input when it is not empty.
	/// </summary>
	public bool ClearButtonEnabled
	{
		get => _clearButton is not null;
		set
		{
			if ( ClearButtonEnabled == value ) return;

			if ( value )
			{
				_clearButton = new SideButton( this, null );
				_end.Add( _clearButton );
				ShowClearButton();
			}
			else
			{
				_end.Remove( _clearButton );
				_clearButton.Destroy();
				_clearButton = null;
			}

			ArrangeButtons();
		}
	}

	void ShowClearButton()
	{
		if ( _clearButton is null ) return;

		var show = Text.Length > 0 && !ReadOnly;
		if ( _clearButton.Hidden != show ) return;

		_clearButton.Visible = show;
		ArrangeButtons();
	}

	/// <summary>
	/// Show an option as a button in front of the text.
	/// </summary>
	public Option AddOptionToFront( Option option ) => AddOption( _front, option );

	/// <summary>
	/// Show an option as a button after the text. The first is at the edge.
	/// </summary>
	public Option AddOptionToEnd( Option option ) => AddOption( _end, option );

	Option AddOption( List<SideButton> side, Option option )
	{
		Assert.NotNull( option );
		side.Add( new SideButton( this, option ) { Visible = true } );
		option.SetParent( this );
		ArrangeButtons();
		return option;
	}

	private protected override void ArrangeParts( bool contentsChanged ) => ArrangeButtons();

	void ArrangeButtons()
	{
		var rect = LocalRect;
		var y = MathF.Floor( (rect.Height - SideButton.ButtonSize) * 0.5f );

		var x = rect.Left + SideButton.Spacing;
		foreach ( var button in _front )
		{
			button.Position = new Vector2( x, y );
			x += SideButton.ButtonSize + SideButton.Spacing;
		}

		x = rect.Right;
		foreach ( var button in _end )
		{
			if ( button.Hidden ) continue;
			x -= SideButton.ButtonSize + SideButton.Spacing;
			button.Position = new Vector2( x, y );
		}

		Update();
	}

	int RoomForButtons( List<SideButton> side )
	{
		var count = 0;
		foreach ( var button in side )
		{
			if ( !button.Hidden ) count++;
		}

		return count * (SideButton.ButtonSize + SideButton.Spacing);
	}

	/// <summary>
	/// An option beside the text, or with no option the one that clears it.
	/// </summary>
	sealed class SideButton : Widget
	{
		public const int ButtonSize = 22;
		public const int Spacing = 4;

		const int IconSize = 16;

		readonly LineEdit _edit;
		readonly Option _option;

		public SideButton( LineEdit edit, Option option ) : base( edit )
		{
			_edit = edit;
			_option = option;
			FixedSize = new Vector2( ButtonSize, ButtonSize );
			Cursor = CursorShape.Arrow;
			ToolTip = option is null ? null : string.IsNullOrEmpty( option.ToolTip ) ? option.Text : option.ToolTip;
		}

		bool CanPress => _option?.Enabled ?? true;

		protected override void OnMousePress( MouseEvent e ) => e.Accepted = true;

		protected override void OnMouseReleased( MouseEvent e )
		{
			e.Accepted = true;
			if ( !e.LeftMouseButton || !LocalRect.IsInside( e.LocalPosition ) || !CanPress ) return;

			if ( _option is null ) _edit.Clear();
			else _option.Trigger();
		}

		protected override void OnPaint()
		{
			var icon = LocalRect.Align( IconSize, TextFlag.Center );
			var color = _edit.ComputedStyle.Color ?? Theme.Text;
			Paint.SetPen( color.WithAlphaMultiplied( !CanPress ? 0.3f : IsUnderMouse ? 1.0f : 0.7f ) );

			if ( _option?.IconImage is { } image ) Paint.Draw( icon, image, CanPress ? 1 : 0.3f );
			else Paint.DrawIcon( icon, _option is null ? "close" : _option.Icon, _option is null ? 12 : IconSize );
		}
	}

	//
	// Size
	//

	private protected override LayoutSize BaseSizeHint()
	{
		var style = ComputedStyle;
		var font = TextFont.Of( style );
		return new LayoutSize( font.WidthOf( "x" ) * 17 + TextMargin * 2, Math.Max( font.LineHeight, 14 ) + 2 ) + (LayoutSize)style.BoxSize
			+ new LayoutSize( RoomForButtons( _front ) + RoomForButtons( _end ), 0 );
	}

	private protected override LayoutSize BaseMinimumSizeHint()
	{
		var style = ComputedStyle;
		var font = TextFont.Of( style );
		return new LayoutSize( font.WidthOf( "W" ) + TextMargin * 2, font.LineHeight + 2 ) + (LayoutSize)style.BoxSize
			+ new LayoutSize( RoomForButtons( _front ) + RoomForButtons( _end ), 0 );
	}

	private protected override void OnStyleChanged() => UpdateGeometry();

	//
	// Drawing
	//

	/// <summary>
	/// Where the text goes across, and is horizontally.
	/// </summary>
	public TextFlag Alignment
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			Update();
		}
	} = TextFlag.LeftCenter;

	/// <summary>
	/// Where text is seen.
	/// </summary>
	Rect TextRect
	{
		get
		{
			var rect = ComputedStyle.ContentRect( LocalRect );
			rect.Left += TextMargin + RoomForButtons( _front );
			rect.Right -= TextMargin + RoomForButtons( _end );
			if ( rect.Right < rect.Left ) rect.Right = rect.Left;
			return rect;
		}
	}

	/// <summary>
	/// Lay the text out, with the caret in view, and return where its top left goes.
	/// </summary>
	Vector2 Arrange( in Rect rect )
	{
		var style = ComputedStyle;
		var color = style.Color ?? Theme.Text;
		if ( !Enabled ) color = color.WithAlphaMultiplied( 0.5f );
		_document.Layout( new TextLook( TextFont.Of( style ), color, color, -1, false, TextFlag.Left, FontManager.Instance.Version ) );

		// Room for the caret after it
		var width = _document.Width + 1;
		var x = 0f;

		if ( width <= rect.Width )
		{
			_scroll = 0;
			if ( Alignment.Contains( TextFlag.Right ) ) x = rect.Width - width;
			else if ( Alignment.Contains( TextFlag.CenterHorizontally ) ) x = MathF.Floor( (rect.Width - width) * 0.5f );
		}
		else
		{
			var caret = MathF.Ceiling( _input.CaretRect.Left );
			if ( caret - _scroll >= rect.Width ) _scroll = caret - rect.Width + 1;
			else if ( caret < _scroll ) _scroll = caret;
			_scroll = Math.Clamp( _scroll, 0, width - rect.Width );
		}

		var y = rect.Top + MathF.Floor( (rect.Height - _document.Height) * 0.5f );
		if ( Alignment.Contains( TextFlag.Top ) ) y = rect.Top + 1;
		else if ( Alignment.Contains( TextFlag.Bottom ) ) y = rect.Bottom - _document.Height - 1;

		return new Vector2( rect.Left + x - _scroll, y );
	}

	private protected override void PaintBase()
	{
		var style = ComputedStyle;
		var rect = TextRect;
		var origin = Arrange( rect );
		var clip = Paint.BeginClip( rect with { Top = LocalRect.Top, Bottom = LocalRect.Bottom } );

		if ( _document.Width == 0 && PlaceholderText.Length > 0 )
		{
			var font = TextFont.Of( style );
			var flags = (Alignment & (TextFlag.Right | TextFlag.CenterHorizontally)) | TextFlag.Top | TextFlag.SingleLine | TextFlag.DontClip;
			if ( (Alignment & (TextFlag.Right | TextFlag.CenterHorizontally)) == 0 ) flags |= TextFlag.Left;

			Paint.SetPen( PartStyle( "placeholder", StyleState ).Color ?? Theme.TextLight );
			Paint.SetFont( font.Family, font.Pixels, font.Weight, font.Italic, sizeInPixels: true );

			// On the line that's typed on. A character from another font can make its own line higher, which would move it up if it was centered
			Paint.DrawText( rect with { Top = origin.y }, Paint.GetElidedText( PlaceholderText, rect.Width ), flags );
		}

		_document.Draw( origin, LocalRect, _input.SelectionStart, _input.SelectionEnd, style.SelectionBackgroundColor ?? Theme.Highlight );

		if ( _input.Editable && IsFocused && _input.CaretShown )
		{
			Paint.ClearPen();
			Paint.SetBrush( style.Color ?? Theme.Text );
			Paint.DrawRect( CaretAt( origin ) );
		}

		Paint.EndClip( clip );
	}

	Rect CaretAt( Vector2 origin )
	{
		var caret = _input.CaretRect;
		caret.Position += origin;
		return caret;
	}

	/// <summary>
	/// Where the text cursor is in this widget.
	/// </summary>
	public Rect CursorRect => CaretAt( Arrange( TextRect ) );

	//
	// Mouse
	//

	Vector2 InText( Vector2 position ) => position - Arrange( TextRect );

	private protected override bool PressBase( in PointerState pointer, MouseButtons button, Vector2 position )
	{
		if ( button != MouseButtons.Left ) return false;
		_input.Press( InText( position ), pointer.Modifiers.Contains( KeyboardModifiers.Shift ) );
		return true;
	}

	private protected override bool DoubleClickBase( in PointerState pointer, MouseButtons button, Vector2 position )
	{
		if ( button != MouseButtons.Left ) return base.DoubleClickBase( pointer, button, position );
		_input.Press( InText( position ), false, doubleClick: true );
		return true;
	}

	private protected override void MoveBase( in PointerState pointer, Vector2 position )
	{
		if ( !_input.IsDragging ) return;

		// A subclass can keep the release to itself
		if ( !pointer.Buttons.Contains( MouseButtons.Left ) ) _input.Release();
		else _input.Drag( InText( position ) );
	}

	private protected override bool ReleaseBase( in PointerState pointer, MouseButtons button, Vector2 position )
	{
		if ( button != MouseButtons.Left ) return false;
		_input.Release();
		return true;
	}

	private protected override bool ContextMenuBase( Vector2 position, Vector2 screenPosition )
	{
		_input.OpenMenu( screenPosition );
		return true;
	}

	//
	// Keyboard
	//

	internal override bool IsTextInput => !ReadOnly;
	private protected override bool IsField => !ReadOnly;

	protected override void OnBlur( FocusChangeReason reason )
	{
		AutoComplete?.OnParentBlur();

		base.OnBlur( reason );
	}

	protected override void OnFocus( FocusChangeReason reason )
	{
		_focusedButNotEdited = true;

		base.OnFocus( reason );
	}

	private bool _focusedButNotEdited = false;

	private protected override void FocusBase( bool focused, FocusChangeReason reason )
	{
		_input.RestartBlink();

		if ( focused )
		{
			if ( reason is FocusChangeReason.Tab or FocusChangeReason.Backtab ) SelectAll();
			return;
		}

		_input.Compose( null );

		// A menu opened from here gives it back
		if ( reason is not (FocusChangeReason.ActiveWindow or FocusChangeReason.Popup) ) Deselect();
		if ( reason == FocusChangeReason.Popup && WidgetInput.ActivePopup is { } popup && popup.Parent == this ) return;

		if ( IsAcceptable ) OnEditingFinished();
	}

	protected override void OnKeyPress( KeyEvent e )
	{
		if ( e.Key == KeyCode.Escape || e.Key == KeyCode.Enter )
		{
			Blur();
			return;
		}

		if ( !AutoCompleteVisible && !HistoryVisible && MaxHistoryItems > 0 && (e.Key == KeyCode.Up || e.Key == KeyCode.Down) )
		{
			OpenHistory();
		}

		if ( HistoryVisible || AutoCompleteVisible )
		{
			if ( e.Key == KeyCode.Tab ) e.Key = KeyCode.Down;
			if ( e.Key == KeyCode.Backtab ) e.Key = KeyCode.Up;
		}

		if ( HistoryVisible )
		{
			historyMenu?.OnParentKeyPress( e );
		}
		else
		{
			AutoComplete?.OnParentKeyPress( e );
		}

		if ( HistoryVisible && !e.Accepted )
		{
			historyMenu.Visible = false;
		}

		if ( ForwardNavigationEvents != null && (e.Key == KeyCode.Up || e.Key == KeyCode.Down || e.Key == KeyCode.Enter) )
		{
			ForwardNavigationEvents.ForwardKeyPress( e );
		}

		base.OnKeyPress( e );
	}

	private protected override bool KeyBase( in KeyPress press, bool down )
	{
		if ( !down ) return false;
		if ( press.Key is KeyCode.Return or KeyCode.Enter )
		{
			if ( !IsAcceptable ) return false;

			// Whatever it's in may want to know too, such as a dialog with a default button
			OnReturnPressed();
			if ( IsValid ) OnEditingFinished();
			return false;
		}

		return _input.KeyPress( press );
	}

	internal override void OnFocusedFrame() => _input.Frame();

	internal override bool OnComposition( string text )
	{
		if ( ReadOnly ) return false;
		_input.Compose( text );
		return true;
	}

	internal override Rect? CompositionRect => ReadOnly ? null : CursorRect;
}
