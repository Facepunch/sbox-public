namespace Editor;

public class VirtualWidget
{
	public Rect Rect;
	public object Object;
	public bool Hovered;
	public bool Selected;
	public bool Pressed;
	public bool Dropping;
	public bool Dragging;
	public int Row;
	public int Column;

	// for tree
	public float Indent;
	public bool HasChildren;
	public bool IsOpen;
	public Rect ChildrenRect;

	/// <summary>
	/// Generically paint a background for this item
	/// </summary>
	public void PaintBackground( Color background, float radius )
	{
		var c = background;
		var r = Rect;
		Paint.ClearPen();

		if ( Hovered )
		{
			c = Color.Lerp( c, Color.White.WithAlpha( System.Math.Max( c.a, 0.06f ) ), 0.08f );
		}

		if ( Selected )
		{
			c = Theme.SelectedBackground;
		}

		if ( c.a > 0 )
		{
			Paint.SetBrush( c );
			Paint.DrawRect( r, radius );
		}
	}

	/// <summary>
	/// 
	/// </summary>
	public Color GetForegroundColor()
	{
		return Selected ? Theme.TextSelected : Theme.Text;
	}
}
