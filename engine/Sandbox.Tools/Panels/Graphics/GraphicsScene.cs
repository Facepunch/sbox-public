using System;
using System.Numerics;

namespace Editor;

/// <summary>
/// The items in a <see cref="GraphicsView"/>: which there are, how they're stacked, which are selected and what's where.
/// </summary>
internal sealed class GraphicsScene
{
	// Both can be taken out of while they're being gone through
	readonly HashSet<GraphicsItem> _items = new();
	readonly HashSet<GraphicsItem> _selection = new();

	public GraphicsScene( GraphicsView view )
	{
		View = view;
	}

	public GraphicsView View { get; }

	/// <summary>
	/// The items that were added to the view. Ones made in another item aren't listed.
	/// </summary>
	public IEnumerable<GraphicsItem> Items => _items;

	public IEnumerable<GraphicsItem> SelectedItems => _selection;

	public Action OnSelectionChanged { get; set; }

	/// <summary>
	/// The items that aren't in another one.
	/// </summary>
	internal ItemStack Roots { get; } = new();

	public void Add( GraphicsItem item )
	{
		if ( !item.IsValid ) return;

		if ( item.Scene != this )
		{
			item.Scene?.Forget( item );
			item.Parent = null;
			item.SetScene( this );
		}

		_items.Add( item );
		OnItemsChanged();
	}

	public GraphicsWidget Add( Widget widget )
	{
		var item = new GraphicsWidget( widget );
		Add( item );
		return item;
	}

	/// <summary>
	/// An item is leaving, along with everything in it.
	/// </summary>
	internal void Forget( GraphicsItem item )
	{
		_items.Remove( item );
		_selection.Remove( item );
		View.Forget( item );
		if ( item is GraphicsWidget widget ) widget.Release();

		foreach ( var child in item.Children ) Forget( child );
	}

	/// <summary>
	/// The view is gone, and so are the items.
	/// </summary>
	internal void Shutdown()
	{
		foreach ( var item in Roots.Sorted )
		{
			if ( item.IsValid ) item.Shutdown();
		}

		_items.Clear();
		_selection.Clear();
	}

	/// <summary>
	/// Something moved, or came, went or changed places.
	/// </summary>
	internal void OnItemsChanged() => View.OnItemsChanged();

	//
	// Selection
	//

	internal void OnItemSelectionChanged( GraphicsItem item, bool selected )
	{
		var changed = selected ? _selection.Add( item ) : _selection.Remove( item );
		if ( changed ) OnSelectionChanged?.Invoke();
	}

	public void ClearSelection( GraphicsItem except = null )
	{
		using var selected = ItemList.Get();
		selected.Items.AddRange( _selection );

		foreach ( var item in selected.Items )
		{
			if ( item != except ) item.Selected = false;
		}
	}

	/// <summary>
	/// Select what's in a convex area, and nothing else unless it's added to what already is.
	/// </summary>
	public void SelectArea( ReadOnlySpan<Vector2> area, bool add = false )
	{
		using var inside = ItemList.Get();
		using var outside = ItemList.Get();

		AddTouching( Roots.Sorted, area, inside.Items );

		if ( !add )
		{
			// Marking them is quicker than looking for each one that's selected in all that are inside
			_selecting++;
			foreach ( var item in inside.Items ) item.SelectMark = _selecting;
			foreach ( var item in _selection )
			{
				if ( item.SelectMark != _selecting ) outside.Items.Add( item );
			}
		}

		foreach ( var item in inside.Items ) item.Selected = true;
		foreach ( var item in outside.Items ) item.Selected = false;
	}

	static long _selecting;

	static void AddTouching( ReadOnlySpan<GraphicsItem> items, ReadOnlySpan<Vector2> parentArea, List<GraphicsItem> results )
	{
		Span<Vector2> area = stackalloc Vector2[parentArea.Length];

		foreach ( var item in items )
		{
			for ( var i = 0; i < area.Length; i++ ) area[i] = item.FromParent( parentArea[i] );

			if ( item.Selectable && item.Touches( area ) ) results.Add( item );

			if ( item.Stack is not { } stack ) continue;
			if ( item.ClipChildren && !SceneMath.Overlaps( area, item.BoundingRect ) ) continue;
			AddTouching( stack.Sorted, area, results );
		}
	}

	//
	// What's where
	//

	/// <summary>
	/// The item in front at a position, or null.
	/// </summary>
	public GraphicsItem ItemAt( Vector2 position )
	{
		using var found = ItemList.Get();
		AddItemsAt( Roots.Sorted, position, found.Items, onlyFirst: true );
		return found.Items.Count > 0 ? found.Items[0] : null;
	}

	/// <summary>
	/// Every item at a position, from front to back.
	/// </summary>
	public void ItemsAt( Vector2 position, List<GraphicsItem> results ) => AddItemsAt( Roots.Sorted, position, results, onlyFirst: false );

	static bool AddItemsAt( ReadOnlySpan<GraphicsItem> items, Vector2 parentPosition, List<GraphicsItem> results, bool onlyFirst )
	{
		for ( var i = items.Length - 1; i >= 0; i-- )
		{
			var item = items[i];
			if ( !item.IsValid() ) continue;

			var position = item.FromParent( parentPosition );

			var children = item.Stack is { } stack && (!item.ClipChildren || item.BoundingRect.IsInside( position )) ? stack.Sorted : default;
			var behind = CountBehind( children );

			if ( AddItemsAt( children[behind..], position, results, onlyFirst ) ) return true;

			if ( item.IsHit( position ) )
			{
				results.Add( item );
				if ( onlyFirst ) return true;
			}

			if ( AddItemsAt( children[..behind], position, results, onlyFirst ) ) return true;
		}

		return false;
	}

	/// <summary>
	/// How many of an item's children are drawn before it. They're sorted, so it's the first ones.
	/// </summary>
	internal static int CountBehind( ReadOnlySpan<GraphicsItem> children )
	{
		var count = 0;
		while ( count < children.Length && children[count].ZIndex < 0 ) count++;
		return count;
	}

	/// <summary>
	/// The rectangle around everything there is.
	/// </summary>
	public Rect ItemsBounds
	{
		get
		{
			Rect? bounds = null;
			AddBounds( Roots.Sorted, Matrix3x2.Identity, ref bounds );
			return bounds ?? default;
		}
	}

	static void AddBounds( ReadOnlySpan<GraphicsItem> items, in Matrix3x2 parent, ref Rect? bounds )
	{
		foreach ( var item in items )
		{
			var transform = item.ParentTransform * parent;
			var rect = SceneMath.Bounds( item.BoundingRect, transform );

			if ( bounds is { } all )
			{
				all.Add( rect );
				bounds = all;
			}
			else
			{
				bounds = rect;
			}

			if ( item.Stack is { } stack ) AddBounds( stack.Sorted, transform, ref bounds );
		}
	}
}

/// <summary>
/// A list to go through items with while they change, reused so events don't allocate. Give it back by disposing it.
/// </summary>
internal readonly struct ItemList : IDisposable
{
	static readonly Stack<List<GraphicsItem>> _pool = new();

	public List<GraphicsItem> Items { get; }

	ItemList( List<GraphicsItem> items ) => Items = items;

	public static ItemList Get() => new( _pool.TryPop( out var items ) ? items : new() );

	public void Dispose()
	{
		Items.Clear();
		_pool.Push( Items );
	}
}
