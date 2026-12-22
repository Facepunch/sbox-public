using System;

namespace Editor;

/// <summary>
/// A piece of editor UI: a rectangle that draws itself, takes input and holds other widgets. One with no parent is a
/// window of its own once it's shown.
/// </summary>
[Expose]
public partial class Widget : QObject
{
	readonly List<Widget> _children = new();
	Widget _parent;

	/// <summary>
	/// A widget that isn't set up yet, for the types which do that themselves.
	/// </summary>
	internal Widget( bool _ )
	{

	}

	/// <summary>
	/// A widget with no parent.
	/// </summary>
	public Widget() : this( null, false )
	{

	}

	/// <summary>
	/// The default widget constructor
	/// </summary>
	/// <param name="parent">The parent to attach this to. This can be null while you're sorting stuff out, before you add it to a layout or something - but generally a null parent is something a window has.</param>
	/// <param name="isDarkWindow">Every window is a dark one: this makes no difference.</param>
	public Widget( Widget parent, bool isDarkWindow = false )
	{
		Create( parent );
	}

	private protected void Create( Widget parent, WindowFlags flags = 0 )
	{
		Initialize();

		_focusOrder = ++_lastFocusOrder;
		_rect = parent is null ? new LayoutRect( 0, 0, 640, 480 ) : new LayoutRect( 0, 0, 100, 30 );

		_windowFlags = parent is null ? flags | WindowFlags.Window : flags;
		if ( parent is not null ) Attach( parent );

		EditorShortcuts.Register( this );
	}

	void Attach( Widget parent )
	{
		_parent = parent;
		parent._children.Add( this );

		// With a parent that isn't on screen yet, it shows when the parent does. Put in one that is, it waits to be shown.
		_hidden = IsWindow || parent.Visible;
		parent.OnChildrenChanged();
	}

	/// <summary>
	/// Makes the widget not interactable. This is also usually be reflected visually by the widget.
	/// The widget will not process any keyboard or mouse inputs. Applies retroactively to all children.
	/// </summary>
	public bool Enabled
	{
		get
		{
			if ( !IsValid || _disabled ) return false;
			return IsWindow || _parent is null || _parent.Enabled;
		}
		set
		{
			if ( !IsValid || _disabled == !value ) return;

			_disabled = !value;
			UpdateTree();
			RefreshStyle();

			if ( !value && FocusIsInside ) MoveFocusOut();
		}
	}

	bool _disabled;

	bool _readonly;

	/// <summary>
	/// Makes the widget read only. I.e. You can copy text of a text entry, but can't edit it.
	/// Applies retroactively to all children.
	/// </summary>
	public virtual bool ReadOnly
	{
		get => Parent != null && Parent.ReadOnly ? true : _readonly;
		set
		{
			if ( _readonly == value ) return;

			_readonly = value;
			RefreshStyle();
		}
	}

	//
	// Tree
	//

	/// <summary>
	/// Parent widget. If non null, position of this widget will be relative to the parent widget. Certain events will also propagate to the parent widget if unhandled.
	/// </summary>
	public Widget Parent
	{
		get => _parent;
		set
		{
			if ( value == this ) throw new Exception( "Trying to parent to self" );
			if ( value == _parent ) return;
			if ( value is not null && IsAncestorOf( value ) ) throw new Exception( "Trying to parent to a descendant" );

			_parent?.Layout?.RemoveWidget( this );
			Reparent( value, _windowFlags & ~WindowFlags.WindowType_Mask );
		}
	}

	/// <summary>
	/// Become a child of the widget whose layout this is already in.
	/// </summary>
	internal void SetParentKeepingLayout( Widget parent )
	{
		if ( parent == _parent ) return;
		if ( parent == this || IsAncestorOf( parent ) ) throw new Exception( "Trying to put a widget in its own layout" );

		_parent?.Layout?.RemoveWidget( this );
		Reparent( parent, _windowFlags & ~WindowFlags.WindowType_Mask );
	}

	/// <summary>
	/// Move to another parent, or become a window or stop being one. Either way it's hidden, and what shows it again is
	/// being shown, or its new parent being.
	/// </summary>
	void Reparent( Widget parent, WindowFlags flags )
	{
		// A hidden widget only stays hidden with its new parent if that's how somebody left it
		var hiddenByHand = _hidden && _shownOrHidden;

		if ( !_hidden ) SetVisible( false );

		if ( FocusIsInside ) WidgetInput.SetFocus( null, FocusChangeReason.Other );
		ForgetFocusChild();

		var oldWindow = GetWindow();
		var oldParent = _parent;

		CloseHost();

		oldParent?._children.Remove( this );
		_parent = null;
		oldParent?.OnChildrenChanged();

		_parent = parent;
		parent?._children.Add( this );
		if ( parent is null && (flags & WindowFlags.WindowType_Mask) == 0 ) flags |= WindowFlags.Window;
		_windowFlags = flags;

		_hidden = IsWindow || parent is null || parent.Visible || hiddenByHand;
		_shownOrHidden = hiddenByHand;

		if ( GetWindow() != oldWindow ) RenewFocusOrder();

		if ( oldParent is not null && !oldParent.IsValid ) oldParent = null;
		if ( parent != oldParent ) RefreshStyle();
		parent?.OnChildrenChanged();
		DetachPanel();
	}

	/// <summary>
	/// Find the closest ancestor widget of type
	/// </summary>
	public T GetAncestor<T>() where T : Widget
	{
		for ( var widget = this; widget is not null; widget = widget._parent )
		{
			if ( widget is T t ) return t;
		}

		return null;
	}

	/// <summary>
	/// Get all descendants of type T
	/// </summary>
	public IEnumerable<T> GetDescendants<T>() where T : Widget
	{
		// Pre-order walk with an explicit stack. Children are pushed reversed so they pop left to right, and are read only
		// once their parent has been yielded. The stack list is pooled: ViewportTools walks its toolbar every frame.
		var stack = _descendantStacks.Count > 0 ? _descendantStacks.Pop() : new List<Widget>( 32 );
		stack.Add( this );

		try
		{
			while ( stack.Count > 0 )
			{
				var widget = stack[^1];
				stack.RemoveAt( stack.Count - 1 );

				if ( widget is T t ) yield return t;

				var start = stack.Count;
				widget.AddChildren( stack );
				stack.Reverse( start, stack.Count - start );
			}
		}
		finally
		{
			stack.Clear();
			_descendantStacks.Push( stack );
		}
	}

	static readonly Stack<List<Widget>> _descendantStacks = new();

	/// <summary>
	/// Returns whether or not the specified Widget is a descendent of this Widget.
	/// </summary>
	public bool IsDescendantOf( Widget parent )
	{
		if ( Parent == parent ) return true;
		if ( Parent == null ) return false;
		return Parent.IsDescendantOf( parent );
	}

	/// <summary>
	/// Returns whether or not the specified Widget is an ancestor of this Widget.
	/// </summary>
	public bool IsAncestorOf( Widget child )
	{
		for ( var parent = child.Parent; parent is not null; parent = parent.Parent )
		{
			if ( parent == this ) return true;
		}

		return false;
	}

	/// <summary>
	/// Child widgets of this widget.
	/// </summary>
	public IEnumerable<Widget> Children
	{
		get
		{
			var children = new List<Widget>( _children.Count );
			AddChildren( children );
			return children;
		}
	}

	/// <summary>
	/// The children from back to front, with any that are being destroyed.
	/// </summary>
	internal List<Widget> ChildList => _children;

	/// <summary>
	/// Appends the valid child widgets to <paramref name="list"/>, from back to front.
	/// </summary>
	internal void AddChildren( List<Widget> list )
	{
		foreach ( var child in _children )
		{
			if ( child.IsValid ) list.Add( child );
		}
	}

	/// <summary>
	/// A child came, went or changed places.
	/// </summary>
	private protected virtual void OnChildrenChanged() => OrderPanels();

	/// <summary>
	/// Destroys all child widgets of this widget.
	/// </summary>
	public void DestroyChildren()
	{
		foreach ( var child in Children )
		{
			child.Destroy();
		}
	}

	/// <summary>
	/// Raises this widget to the top of the parent widget's stack.
	/// After this call the widget will be visually in front of any overlapping sibling widgets.
	/// </summary>
	public void Raise()
	{
		if ( IsWindow )
		{
			_host?.Native?.Raise();
			return;
		}

		MoveInParent( _parent._children.Count - 1 );
	}

	/// <summary>
	/// Lowers the widget to the bottom of the parent widget's stack.
	/// After this call the widget will be visually behind (and therefore obscured by) any overlapping sibling widgets.
	/// </summary>
	public void Lower()
	{
		if ( IsWindow )
		{
			_host?.Native?.Lower();
			return;
		}

		MoveInParent( 0 );
	}

	void MoveInParent( int index )
	{
		if ( _parent._children[index] == this ) return;

		_parent._children.Remove( this );
		_parent._children.Insert( index, this );
		_parent.OnChildrenChanged();
	}

	/// <summary>
	/// Get the top level window widget
	/// </summary>
	public Widget GetWindow()
	{
		var widget = this;
		while ( !widget.IsWindow && widget._parent is { } parent ) widget = parent;
		return widget;
	}

	//
	// Destroying
	//

	internal override void OnDestroyingLater()
	{
		// Out of sight and out of the tree. IsValid is already false, so not through the properties.
		SetVisible( false );
		_parent?.Layout?.RemoveWidget( this );
		if ( _parent is not null ) Reparent( null, WindowFlags.Window );
	}

	internal override void OnDestroying()
	{
		base.OnDestroying();

		if ( _visible ) SetVisible( false );

		// Children first. Each takes itself out of the list.
		while ( _children.Count > 0 )
			_children[^1].DestroyNow();

		_layout?.DestroyNow();
		_layout = null;

		WidgetInput.Forget( this );
		ForgetFocusChild();
		CloseHost();
		DetachPanel();

		if ( _parent is { } parent )
		{
			parent.Layout?.RemoveWidget( this );
			parent._children.Remove( this );
			_parent = null;
			parent.OnChildrenChanged();
		}

		EditorShortcuts.Unregister( this );
		_styleWatch?.Dispose();
	}

	//
	// Odds and ends
	//

	/// <summary>
	/// The window draws its own title bar and border, so it doesn't get the system's.
	/// </summary>
	internal virtual bool DrawsWindowFrame => false;

	/// <summary>
	/// Panels in this widget take the mouse and keyboard themselves, whenever it lets them have it.
	/// </summary>
	internal virtual bool HostsPanels => false;

	/// <summary>
	/// Name of the widget, usually for debugging purposes.
	/// </summary>
	public string Name
	{
		get => _name;
		set
		{
			if ( _name == value ) return;
			_name = value ?? "";
			RefreshStyle();
		}
	}

	string _name = "";

	/// <summary>
	/// If set, this text will be displayed after a certain delay of hovering this widget with the mouse cursor.
	/// </summary>
	public virtual string ToolTip { get; set; } = "";

	/// <summary>
	/// The tooltip for whatever the mouse is over in this widget.
	/// </summary>
	internal virtual string ShownToolTip => ToolTip;

	/// <summary>
	/// If set, hovering over this widget will set the text of a <see cref="StatusBar"/> of the window the widget belongs to.
	/// </summary>
	public string StatusTip { get; set; } = "";

	/// <summary>
	/// Show a status tip, or take it away with an empty one. The window with a status bar does it.
	/// </summary>
	internal virtual void ShowStatusTip( string tip ) => _parent?.ShowStatusTip( tip );

	/// <summary>
	/// Called when a value of this or something inside it was changed by the user.
	/// </summary>
	public event Action<Widget> OnChildValuesChanged;

	/// <summary>
	/// Called when something inside this widget, or the widget itself, sent a signal. Passes it on to the parent.
	/// </summary>
	protected virtual void Signal( WidgetSignal signal )
	{
		if ( signal.Type == "valuechanged" )
		{
			ChildValuesChanged( signal.SourceWidget );
		}

		if ( !signal.Propagate )
			return;

		Parent?.Signal( signal );
	}

	/// <summary>
	/// Called when a value of this or something inside it was changed by the user.
	/// </summary>
	public virtual void ChildValuesChanged( Widget source )
	{
		OnChildValuesChanged?.Invoke( source );
	}

	/// <summary>
	/// Send a signal to this widget and up through its parents.
	/// </summary>
	public void MakeSignal( string name )
	{
		Signal( new WidgetSignal { SourceWidget = this, Type = name, Propagate = true } );
	}

	/// <summary>
	/// When a value on this widget changed due to user input (ie, checking a box, editing a form)
	/// this is called, which sends a signal up the parent widgets.
	/// </summary>
	protected void SignalValuesChanged()
	{
		BindSystem?.Flush();
		MakeSignal( "valuechanged" );
	}
}
