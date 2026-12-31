using System;

namespace Editor;

public partial class BaseWindow : Widget
{
	/// <summary>
	/// Position the window at the centre of the screen (or main editor window if one is present) by default.
	/// </summary>
	public bool StartCentered { get; set; } = true;

	public Action OnWindowClosed { get; set; }

	public override void SetWindowIcon( string name )
	{
		var icon = new Pixmap( 128, 128 );
		icon.Clear( Color.Transparent );


		using ( Paint.ToPixmap( icon ) )
		{
			var r = new Rect( 0, 0, 128, 128 );

			Paint.ClearPen();
			Paint.SetBrush( Theme.HeaderBackground );
			Paint.DrawRect( r, 16 );

			Paint.SetPen( Theme.Text );
			Paint.DrawIcon( r, name, 120 );
		}

		base.SetWindowIcon( icon );
	}

	public BaseWindow() : base( null, true )
	{
		IsWindow = true;
		DeleteOnClose = true;
	}

	protected override void OnClosed()
	{
		OnWindowClosed?.Invoke();
	}

	protected override void OnPaint()
	{
		Paint.ClearPen();
		Paint.SetBrush( Theme.WidgetBackground );
		Paint.DrawRect( LocalRect );
	}

	public override void Show()
	{
		if ( StartCentered )
		{
			CenterWindow();
		}

		base.Show();
	}
}
