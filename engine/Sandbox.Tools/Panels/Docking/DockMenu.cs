using System;

namespace Editor;

/// <summary>
/// What's in a tab's or title bar's menu.
/// </summary>
internal sealed class DockMenu
{
	/// <param name="Name">What it says. Null is a line between the others.</param>
	/// <param name="Run">What it does.</param>
	/// <param name="Enabled">Whether it can be picked.</param>
	/// <param name="Items">What's in it, if it's another menu.</param>
	public sealed record Item( string Name, Action Run = null, bool Enabled = true, DockMenu Items = null );

	readonly List<Item> _items = new();

	public IReadOnlyList<Item> Items => _items;

	public void Add( string name, Action run, bool enabled = true ) => _items.Add( new Item( name, run, enabled ) );
	public void Add( string name, DockMenu items, bool enabled = true ) => _items.Add( new Item( name, null, enabled, items ) );

	/// <summary>
	/// A line, unless there's nothing above it.
	/// </summary>
	public void AddSeparator()
	{
		if ( _items.Count > 0 ) _items.Add( new Item( null ) );
	}

	public void Open( Widget parent, Vector2 screenPosition )
	{
		var menu = new Menu( parent );
		Fill( menu );
		menu.OpenAt( screenPosition, false );
	}

	void Fill( Menu menu )
	{
		foreach ( var item in _items )
		{
			if ( item.Name is null )
			{
				menu.AddSeparator();
			}
			else if ( item.Items is { } items )
			{
				var inner = menu.AddMenu( item.Name );
				inner.Enabled = item.Enabled;
				items.Fill( inner );
			}
			else
			{
				menu.AddOption( item.Name, null, item.Run ).Enabled = item.Enabled;
			}
		}
	}
}
