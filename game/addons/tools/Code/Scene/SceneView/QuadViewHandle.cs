namespace Editor;

/// <summary>Drag the intersection of the scene view dividers to resize both axes together.</summary>
internal sealed class QuadViewHandle : Widget
{
	readonly Splitter _columns;
	readonly Splitter _left;
	readonly Splitter _right;
	readonly Widget _bottomLeft;
	Vector2? _grabOffset;

	public QuadViewHandle( Splitter columns, Splitter left, Splitter right, Widget bottomLeft ) : base( columns.Parent )
	{
		_columns = columns;
		_left = left;
		_right = right;
		_bottomLeft = bottomLeft;
		FixedSize = 14;
		Cursor = CursorShape.SizeAll;

		// Follow the actual divider positions, including layout restores and single-axis drags.
		right.Moved += Reposition;
		bottomLeft.Moved += Reposition;
		Reposition();
	}

	void Reposition()
	{
		var corner = new Vector2( _right.Position.x, _bottomLeft.Position.y );
		var dividers = new Vector2( _columns.HandleWidth, _left.HandleWidth );
		Position = corner - (Size + dividers) * 0.5f;
	}

	protected override void OnPaint()
	{
		if ( !IsUnderMouse ) return;

		Paint.Antialiasing = true;
		Paint.SetBrushAndPen( Theme.Primary );
		Paint.DrawCircle( Size * 0.5f, 8 );
	}

	protected override void OnMousePress( MouseEvent e )
	{
		if ( !e.LeftMouseButton ) return;

		e.Accepted = true;
		_grabOffset = e.LocalPosition - Size * 0.5f;
	}

	protected override void OnMouseMove( MouseEvent e )
	{
		if ( _grabOffset is not { } offset || (e.ButtonState & MouseButtons.Left) == 0 ) return;

		var center = Position + e.LocalPosition - offset;
		ResizePanes( _columns, center.x );

		// Linked splitters mirror handle drags, but SetSizes only changes one column.
		ResizePanes( _left, center.y );
		ResizePanes( _right, center.y );
	}

	static void ResizePanes( Splitter splitter, float center )
	{
		var length = splitter.IsHorizontal ? splitter.Width : splitter.Height;
		var available = (int)length - splitter.HandleWidth;
		if ( available < 2 ) return;

		var first = ((int)(center - splitter.HandleWidth * 0.5f)).Clamp( 1, available - 1 );
		splitter.SetSizes( first, available - first );
	}

	protected override void OnMouseReleased( MouseEvent e )
	{
		if ( !e.LeftMouseButton ) return;

		_grabOffset = null;
		e.Accepted = true;
	}
}
