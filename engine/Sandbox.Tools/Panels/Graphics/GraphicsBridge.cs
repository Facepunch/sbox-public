using Native;

// What the generated bindings, and the types that are still Qt's, expect of the canvas ones. See QtBridge.cs.

namespace Native
{
	enum GraphicsItemFlag { }
}

namespace Editor
{
	enum RenderHints { }

	public abstract partial class GraphicsItem
	{
		internal void InternalPaint( QPainter painter, int state ) { }
		internal Rect InternalGetPaintRect() => default;
		internal Rect InternalGetBoundingRect() => default;
		internal void InternalMousePressEvent( QGraphicsSceneMouseEvent e ) { }
		internal void InternalMouseReleaseEvent( QGraphicsSceneMouseEvent e ) { }
		internal void InternalMouseMoveEvent( QGraphicsSceneMouseEvent e ) { }
		internal void InternalHoverEnterEvent( QGraphicsSceneHoverEvent e ) { }
		internal void InternalHoverMoveEvent( QGraphicsSceneHoverEvent e ) { }
		internal void InternalHoverLeaveEvent( QGraphicsSceneHoverEvent e ) { }
		internal void InternalKeyPressEvent( QKeyEvent e ) { }
		internal void InternalKeyReleaseEvent( QKeyEvent e ) { }
		internal void InternalItemChange( int change ) { }
	}

	public partial class GraphicsWidget
	{
		internal void Poop() { }
	}

	public ref partial struct GraphicsMouseEvent
	{
		internal readonly QGraphicsSceneMouseEvent ptr => default;
	}
}
