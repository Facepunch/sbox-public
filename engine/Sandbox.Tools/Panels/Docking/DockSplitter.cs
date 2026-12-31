namespace Editor;

/// <summary>
/// What dock areas are side by side or on top of each other in. It holds areas, and splitters going the other way.
/// </summary>
internal sealed class DockSplitter : Splitter
{
	public DockSplitter( bool horizontal ) : base( null )
	{
		ChildrenCollapsible = false;
		SetOrientation( horizontal );
	}

	/// <summary>
	/// Make it go the other way. Only makes sense with one thing in it, or none.
	/// </summary>
	public void Orient( bool horizontal ) => SetOrientation( horizontal );

	/// <summary>
	/// Put a widget where another one is, just as big. The other one is left without a parent.
	/// </summary>
	public void Replace( Widget old, Widget with )
	{
		var sizes = StoredSizes;
		var index = IndexOf( old );

		old.Parent = null;
		InsertWidget( index, with );
		StoredSizes = sizes;
	}

	/// <summary>
	/// Show the splitters with an open dock somewhere in them, and the areas with one. Returns whether there was any.
	/// </summary>
	public bool RefreshVisible( DockAreaWidget central )
	{
		var anyOpen = false;
		var centralIndex = -1;

		for ( var i = 0; i < Count; i++ )
		{
			var child = WidgetAt( i );
			var open = child is DockSplitter splitter ? splitter.RefreshVisible( central ) : child is DockAreaWidget { HasOpenDocks: true };
			if ( child.Hidden == open || !child.IsExplicitlyHidden && !open ) child.Visible = open;

			anyOpen |= open;
			if ( central is not null && (child == central || child.IsAncestorOf( central )) ) centralIndex = i;
		}

		// The central area has whatever the others leave
		for ( var i = 0; i < Count; i++ ) SetStretch( i, i == centralIndex ? 1 : 0 );
		return anyOpen;
	}
}
