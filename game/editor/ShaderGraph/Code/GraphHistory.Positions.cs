using System.Collections.Generic;

namespace Editor.ShaderGraph;

internal sealed partial class GraphHistory
{
	// Dragging across nested comments can change the stacking order of several annotations many times.
	private sealed class CommentChange( GraphNode node ) : IValueChange
	{
		public GraphNode Target => node;
		private readonly CommentState start = node.Comment;
		public CommentState End;
		public bool Changed => start != End;
		public void Undo() => node.Comment = start;
		public void Redo() => node.Comment = End;
	}

	internal void SetComment( GraphNode node, CommentState state )
	{
		if ( !state.Shrink ) state = state with { ExcludedNodes = null };
		if ( node.Comment == state ) return;
		if ( pending == null )
		{
			node.Comment = state;
			return;
		}

		pending.Comments ??= new();
		bool repeated = pending.Comments.TryGetValue( node, out var change );
		if ( !repeated ) pending.Comments.Add( node, change = new( node ) );
		change.End = state;
		RecordValue( change, repeated: repeated );
	}

	// Only the active gesture needs an index. Committed steps keep the two coordinates.
	private Dictionary<GraphNode, MoveChange> moves;

	private sealed class MoveChange( GraphNode node ) : IValueChange
	{
		private readonly Vector2 start = node.Position;
		private readonly bool imported = !node.PositionEdited;
		private readonly bool missing = !node.HasPosition;
		public GraphNode Node => node;
		public Vector2 End;
		public bool Changed => missing || End != start;

		public void Undo() => node.SetPosition( start, !imported );
		public void Redo() => node.SetPosition( End, !imported || Changed );
	}

	internal void Move( GraphNode node, Vector2 position )
	{
		if ( pending == null )
		{
			node.Position = position;
			return;
		}

		moves ??= new();
		bool repeated = moves.TryGetValue( node, out var move );
		if ( !repeated )
		{
			if ( node.Position == position && node.HasPosition ) return;
			moves.Add( node, move = new( node ) );
		}
		else if ( move.End == position ) return;
		move.End = position;
		RecordValue( move, repeated: repeated );
	}
}
