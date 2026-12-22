using System;

namespace Editor;

/// <summary>
/// A simple button widget.
/// </summary>
public partial class Button : Widget
{
	const int IconSize = 16;
	const int IconSpacing = 4;

	readonly ButtonPress _press;

	/// <inheritdoc cref="OnClicked"/>
	public Action Clicked;

	/// <inheritdoc cref="OnPressed"/>
	public Action Pressed;

	/// <inheritdoc cref="OnReleased"/>
	public Action Released;

	/// <inheritdoc cref="OnToggled"/>
	public Action Toggled;

	/// <summary>
	/// Text on the button.
	/// </summary>
	public string Text
	{
		get;
		set
		{
			value ??= "";
			if ( field == value ) return;
			field = value;
			Update();
			UpdateGeometry();
		}
	} = "";

	/// <summary>
	/// The tint of the button color
	/// </summary>
	public Color Tint
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			Update();
		}
	} = Theme.ButtonBackground;

	/// <summary>
	/// Whether this button is checked. See <see cref="IsToggle"/>.
	/// </summary>
	public bool IsChecked
	{
		get;
		set
		{
			if ( !IsToggle || field == value ) return;
			field = value;
			RefreshStyle();
			OnToggled();
		}
	}

	/// <summary>
	/// Whether this button can be toggled on or off. See <see cref="IsChecked"/>.
	/// </summary>
	public bool IsToggle
	{
		get;
		set
		{
			if ( field == value ) return;
			if ( !value ) IsChecked = false;
			field = value;
			RefreshStyle();
		}
	}

	public Button( Widget parent = null ) : base( parent )
	{
		_press = new ButtonPress( this )
		{
			Pressed = OnPressed,
			Released = OnReleased,
			Toggle = () => IsChecked = !IsChecked,
			Clicked = OnClicked
		};

		SetSizeMode( SizeMode.CanGrow, 0 );
		FocusMode = FocusMode.TabOrClick;
		Cursor = CursorShape.Finger;
	}

	public Button( string title, Widget parent = null ) : this( parent )
	{
		if ( title != null )
			Text = title;
	}

	public Button( string title, string icon, Widget parent = null ) : this( title, parent )
	{
		if ( icon != null )
			Icon = icon;
	}

	/// <summary>
	/// Called when the button was let go of with the mouse still over it.
	/// </summary>
	protected virtual void OnClicked()
	{
		Clicked?.Invoke();
	}

	/// <summary>
	/// Called when the button goes down.
	/// </summary>
	protected virtual void OnPressed()
	{
		Pressed?.Invoke();
	}

	/// <summary>
	/// Called when the button comes back up.
	/// </summary>
	protected virtual void OnReleased()
	{
		Released?.Invoke();
	}

	/// <summary>
	/// Called when <see cref="IsChecked"/> changed.
	/// </summary>
	protected virtual void OnToggled()
	{
		Toggled?.Invoke();
	}

	Pixmap _pixmap;

	/// <summary>
	/// Sets an icon for the button via a filepath.
	/// </summary>
	public string Icon
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			_pixmap = null;
			Update();
			UpdateGeometry();
		}
	}

	/// <summary>
	/// Sets an icon for the button via a raw image.
	/// </summary>
	public void SetIcon( Pixmap pixmap )
	{
		_pixmap = pixmap;
		Update();
		UpdateGeometry();
	}

	/// <summary>
	/// The icon as an image, or null if there isn't one.
	/// </summary>
	public Pixmap GetIcon()
	{
		if ( _pixmap is not null || string.IsNullOrWhiteSpace( Icon ) ) return _pixmap;

		var pixmap = new Pixmap( IconSize, IconSize );
		pixmap.Clear( Color.Transparent );
		using ( Paint.ToPixmap( pixmap ) )
		{
			Paint.SetPen( Theme.TextButton );
			Paint.DrawIcon( new Rect( 0, pixmap.Size ), Icon, IconSize );
		}

		return pixmap;
	}

	internal override StyleState StyleState => base.StyleState | (IsToggle ? IsChecked ? StyleState.Checked : StyleState.Unchecked : 0);

	private protected override LayoutSize BaseSizeHint()
	{
		var style = ComputedStyle;
		var font = TextFont.Of( style );
		var hasIcon = _pixmap is not null || !string.IsNullOrWhiteSpace( Icon );

		// With nothing on it, it's as big as if there was something
		var text = Text.Length > 0 ? Text : hasIcon ? "" : "XXXX";
		var size = new LayoutSize( font.WidthOf( text ), text.Length > 0 ? font.LineHeight : 0 );
		if ( hasIcon ) size = new LayoutSize( size.Width + IconSize + IconSpacing, Math.Max( size.Height, IconSize ) );

		if ( style.BoxSize != default || style.HasPadding || style.HasMargin ) return size + (LayoutSize)style.BoxSize;

		size += new LayoutSize( 10, 10 );
		return size.AtLeast( new LayoutSize( Text.Length > 0 ? 75 : 0, 23 ) );
	}

	private protected override LayoutSize BaseMinimumSizeHint() => BaseSizeHint();
	private protected override void OnStyleChanged() => UpdateGeometry();

	private protected override bool PressBase( in PointerState pointer, MouseButtons button, Vector2 position ) => _press.MousePress( button, position );
	private protected override bool ReleaseBase( in PointerState pointer, MouseButtons button, Vector2 position ) => _press.MouseRelease( button );
	private protected override void MoveBase( in PointerState pointer, Vector2 position ) => _press.MouseMove( pointer.Buttons, position );
	private protected override bool KeyBase( in KeyPress press, bool down ) => down ? _press.KeyPress( press ) : _press.KeyRelease( press );

	/// <summary>
	/// It has a line around it, as somebody got to it with the keyboard.
	/// </summary>
	internal bool ShowsFocus { get; private set; }

	private protected override void FocusBase( bool focused, FocusChangeReason reason )
	{
		if ( !focused && reason != FocusChangeReason.Popup ) _press.Cancel();

		// Somebody who clicked it knows where they are
		ShowsFocus = focused && reason is (FocusChangeReason.Tab or FocusChangeReason.Backtab or FocusChangeReason.Shortcut);
	}

	protected override void OnPaint()
	{
		var enabled = Enabled && !ReadOnly;
		var tint = IsToggle && IsChecked ? Theme.Active : Tint;
		Theme.DrawButtonBox( LocalRect, tint, enabled );

		if ( ShowsFocus && IsFocused && enabled )
		{
			Paint.ClearBrush();
			Paint.SetPen( Theme.Focus, 1 );
			Paint.DrawRect( LocalRect.Shrink( 0.5f ), Theme.ControlRadius );
		}

		Paint.SetDefaultFont();

		var textSize = Paint.MeasureText( Text );
		float iconSize = 16;
		float spacing = 4;

		float totalWidth = textSize.x;
		if ( !string.IsNullOrWhiteSpace( Icon ) )
		{
			totalWidth += iconSize + spacing;
		}

		float startX = LocalRect.Center.x - (totalWidth / 2);
		float centerY = LocalRect.Center.y;

		var color = Theme.TextOn( tint, enabled );
		Paint.SetPen( Tint.a > 0 ? color : color.WithAlphaMultiplied( 0.7f + 0.3f * Paint.HoverAmount ) );

		if ( !string.IsNullOrWhiteSpace( Icon ) )
		{
			var iconRect = new Rect( startX, centerY - iconSize / 2, iconSize, iconSize );
			Paint.DrawIcon( iconRect, Icon, iconSize );
			startX += iconSize + spacing;
		}

		var textRect = new Rect( startX, LocalRect.Top, textSize.x, LocalRect.Height );
		Paint.DrawText( textRect, Text, TextFlag.Center );
	}

	/// <summary>
	/// A visually distinct button.
	/// </summary>
	public class Primary : Button
	{
		public Primary( string title, Widget parent = null ) : this( title, null, parent )
		{

		}

		public Primary( string title, string icon, Widget parent = null ) : base( title, icon, parent )
		{
			Tint = Theme.Primary;
		}
	}

	/// <summary>
	/// A button with no background.
	/// </summary>
	public class Clear : Button
	{
		public Clear( string title, Widget parent = null ) : this( title, null, parent )
		{

		}

		public Clear( string title, string icon, Widget parent = null ) : base( title, icon, parent )
		{
			Tint = Color.Transparent;
		}
	}

	/// <summary>
	/// A button for something that can't be taken back.
	/// </summary>
	public class Danger : Button
	{
		public Danger( string title, Widget parent = null ) : this( title, null, parent )
		{

		}

		public Danger( string title, string icon, Widget parent = null ) : base( title, icon, parent )
		{
			Tint = Theme.Red;
		}
	}
}
