using Sandbox;
using Sandbox.UI;
using System;

namespace Editor.Graphs;

/// <summary>Preview the order in the panel tree. Only the drop edits the graph.</summary>
internal sealed class SocketReorder : CanvasPanel.Handle
{
	private readonly SocketPanel socket;
	private readonly Action<GraphSocket, GraphSocket> move;
	private int start, first, last;

	internal SocketReorder( SocketPanel socket, Sandbox.UI.Label label, Action<GraphSocket, GraphSocket> move )
	{
		this.socket = socket;
		this.move = move;
		Positioned = false;
		MovementAxis = Axis.Vertical;
		AddClass( "socket-reorder" );
		Tooltip = socket.Tooltip;
		var icon = new IconPanel { Text = "drag_indicator", Tooltip = "Drag to reorder. Esc to cancel." };
		icon.Style.PointerEvents = PointerEvents.All;
		AddChild( socket.IsOutput ? icon : label );
		var end = AddChild<RightEdge>();
		end.Style.MarginLeft = Length.Auto;
		end.Style.PointerEvents = PointerEvents.None;
		if ( socket.IsOutput ) end.Style.PaddingRight = 4;
		end.AddChild( socket.IsOutput ? label : icon );
	}

	// The node snaps to grid width after flex layout. Widen the hit area with it.
	public override void OnLayout( ref Rect rect )
	{
		base.OnLayout( ref rect );
		if ( Parent.Parent is not NodePanel node ) return;
		var bounds = node.Box.Rect;
		var inset = 6 * ScaleToScreen;
		if ( socket.IsOutput ) rect.Left = bounds.Left + inset;
		else rect.Right = bounds.Right - inset;
	}

	private sealed class RightEdge : Panel
	{
		public override void OnLayout( ref Rect rect )
		{
			base.OnLayout( ref rect );
			rect.Position = rect.Position.WithX( Parent.Box.Rect.Right - rect.Width );
		}
	}

	// Only adjacent, draggable rows on the same side belong to this list.
	private GraphSocket At( int index )
	{
		var row = Parent.Parent.GetChild( index );
		var grip = row?.GetChild( socket.IsOutput ? 0 : 1 ) as SocketReorder;
		return grip?.socket.IsOutput == socket.IsOutput ? grip.socket.Socket : null;
	}

	protected override bool OnDragStart( MousePanelEvent e )
	{
		first = last = start = Parent.SiblingIndex;
		while ( At( first - 1 ) != null ) --first;
		while ( At( last + 1 ) != null ) ++last;
		Parent.AddClass( "reordering" );
		Style.BackgroundColor = Color.FromBytes( 50, 115, 235 );
		return true;
	}

	protected override void OnDragMove( Vector2 delta )
	{
		const float step = GraphCanvas.GridSpacing;
		var position = Math.Clamp( start + delta.y / step, first, last );
		var slot = (int)MathF.Round( position );
		Parent.Parent.SetChildIndex( Parent, slot );
		OffsetRow( (position - slot) * step );
	}

	// The row itself snaps to the grid. Move its contents together between slots.
	private void OffsetRow( Length? offset )
	{
		for ( int i = 0; i < Parent.ChildrenCount; ++i )
			Parent.GetChild( i ).Style.Top = offset;
	}

	protected override void OnDragFinish( bool cancelled )
	{
		if ( !socket.IsValid || Parent?.Parent is not { } column ) return;
		Parent.RemoveClass( "reordering" );
		Style.BackgroundColor = null;
		OffsetRow( null );

		var target = Parent.SiblingIndex;
		column.SetChildIndex( Parent, start );
		if ( !cancelled && start != target && At( target ) is { } other )
			move( socket.Socket, other );
	}
}
