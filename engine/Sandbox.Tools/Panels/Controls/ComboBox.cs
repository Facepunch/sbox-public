using System;

namespace Editor;

/// <summary>
/// Picks one of a list of items, which drops down from it. Can also let something else be typed.
/// </summary>
public partial class ComboBox : Widget
{
	internal const int IconSize = 16;
	internal const int IconSpacing = 4;

	// The arrow's part of it
	const int ArrowWidth = 24;

	internal sealed class Item
	{
		public string Text { get; init; }
		public string Icon { get; init; }
		public string Description { get; init; }
		public bool Enabled { get; init; }

		public bool HasIcon => !string.IsNullOrWhiteSpace( Icon );
	}

	readonly List<Item> _items = new();
	readonly ItemSearch _search = new();

	int _index = -1;
	ComboBoxList _list;

	// How big it wanted to be when it was first shown. What's added after that doesn't move what's around it.
	LayoutSize? _hint;

	// The press that closed the list doesn't open it again
	bool _closedByPress;

	/// <summary>
	/// What's typed into while it's <see cref="Editable"/>. Hidden otherwise.
	/// </summary>
	public LineEdit LineEdit { get; init; }

	public ComboBox( Widget parent = null ) : base( parent )
	{
		SetSizeMode( SizeMode.Default, 0 );
		FocusMode = FocusMode.TabOrClickOrWheel;

		// The keyboard is always this widget's, so what derives from it hears every key
		LineEdit = new LineEdit( this ) { Visible = false, FocusProxy = this };
		LineEdit.TextChanged += _ =>
		{
			if ( Editable ) OnTextChanged();
		};
	}

	internal IReadOnlyList<Item> Items => _items;

	/// <summary>
	/// What's selected, or typed.
	/// </summary>
	public string CurrentText
	{
		get => Editable ? LineEdit.Text : _index >= 0 ? _items[_index].Text : "";
		set
		{
			if ( Editable ) LineEdit.Text = value;

			if ( !changedProgramatically )
			{
				if ( FindIndex( value ) is int index )
					CurrentIndex = index;
			}
		}
	}

	/// <summary>
	/// Which item is selected, or -1.
	/// </summary>
	public int CurrentIndex
	{
		get => _index;
		set
		{
			if ( CurrentIndex == value )
				return;

			changedProgramatically = true;
			SetIndex( value );
			changedProgramatically = false;
		}
	}

	bool changedProgramatically = false;

	internal void SetIndex( int index )
	{
		if ( index < 0 || index >= _items.Count ) index = -1;

		var changed = _index != index;
		_index = index;

		if ( Editable ) LineEdit.Text = index >= 0 ? _items[index].Text : "";
		if ( !changed || !IsValid ) return;

		Update();
		OnItemChanged();
	}

	/// <summary>
	/// How many items there are.
	/// </summary>
	public int Count => _items.Count;

	/// <summary>
	/// The first item with this text, or null.
	/// </summary>
	public int? FindIndex( string text )
	{
		var index = _items.FindIndex( x => x.Text == (text ?? "") );
		return index < 0 ? null : index;
	}

	public bool TrySelectNamed( string name )
	{
		var i = FindIndex( name );
		if ( i == null ) return false;

		var changed = CurrentIndex != i.Value;
		CurrentIndex = i.Value;
		if ( changed ) OnItemChanged();
		return true;
	}

	/// <summary>
	/// Clear what's typed.
	/// </summary>
	public void ClearText()
	{
		if ( Editable ) LineEdit.Text = "";
	}

	/// <summary>
	/// Remove all of the items.
	/// </summary>
	public void Clear()
	{
		CloseList();
		_items.Clear();
		SetIndex( -1 );
		Update();
	}

	/// <summary>
	/// Whether typing something that's already an item and pressing return adds another.
	/// </summary>
	public bool AllowDuplicates { get; set; }

	/// <summary>
	/// How many items the list shows before it scrolls.
	/// </summary>
	public int MaxVisibleItems { get; set; } = 10;

	/// <summary>
	/// Whether something that isn't an item can be typed.
	/// </summary>
	public bool Editable
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;

			if ( value ) LineEdit.Text = _index >= 0 ? _items[_index].Text : "";
			LineEdit.Visible = value;

			_hint = null;
			ArrangeLineEdit();
			RefreshStyle();
			UpdateGeometry();
		}
	}

	/// <summary>
	/// Where what's typed becomes an item, when return is pressed.
	/// </summary>
	public InsertMode Insertion { get; set; } = InsertMode.AtBottom;

	public Action OnReturn { get; internal set; }

	public enum InsertMode
	{
		Skip,
		AtTop,
		AtCurrent,
		AtBottom,
		AfterCurrent,
		BeforeCurrent,
		Alphabetically
	}

	/// <summary>
	/// What's typed changed.
	/// </summary>
	public event Action TextChanged;

	/// <summary>
	/// Another item was selected.
	/// </summary>
	public event Action ItemChanged;

	protected virtual void OnTextChanged()
	{
		var txt = CurrentText;

		AutoComplete?.OnAutoComplete( txt, ScreenPosition );
		TextChanged?.Invoke();

		InvokeSelected();
	}

	Dictionary<string, Action> ItemActions = new();

	/// <summary>
	/// Add an item to the end. The first is selected, until something else is.
	/// </summary>
	public void AddItem( string text, string icon = null, Action onSelected = null, string description = null, bool selected = false, bool enabled = true )
	{
		text ??= "";
		Insert( _items.Count, new Item { Text = text, Icon = icon, Description = description, Enabled = enabled || selected } );

		if ( selected )
		{
			CurrentIndex = Count - 1;
		}

		if ( onSelected != null )
		{
			ItemActions[text] = onSelected;
		}
	}

	void Insert( int index, Item item )
	{
		CloseList();
		_items.Insert( index, item );
		UpdateGeometry();

		if ( _items.Count == 1 ) SetIndex( 0 );
		else if ( index <= _index ) _index++;
	}

	public void InvokeSelected()
	{
		if ( ItemActions.TryGetValue( CurrentText, out var action ) )
		{
			action.Invoke();
		}
	}

	protected virtual void OnItemChanged()
	{
		SaveToStateCookie();

		ItemChanged?.Invoke();

		InvokeSelected();

		if ( !changedProgramatically )
			SignalValuesChanged();
	}

	public void SetAutoComplete( Action<Menu, string> func )
	{
		AutoComplete = new AutoComplete( this );
		AutoComplete.OnOptionSelected = ( o ) => CurrentText = o;
		AutoComplete.OnBuildOptions = func;
	}

	public AutoComplete AutoComplete { get; set; }

	//
	// Size
	//

	LayoutSize MeasureContents()
	{
		var style = ComputedStyle;
		var font = TextFont.Of( style );
		var width = 0;
		var height = Math.Max( font.LineHeight, 14 );

		foreach ( var item in _items )
		{
			var itemWidth = font.WidthOf( item.Text );
			if ( item.HasIcon )
			{
				itemWidth += IconSize + IconSpacing;
				height = Math.Max( height, IconSize );
			}

			width = Math.Max( width, itemWidth );
		}

		if ( _items.Count == 0 ) width = font.WidthOf( "x" ) * 7;
		return new LayoutSize( width + ArrowWidth, height + 2 ) + (LayoutSize)style.BoxSize;
	}

	private protected override LayoutSize BaseSizeHint() => _hint ?? MeasureContents();
	private protected override LayoutSize BaseMinimumSizeHint() => BaseSizeHint();

	private protected override void OnStyleChanged()
	{
		if ( _hint is not null ) _hint = MeasureContents();
		UpdateGeometry();
	}

	private protected override void ArrangeParts( bool contentsChanged )
	{
		_hint ??= MeasureContents();
		ArrangeLineEdit();
	}

	/// <summary>
	/// Where the selected item's text goes.
	/// </summary>
	Rect TextRect
	{
		get
		{
			var rect = ComputedStyle.ContentRect( LocalRect );
			rect.Right = Math.Max( Math.Min( rect.Right, LocalRect.Right - ArrowWidth ), rect.Left );
			return rect;
		}
	}

	void ArrangeLineEdit()
	{
		if ( !Editable ) return;

		var rect = TextRect;
		var least = LineEdit.MinSizeLimit.Height;
		var height = Math.Max( (int)rect.Height, least );
		LineEdit.SetGeometry( new LayoutRect( (int)rect.Left, (int)MathF.Floor( rect.Center.y - height * 0.5f ), (int)rect.Width, height ) );
	}

	//
	// Drawing
	//

	internal override StyleState StyleState => base.StyleState | (_list is null ? StyleState.Closed : StyleState.Open);

	private protected override void PaintBase()
	{
		var style = ComputedStyle;
		var color = style.Color ?? Theme.Text;
		if ( !Enabled ) color = color.WithAlphaMultiplied( 0.5f );

		var arrow = LocalRect;
		arrow.Left = arrow.Right - ArrowWidth;
		Paint.Draw( arrow.Align( IconSize, TextFlag.Center ), "image/tree-open.png", Enabled ? 1 : 0.5f );

		if ( !Editable && _index >= 0 ) PaintItem( _items[_index], TextRect, TextFont.Of( style ), color );
	}

	internal static void PaintItem( Item item, Rect rect, in TextFont font, Color color )
	{
		Paint.SetPen( color );

		if ( item.HasIcon )
		{
			Paint.DrawIcon( rect with { Width = IconSize }, item.Icon, IconSize );
			rect.Left += IconSize + IconSpacing;
		}

		if ( rect.Width <= 0 ) return;

		Paint.SetFont( font.Family, font.Pixels, font.Weight, font.Italic, sizeInPixels: true );
		Paint.DrawText( rect, Paint.GetElidedText( item.Text, rect.Width ), TextFlag.LeftCenter | TextFlag.SingleLine );
	}

	//
	// List
	//

	void OpenList()
	{
		if ( _list is not null || _items.Count == 0 ) return;

		_list = new ComboBoxList( this );
		_list.Open();
		RefreshStyle();
	}

	void CloseList()
	{
		if ( _list is { IsValid: true } list ) list.Close();
	}

	internal void OnListClosed()
	{
		if ( _list is null ) return;
		_list = null;

		_closedByPress = Application.MouseButtons.Contains( MouseButtons.Left ) && ScreenRect.IsInside( WidgetInput.ScreenPosition );
		if ( IsValid ) RefreshStyle();
	}

	//
	// Input
	//

	private protected override bool PressBase( in PointerState pointer, MouseButtons button, Vector2 position )
	{
		if ( button != MouseButtons.Left ) return false;

		var closed = _closedByPress;
		_closedByPress = false;
		if ( !closed ) OpenList();
		return true;
	}

	private protected override bool ReleaseBase( in PointerState pointer, MouseButtons button, Vector2 position ) => button == MouseButtons.Left;

	private protected override bool WheelBase( Vector2 delta, in PointerState pointer, Vector2 position )
	{
		if ( delta.y != 0 ) Step( _index, delta.y > 0 ? -1 : 1 );
		return true;
	}

	/// <summary>
	/// Select the next item from one in a direction that can be.
	/// </summary>
	void Step( int from, int direction )
	{
		if ( NextEnabled( from, direction ) is { } index && index != _index ) SetIndex( index );
	}

	internal int? NextEnabled( int from, int direction )
	{
		for ( var i = from + direction; i >= 0 && i < _items.Count; i += direction )
		{
			if ( _items[i].Enabled ) return i;
		}

		return null;
	}

	protected override void OnBlur( FocusChangeReason reason )
	{
		AutoComplete?.OnParentBlur();

		base.OnBlur( reason );
	}

	protected override void OnKeyPress( KeyEvent e )
	{
		AutoComplete?.OnParentKeyPress( e );

		base.OnKeyPress( e );
	}

	private protected override bool KeyBase( in KeyPress press, bool down )
	{
		if ( !down ) return false;
		var ctrl = press.Modifiers.Contains( KeyboardModifiers.Ctrl );
		var alt = press.Modifiers.Contains( KeyboardModifiers.Alt );

		switch ( press.Key )
		{
			case KeyCode.F4 when press.Modifiers == KeyboardModifiers.None:
			case KeyCode.Down when alt:
			case KeyCode.Space when !Editable:
				OpenList();
				return true;

			case KeyCode.Up when !ctrl:
				Step( _index, -1 );
				return true;

			case KeyCode.Down when !ctrl:
				Step( _index, 1 );
				return true;

			case KeyCode.PageUp or KeyCode.Home when !Editable:
				Step( -1, 1 );
				return true;

			case KeyCode.PageDown or KeyCode.End when !Editable:
				Step( _items.Count, -1 );
				return true;
		}

		if ( Editable )
		{
			if ( press.Key is KeyCode.Return or KeyCode.Enter ) AddTyped();
			return IsValid && LineEdit.SendKey( press, true );
		}

		if ( ctrl || alt || _search.Find( _items, _index, press.Text ) is not { } found ) return false;
		if ( found != _index ) SetIndex( found );
		return true;
	}

	/// <summary>
	/// Return was pressed: what's typed becomes an item, unless it is one.
	/// </summary>
	void AddTyped()
	{
		var text = LineEdit.Text;
		if ( text.Length == 0 ) return;

		if ( !AllowDuplicates && FindIndex( text ) is { } existing )
		{
			SetIndex( existing );
			return;
		}

		var current = Math.Max( _index, 0 );
		int at;

		switch ( Insertion )
		{
			case InsertMode.AtTop: at = 0; break;
			case InsertMode.AtBottom: at = _items.Count; break;
			case InsertMode.BeforeCurrent: at = current; break;
			case InsertMode.AfterCurrent: at = Math.Min( _index + 1, _items.Count ); break;
			case InsertMode.Alphabetically:
				at = _items.FindIndex( x => string.Compare( text, x.Text, StringComparison.CurrentCultureIgnoreCase ) < 0 );
				if ( at < 0 ) at = _items.Count;
				break;

			case InsertMode.AtCurrent when _index >= 0:
				_items[_index] = new Item { Text = text, Icon = _items[_index].Icon, Enabled = true };
				Update();
				return;

			default: return;
		}

		Insert( at, new Item { Text = text, Enabled = true } );
		SetIndex( at );
	}

	//
	// What's typed goes to the line edit
	//

	internal override bool IsTextInput => Editable && LineEdit.IsTextInput;

	internal override void OnFocusedFrame()
	{
		if ( Editable ) LineEdit.OnFocusedFrame();
	}

	internal override bool OnComposition( string text ) => Editable && LineEdit.OnComposition( text );

	internal override Rect? CompositionRect
	{
		get
		{
			if ( !Editable || LineEdit.CompositionRect is not { } rect ) return null;
			rect.Position += LineEdit.Position;
			return rect;
		}
	}

	private protected override void FocusBase( bool focused, FocusChangeReason reason )
	{
		if ( !Editable ) return;
		LineEdit.RefreshStyleState();
		LineEdit.SendFocusChanged( focused, reason );
	}

	/// <summary>
	/// Finds items by the start of their text as it's typed.
	/// </summary>
	internal sealed class ItemSearch
	{
		const float Pause = 0.4f;

		string _typed = "";
		RealTimeSince _sinceTyped;

		public int? Find( IReadOnlyList<Item> items, int from, string text )
		{
			if ( string.IsNullOrEmpty( text ) || char.IsControl( text[0] ) || items.Count == 0 ) return null;

			if ( _sinceTyped > Pause ) _typed = "";
			_sinceTyped = 0;

			// The same letter again goes to the next one that starts with it
			var again = _typed.Length > 0 && _typed.All( x => x == text[0] ) && text.Length == 1;
			var fresh = _typed.Length == 0;
			_typed += text;

			var search = again ? text : _typed;
			var start = fresh || again ? from + 1 : Math.Max( from, 0 );

			for ( var i = 0; i < items.Count; i++ )
			{
				var index = (start + i) % items.Count;
				if ( items[index].Enabled && items[index].Text.StartsWith( search, StringComparison.CurrentCultureIgnoreCase ) ) return index;
			}

			return null;
		}
	}
}
