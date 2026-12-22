using Feature = Editor.DockManager.DockWidgetFeature;
using Side = Editor.DockManager.Area;

namespace Editor;

/// <summary>
/// Container for docked widgets
/// </summary>
public partial class DockWidget : Frame
{
	const Feature DefaultFeatures = Feature.Closable | Feature.Movable | Feature.Floatable | Feature.Focusable | Feature.Pinnable;

	static readonly LayoutMargins Padding = new( 2, 2, 2, 2 );
	static readonly LayoutSize LeastSize = new( 60, 40 );

	readonly DockManager _manager;

	Feature _features = DefaultFeatures;
	Widget _content;
	bool _minimumFromContent;

	internal DockWidget( DockManager manager, string name, string icon ) : base( null )
	{
		_manager = manager;
		ArrangesItself = true;
		Name = name;
		WindowTitle = name;
		Icon = icon;
		Visible = false;
	}

	internal override void OnDestroyingLater()
	{
		Leave();
		base.OnDestroyingLater();
	}

	internal override void OnDestroying()
	{
		Leave();
		base.OnDestroying();
	}

	void Leave()
	{
		if ( _manager.IsValid ) _manager.Forget( this );
	}

	internal string Icon { get; }

	/// <summary>
	/// The tabs this is one of. Null if it isn't anywhere, which is where a layout that doesn't mention it leaves it.
	/// </summary>
	internal DockAreaWidget Area { get; set; }

	/// <summary>
	/// The one last typed or clicked in. It's still that one while a menu has the keyboard.
	/// </summary>
	internal static DockWidget InUse { get; private set; }

	internal static void OnFocusMoved( Widget to )
	{
		while ( to is not null and not DockWidget ) to = to.Parent;
		if ( to is not DockWidget dock || dock == InUse ) return;

		var was = InUse;
		InUse = dock;
		was?.UpdateTab();
		dock.UpdateTab();
	}

	void UpdateTab()
	{
		if ( Area is not { IsValid: true } area ) return;
		foreach ( var tab in area.TitleBar.Tabs ) tab.Update();
	}

	/// <summary>
	/// Whether it has a place to open in.
	/// </summary>
	internal bool IsPlaced => Area is not null;

	internal bool Has( Feature feature ) => (_features & feature) != 0;

	internal void SetFeature( Feature feature, bool on ) => _features = on ? _features | feature : _features & ~feature;

	/// <summary>
	/// Whether this dock is closed. It keeps its place, and its widget.
	/// </summary>
	public bool IsClosed { get; internal set; }

	/// <summary>
	/// The Widget this DockWidget is wrapping.
	/// </summary>
	public Widget Widget
	{
		get => _content is { IsValid: true } ? _content : null;
		set
		{
			if ( _content == value ) return;

			var old = Widget;
			_content = value;
			if ( old is not null && old.Parent == this ) old.Parent = null;
			if ( value is null ) return;

			var show = Visible && !value.IsExplicitlyHidden;
			value.Parent = this;
			if ( show ) value.Show();
			ArrangeParts( true );
			UpdateGeometry();
			Area?.TitleBar.RefreshBeside();
		}
	}

	/// <summary>
	/// The text on the tab, and on the title bar of a window with only this in it.
	/// </summary>
	public override string WindowTitle
	{
		get => base.WindowTitle;
		set
		{
			if ( base.WindowTitle == value ) return;
			base.WindowTitle = value;
			if ( Area is null ) return;

			Area.TitleBar.OnTabsChanged();
			_manager.Refresh();
		}
	}

	/// <summary>
	/// Text tooltip for the title bar widget.
	/// </summary>
	public string TabTooltip
	{
		internal get;
		set
		{
			field = value;
			Area?.TitleBar.OnTabsChanged();
		}
	}

	/// <summary>
	/// Prevents the user from closing, moving, floating or pinning this dock.
	/// </summary>
	public bool Locked
	{
		set
		{
			SetFeature( Feature.Closable | Feature.Movable | Feature.Floatable | Feature.Pinnable, !value );
			Area?.TitleBar.OnTabsChanged();
		}
	}

	/// <summary>
	/// When true, the dock's minimum size follows its content widget's minimum size.
	/// By default docks can shrink to a tiny fixed size regardless of content.
	/// </summary>
	public bool MinimumSizeFromContent
	{
		set
		{
			if ( _minimumFromContent == value ) return;
			_minimumFromContent = value;
			UpdateGeometry();
		}
	}

	/// <summary>
	/// Raise this dock to the front of any tab group it belongs to.
	/// </summary>
	public void SetAsCurrentTab()
	{
		if ( Area is null || IsClosed ) return;

		Area.Current = this;
		_manager.Refresh();
	}

	/// <summary>
	/// Whether this dock is floating in its own top-level window.
	/// </summary>
	public bool IsFloating => Area?.Container is { Floating: not null } container && container.OnlyDock == this;

	/// <summary>
	/// Detach this dock into its own floating top-level window.
	/// </summary>
	public void Float()
	{
		if ( IsClosed || !Has( Feature.Floatable ) || IsFloating ) return;

		var at = Area is null ? ScreenRect : new Rect( Area.ScreenPosition, Area.Size );
		_manager.Float( this, at );
	}

	/// <summary>
	/// Toggle the dock open or closed.
	/// </summary>
	public void ToggleView( bool open ) => _manager.SetOpen( this, open );

	internal void CloseDockWidget() => ToggleView( false );

	/// <summary>
	/// Closing it leaves it where it is, to be opened again.
	/// </summary>
	public override void Close() => CloseDockWidget();

	internal DockManager GetDockManager() => _manager;

	internal void Pin( Side side )
	{
		if ( Has( Feature.Pinnable ) ) _manager.Pin( this, side );
	}

	//
	// Its widget fills it
	//

	private protected override void ArrangeParts( bool contentsChanged )
	{
		var area = new LayoutRect( 0, 0, Geometry.Width, Geometry.Height ).Shrink( Padding );
		Widget?.SetGeometry( area );

		if ( contentsChanged && _minimumFromContent ) UpdateGeometry();
	}

	private protected override LayoutSize BaseSizeHint()
	{
		if ( Widget is not { } content ) return LeastSize;
		return content.QuerySizeHint().AtLeast( WidgetItem.LeastSize( content ) ) + Padding.Size;
	}

	private protected override LayoutSize BaseMinimumSizeHint()
		=> _minimumFromContent && Widget is { } content ? WidgetItem.LeastSize( content ) + Padding.Size : LeastSize;

	protected override void OnPaint()
	{
		Paint.ClearPen();
		Paint.SetBrush( Theme.SurfaceBackground );
		Paint.DrawRect( LocalRect, Theme.ControlRadius );
		Paint.DrawRect( LocalRect with { Height = Theme.ControlRadius } );
	}
}
