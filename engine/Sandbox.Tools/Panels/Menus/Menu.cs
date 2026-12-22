using System;

namespace Editor;

/// <summary>
/// A list of options that opens over everything else, until something's chosen from it or the mouse is pressed anywhere
/// else. It can have more menus and other widgets in it.
/// </summary>
public partial class Menu : Widget
{
	public event Action AboutToShow;
	public event Action AboutToHide;

	// What it is in a menu or menu bar that opens it
	readonly Option _item;

	readonly OptionList _items;
	readonly List<Widget> _widgets = [];

	protected List<Menu> Menus = [];
	protected List<Option> Options = [];

	public Menu( Widget parent = null ) : base( false )
	{
		_items = new OptionList( OnItemsChanged );

		Create( parent, WindowFlags.Popup );
		MouseTracking = true;
		DeleteOnClose = true;

		_item = new Option( this ) { Submenu = this };
	}

	public Menu( string title, Widget parent = null ) : this( parent )
	{
		Title = title;
	}

	internal override void OnDestroying()
	{
		base.OnDestroying();

		_items.Clear();
		Options.Clear();
	}

	/// <summary>
	/// What it's called in the menu or menu bar it's in.
	/// </summary>
	public string Title
	{
		get => _item.Text ?? "";
		set => _item.Text = value;
	}

	public string Icon
	{
		get => _item.Icon;
		set => _item.Icon = value;
	}

	/// <summary>
	/// What opens this from the menu or menu bar it's in.
	/// </summary>
	internal Option Item => _item;

	/// <summary>
	/// <para>
	/// This property holds whether tooltips of menu actions should be visible.
	/// </para>
	/// <para>
	/// This property specifies whether action menu entries show their tooltip.
	/// </para>
	/// <para>
	/// By default, this property is <c>false</c>.
	/// </para>
	/// </summary>
	public bool ToolTipsVisible { get; set; }

	public override string ToolTip
	{
		get => ParentMenu is not null ? _item.ToolTip : base.ToolTip;
		set
		{
			if ( ParentMenu is not null ) _item.ToolTip = value;
			else base.ToolTip = value;
		}
	}

	public Menu ParentMenu { get; private set; }
	public Menu RootMenu => ParentMenu?.RootMenu ?? this;

	protected virtual void OnAboutToShow()
	{
		foreach ( var o in Options )
		{
			o.AboutToShow();
		}

		AboutToShow?.InvokeWithWarning();
	}

	protected virtual void OnAboutToHide()
	{
		AboutToHide?.InvokeWithWarning();
	}

	public virtual Option AddOption( string name, string icon = null, Action action = null, string shortcut = null )
	{
		if ( string.IsNullOrWhiteSpace( icon ) ) icon = null;

		var o = new Option( this, name, icon, action );

		if ( shortcut != null ) o.ShortcutName = shortcut;

		return AddOption( o );
	}

	public virtual Option AddOptionWithImage( string name, Pixmap icon, Action action = null, string shortcut = null )
	{
		var o = new Option( this, name, icon, action );

		if ( shortcut != null ) o.ShortcutName = shortcut;

		return AddOption( o );
	}

	/// <summary>
	/// Like AddOption, except will automatically create the menu path from the array of names
	/// </summary>
	public Option AddOption( string[] path, string icon = null, Action action = null, string shortcut = null )
	{
		return AddOption( path.Select( x => new PathElement( x, icon ) ).ToArray(), action, shortcut );
	}

	/// <summary>
	/// Like AddOption, except will automatically create the menu path from the array of names
	/// </summary>
	public Option AddOption( ReadOnlySpan<PathElement> path, Action action = null, string shortcut = null )
	{
		if ( path.Length == 1 )
		{
			return AddOption( path[0].Name, path[0].Icon, action, shortcut );
		}

		var o = FindOrCreateMenu( path[0].Name );
		if ( string.IsNullOrEmpty( o.Icon ) )
		{
			o.Icon = path[0].Icon;
		}

		return o.AddOption( path[1..], action, shortcut );
	}

	public virtual Option AddOption( Option option )
	{
		option.SetParent( this );
		_items.Add( option );
		Options.Add( option );
		return option;
	}

	/// <summary>
	/// Add a widget as an action to the menu.<br/>
	/// Some widgets such as <see cref="Widget"/> and <see cref="LineEdit"/> require <see cref="Widget.OnMouseReleased"/>
	/// to set <see cref="MouseEvent.Accepted"/> to <see langword="true"/> to prevent the menu from closing.
	/// </summary>
	public T AddWidget<T>( T widget ) where T : Widget
	{
		HostWidget( widget, _items.Count );
		return widget;
	}

	/// <summary>
	/// Insert a widget at a specific position in the menu
	/// </summary>
	internal T InsertWidgetAt<T>( T widget, int position ) where T : Widget
	{
		HostWidget( widget, position );
		return widget;
	}

	void HostWidget( Widget widget, int position )
	{
		var hidden = widget.IsExplicitlyHidden;
		widget.Parent = this;

		_widgets.Add( widget );
		_items.Insert( position, new Option( this ) { Hosted = widget } );

		if ( Visible && !hidden ) widget.ShowLater();
	}

	private class Heading : Widget
	{
		public Label Label { get; }

		public Heading( string title ) : base( null )
		{
			Layout = Layout.Row();
			Layout.Margin = 6;
			Layout.Spacing = 4;

			Label = Layout.Add( new Label( title ) { Color = Theme.TextLight } );
		}
	}

	public Label AddHeading( string title )
	{
		return AddWidget( new Heading( title ) ).Label;
	}

	public void GetPathTo( string path, List<Menu> list )
	{
		GetPathTo( GetSplitPath( path ), list );
	}

	public void GetPathTo( ReadOnlySpan<PathElement> path, List<Menu> list )
	{
		if ( path.Length <= 1 )
		{
			return;
		}

		var menu = FindOrCreateMenu( path[0].Name );
		if ( menu == null ) return;

		menu.Icon ??= path[0].Icon;

		list.Add( menu );

		menu.GetPathTo( path[1..], list );
	}

	public Menu FindOrCreateMenu( string name )
	{
		Menus.RemoveAll( x => !x.IsValid );

		var m = Menus.FirstOrDefault( x => x.Title.ToLower() == name.ToLower() );
		if ( m != null ) return m;

		return AddMenu( name );
	}

	public bool HasOptions => Options.Count > 0;
	public bool HasMenus => Menus.Count > 0;

	public int OptionCount => Options.Count;
	public int MenuCount => Menus.Count;

	public IReadOnlyList<Widget> Widgets => _widgets.Where( x => x.IsValid ).ToArray();

	/// <summary>
	/// Get all options in this menu and all submenus recursively
	/// </summary>
	internal List<(Option Option, string FullPath)> GetAllOptionsRecursive( string pathPrefix = "" )
	{
		var result = new List<(Option, string)>();

		foreach ( var option in Options )
		{
			var fullPath = string.IsNullOrEmpty( pathPrefix ) ? option.Text : $"{pathPrefix} > {option.Text}";
			result.Add( (option, fullPath) );
		}

		foreach ( var menu in Menus )
		{
			var newPath = string.IsNullOrEmpty( pathPrefix ) ? menu.Title : $"{pathPrefix} > {menu.Title}";
			result.AddRange( menu.GetAllOptionsRecursive( newPath ) );
		}

		return result;
	}

	public Menu AddMenu( string name, string icon = null )
	{
		var menu = new Menu( name, this ) { ParentMenu = this };

		if ( icon != null ) menu.Icon = icon;
		return AddMenu( menu );
	}

	public Menu AddMenu( Menu menu )
	{
		_items.Add( menu._item );

		Menus.Add( menu );

		menu.ParentMenu = this;
		menu.DeleteOnClose = false;

		return menu;
	}

	public Option GetOption( string name )
	{
		return Options.FirstOrDefault( x => x.Text == name );
	}

	public void RemoveOption( string name )
	{
		var o = GetOption( name );
		if ( o == null ) return;
		RemoveOption( o );
	}

	public void RemoveOption( Option option )
	{
		Options.Remove( option );
		_items.Remove( option );
	}

	/// <summary>
	/// Take a widget out of the menu. It's hidden, not destroyed.
	/// </summary>
	public void RemoveWidget( Widget widget )
	{
		if ( !_widgets.Remove( widget ) || FindHosted( widget ) is not { } option ) return;

		if ( widget.IsValid && widget.Parent == this ) widget.Hide();
		option.Destroy();
	}

	Option FindHosted( Widget widget )
	{
		foreach ( var item in _items )
		{
			if ( item.Hosted == widget ) return item;
		}

		return null;
	}

	/// <summary>
	/// Remove all options
	/// </summary>
	public void RemoveOptions()
	{
		foreach ( var option in Options )
		{
			_items.Remove( option );
		}

		Options.Clear();
	}

	/// <summary>
	/// Remove all menus
	/// </summary>
	public void RemoveMenus()
	{
		foreach ( var menu in Menus.Where( x => x.IsValid ) )
		{
			menu.Destroy();
		}

		Menus.Clear();
	}

	/// <summary>
	/// Remove all widgets
	/// </summary>
	public void RemoveWidgets()
	{
		foreach ( var widget in _widgets.ToArray() )
		{
			FindHosted( widget )?.Destroy();
			if ( widget.IsValid && widget.Parent == this ) widget.Destroy();
		}

		_widgets.Clear();
	}

	public Option AddSeparator()
	{
		var separator = new Option( this ) { IsSeparator = true };
		_items.Add( separator );
		return separator;
	}

	public void Clear()
	{
		if ( !IsValid ) return;

		RemoveWidgets();

		// The options go with the menu they were made for. Others only leave the menu.
		foreach ( var item in Items() )
		{
			if ( item.Submenu is null && item.IsOwnedBy( this ) ) item.Destroy();
		}

		_items.Clear();
		Menus.Clear();
		Options.Clear();
	}

	/// <summary>
	/// Everything that's in the menu, in order.
	/// </summary>
	private protected Option[] Items()
	{
		var items = new Option[_items.Count];
		for ( var i = 0; i < items.Length; i++ ) items[i] = _items[i];
		return items;
	}

	/// <summary>
	/// Have only what comes after the first few in a list, for a menu bar without room for them.
	/// </summary>
	internal void ShowHidden( OptionList from, int first )
	{
		_items.Clear();
		for ( var i = first; i < from.Count; i++ ) _items.Add( from[i] );
	}

	/// <summary>
	/// Have only these in the menu, in this order.
	/// </summary>
	private protected void ShowItems( Option[] items )
	{
		_items.Clear();

		foreach ( var item in items )
		{
			if ( item.IsValid ) _items.Add( item );
		}
	}

	/// <summary>
	/// What's being pointed at, with the mouse or the arrow keys.
	/// </summary>
	public Option SelectedOption => _current;
}
