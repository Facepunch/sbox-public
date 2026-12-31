using Sandbox;
using Sandbox.UI;

namespace Editor.Graphs;

public partial class GraphCanvas
{
	private Minimap minimap;

	public void EnableMinimap( GraphMinimapSettings settings )
	{
		minimap ??= AddChild( new Minimap( this, settings ) );
	}

	private sealed class Minimap( GraphCanvas graph, GraphMinimapSettings settings ) : GraphMinimap( settings )
	{
		protected override bool CanNavigate => graph.CanNavigate && !graph.IsEditing && !graph.IsPanning;
		protected override Rect VisibleArea => Rect.FromPoints( graph.ScreenToCanvas( graph.Viewport.TopLeft ), graph.ScreenToCanvas( graph.Viewport.BottomRight ) );

		protected override Rect IncludeGraph( Rect bounds )
		{
			foreach ( var node in graph.nodes ) bounds.Add( node.Bounds );
			return bounds;
		}

		protected override void DrawGraph( Painter painter )
		{
			foreach ( var frame in graph.backdrops ) Backdrop( painter, frame.Bounds, frame.Color );
			foreach ( var (input, output) in graph.connections ) Link( painter, output.Center, input.Center );
			foreach ( var node in graph.nodes )
				if ( !node.IsBackdrop ) Card( painter, node.Bounds, node.Color, graph.IsSelected( node ) );
		}

		protected override void Navigate( Vector2 center, Vector2? size )
		{
			var span = size is { } area ? Vector2.Max( area, graph.Viewport.Size * ScaleFromScreen / MaxZoom )
				: graph.ViewMax - graph.ViewMin;
			graph.SetView( center - span * 0.5f, center + span * 0.5f );
			graph.UpdateViews();
		}
	}
}
