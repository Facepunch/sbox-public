namespace Editor;

partial class SceneNode : GameObjectNode
{
	public SceneNode( Scene scene ) : base( scene )
	{

	}

	public override bool HasChildren => Value.Children.Where( x => x.ShouldShowInHierarchy() ).Any();

	protected override void BuildChildren() => SetChildren( Value.Children.Where( x => x.ShouldShowInHierarchy() ), x => new GameObjectNode( x ) );
	protected override bool HasDescendant( object obj ) => obj is GameObject go && Value.IsDescendant( go );

	public override void OnPaint( VirtualWidget item )
	{
		var isEven = item.Row % 2 == 0;
		var isHovered = item.Hovered;
		var fullSpanRect = item.Rect;
		fullSpanRect.Left = 0;
		fullSpanRect.Right = TreeView.Width;

		if ( item.Selected )
		{
			Paint.ClearPen();
			Paint.SetBrush( Theme.SelectedBackground );
			Paint.DrawRect( fullSpanRect );
		}
		else if ( isHovered )
		{
			Paint.ClearPen();
			Paint.SetBrush( Color.White.WithAlpha( 0.05f ) );
			Paint.DrawRect( fullSpanRect );
		}
		else if ( isEven )
		{
			Paint.ClearPen();
			Paint.SetBrush( Color.White.WithAlpha( 0.012f ) );
			Paint.DrawRect( fullSpanRect );
		}

		var r = HierarchyTree.PaintRight( item, this );
		Paint.SetPen( item.Selected ? Theme.TextSelected : Theme.TextLight );

		r.Left += 4;
		Paint.DrawIcon( r, "perm_media", 14, TextFlag.LeftCenter );
		r.Left += 22;
		Paint.SetDefaultFont();
		Paint.DrawText( r, $"{Value.Name}", TextFlag.LeftCenter );
	}

	public override int ValueHash
	{
		get
		{
			if ( Value?.Children is null )
				return 0;

			HashCode hc = new HashCode();

			foreach ( var val in Value.Children )
			{
				if ( !val.ShouldShowInHierarchy() ) continue;
				hc.Add( val );
			}

			return hc.ToHashCode();
		}
	}

	public override bool OnContextMenu()
	{
		var m = new ContextMenu( TreeView );

		m.AddSeparator();

		GameObjectNode.AddGameObjectMenuItems( m, this );

		m.OpenAtCursor( false );

		return true;
	}

	public override bool OnDragStart()
	{
		return false;
	}
}

