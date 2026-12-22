using System;
using System.Collections.Generic;
using System.Linq;

namespace Editor.ShaderGraph;

internal enum Arrangement { Layout, Left, Top, Horizontal, Vertical, Straighten }

internal sealed partial class GraphPage
{
	internal bool CanArrange( Arrangement mode ) => mode == Arrangement.Straighten
		? view.Selection.OfType<NodeView>().Any( n => SelectedInput( n ) != null )
		: view.Selection.Count( n => !n.IsBackdrop ) >= (mode is Arrangement.Horizontal or Arrangement.Vertical ? 3 : 2);

	private (ShaderSocket Input, ShaderSocket Output)? SelectedInput( NodeView item )
	{
		foreach ( var input in item.Sockets )
			if ( !input.IsOutput && input.Model.Source( input.Port ) is {} link &&
				outputs.TryGetValue( (link.Node, link.Output), out var output ) && view.Selection.Contains( output.Node ) &&
				input.Panel != null && output.Panel != null && output.Node != item )
				return (input, output);
		return null;
	}

	internal void Arrange( Arrangement mode )
	{
		if ( !CanArrange( mode ) ) return;
		var items = view.Selection.OfType<NodeView>().Where( n => !n.IsBackdrop ).ToArray();
		Edit( "Arrange Nodes", () =>
		{
			if ( mode == Arrangement.Layout )
			{
				GraphLayout.PlaceNodes( document, items.OrderBy( n => n.Position.y ).Select( n => n.Model ).ToArray(),
					items.ToDictionary( n => n.Model, n => n.Size ) );
				return;
			}

			if ( mode == Arrangement.Straighten )
			{
				// Follow the first selected input back to its anchor. Process each card once
				// even where a chain forks or a wire runs from right to left.
				var pending = items.ToHashSet();
				var chain = new Stack<(ShaderSocket Input, ShaderSocket Output)>();
				foreach ( var item in items )
				{
					var current = item;
					while ( pending.Remove( current ) && SelectedInput( current ) is {} wire )
					{
						chain.Push( wire );
						current = (NodeView)wire.Output.Node;
					}
					while ( chain.TryPop( out var link ) )
					{
						var y = link.Output.Model.Position.y + Offset( link.Output ) - Offset( link.Input );
						document.History.Move( link.Input.Model, link.Input.Model.Position.WithY( y ) );
					}
				}
				return;
			}

			bool horizontal = mode is Arrangement.Horizontal or Arrangement.Left;
			float Axis( Vector2 v ) => horizontal ? v.x : v.y;
			var ordered = items.OrderBy( n => Axis( n.Position ) ).ToArray();
			var start = Axis( ordered[0].Position );
			var end = Axis( ordered[^1].Position + ordered[^1].Size );
			var gap = Math.Max( 16, (end - start - ordered.Sum( n => Axis( n.Size ) )) / (ordered.Length - 1) );
			foreach ( var item in ordered )
			{
				var pos = item.Position;
				document.History.Move( item.Model, horizontal ? pos.WithX( start ) : pos.WithY( start ) );
				if ( mode is Arrangement.Horizontal or Arrangement.Vertical ) start += Axis( item.Size ) + gap;
			}
		}, layoutOnly: true );

		static float Offset( ShaderSocket socket ) =>
			(socket.Panel.Box.Rect.Center.y - socket.Node.Panel.Box.Rect.Top) * socket.Panel.ScaleFromScreen;
	}
}
