using Sandbox.UI;

namespace Editor;

public class ToolSidebarWidget : Widget
{
	public ToolSidebarWidget( Widget parent = null ) : base( parent )
	{
		Layout = Layout.Column();
		Layout.Spacing = 2;
		Layout.Margin = 8;
	}

	protected override void OnPaint()
	{
		base.OnPaint();

		Paint.ClearPen();
		Paint.SetBrushAndPen( Theme.TabBackground );
		Paint.DrawRect( Paint.LocalRect, 0 );
	}

	public void AddTitle( string title, string icon = "people" ) => AddTitleWidget( title, icon );

	internal SidebarTitle AddTitleWidget( string title, string icon )
	{
		var widget = Layout.Add( new SidebarTitle { Title = title, Icon = icon } );
		Layout.AddSpacingCell( 4 );
		return widget;
	}

	/// <summary>
	/// Add a row with a name at the left and something to choose with beside it.
	/// </summary>
	internal T AddLabeled<T>( string name, T widget ) where T : Widget
	{
		var row = Layout.AddRow();
		row.Add( new Label( name ) { FixedWidth = 64 } );
		return row.Add( widget, 1 );
	}

	public Layout AddGroup( string title, SizeMode sizeMode = SizeMode.CanShrink, bool collapsible = false )
	{
		var group = CreateGroupWidget( title, sizeMode, collapsible );
		Layout.Add( group );
		return group.ContentLayout;
	}

	/// <summary>
	/// Creates a group widget parented to the given widget without adding it to this sidebar's layout.
	/// Use this to build groups that belong to a separately-controlled container.
	/// </summary>
	internal static SidebarGroupWidget CreateGroupWidget( string title, SizeMode sizeMode = SizeMode.CanShrink, bool collapsible = false )
	{
		var group = new SidebarGroupWidget();
		group.Title = title;
		group.VerticalSizeMode = sizeMode;
		group.Collapsible = collapsible;
		group.RestoreState();
		return group;
	}

	protected static string ShortcutTip( string label, string shortcut )
	{
		if ( string.IsNullOrEmpty( shortcut ) ) return label;

		var keys = EditorShortcuts.GetDisplayKeys( shortcut );
		return string.IsNullOrEmpty( keys ) ? label : $"{label} [{keys}]";
	}

	public IconButton CreateButton( string text, string icon, string keybind, Action clicked, bool enabled, Layout addToLayout = null, bool active = false )
	{
		var btn = new SidebarButton( icon, clicked, this )
		{
			Enabled = enabled,
			ToolTip = ShortcutTip( text, keybind ),
			IconSize = 20,
			FixedSize = 28,
		};

		if ( active )
		{
			btn.IsActive = true;
		}

		addToLayout?.Add( btn );

		return btn;
	}

	public Widget CreateSmallButton( string text, string icon, string keybind, Action clicked, bool enabled, Layout addToLayout = null )
	{
		var btn = new SidebarButton( icon, clicked, this )
		{
			Enabled = enabled,
			ToolTip = ShortcutTip( text, keybind ),
			FixedSize = Theme.RowHeight,
		};

		addToLayout?.Add( btn );

		return btn;
	}

	/// <summary>
	/// Add a collapsible "Shortcuts" section listing the given shortcut identifiers.
	/// </summary>
	public void AddShortcuts( params string[] identifiers )
	{
		AddShortcuts( identifiers
			.Select( id => EditorShortcuts.Entries.FirstOrDefault( e => e.Identifier == id ) )
			.Where( e => e is not null )
			.Select( e => (e.Name, e.DisplayKeys) )
			.ToArray() );
	}

	/// <summary>
	/// Add a collapsible "Shortcuts" section with manual name/key pairs for shortcuts
	/// that don't have a [Shortcut] attribute (e.g. "Lasso", "Alt + Click").
	/// </summary>
	public void AddShortcuts( params (string Name, string Keys)[] shortcuts )
	{
		if ( shortcuts.Length == 0 ) return;

		var group = AddGroup( "Shortcuts", collapsible: true );
		for ( var i = 0; i < shortcuts.Length; i++ )
			group.Add( new ShortcutRow( shortcuts[i].Name, shortcuts[i].Keys ) );
	}
}

/// <summary>
/// The name of what the sidebar's for, at its top.
/// </summary>
internal sealed class SidebarTitle : Widget
{
	public string Title
	{
		get;
		set
		{
			field = value;
			Update();
		}
	}

	public string Icon
	{
		get;
		set
		{
			field = value;
			Update();
		}
	}

	public SidebarTitle() : base( null )
	{
		FixedHeight = 24;
	}

	protected override void OnPaint()
	{
		var rect = LocalRect;

		if ( !string.IsNullOrEmpty( Icon ) )
		{
			Paint.SetPen( Theme.TextLight );
			Paint.DrawIcon( rect with { Width = 18 }, Icon, 18 );
			rect.Left += 24;
		}

		Paint.SetPen( Theme.Text );
		Paint.SetHeadingFont( 13, 500, sizeInPixels: true );
		Paint.DrawText( rect, Title ?? "", TextFlag.LeftCenter | TextFlag.SingleLine );
	}
}

/// <summary>
/// One of the small square buttons in a sidebar. It has a box only while it can be used, so a row of ones that can't is quiet.
/// </summary>
internal sealed class SidebarButton( string icon, Action onClick = null, Widget parent = null ) : IconButton( icon, onClick, parent )
{
	protected override void OnPaint()
	{
		if ( Enabled )
		{
			base.OnPaint();
			return;
		}

		Paint.Antialiasing = true;
		Paint.SetPen( Foreground.WithAlphaMultiplied( 0.3f ) );
		Paint.DrawIcon( LocalRect, Icon, IconSize, TextFlag.Center );
	}
}

/// <summary>
/// A button that finishes what a tool's doing. Only its symbol has a colour.
/// </summary>
internal sealed class ToolActionButton( string title, string icon, Color? color = null ) : Button( title, icon )
{
	protected override void OnPaint()
	{
		Theme.DrawButtonBox( LocalRect, Theme.ButtonBackground, Enabled );

		Paint.SetDefaultFont();
		const float iconSize = 16;
		const float gap = 6;
		var width = Paint.MeasureText( Text ).x + iconSize + gap;
		var rect = LocalRect with { Left = MathF.Round( LocalRect.Center.x - width / 2 ) };

		var text = Enabled ? Color.Lerp( Theme.Text, Color.White, Paint.HoverAmount ) : Theme.TextDisabled;
		Paint.SetPen( Enabled ? color ?? Theme.TextLight : Theme.TextDisabled );
		Paint.DrawIcon( rect with { Width = iconSize }, Icon, iconSize );

		Paint.SetPen( text );
		Paint.DrawText( rect with { Left = rect.Left + iconSize + gap }, Text, TextFlag.LeftCenter | TextFlag.SingleLine | TextFlag.DontClip );
	}
}

/// <summary>
/// A single shortcut row: name on the left, keys on the right.
/// </summary>
file class ShortcutRow : Widget
{
	readonly string _name;
	readonly string _keys;

	public ShortcutRow( string name, string keys )
	{
		_name = name;
		_keys = keys;
		FixedHeight = 18;
	}

	protected override void OnPaint()
	{
		Paint.SetDefaultFont();

		Paint.SetPen( Theme.TextLight );
		Paint.DrawText( LocalRect, _name, TextFlag.LeftCenter );
		Paint.SetPen( Theme.TextLight.WithAlphaMultiplied( 0.6f ) );
		Paint.DrawText( LocalRect, _keys, TextFlag.RightCenter );
	}
}

/// <summary>
/// A section of a sidebar: its name with a line after it, and what's in it under that.
/// </summary>
internal class SidebarGroupWidget : Widget
{
	const float HeaderHeight = 24;

	public readonly Layout ContentLayout;

	public string Title { get; set; }
	public bool Collapsible { get; set; }

	readonly Widget _contentWidget;
	bool _collapsed;
	bool _titleHovered;

	bool Collapsed
	{
		get => _collapsed;
		set
		{
			_collapsed = value;
			UpdateContent();
			if ( Collapsible ) EditorCookie.Set( $"SidebarGroup.{Title}", value );
		}
	}

	public SidebarGroupWidget( Widget parent = null ) : base( parent )
	{
		Layout = Layout.Column();

		_contentWidget = new Widget( this );
		_contentWidget.Layout = Layout.Column();
		_contentWidget.Layout.Spacing = 4;
		Layout.Add( _contentWidget );

		ContentLayout = _contentWidget.Layout;

		HorizontalSizeMode = SizeMode.Expand | SizeMode.CanGrow;
		VerticalSizeMode = SizeMode.CanShrink;
		MouseTracking = true;

		UpdateContent();
	}

	public void RestoreState()
	{
		if ( !Collapsible ) return;
		_collapsed = EditorCookie.Get( $"SidebarGroup.{Title}", false );
		UpdateContent();
	}

	void UpdateContent()
	{
		_contentWidget.Visible = !_collapsed;
		Layout.Margin = new Margin( 0, HeaderHeight, 0, _collapsed ? 0 : 8 );
		Update();
	}

	protected override Vector2 SizeHint()
	{
		return 0;
	}

	protected override void OnMouseMove( MouseEvent e ) => SetTitleHovered( Collapsible && e.LocalPosition.y < HeaderHeight );

	protected override void OnMouseLeave() => SetTitleHovered( false );

	void SetTitleHovered( bool hovered )
	{
		if ( _titleHovered == hovered ) return;

		_titleHovered = hovered;
		Cursor = hovered ? CursorShape.Finger : CursorShape.Arrow;
		Update();
	}

	protected override void OnMouseClick( MouseEvent e )
	{
		if ( !Collapsible ) return;
		if ( e.LocalPosition.y > HeaderHeight ) return;

		Collapsed = !Collapsed;
		e.Accepted = true;
	}

	protected override void OnPaint()
	{
		var rect = LocalRect with { Height = HeaderHeight };

		Paint.SetDefaultFont( 8, 500 );
		Paint.SetPen( _titleHovered ? Theme.Text : Theme.TextLight );
		var title = Paint.DrawText( rect, Title ?? "", TextFlag.LeftCenter | TextFlag.SingleLine );

		if ( Collapsible )
		{
			Paint.DrawIcon( rect with { Left = rect.Right - 16 }, _collapsed ? "chevron_left" : "expand_more", 14 );
			rect.Right -= 20;
		}

		Paint.Antialiasing = false;
		Paint.ClearPen();
		Paint.SetBrush( Color.White.WithAlpha( 0.08f ) );
		Paint.DrawRect( new Rect( title.Right + 8, MathF.Floor( rect.Center.y ), MathF.Max( 0, rect.Right - title.Right - 8 ), 1 ) );
	}
}
