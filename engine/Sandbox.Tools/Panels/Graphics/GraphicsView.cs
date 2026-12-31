using System;

namespace Editor;

/// <summary>
/// When something that scrolls has a scroll bar.
/// </summary>
public enum ScrollbarMode
{
	/// <summary>
	/// Only show the scrollbar when necessary.
	/// </summary>
	Auto,

	/// <summary>
	/// Never show the scrollbar.
	/// </summary>
	Off,

	/// <summary>
	/// Always show the scrollbar.
	/// </summary>
	On
}

/// <summary>
/// A canvas of <see cref="GraphicsItem"/>s that can be panned and zoomed.
/// </summary>
public partial class GraphicsView : Widget
{
	bool _refreshPosted;
	bool _itemsChanged;
	bool _painting;
	bool _updateAgain;

	/// <summary>
	/// An empty canvas.
	/// </summary>
	public GraphicsView( Widget parent = null ) : base( false )
	{
		Create( parent );

		_bars = new ScrollBarPair( this, UpdateScrollRange );
		_bars.Horizontal.ValueChanged = OnScrolled;
		_bars.Vertical.ValueChanged = OnScrolled;

		Scene = new GraphicsScene( this );
		Scene.OnSelectionChanged += () => OnSelectionChanged?.Invoke();

		MouseTracking = true;
		FocusMode = FocusMode.TabOrClick;
		AcceptDrops = true;

		// common defaults
		SetSizeMode( SizeMode.Default, SizeMode.Default );
		HorizontalScrollbar = ScrollbarMode.Off;
		VerticalScrollbar = ScrollbarMode.Off;
		Antialiasing = true;
		TextAntialiasing = true;
		BilinearFiltering = true;
		TransformAnchor = ViewportAnchorType.NoAnchor;
	}

	internal GraphicsScene Scene
	{
		get;
		init;
	}

	internal override void OnDestroying()
	{
		base.OnDestroying();
		Scene?.Shutdown();
	}

	//
	// Items
	//

	/// <summary>
	/// Everything that was added. Items made in another item are in its <see cref="GraphicsItem.Children"/>.
	/// </summary>
	public IEnumerable<GraphicsItem> Items => Scene.Items;

	/// <summary>
	/// Put an item in the view.
	/// </summary>
	public void Add( GraphicsItem t ) => Scene.Add( t );

	/// <summary>
	/// Put a widget in the view, in an item that moves and zooms with the rest.
	/// </summary>
	public GraphicsWidget Add( Widget t ) => Scene.Add( t );

	/// <summary>
	/// Destroy everything that was added.
	/// </summary>
	public void DeleteAllItems()
	{
		foreach ( var item in Items.ToArray() )
		{
			item.Destroy();
		}
	}

	/// <summary>
	/// The item in front at a position in the scene, or null.
	/// </summary>
	public GraphicsItem GetItemAt( Vector2 scenePosition ) => Scene.ItemAt( scenePosition );

	/// <summary>
	/// The items that are selected.
	/// </summary>
	public IEnumerable<GraphicsItem> SelectedItems => Scene.SelectedItems;

	/// <summary>
	/// Called when an item was selected, or isn't any more.
	/// </summary>
	public Action OnSelectionChanged { get; set; }

	/// <summary>
	/// All items inside this rect will be selected
	/// </summary>
	public Rect SelectionRect
	{
		set => SelectInView( value, add: false );
	}

	void SelectInView( Rect rect, bool add )
	{
		Span<Vector2> area = stackalloc Vector2[4];
		SceneMath.Corners( rect, SceneFromView, area );
		Scene.SelectArea( area, add );
	}

	/// <summary>
	/// Something moved, or came, went or changed places.
	/// </summary>
	internal void OnItemsChanged()
	{
		_itemsChanged = true;
		RequestRefresh();
		Update();
	}

	void RequestRefresh()
	{
		if ( _refreshPosted ) return;
		_refreshPosted = true;
		PostedEvents.Refresh( this );
	}

	internal override void RunRefresh()
	{
		_refreshPosted = false;
		if ( !IsValid ) return;

		using var _ = PostedEvents.Dispatch();

		if ( _updateAgain )
		{
			_updateAgain = false;
			Update();
		}

		if ( !_itemsChanged ) return;
		_itemsChanged = false;

		if ( !_hasSceneRect ) UpdateScrollRange();
		GraphicsWidget.PlaceAll( this );
		RefreshHover();
	}

	/// <summary>
	/// A widget was put in front of the scroll bars.
	/// </summary>
	internal void RaiseBars() => _bars.Arrange();

	/// <summary>
	/// Redraw the view before the next frame.
	/// </summary>
	public override void Update()
	{
		// It's being drawn as it was. Asking from there is about the next frame.
		if ( _painting )
		{
			_updateAgain = true;
			RequestRefresh();
			return;
		}

		base.Update();
	}
}
