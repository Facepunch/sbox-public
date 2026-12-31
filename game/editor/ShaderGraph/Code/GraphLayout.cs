using Sandbox;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

internal static class GraphLayout
{
	// Reserve the widest NodePanel plus a lane for the sockets and wires between columns.
	private const float MaxNodeWidth = Editor.Graphs.NodeItem.MaxWidth;
	internal const float ColumnSpacing = MaxNodeWidth + 32;
	internal static readonly Vector2 RerouteSize = new( 48, 24 );
	internal static readonly Vector2 DefaultCommentSize = new( 300 );

	internal static JsonValue Encode( Vector2 value ) => GraphNumbers.Encode( [value.x, value.y] );
	internal static Vector2 Read( JsonNode stored, Vector2 fallback = default )
	{
		if ( stored is not JsonValue field ) return fallback;
		if ( field.TryGetValue<Vector2>( out var value ) ) return value;
		return field.TryGetValue<string>( out var text ) ? Vector2.Parse( text ) : default;
	}

	internal static Vector2 PositionOf( JsonObject node ) => Read( node["Position"] );
	internal static Vector2 SizeOf( JsonObject node )
	{
		var size = Read( node["Size"], DefaultCommentSize );
		return size.IsFinite ? GraphNode.CommentLimits.ClosestPoint( size ) : DefaultCommentSize;
	}

	// A comment can extend past the normal node width. Keep generated outputs clear of its frame.
	internal static float NextColumn( GraphNode node ) =>
		node.Position.x + (node.Kind == "CommentNode" ? node.CommentSize.x + 48 : ColumnSpacing);

	// The output is a sink. Leave room for the existing root nodes on its left.
	internal static Vector2 OutputPosition( GraphDocument document )
	{
		Vector2? end = null;
		foreach ( var node in document.ChildNodes( null ) )
		{
			var pos = node.Position.WithX( NextColumn( node ) );
			if ( end == null || pos.x > end.Value.x ) end = pos;
		}
		return end ?? Vector2.Zero;
	}

	private sealed class Placement( GraphNode node )
	{
		public GraphNode Node { get; } = node;
		public List<Placement> Consumers { get; } = new();
		public int PendingInputs;
		public int Column;
	}

	// Preserve authored positions. Each group has its own coordinate space.
	internal static void PlaceNodes( GraphDocument doc, IReadOnlyList<GraphNode> nodes, Dictionary<GraphNode, Vector2> sizes = null )
	{
		Dictionary<string, GraphDocument.GroupBoundary> groups = null;
		foreach ( var group in nodes.GroupBy( n => n.GroupId ) )
		{
			var placements = group.ToDictionary( n => n.Id, n => new Placement( n ) );
			float? upstream = null;
			foreach ( var placement in placements.Values )
			{
				foreach ( var wire in placement.Node.Inputs.Values )
				{
					var source = wire.Node;
					if ( placements.TryGetValue( source, out var input ) )
					{
						input.Consumers.Add( placement );
						placement.PendingInputs++;
					}
					else if ( doc.FindNodeOrDefault( source ) is {} fixedNode && fixedNode.GroupId == group.Key )
					{
						var x = fixedNode.Position.x;
						upstream = Math.Max( upstream ?? x, x );
					}
				}
			}

			// Visit each edge once. Nodes in an invalid imported cycle still receive separate rows.
			var ready = new Queue<Placement>( placements.Values.Where( p => p.PendingInputs == 0 ) );
			while ( ready.TryDequeue( out var source ) )
			{
				foreach ( var target in source.Consumers )
				{
					target.Column = Math.Max( target.Column, source.Column + 1 );
					if ( --target.PendingInputs == 0 ) ready.Enqueue( target );
				}
			}

			var last = placements.Values.Max( p => p.Column );
			IEnumerable<GraphNode> neighbors = nodes.Count == doc.NodeCount ? [] : doc.ChildNodes( group.Key ).Where( n => !placements.ContainsKey( n.Id ) );
			float LeftEdge() => neighbors.Select( n => n.Position.x ).DefaultIfEmpty( ColumnSpacing ).Min();
			var start = upstream + ColumnSpacing ?? LeftEdge() - ColumnSpacing * (last + 1);
			var nextY = new float[last + 1];
			if ( sizes != null )
			{
				start = group.Min( n => n.Position.x );
				Array.Fill( nextY, group.Min( n => n.Position.y ) );
			}
			else if ( upstream != null )
			{
				// Existing consumers can occupy the same columns. Reserve their rows before adding any nodes.
				foreach ( var neighbor in neighbors )
				{
					var pos = neighbor.Position;
					var first = Math.Max( 0, (int)MathF.Floor( (pos.x - start) / ColumnSpacing ) );
					var width = neighbor.Kind == "CommentNode" ? neighbor.CommentSize.x : ColumnSpacing;
					var lastOccupied = Math.Min( last, (int)MathF.Ceiling( (pos.x + width - start) / ColumnSpacing ) - 1 );
					if ( first > lastOccupied ) continue;
					var bottom = pos.y + RowHeight( neighbor );
					for ( int i = first; i <= lastOccupied; ++i )
						nextY[i] = Math.Max( nextY[i], bottom );
				}
			}
			foreach ( var placement in placements.Values )
			{
				var node = placement.Node;
				var index = placement.Column;
				doc.History.Move( node, new( start + ColumnSpacing * index, nextY[index] ) );
				nextY[index] += RowHeight( node );
			}
		}

		float RowHeight( GraphNode node )
		{
			if ( sizes != null ) return sizes[node].y + 40;
			if ( node.Kind == GraphDocument.GroupType ) groups ??= doc.ProjectGroups( doc.NodeModels );
			return EstimateSize( doc, node, groups ).y + (node.Kind == "CommentNode" ? 48 : 40);
		}
	}

	// Headless edits use the same row search as the editor, with conservative sizes for unmounted nodes.
	internal static Vector2 DuplicateOffset( GraphDocument doc, GraphNode[] roots )
	{
		var siblings = doc.ChildNodes( roots[0].GroupId );
		var groups = doc.ProjectGroups( siblings );
		Rect Bounds( GraphNode node ) => new( node.Position, EstimateSize( doc, node, groups ) );

		var area = Bounds( roots[0] );
		for ( int i = 1; i < roots.Length; ++i ) area.Add( Bounds( roots[i] ) );
		return Editor.Graphs.GraphCanvas.FindOpenRow( area, siblings.Select( Bounds ).ToArray() ) - area.Position;
	}

	// Placement and the canvas must agree on which sockets share a row.
	// Constants show a scalar or swatch in the header, or numbers beside their channels.
	internal static (string HeaderOutput, bool Columns, int Rows) SocketLayout( GraphNode node, NodeDefinition type )
	{
		var inputs = type.Inputs.Length;
		var outputs = type.Outputs.Length;
		if ( outputs == 0 || node.Kind is GraphDocument.GroupType or "SubgraphNode" or "Reroute" )
			return (null, false, inputs + outputs);

		var first = type.Outputs[0];
		bool primary = first is "Result" or "Out" or "Output" && type.PortLabel( first, true ) == first;
		if ( primary ) outputs--;
		return (primary ? first : null, inputs > 0 && outputs > 0, Math.Max( inputs, outputs ) + type.Choices.Count( choice => choice.ShowOnNode ) + (type.InlineSetting == null ? 0 : 1));
	}

	// The header and each socket row occupy one grid cell.
	internal static Vector2 NodeSize( int rows ) => new( MaxNodeWidth, (rows + 1) * Editor.Graphs.GraphCanvas.GridSpacing );

	internal static Vector2 EstimateSize( GraphDocument doc, GraphNode node, Dictionary<string, GraphDocument.GroupBoundary> groups )
	{
		if ( node.Kind == "CommentNode" ) return node.CommentSize;
		if ( node.Kind == GraphDocument.GroupType ) return NodeSize( groups[node.Id].PublicPorts().Count() );
		if ( node.Kind == "Reroute" )
		{
			bool note = !string.IsNullOrWhiteSpace( node.RerouteComment );
			return new( note || node.Title != null ? MaxNodeWidth : RerouteSize.x, RerouteSize.y + (note ? Editor.Graphs.GraphCanvas.GridSpacing : 0) );
		}
		var type = doc.Describe( node );
		return NodeSize( type == null ? node.SavedInputs().Length : SocketLayout( node, type ).Rows );
	}
}
