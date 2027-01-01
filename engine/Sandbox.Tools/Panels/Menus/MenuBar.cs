using System;

namespace Editor;

/// <summary>
/// A row of menus, along the top of a window.
/// </summary>
public partial class MenuBar : Widget
{
	const int SeparatorWidth = 8;

	readonly OptionList _items;

	// Where each item is. The ones there's no room for are in a menu after the rest.
	readonly List<Rect> _rects = [];
	readonly Option _more;
	Rect _moreRect;

	bool _arranged;
	Option _hovered;
	Option _open;

	List<Menu> Menus = new();

	/// <summary>
	/// Whether there's anything on the bar.
	/// </summary>
	internal bool HasItems => _items.Count > 0;

	/// <summary>
	/// Something was added to the bar, taken off it or changed.
	/// </summary>
	internal Action ItemsChanged { get; set; }

	public MenuBar( Widget parent ) : base( false )
	{
		_items = new OptionList( OnItemsChanged );

		Create( parent );
		MouseTracking = true;

		_more = new Option( this, "»" ) { Submenu = new Menu( this ) { DeleteOnClose = false } };
	}

	internal override void OnDestroying()
	{
		base.OnDestroying();
		_items.Clear();
	}

	public Option AddOption( string path, string icon = null, Action action = null, string shortcut = null )
	{
		var menu = GetPathTo( path );
		if ( menu is not { Count: > 0 } ) return null;

		var parts = path.Split( '/', StringSplitOptions.RemoveEmptyEntries );
		return menu.Last().AddOption( parts.Last(), icon, action, shortcut );
	}

	public void AddOption( string path, Option option )
	{
		if ( option == null ) return;

		var menu = GetPathTo( path );
		if ( menu is not { Count: > 0 } ) return;

		var parts = path.Split( '/', StringSplitOptions.RemoveEmptyEntries );
		option.Text = parts.Last();
		menu.Last().AddOption( option );
	}

	public void RemovePath( string path )
	{
		var menus = GetPathTo( path );
		if ( menus is not { Count: > 0 } ) return;

		var parts = path.Split( '/', StringSplitOptions.RemoveEmptyEntries );

		menus.Last().RemoveOption( parts.Last() );
		menus.Reverse();

		foreach ( var menu in menus )
		{
			if ( menu.HasOptions ) break;
			if ( menu.HasMenus ) break;

			menu.Destroy();
		}
	}

	public List<Menu> GetPathTo( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return null;

		var list = new List<Menu>();
		var parts = Menu.GetSplitPath( path );
		if ( parts.Length == 1 ) return null;

		var menu = FindOrCreateMenu( parts[0].Name );
		if ( menu == null ) return null;

		menu.Icon = parts[0].Icon;

		list.Add( menu );

		if ( parts.Length <= 2 ) return list;

		menu.GetPathTo( parts[1..], list );
		return list;
	}

	public Menu FindOrCreateMenu( string name )
	{
		Menus.RemoveAll( x => !x.IsValid );

		var m = Menus.FirstOrDefault( x => string.Equals( x.Title, name, StringComparison.OrdinalIgnoreCase ) );
		if ( m != null ) return m;

		return AddMenu( name );
	}

	public Option AddSeparator()
	{
		var separator = new Option( this ) { IsSeparator = true };
		_items.Add( separator );
		return separator;
	}

	public Menu AddMenu( string name )
	{
		var m = new Menu( name, this );
		m.DeleteOnClose = false;

		_items.Add( m.Item );

		Menus.Add( m );

		return m;
	}

	public Menu AddMenu( string icon, string name )
	{
		var m = new Menu( name, this );
		m.DeleteOnClose = false;

		_items.Add( m.Item );
		return m;
	}

	/// <summary>
	/// Take everything off the bar. The menus are destroyed.
	/// </summary>
	public void Clear()
	{
		var items = new List<Option>();
		foreach ( var item in _items ) items.Add( item );

		_items.Clear();
		Menus.Clear();

		foreach ( var item in items )
		{
			if ( item.Submenu is { } menu ) menu.Destroy();
			else item.Destroy();
		}
	}

	//
	// Layout
	//

	void OnItemsChanged()
	{
		_arranged = false;
		if ( _hovered is not null && _hovered != _more && !_items.Contains( _hovered ) ) _hovered = null;
		if ( _open is not null && _open != _more && !_items.Contains( _open ) ) _open = null;

		UpdateGeometry();
		Update();
		ItemsChanged?.Invoke();
	}

	private protected override void OnStyleChanged()
	{
		_arranged = false;
		UpdateGeometry();
	}

	float WidthOf( Option item )
	{
		if ( item.IsSeparator ) return SeparatorWidth;

		var style = PartStyle( "item", StyleState.Enabled );
		OptionPainter.SetFont( style, ComputedStyle );
		return MathF.Ceiling( Paint.MeasureText( item.Label ).x + style.BoxSize.x );
	}

	float ItemHeight
	{
		get
		{
			var style = PartStyle( "item", StyleState.Enabled );
			OptionPainter.SetFont( style, ComputedStyle );
			return Paint.MeasureText( "X" ).y + style.BoxSize.y;
		}
	}

	private protected override LayoutSize BaseSizeHint()
	{
		var width = 0.0f;
		foreach ( var item in _items ) width += WidthOf( item );

		var box = ComputedStyle.BoxSize;
		return new( LayoutSize.ToUnit( MathF.Ceiling( width + box.x ) ), LayoutSize.ToUnit( MathF.Ceiling( ItemHeight + box.y ) ) );
	}

	// There's always the menu with everything there's no room for
	private protected override LayoutSize BaseMinimumSizeHint()
	{
		var hint = BaseSizeHint();
		return _items.Count == 0 ? hint : hint with { Width = Math.Min( hint.Width, LayoutSize.ToUnit( WidthOf( _more ) + ComputedStyle.BoxSize.x ) ) };
	}

	private protected override void ArrangeParts( bool contentsChanged ) => _arranged = false;

	void Arrange()
	{
		if ( _arranged ) return;
		_arranged = true;

		var area = ComputedStyle.ContentRect( LocalRect );
		var height = MathF.Min( ItemHeight, Height );
		var top = MathF.Round( (Height - height) * 0.5f );

		var total = 0.0f;
		foreach ( var item in _items ) total += WidthOf( item );

		var moreWidth = WidthOf( _more );
		var right = total > area.Width ? area.Right - moreWidth : area.Right;

		_rects.Clear();
		_moreRect = default;

		var x = area.Left;
		foreach ( var item in _items )
		{
			var width = WidthOf( item );
			if ( x + width > right && total > area.Width ) break;

			_rects.Add( new Rect( x, top, width, height ) );
			x += width;
		}

		if ( _rects.Count < _items.Count ) _moreRect = new Rect( x, top, moreWidth, height );
	}

	Option ItemAt( Vector2 position )
	{
		Arrange();

		for ( var i = 0; i < _rects.Count; i++ )
		{
			if ( _rects[i].IsInside( position ) ) return _items[i].IsSeparator ? null : _items[i];
		}

		return _moreRect.IsInside( position ) ? _more : null;
	}

	internal Rect RectOf( Option item )
	{
		Arrange();
		if ( item == _more ) return _moreRect;

		var index = _items.IndexOf( item );
		return index >= 0 && index < _rects.Count ? _rects[index] : _moreRect;
	}

	//
	// Opening
	//

	void OpenMenu( Option item, bool pressed = false )
	{
		if ( item?.Submenu is not { IsValid: true } menu || !item.Enabled ) return;

		if ( item == _more ) FillMore( menu );

		if ( _open?.Submenu is { IsValid: true, Visible: true } old && old != menu ) old.Close();

		_open = item;
		_hovered = item;

		var rect = RectOf( item );
		menu.OpenFrom( this, new Rect( ToScreen( rect.Position ), rect.Size ), pressed );
		if ( !menu.Visible ) _open = null;

		Update();
	}

	void FillMore( Menu menu )
	{
		menu.ShowHidden( _items, _rects.Count );
	}

	internal void OnMenuClosed( Menu menu )
	{
		if ( _open != menu.Item && !(_open == _more && _more.Submenu == menu) ) return;

		_open = null;
		_hovered = IsUnderMouse ? ItemAt( FromScreen( WidgetInput.ScreenPosition ) ) : null;
		Update();
	}

	/// <summary>
	/// The mouse went somewhere while one of the bar's menus is open. Over another, that opens instead.
	/// </summary>
	internal void PointAt( Vector2 screenPosition )
	{
		var position = FromScreen( screenPosition );
		if ( !Visible || !LocalRect.IsInside( position ) ) return;

		if ( ItemAt( position ) is { Enabled: true } item && item != _open ) OpenMenu( item );
	}

	/// <summary>
	/// Open the menu beside the open one.
	/// </summary>
	internal void OpenNext( int direction )
	{
		Arrange();

		var count = _moreRect.Width > 0 ? _rects.Count + 1 : _rects.Count;
		var start = _open == _more ? _rects.Count : _items.IndexOf( _open );

		for ( var i = 1; i < count; i++ )
		{
			var index = (start + i * direction + count * 2) % count;
			var item = index == _rects.Count ? _more : _items[index];
			if ( item.IsSeparator || !item.Enabled || item == _open ) continue;

			OpenMenu( item );
			_open?.Submenu.SelectFirst();
			return;
		}
	}

	/// <summary>
	/// Alt and a letter opens the menu that has it for a mnemonic, in any menu bar in the window.
	/// </summary>
	internal static bool OpenByMnemonic( Widget window, in KeyPress press )
	{
		if ( press.Modifiers != KeyboardModifiers.Alt || press.Key is < KeyCode.A or > KeyCode.Z ) return false;

		foreach ( var bar in window.GetDescendants<MenuBar>() )
		{
			if ( !bar.Visible || !bar.Enabled ) continue;

			foreach ( var item in bar._items )
			{
				if ( item.Mnemonic != (char)press.Key ) continue;

				bar.OpenMenu( item );
				bar._open?.Submenu.SelectFirst();
				return true;
			}
		}

		return false;
	}

	//
	// Mouse
	//

	protected override void OnMousePress( MouseEvent e )
	{
		base.OnMousePress( e );
		if ( !e.LeftMouseButton || ItemAt( e.LocalPosition ) is not { } item ) return;

		e.Accepted = true;

		// It was open, and this press is what closed it
		if ( item.Submenu?.ClosedByPress == WidgetInput.PressCount ) return;
		OpenMenu( item, true );
	}

	protected override void OnMouseMove( MouseEvent e )
	{
		base.OnMouseMove( e );
		SetHovered( ItemAt( e.LocalPosition ) );
	}

	protected override void OnMouseLeave()
	{
		base.OnMouseLeave();
		SetHovered( null );
	}

	void SetHovered( Option item )
	{
		if ( _open is not null || _hovered == item ) return;
		_hovered = item;
		Update();
	}

	//
	// Painting
	//

	private protected override void PaintBase()
	{
		Arrange();

		for ( var i = 0; i < _rects.Count; i++ )
		{
			if ( !_items[i].IsSeparator ) PaintItem( _items[i], _rects[i] );
		}

		if ( _moreRect.Width > 0 ) PaintItem( _more, _moreRect );
	}

	void PaintItem( Option item, Rect rect )
	{
		var state = item.Enabled && Enabled ? StyleState.Enabled : StyleState.Disabled;
		if ( item == _hovered || item == _open ) state |= StyleState.Selected;
		if ( item == _open ) state |= StyleState.Pressed;

		var style = PartStyle( "item", state );
		Paint.DrawBox( rect, style );

		var color = style.Color ?? ComputedStyle.Color ?? Theme.Text;
		if ( state.Contains( StyleState.Disabled ) ) color = Theme.TextDisabled;

		Paint.SetPen( color );
		OptionPainter.SetFont( style, ComputedStyle );
		Paint.DrawText( rect, item.Label, TextFlag.Center | TextFlag.SingleLine );
	}
}
