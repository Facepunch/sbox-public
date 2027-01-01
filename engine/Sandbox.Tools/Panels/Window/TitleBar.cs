using System;

namespace Editor;

/// <summary>
/// Along the top of a <see cref="Window"/>: its icon, menu, title and buttons. Dragging it moves the window.
/// </summary>
internal class TitleBar : Widget
{
	/// <summary>
	/// How tall it is.
	/// </summary>
	public const int BarHeight = 35;

	/// <summary>
	/// How tall the main window's is, as there's more in it.
	/// </summary>
	const int MainBarHeight = 42;

	const int IconSize = 18;

	readonly Widget _window;
	readonly bool _isMainWindow;
	readonly TitleBarIcon _icon;
	readonly Layout _left;
	readonly Widget _grabber;
	readonly WindowControlButton _minimize;
	readonly WindowControlButton _maximize;
	readonly WindowControlButton _close;

	/// <summary>
	/// The buttons beside the ones that minimize, maximize and close the window.
	/// </summary>
	public TitleBarButtons TitleBarButtons { get; }

	/// <summary>
	/// What's in the middle of the main window's title bar instead of its title.
	/// </summary>
	readonly TitleBarButtons _center;

	/// <summary>
	/// The menu beside the icon. It's made the first time somebody wants it.
	/// </summary>
	public MenuBar MenuBar
	{
		get
		{
			if ( HasMenuBar || !IsValid ) return _menuBar;

			_menuBar = new MenuBar( this ) { DragsWindow = false, ItemsChanged = RefreshVisibility };
			_left.Add( _menuBar );
			return _menuBar;
		}
	}

	MenuBar _menuBar;

	/// <summary>
	/// Somebody wanted the menu.
	/// </summary>
	public bool HasMenuBar => _menuBar is { IsValid: true };

	/// <summary>
	/// The picture on the left.
	/// </summary>
	public Pixmap IconPixmap
	{
		set => _icon.Pixmap = value?.Resize( IconSize );
	}

	/// <summary>
	/// The text in the middle.
	/// </summary>
	public string Title
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			Update();
		}
	}

	public TitleBar( Widget window, bool isMainWindow = false ) : base( window )
	{
		_window = window;
		_isMainWindow = isMainWindow;
		Name = "TitleBar";
		DragsWindow = true;
		HorizontalSizeMode = SizeMode.Flexible;

		Layout = Layout.Row();
		Layout.Alignment = TextFlag.LeftCenter;

		//
		// Left
		//
		_left = Layout.AddRow();

		// macOS draws its traffic lights here, leave room for them
		if ( HasSystemButtons && OperatingSystem.IsMacOS() ) _left.AddSpacingCell( 72 );

		_icon = _left.Add( new TitleBarIcon() );

		//
		// Center
		//
		_grabber = Layout.Add( new Widget { FixedHeight = isMainWindow ? MainBarHeight : BarHeight, HorizontalSizeMode = SizeMode.Flexible, TransparentForMouseEvents = true }, 1 );

		//
		// Right
		//
		var right = Layout.AddRow();
		right.Alignment = TextFlag.RightCenter;

		TitleBarButtons = right.Add( new TitleBarButtons() );
		_minimize = right.Add( new WindowControlButton( WindowControlIcon.Minimize, _window.MakeMinimized ) { DragsWindow = false } );
		_maximize = right.Add( new WindowControlButton( WindowControlIcon.Maximize, ToggleMaximized ) { DragsWindow = false } );
		_close = right.Add( new WindowControlButton( WindowControlIcon.Close, _window.Close ) { DragsWindow = false } );
		_close.HighlightColor = Color.Parse( "#c42b1c" ).Value;

		if ( isMainWindow )
		{
			SetStyles( $"#TitleBar {{ min-height: {MainBarHeight}px; max-height: {MainBarHeight}px; }}" );
			_icon.Room = 44;
			foreach ( var button in new[] { _minimize, _maximize, _close } ) button.FixedSize = new Vector2( 46, MainBarHeight );

			_center = new TitleBarButtons { Parent = this };
			_center.Layout.SizeConstraint = SizeConstraint.SetFixedSize;
		}

		if ( HasSystemButtons ) _icon.Visible = false;
		RefreshButtons();
		RefreshVisibility();
	}

	/// <summary>
	/// On Linux the window manager's title bar is above this one, so all that's left here is the menu. Without one it's
	/// an empty strip, so hide it. The main window's has more in it, and macOS draws its buttons over this row.
	/// </summary>
	void RefreshVisibility()
	{
		if ( _isMainWindow || !HasSystemButtons || !OperatingSystem.IsLinux() ) return;

		Visible = _menuBar is { IsValid: true, HasItems: true };
	}

	/// <summary>
	/// The system draws the window's buttons: macOS its traffic lights, Linux its window manager's title bar. That has the
	/// icon and title too.
	/// </summary>
	bool HasSystemButtons => !_window.DrawsWindowFrame;

	/// <summary>
	/// Whether there's a button to minimize the window.
	/// </summary>
	public bool CanMinimize
	{
		get;
		set
		{
			field = value;
			RefreshButtons();
		}
	} = true;

	/// <summary>
	/// Show the buttons this kind of window has.
	/// </summary>
	public void RefreshButtons()
	{
		var window = _window as Window;
		var sizes = !HasSystemButtons && window?.IsDialog != true;

		_minimize.Visible = sizes && CanMinimize;
		_maximize.Visible = sizes;
		_close.Visible = !HasSystemButtons && window?.CloseButtonVisible != false;
	}

	/// <summary>
	/// The window keeps the system's title bar and buttons, so this row doesn't repeat them.
	/// </summary>
	internal static bool HasSystemTitleBar => OperatingSystem.IsMacOS() || OperatingSystem.IsLinux();

	protected override void OnPaint()
	{
		if ( string.IsNullOrEmpty( Title ) || _center is not null || (HasSystemButtons && OperatingSystem.IsLinux()) )
			return;

		Paint.ClearBrush();
		Paint.SetPen( Theme.TextControl );
		Paint.SetDefaultFont();
		Paint.DrawText( LocalRect, Title, TextFlag.Center );
	}

	private protected void ToggleMaximized()
	{
		if ( !_maximize.Enabled ) return;

		if ( _window.IsMaximized )
			_window.MakeWindowed();
		else
			_window.MakeMaximized();
	}

	public override void Update()
	{
		base.Update();
		if ( _maximize is null ) return;

		_maximize.Icon = _window.IsMaximized ? WindowControlIcon.Restore : WindowControlIcon.Maximize;
		_maximize.Enabled = _window.MinSizeLimit != _window.MaxSizeLimit;
	}

	[Event( "refresh" )]
	[Event( "project.settings.saved" )]
	public void OnHotload()
	{
		if ( _window is not EditorMainWindow ) return;

		TitleBarButtons.Layout.Clear( true );
		EditorEvent.Run( "editor.titlebar.buttons.build", TitleBarButtons );
		EditorEvent.Run( "tools.titlebar.build", TitleBarButtons.Layout );

		_center.Layout.Clear( true );
		EditorEvent.Run( "editor.titlebar.center.build", _center );
		ArrangeCenter();
	}

	protected override void OnResize()
	{
		base.OnResize();
		ArrangeCenter();
	}

	[EditorEvent.Frame]
	void Frame() => ArrangeCenter();

	/// <summary>
	/// It's in the middle of the window, or as near as the menu and buttons let it be.
	/// </summary>
	void ArrangeCenter()
	{
		if ( _center is null ) return;

		var space = _grabber.Position.x + _grabber.Width - _center.Width;
		var x = MathF.Floor( Math.Clamp( (Width - _center.Width) / 2, _grabber.Position.x, MathF.Max( space, _grabber.Position.x ) ) );
		var position = new Vector2( x, MathF.Floor( (Height - _center.Height) / 2 ) );
		if ( _center.Position != position ) _center.Position = position;
	}

	/// <summary>
	/// The window's icon. It takes no room until there is one.
	/// </summary>
	sealed class TitleBarIcon : Widget
	{
		/// <summary>
		/// How wide it is when there's an icon.
		/// </summary>
		public int Room { get; set; } = 32;

		public Pixmap Pixmap
		{
			get;
			set
			{
				field = value;
				FixedSize = value is null ? 0 : new Vector2( Room, 32 );
				Update();
			}
		}

		public TitleBarIcon()
		{
			FixedSize = 0;
			TransparentForMouseEvents = true;
		}

		protected override void OnPaint()
		{
			if ( Pixmap is not null ) Paint.Draw( LocalRect.Contain( IconSize ), Pixmap );
		}
	}
}

/// <summary>
/// A list of title bar buttons, at the top right of a window.
/// </summary>
public class TitleBarButtons : Widget
{
	/// <summary>
	/// An empty list.
	/// </summary>
	public TitleBarButtons()
	{
		DragsWindow = false;
		Layout = Layout.Row();
	}

	/// <summary>
	/// Adds a button to the title bar.
	/// </summary>
	/// <param name="icon"></param>
	/// <param name="onClick"></param>
	/// <returns></returns>
	public Widget AddButton( string icon, Action onClick )
	{
		return Layout.Add( new TitleBarButton( icon, onClick ) );
	}

	/// <summary>
	/// Adds a toggle button to the title bar.
	/// </summary>
	/// <param name="icon"></param>
	/// <param name="onSet"></param>
	/// <param name="initialValue"></param>
	/// <returns></returns>
	public Widget AddToggleButton( string icon, Action<bool> onSet, bool initialValue = false )
	{
		var b = Layout.Add( new TitleBarToggle( icon, onSet ) );
		b.Value = initialValue;

		return b;
	}

	/// <inheritdoc cref="AddToggleButton(string, Action{bool}, bool)"/>
	public Widget AddToggleButton( Pixmap icon, Action<bool> onSet, bool initialValue = false )
	{
		var b = Layout.Add( new TitleBarToggle( icon, onSet ) );
		b.Value = initialValue;

		return b;
	}

	/// <summary>
	/// Adds a custom widget to the title bar.
	/// </summary>
	/// <param name="widget"></param>
	/// <returns></returns>
	public Widget Add( Widget widget )
	{
		return Layout.Add( widget );
	}
}

internal class TitleBarButton : Widget
{
	private Action _onClick;

	public string Icon { get; set; }
	public Color HighlightColor { get; set; } = Theme.Text.WithAlpha( 0.1f );

	public TitleBarButton( string icon, Action onClick = null )
	{
		_onClick = onClick;

		Icon = icon;
		FixedSize = new Vector2( 40, 32 );
	}

	protected override void OnMouseClick( MouseEvent e )
	{
		_onClick?.Invoke();
	}

	protected override void OnPaint()
	{
		Paint.ClearPen();

		if ( Paint.HoverAmount > 0 )
		{
			Paint.SetBrush( HighlightColor.WithAlphaMultiplied( Paint.HoverAmount ) );
			Paint.DrawRect( LocalRect );
		}

		Paint.ClearBrush();
		Paint.SetPen( Theme.Text );

		if ( !Enabled )
			Paint.SetPen( Theme.Text.WithAlpha( 0.5f ) );

		Paint.DrawIcon( LocalRect, Icon, 13.0f );
	}
}

internal class TitleBarToggle : Widget
{
	private Action<bool> _onSet;

	public string Icon { get; set; }
	public Pixmap PixmapIcon { get; set; }
	public Color HighlightColor { get; set; } = Theme.Text.WithAlpha( 0.1f );

	public bool Value { get; set; }

	public TitleBarToggle( string icon, Action<bool> onSet )
	{
		Icon = icon;
		Init( onSet );
	}

	public TitleBarToggle( Pixmap icon, Action<bool> onSet )
	{
		PixmapIcon = icon;
		Init( onSet );
	}

	private void Init( Action<bool> onSet )
	{
		_onSet = onSet;
		FixedSize = new Vector2( 40, 32 );
	}

	protected override void OnMouseClick( MouseEvent e )
	{
		Value = !Value;

		_onSet?.Invoke( Value );
	}

	protected override void OnPaint()
	{
		Paint.ClearPen();

		if ( Paint.HoverAmount > 0 )
		{
			Paint.SetBrush( HighlightColor.WithAlphaMultiplied( Paint.HoverAmount ) );
			Paint.DrawRect( LocalRect );
		}

		Paint.ClearBrush();
		Paint.SetPen( Theme.Text );

		if ( !Enabled )
			Paint.SetPen( Theme.Text.WithAlpha( 0.5f ) );

		if ( PixmapIcon is not null )
		{
			Paint.Draw( LocalRect, PixmapIcon );
		}
		else
		{
			Paint.DrawIcon( LocalRect, Icon, 13.0f );
		}

		if ( Value )
		{
			Paint.ClearPen();
			Paint.SetBrush( Theme.Primary );

			var borderHeight = 2.0f;
			var r = LocalRect;
			r.Top = r.Bottom - borderHeight;

			Paint.DrawRect( r );
		}
	}
}
