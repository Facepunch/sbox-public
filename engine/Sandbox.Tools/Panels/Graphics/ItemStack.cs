using System;
using System.Runtime.InteropServices;

namespace Editor;

/// <summary>
/// The items in one parent, or by themselves in a scene, from back to front. Only sorted once somebody looks.
/// </summary>
internal sealed class ItemStack
{
	static long _lastOrder;

	readonly List<GraphicsItem> _items = new();
	bool _sorted = true;

	public void Add( GraphicsItem item )
	{
		item.Order = ++_lastOrder;
		if ( _items.Count > 0 && _items[^1].ZIndex > item.ZIndex ) _sorted = false;
		_items.Add( item );
	}

	public void Remove( GraphicsItem item )
	{
		// The last ones added are often the first to go
		var index = _items.LastIndexOf( item );
		if ( index >= 0 ) _items.RemoveAt( index );
	}

	/// <summary>
	/// An item changed its <see cref="GraphicsItem.ZIndex"/>.
	/// </summary>
	public void Reorder( GraphicsItem item )
	{
		if ( _items.Count > 1 ) _sorted = false;
	}

	/// <summary>
	/// From back to front. If items go while it's being used, the others move up and there are nulls at the end.
	/// </summary>
	public ReadOnlySpan<GraphicsItem> Sorted
	{
		get
		{
			if ( !_sorted )
			{
				_sorted = true;
				_items.Sort( _compare );
			}

			return CollectionsMarshal.AsSpan( _items );
		}
	}

	static readonly Comparison<GraphicsItem> _compare = static ( a, b ) =>
	{
		var z = a.ZIndex.CompareTo( b.ZIndex );
		return z != 0 ? z : a.Order.CompareTo( b.Order );
	};
}
