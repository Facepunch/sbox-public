using System;

namespace Editor;

/// <summary>
/// Says when the editor isn't connected to the backend, in its status bar. It isn't there otherwise.
/// </summary>
internal sealed class OfflineStatus : Widget
{
	const int IconSize = 14;
	const string Text = "Offline";

	public OfflineStatus( Widget parent ) : base( parent )
	{
		FixedHeight = Theme.ControlHeight;
		ToolTip = "Not connected to s&box";
	}

	protected override Vector2 SizeHint()
	{
		Paint.SetDefaultFont();
		return new Vector2( MathF.Ceiling( Paint.MeasureText( Text ).x ) + IconSize + 22, Theme.ControlHeight );
	}

	[EditorEvent.Frame]
	void Frame()
	{
		if ( Hidden == Global.IsApiConnected ) return;
		Visible = !Global.IsApiConnected;
	}

	protected override void OnPaint()
	{
		var rect = LocalRect.Shrink( 8, 0 );
		Paint.SetPen( Theme.Yellow );
		Paint.DrawIcon( rect with { Width = IconSize }, "cloud_off", IconSize );

		rect.Left += IconSize + 6;
		Paint.SetPen( Theme.TextControl );
		Paint.SetDefaultFont();
		Paint.DrawText( rect, Text, TextFlag.LeftCenter | TextFlag.SingleLine );
	}
}
