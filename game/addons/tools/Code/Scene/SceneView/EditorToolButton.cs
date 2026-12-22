namespace Editor;

/// <summary>
/// A button for a toolbar: an icon, some text beside it if there is any, and an arrow if it opens a menu.
/// </summary>
internal class EditorToolButton : Widget
{
	const float Spare = 6;
	const float AfterIcon = 5;
	const float ArrowSize = 14;

	public Action Action { get; set; }
	public Func<bool> IsActive { get; set; }

	public Func<string> GetIcon { get; set; }

	/// <summary>
	/// What it says beside the icon, if anything. The button is as wide as this needs.
	/// </summary>
	public Func<string> GetText { get; set; }

	/// <summary>
	/// Checked every frame, for buttons that can't always be used.
	/// </summary>
	public Func<bool> GetEnabled { get; set; }

	/// <summary>
	/// It opens a menu, so it has an arrow.
	/// </summary>
	public bool HasMenu { get; init; }

	public float IconSize { get; init; } = 16;

	public new bool Enabled
	{
		get => base.Enabled;
		set
		{
			base.Enabled = value;
			Cursor = value ? CursorShape.Finger : CursorShape.Arrow;
		}
	}

	public Color Color { get; set; } = Theme.TextControl;

	string _text;

	public EditorToolButton()
	{
		Cursor = CursorShape.Finger;
		MinimumWidth = Theme.RowHeight;
	}

	protected override Vector2 SizeHint()
	{
		var icon = GetIcon is not null;
		var text = GetText?.Invoke();
		if ( text is null ) return new Vector2( icon && HasMenu ? Theme.ControlHeight + ArrowSize : Theme.ControlHeight, Theme.ControlHeight );

		Paint.SetDefaultFont();
		var width = MathF.Ceiling( Paint.MeasureText( text ).x ) + Spare * 2;
		if ( icon ) width += IconSize + AfterIcon;
		if ( HasMenu ) width += ArrowSize;
		return new Vector2( width, Theme.ControlHeight );
	}

	protected override void OnDoubleClick( MouseEvent e )
	{
		//	e.Accepted = false;
	}

	protected override void OnMousePress( MouseEvent e )
	{
		if ( !Enabled )
			return;

		if ( e.LeftMouseButton )
		{
			Action?.Invoke();
			e.Accepted = true;
		}
	}

	protected override void OnPaint()
	{
		Paint.Antialiasing = true;
		Paint.TextAntialiasing = true;

		bool active = IsActive?.Invoke() ?? false;
		Color pen;

		if ( active )
		{
			Theme.DrawButtonBox( LocalRect, Theme.Active, Enabled );
			pen = Theme.TextSelected;
		}
		else
		{
			Theme.DrawHover( LocalRect );
			pen = Color.Lerp( Color, Color.White, Paint.HoverAmount * 0.6f );
		}

		if ( !Enabled )
		{
			pen = Color.Darken( 0.2f ).WithAlpha( 0.35f );
		}

		var icon = GetIcon?.Invoke();
		var text = GetText?.Invoke();
		var rect = LocalRect;

		if ( HasMenu )
		{
			Paint.SetPen( pen.WithAlphaMultiplied( 0.7f ) );
			Paint.DrawIcon( new Rect( rect.Right - ArrowSize - 3, 0, ArrowSize, Height ), "arrow_drop_down", ArrowSize );
			rect.Right -= ArrowSize;
		}

		Paint.SetPen( pen );

		if ( text is null )
		{
			Paint.DrawIcon( rect, icon, IconSize, TextFlag.Center );
			return;
		}

		rect.Left += Spare;

		if ( icon is not null )
		{
			Paint.DrawIcon( rect with { Width = IconSize }, icon, IconSize );
			rect.Left += IconSize + AfterIcon;
		}

		Paint.SetPen( active ? pen : Enabled ? Color.Lerp( Theme.TextControl, Color.White, Paint.HoverAmount * 0.6f ) : pen );
		Paint.SetDefaultFont();
		Paint.DrawText( rect, text, TextFlag.LeftCenter | TextFlag.SingleLine | TextFlag.DontClip );
	}

	[EditorEvent.Frame]
	public void UpdateState()
	{
		if ( GetEnabled is not null )
		{
			var enabled = GetEnabled();
			if ( enabled != Enabled ) Enabled = enabled;
		}

		var text = GetText?.Invoke();
		if ( text != _text )
		{
			_text = text;
			UpdateGeometry();
		}

		SetContentHash( HashCode.Combine( IsActive?.Invoke() ?? false, Color, Enabled, text ), 0.1f );
	}
}
