using Sandbox.UI;

namespace Editor;

/// <summary>
/// A note with an icon beside its first line. The text is like any other, and the color says how much it matters.
/// </summary>
public class WarningBox : Widget
{
	/// <summary>
	/// The color of the icon, with a little of it behind the text.
	/// </summary>
	public Color BackgroundColor
	{
		get;
		set
		{
			field = value;
			Update();
		}
	}

	public Label Label;

	string _icon;
	public string Icon
	{
		get => _icon;
		set
		{
			_icon = value;
			SetProperty( "hasIcon", string.IsNullOrEmpty( _icon ) ? "1" : "0" );
			Layout.Margin = new Margin( Padding + IconSize + Padding, Padding, Padding, Padding );
		}
	}

	private const float Padding = 8;
	private const float IconSize = 16;

	public WarningBox( Widget parent = null ) : this( null, parent ) { }

	public WarningBox( string title, Widget parent = null ) : base( parent )
	{
		Layout = Layout.Column();

		Label = new Label( title, this );
		Label.WordWrap = true;
		Label.Alignment = TextFlag.LeftTop;

		Layout.Add( Label );

		Icon = "warning";
		BackgroundColor = Theme.Yellow;
	}

	protected override void OnPaint()
	{
		base.OnPaint();

		Paint.Antialiasing = true;
		Paint.ClearPen();
		Paint.SetBrush( BackgroundColor.WithAlpha( 0.1f ) );
		Paint.DrawRect( LocalRect, Theme.ControlRadius );

		if ( string.IsNullOrEmpty( _icon ) ) return;

		Paint.SetDefaultFont();
		var line = Paint.MeasureText( "X" ).y;

		Paint.SetPen( BackgroundColor );
		Paint.DrawIcon( new Rect( Padding, Label.Position.y + (line - IconSize) * 0.5f, IconSize, IconSize ), _icon, IconSize );
	}
}

public class InformationBox : WarningBox
{
	public InformationBox( Widget parent = null ) : this( null, parent ) { }

	public InformationBox( string title, Widget parent = null ) : base( title, parent )
	{
		BackgroundColor = Theme.Blue;
		Icon = "info";
	}
}
