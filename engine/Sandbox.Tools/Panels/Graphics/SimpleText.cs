namespace Editor.Graphic;

/// <summary>
/// An item that's a line or more of text in the editor's font, as big as the text.
/// </summary>
public class SimpleText : GraphicsItem
{
	string _text;
	Vector2 _size;

	/// <summary>
	/// An item that shows some text.
	/// </summary>
	public SimpleText( string text, GraphicsItem parent = null ) : base( parent )
	{
		Text = text;
	}

	/// <summary>
	/// What it says.
	/// </summary>
	public string Text
	{
		get => _text;
		set
		{
			if ( _text == value ) return;
			_text = value;

			Paint.SetDefaultFont();
			_size = Paint.MeasureText( value );
			PrepareGeometryChange();
		}
	}

	/// <summary>
	/// The size of the text. It can't be another.
	/// </summary>
	public override Vector2 Size
	{
		get => _size;
		set { }
	}

	protected override void OnPaint()
	{
		Paint.SetDefaultFont();
		Paint.SetPen( Theme.Text );
		Paint.DrawText( LocalRect, _text, TextFlag.LeftTop | TextFlag.DontClip );
	}
}
