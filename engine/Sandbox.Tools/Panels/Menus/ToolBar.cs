using System;

namespace Editor;

public enum ToolButtonStyle
{
	IconOnly,
	TextOnly,
	TextBesideIcon,
	TextUnderIcon,
	Default
}

/// <summary>
/// A row of buttons and other widgets. <see cref="Window.AddToolBar"/> puts it along an edge of a window.
/// </summary>
public class ToolBar : Widget
{
	const int Spacing = 1;
	const int DefaultIconSize = 24;

	readonly Layout _row;
	readonly List<Widget> _parts = [];

	public ToolBar( Widget parent, string name = null ) : base( false )
	{
		Create( parent );

		// Everything's at the start, unless there's something that wants the rest
		var layout = (BoxLayout)Layout.Row();
		Layout = layout;
		_row = layout.AddRow();
		_row.Spacing = Spacing;
		layout.AddStretchCell();

		if ( name is not null )
		{
			Name = name;
			Title = name;
		}
	}

	public string Title
	{
		get => this.WindowTitle;
		set => WindowTitle = value;
	}

	/// <summary>
	/// Whether it can be dragged to another edge of its window. It stays where it's put, so this makes no difference.
	/// </summary>
	public bool Movable { get; set; } = true;

	/// <summary>
	/// Whether it can be dragged out of its window. It stays where it's put, so this makes no difference.
	/// </summary>
	public bool Floatable { get; set; } = true;

	public Option AddOption( string text, string icon = null, Action action = null )
	{
		return AddOption( new Option( this, text, icon, action ) );
	}

	public Option AddOption( Option option )
	{
		option.SetParent( this );
		AddPart( new ToolBarButton( this, option ) );

		return option;
	}

	/// <summary>
	/// Remove everything. The widgets in it are destroyed.
	/// </summary>
	public void Clear()
	{
		foreach ( var part in _parts )
		{
			if ( part is ToolBarButton button && button.Option.IsOwnedBy( this ) ) button.Option.Destroy();
			if ( part.IsValid ) part.Destroy();
		}

		_parts.Clear();
		ShareSpace();
	}

	public Option AddSeparator()
	{
		var separator = new Option( this ) { IsSeparator = true };
		AddPart( new ToolBarButton( this, separator ) );
		return separator;
	}

	public T AddWidget<T>( T widget ) where T : Widget
	{
		AddPart( widget );
		return widget;
	}

	void AddPart( Widget widget )
	{
		_parts.Add( widget );
		_row.Add( widget );
		ShareSpace();
	}

	/// <summary>
	/// If something in it wants all the room it can get, there's no empty space at the end.
	/// </summary>
	void ShareSpace() => ((BoxLayout)Layout).SetCellStretch( _row, _parts.Any( x => x.IsValid && WantsSpace( x ) ) ? 1 : 0 );

	static bool WantsSpace( Widget widget ) => (widget.HorizontalSizeMode & SizeMode.Expand) != 0 || widget.Layout is { ExpandsX: true };

	private protected override void OnStyleChanged()
	{
		if ( Layout is null ) return;

		var style = ComputedStyle;
		var start = style.ContentRect( default ).Position;
		var size = style.BoxSize;
		Layout.Margin = new Sandbox.UI.Margin( start.x, start.y, size.x - start.x, size.y - start.y );
	}

	/// <summary>
	/// How big the icons on its buttons are.
	/// </summary>
	internal Vector2 IconSize { get; private set; } = DefaultIconSize;

	public void SetIconSize( Vector2 size )
	{
		if ( IconSize == size )
			return;

		IconSize = size;
		RefreshButtons();
	}

	public ToolButtonStyle ButtonStyle
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			RefreshButtons();
		}
	} = ToolButtonStyle.IconOnly;

	void RefreshButtons()
	{
		foreach ( var part in _parts )
		{
			if ( part is not ToolBarButton button ) continue;
			button.UpdateGeometry();
			button.Update();
		}
	}
}

/// <summary>
/// An option on a <see cref="ToolBar"/>, or the line between two.
/// </summary>
internal sealed class ToolBarButton : Widget
{
	const int TextGap = 4;

	readonly ToolBar _bar;

	public Option Option { get; }

	public ToolBarButton( ToolBar bar, Option option ) : base( bar )
	{
		_bar = bar;
		Option = option;

		SetSizeMode( SizeMode.CanShrink, SizeMode.Default );

		option.Changed += OnOptionChanged;
		OnOptionChanged( option );
	}

	internal override void OnDestroying()
	{
		base.OnDestroying();
		Option.Changed -= OnOptionChanged;
	}

	void OnOptionChanged( Option option )
	{
		if ( !option.IsValid )
		{
			Destroy();
			return;
		}

		Enabled = option.Enabled;
		StatusTip = option.StatusTip;
		RefreshStyleState();
		UpdateGeometry();
		Update();
	}

	internal override StyleState StyleState => base.StyleState | (Option is { Checked: true } ? StyleState.Checked : StyleState.Unchecked);

	public override string ToolTip
	{
		get => Option is null || Option.IsSeparator ? "" : Option.DescribeWithKeys( string.IsNullOrEmpty( Option.ToolTip ) ? Option.IconText : Option.ToolTip );
		set { }
	}

	bool ShowsIcon => Option.HasIcon && _bar.ButtonStyle != ToolButtonStyle.TextOnly;
	bool ShowsText => !Option.HasIcon || _bar.ButtonStyle is ToolButtonStyle.TextOnly or ToolButtonStyle.TextBesideIcon or ToolButtonStyle.TextUnderIcon;

	// The line between buttons is the bar's to style
	WidgetStyle SeparatorStyle => _bar.PartStyle( "separator", StyleState.Horizontal );

	Vector2 TextSize()
	{
		OptionPainter.SetFont( ComputedStyle );
		return Paint.MeasureText( Option.IconText );
	}

	private protected override LayoutSize BaseSizeHint()
	{
		if ( Option.IsSeparator )
		{
			var line = SeparatorStyle;
			return new( LayoutSize.ToUnit( (line.Width ?? 1) + line.BoxSize.x ), 0 );
		}

		var size = Vector2.Zero;
		if ( ShowsIcon ) size = _bar.IconSize;

		if ( ShowsText )
		{
			var text = TextSize();

			if ( !ShowsIcon ) size = text + new Vector2( TextGap * 2, 0 );
			else if ( _bar.ButtonStyle == ToolButtonStyle.TextUnderIcon ) size = new Vector2( MathF.Max( size.x, text.x + TextGap * 2 ), size.y + text.y );
			else size = new Vector2( size.x + TextGap * 2 + text.x, MathF.Max( size.y, text.y ) );
		}

		return (LayoutSize)(size + ComputedStyle.BoxSize);
	}

	private protected override LayoutSize BaseMinimumSizeHint() => BaseSizeHint();

	protected override void OnMousePress( MouseEvent e )
	{
		base.OnMousePress( e );
		if ( !e.LeftMouseButton || Option.IsSeparator ) return;

		e.Accepted = true;
		RefreshStyleState();
	}

	protected override void OnMouseReleased( MouseEvent e )
	{
		if ( !e.LeftMouseButton || Option.IsSeparator )
		{
			base.OnMouseReleased( e );
			return;
		}

		e.Accepted = true;
		RefreshStyleState();
		if ( LocalRect.IsInside( e.LocalPosition ) && Option.Enabled ) Option.Trigger();
	}

	private protected override void PaintBase()
	{
		if ( Option.IsSeparator )
		{
			Paint.DrawBox( LocalRect, SeparatorStyle );
			return;
		}

		var style = ComputedStyle;
		var content = style.ContentRect( LocalRect );
		var active = IsUnderMouse || Option.Checked;

		var icon = content;
		var text = content;

		if ( ShowsIcon && ShowsText )
		{
			if ( _bar.ButtonStyle == ToolButtonStyle.TextUnderIcon )
			{
				icon.Height = _bar.IconSize.y;
				text.Top = icon.Bottom;
			}
			else
			{
				icon.Width = _bar.IconSize.x;
				text.Left = icon.Right + TextGap;
			}
		}

		if ( ShowsIcon ) OptionPainter.DrawIcon( Option, icon.Align( _bar.IconSize, TextFlag.Center ), active );
		if ( !ShowsText ) return;

		Paint.SetPen( Option.Enabled ? style.Color ?? _bar.ComputedStyle.Color ?? Theme.TextLight : Theme.TextDisabled );
		OptionPainter.SetFont( style );
		Paint.DrawText( text, Option.IconText, (_bar.ButtonStyle == ToolButtonStyle.TextBesideIcon && ShowsIcon ? TextFlag.LeftCenter : TextFlag.Center) | TextFlag.SingleLine );
	}
}
