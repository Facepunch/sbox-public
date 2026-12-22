using System;

namespace Editor;

/// <summary>
/// The strip along the bottom of a window: widgets at the left and right, and messages that take the place of the left ones
/// while they're shown.
/// </summary>
public class StatusBar : Widget
{
	readonly BoxLayout _row;
	readonly BoxLayout _start;
	readonly BoxLayout _left;
	readonly BoxLayout _right;
	readonly BoxLayout _end;

	readonly List<Widget> _leftWidgets = new();
	readonly List<Widget> _rightWidgets = new();

	// Hidden by the message, not by whoever added them
	readonly List<Widget> _hiddenByMessage = new();

	int _leftStretch;
	int _rightStretch;

	string _message = "";
	int _messageNumber;

	public StatusBar( Widget parent ) : base( parent )
	{
		Layout = Layout.Column();
		Layout.Spacing = 0;
		Layout.Margin = 0;
		Layout.AddSpacingCell( 3 );

		_row = Row( Layout );
		_row.AddSpacingCell( 2 );
		_start = Row( _row );
		_left = Row( _row );
		_row.AddStretchCell();
		_right = Row( _row );
		_end = Row( _row );

		Layout.AddSpacingCell( 2 );
	}

	static BoxLayout Row( Layout parent )
	{
		var row = (BoxLayout)Layout.Row();
		row.Spacing = 6;
		row.Margin = 0;
		parent.Add( row );
		return row;
	}

	readonly List<Widget> _startWidgets = new();

	/// <summary>
	/// Add a widget at the far left, before the ones messages take the place of.
	/// </summary>
	internal void AddWidgetStart( Widget w )
	{
		_start.Add( w );
		_startWidgets.Add( w );
	}

	/// <summary>
	/// Add a widget after the ones on the left. Messages hide it.
	/// </summary>
	public void AddWidgetLeft( Widget w, int stretch = 0 )
	{
		_left.Add( w, stretch );
		_leftWidgets.Add( w );
		_row.SetCellStretch( _left, _leftStretch += stretch );

		if ( _message.Length > 0 ) HideForMessage( w );
		else w.Visible = true;
	}

	/// <summary>
	/// Take a widget out, which hides it.
	/// </summary>
	public void RemoveWidget( Widget w )
	{
		_leftWidgets.Remove( w );
		_rightWidgets.Remove( w );
		_hiddenByMessage.Remove( w );
		if ( w == Corner ) _corner = null;

		if ( !_left.RemoveWidget( w ) && !_right.RemoveWidget( w ) && !_end.RemoveWidget( w ) ) return;
		w.Visible = false;
	}

	/// <summary>
	/// Add a widget at the right. It stays there while there's a message.
	/// </summary>
	public void AddWidgetRight( Widget w, int stretch = 0 )
	{
		_right.Add( w, stretch );
		_rightWidgets.Add( w );
		_row.SetCellStretch( _right, _rightStretch += stretch );
		w.Visible = true;
	}

	Widget _corner;

	/// <summary>
	/// A widget kept at the far right, after the ones added later.
	/// </summary>
	internal Widget Corner
	{
		get => _corner;
		set
		{
			_corner = value;
			_end.Add( value );
		}
	}

	/// <summary>
	/// Show some text instead of the widgets on the left.
	/// </summary>
	/// <param name="text">The text. Nothing puts the widgets back.</param>
	/// <param name="seconds">How long for. Zero is until there's another.</param>
	public void ShowMessage( string text, float seconds = 5.0f )
	{
		text ??= "";
		var number = ++_messageNumber;

		if ( _message != text )
		{
			_message = text;
			Update();

			if ( text.Length > 0 )
			{
				foreach ( var widget in _leftWidgets ) HideForMessage( widget );
			}
			else
			{
				foreach ( var widget in _hiddenByMessage )
				{
					if ( widget.IsValid ) widget.Visible = true;
				}

				_hiddenByMessage.Clear();
			}
		}

		if ( text.Length > 0 && seconds > 0 ) _ = ClearMessageAfter( seconds, number );
	}

	async System.Threading.Tasks.Task ClearMessageAfter( float seconds, int number )
	{
		await System.Threading.Tasks.Task.Delay( (int)(seconds * 1000.0f) );
		if ( IsValid && number == _messageNumber ) ShowMessage( "" );
	}

	void HideForMessage( Widget widget )
	{
		if ( !widget.IsValid || widget.Hidden || _hiddenByMessage.Contains( widget ) ) return;
		_hiddenByMessage.Add( widget );
		widget.Visible = false;
	}

	/// <summary>
	/// Whether there's a handle in the corner for resizing the window. Windows are resized by their edges, so there never is.
	/// </summary>
	public bool SizeGrip { get; set; }

	private protected override void PaintBase()
	{
		if ( _message.Length == 0 ) return;

		var right = Width - 12;
		foreach ( var widget in _rightWidgets )
		{
			if ( widget.IsValid && widget.Visible ) right = MathF.Min( right, widget.Position.x + widget.Parent.WindowOffset.x - WindowOffset.x - 2 );
		}

		if ( _corner is { IsValid: true, Visible: true } ) right = MathF.Min( right, _corner.Position.x - 2 );

		var left = 6.0f;
		foreach ( var widget in _startWidgets )
		{
			if ( widget.IsValid && widget.Visible ) left = MathF.Max( left, widget.Position.x + widget.Width + 8 );
		}

		if ( right <= left ) return;

		var style = ComputedStyle;
		var font = TextFont.Of( style );
		Paint.SetPen( style.Color ?? Theme.Text );
		Paint.SetFont( font.Family, font.Pixels, font.Weight, font.Italic, sizeInPixels: true );
		Paint.DrawText( new Rect( left, 0, right - left, Height ), _message, TextFlag.LeftCenter | TextFlag.SingleLine );
	}
}
