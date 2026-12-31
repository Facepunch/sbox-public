using Sandbox.UI;
using System;

namespace Editor;

/// <summary>
/// A simple text label.
/// </summary>
public class Label : Widget
{
	const int NoWidth = 0xffffff;

	readonly TextDocument _document = new();
	TextInput _input;

	string _text = "";
	TextFont _parsedFor;
	bool _isMarkup;

	string _pressedLink;
	bool _overLink;

	/// <summary>
	/// The text of this label. Text with HTML tags in it is shown as they say.
	/// </summary>
	public string Text
	{
		get => _text;
		set
		{
			value ??= "";
			if ( _text == value ) return;

			_text = value;
			_isMarkup = TextMarkup.IsMarkup( value );
			Read();
			UpdateGeometry();
		}
	}

	void Read()
	{
		if ( _isMarkup )
		{
			_parsedFor = TextFont.Of( ComputedStyle );
			_document.SetContents( TextMarkup.Parse( _text, _parsedFor ) );
		}
		else
		{
			_document.Text = _text;
		}

		_input?.Reset( 0 );
		_overLink = false;
		Update();
	}

	/// <summary>
	/// Start another line when the text reaches the edge, instead of being as wide as the text is.
	/// </summary>
	public bool WordWrap
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			Update();
			UpdateGeometry();
		}
	}

	/// <summary>
	/// The text can be selected and copied.
	/// </summary>
	public bool TextSelectable
	{
		get => _input is not null;
		set
		{
			if ( TextSelectable == value ) return;

			_input = value ? new TextInput( this, _document ) { Editable = false } : null;
			FocusMode = value ? FocusMode.TabOrClick : FocusMode.None;
			Cursor = value ? CursorShape.IBeam : CursorShape.None;
			Update();
		}
	}

	/// <summary>
	/// If true, clicking a html link on this label will open the website.
	/// This is true by default.
	/// </summary>
	public bool OpenExternalLinks { get; set; } = true;

	/// <summary>
	/// Space between the edge that the text is aligned to and the text.
	/// </summary>
	public float Indent
	{
		get;
		set
		{
			value = (int)value;
			if ( field == value ) return;
			field = value;
			Update();
			UpdateGeometry();
		}
	}

	/// <summary>
	/// Space around the text.
	/// </summary>
	public float Margin
	{
		get;
		set
		{
			value = (int)value;
			if ( field == value ) return;
			field = value;
			Update();
			UpdateGeometry();
		}
	}

	/// <summary>
	/// The colour of the text. Setting it replaces the label's styles.
	/// </summary>
	public Color Color
	{
		get;
		set
		{
			if ( field == value ) return;

			field = value;
			SetStyles( $"color: {Color.Hex};" );
		}
	} = new Color( 0.6f, 0.6f, 0.6f );

	/// <summary>
	/// Where the text goes in the label.
	/// </summary>
	public TextFlag Alignment
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			if ( value.Contains( TextFlag.WordWrap ) ) WordWrap = true;
			Update();
			UpdateGeometry();
		}
	} = TextFlag.LeftCenter;

	public Label( Widget parent = null ) : base( parent )
	{
		SetSizeMode( SizeMode.Default, SizeMode.Default );
		MouseTracking = true;
	}

	public Label( string text, Widget parent = null ) : this( parent )
	{
		Text = text;
	}

	//
	// Lines
	//

	private protected override void OnStyleChanged()
	{
		// Sizes in the text can be relative to the label's
		if ( _isMarkup && _parsedFor != TextFont.Of( ComputedStyle ) ) Read();
		UpdateGeometry();
	}

	/// <summary>
	/// What's around the text on both sides together: the style's box, the margins, and the indent on the side it's aligned to.
	/// </summary>
	LayoutSize Around
	{
		get
		{
			var around = (LayoutSize)ComputedStyle.BoxSize + UnitMargins.Size + new LayoutSize( (int)Margin * 2, (int)Margin * 2 );
			var indent = (int)Indent;
			if ( indent <= 0 ) return around;

			if ( !Alignment.Contains( TextFlag.CenterHorizontally ) ) around += new LayoutSize( indent, 0 );
			if ( Alignment.Contains( TextFlag.Top ) || Alignment.Contains( TextFlag.Bottom ) ) around += new LayoutSize( 0, indent );
			return around;
		}
	}

	TextLook Look( int width, TextFlag align = TextFlag.Left )
	{
		var style = ComputedStyle;
		var color = style.Color ?? Theme.Text;
		if ( !Enabled ) color = color.WithAlphaMultiplied( 0.5f );
		return new TextLook( TextFont.Of( style ), color, Theme.TextLink, width, WordWrap && width >= 0, align, FontManager.Instance.Version );
	}

	/// <summary>
	/// The size of the text in some width, or with no limit.
	/// </summary>
	LayoutSize Measure( int width )
	{
		var look = Look( width );
		_document.Layout( look );

		// No text is still a line high
		if ( _text.Length == 0 ) return new LayoutSize( 0, look.Font.LineHeight );
		return new LayoutSize( _document.Width, (int)MathF.Ceiling( _document.Height ) );
	}

	/// <summary>
	/// A width that makes a block of text of wrapped text, rather than one long line.
	/// </summary>
	LayoutSize MeasureComfortably()
	{
		var font = TextFont.Of( ComputedStyle );
		var most = font.WidthOf( "x" ) * 80;

		if ( _isMarkup )
		{
			var size = Measure( most );
			size = Measure( Math.Min( (int)MathF.Sqrt( 5.0f * size.Height * size.Width / 3 ), most ) );
			if ( size.Width * 3 < 5 * size.Height ) size = Measure( Math.Min( (int)MathF.Sqrt( 2.0f * size.Height * size.Width ), most ) );
			return Measure( size.Width );
		}

		most = Math.Min( most, (int)MaximumWidth > 0 ? (int)MaximumWidth : most ) - Around.Width;

		var line = font.LineHeight;
		var text = Measure( most );
		if ( text.Height < 4 * line && text.Width > most / 2 ) text = Measure( most / 2 );
		if ( text.Height < 2 * line && text.Width > most / 4 ) text = Measure( most / 4 );
		return text;
	}

	private protected override LayoutSize BaseSizeHint() => (WordWrap ? MeasureComfortably() : Measure( -1 )) + Around;

	private protected override LayoutSize BaseMinimumSizeHint()
	{
		var hint = BaseSizeHint();
		if ( !WordWrap ) return hint;

		// As narrow as its longest word, and as high as it is when nothing makes it wrap
		return new LayoutSize( Measure( 0 ).Width + Around.Width, Math.Min( Measure( NoWidth ).Height + Around.Height, hint.Height ) );
	}

	internal override bool HasHeightForWidth => WordWrap;

	internal override int HeightForWidth( int width )
	{
		var around = Around;
		return Measure( Math.Max( width - around.Width, 0 ) ).Height + around.Height;
	}

	/// <summary>
	/// Lay the text out for the size the label is, and return where its top left goes.
	/// </summary>
	Vector2 Arrange()
	{
		var area = ComputedStyle.ContentRect( ContentRect ).Shrink( Margin );
		if ( Indent > 0 )
		{
			if ( Alignment.Contains( TextFlag.Right ) ) area.Right -= Indent;
			else if ( !Alignment.Contains( TextFlag.CenterHorizontally ) ) area.Left += Indent;

			if ( Alignment.Contains( TextFlag.Top ) ) area.Top += Indent;
			else if ( Alignment.Contains( TextFlag.Bottom ) ) area.Bottom -= Indent;
		}

		_document.Layout( Look( Math.Max( (int)area.Width, 0 ), Alignment ) );

		var y = area.Top;
		if ( Alignment.Contains( TextFlag.Bottom ) ) y = area.Bottom - _document.Height;
		else if ( !Alignment.Contains( TextFlag.Top ) ) y = area.Top + MathF.Floor( (area.Height - _document.Height) * 0.5f );

		return new Vector2( area.Left, y );
	}

	private protected override void PaintBase()
	{
		if ( _text.Length == 0 ) return;

		var origin = Arrange();
		_document.Draw( origin, LocalRect, _input?.SelectionStart ?? 0, _input?.SelectionEnd ?? 0, ComputedStyle.SelectionBackgroundColor ?? Theme.Highlight );
	}

	//
	// Links and selecting
	//

	string LinkAt( Vector2 position ) => _isMarkup ? _document.LinkAt( position - Arrange() ) : null;

	private protected override bool PressBase( in PointerState pointer, MouseButtons button, Vector2 position )
	{
		if ( button != MouseButtons.Left ) return false;

		_pressedLink = LinkAt( position );
		_input?.Press( position - Arrange(), pointer.Modifiers.Contains( KeyboardModifiers.Shift ) );
		return _pressedLink is not null || _input is not null;
	}

	private protected override bool DoubleClickBase( in PointerState pointer, MouseButtons button, Vector2 position )
	{
		if ( button != MouseButtons.Left || _input is null ) return base.DoubleClickBase( pointer, button, position );
		_input.Press( position - Arrange(), false, doubleClick: true );
		return true;
	}

	private protected override void MoveBase( in PointerState pointer, Vector2 position )
	{
		if ( _input is { IsDragging: true } )
		{
			_input.Drag( position - Arrange() );
			return;
		}

		if ( !_isMarkup || pointer.Buttons != MouseButtons.None ) return;

		var overLink = LinkAt( position ) is not null;
		if ( _overLink == overLink ) return;
		_overLink = overLink;
	}

	private protected override CursorShape OwnCursor => _overLink ? CursorShape.Finger : base.OwnCursor;

	private protected override bool ReleaseBase( in PointerState pointer, MouseButtons button, Vector2 position )
	{
		if ( button != MouseButtons.Left ) return false;

		var link = _pressedLink;
		_pressedLink = null;
		_input?.Release();

		if ( link is null || LinkAt( position ) != link ) return _input is not null;
		if ( OpenExternalLinks && _input is not { HasSelection: true } ) EditorUtility.OpenFile( link );
		return true;
	}

	private protected override bool ContextMenuBase( Vector2 position, Vector2 screenPosition )
	{
		if ( _input is null ) return false;
		_input.OpenMenu( screenPosition );
		return true;
	}

	private protected override bool KeyBase( in KeyPress press, bool down )
	{
		if ( !down ) return false;
		if ( _input is null ) return false;
		Arrange();
		return _input.KeyPress( press );
	}

	private protected override void FocusBase( bool focused, FocusChangeReason reason )
	{
		if ( !focused && reason is not (FocusChangeReason.Popup or FocusChangeReason.ActiveWindow) ) _input?.MoveTo( _input.Cursor );
	}

	/// <summary>
	/// Text at the size of a page's title.
	/// </summary>
	public class Title : Label
	{
		public Title( Widget parent = null ) : this( null, parent ) { }

		public Title( string title, Widget parent = null ) : base( title, parent )
		{
			SetProperty( "type", "title" );
			WordWrap = true;
		}
	}

	/// <summary>
	/// Text at the size of a section's title.
	/// </summary>
	public class Subtitle : Label
	{
		public Subtitle( Widget parent = null ) : this( null, parent ) { }

		public Subtitle( string title, Widget parent = null ) : base( title, parent )
		{
			SetProperty( "type", "subtitle" );
			WordWrap = true;
		}
	}

	/// <summary>
	/// Text for details.
	/// </summary>
	public class Small : Label
	{
		public Small( Widget parent = null ) : this( null, parent ) { }

		public Small( string title, Widget parent = null ) : base( title, parent )
		{
			SetProperty( "type", "small" );
			WordWrap = true;
		}
	}

	/// <summary>
	/// A paragraph of text.
	/// </summary>
	public class Body : Label
	{
		public Body( Widget parent = null ) : this( null, parent ) { }

		public Body( string title, Widget parent = null ) : base( title, parent )
		{
			SetProperty( "type", "body" );
			WordWrap = true;
		}
	}

	/// <summary>
	/// Bold text, as high as a row.
	/// </summary>
	public class Header : Label
	{
		public Header( Widget parent = null ) : this( null, parent ) { }

		public Header( string title, Widget parent = null ) : base( title, parent )
		{
			SetStyles( "font-weight: bold;" );
			FixedHeight = Theme.RowHeight;
			WordWrap = true;
		}
	}
}
