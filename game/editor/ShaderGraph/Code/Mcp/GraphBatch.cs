using System;
using System.Collections.Generic;

namespace Editor.ShaderGraph;

/// <summary>One MCP operation. Both tabs and closed files record the same replay and preview information.</summary>
internal readonly record struct GraphBatch( Action<GraphDocument> Change, string Node = null, string Port = null, IReadOnlyCollection<string> MovedNodes = null )
{
	internal GraphHistory.Edit Begin( GraphDocument document, string level = null )
	{
		var history = document.History;
		var valueNode = Node;
		if ( valueNode == null && Port is ("FunctionOutputs" or "OutputLabel" or "OutputType" or "PreviewChannel") )
			valueNode = document.MaterialOutput?.Id;

		var (name, layoutOnly) = Port switch
		{
			GraphNode.GroupPortsField => ("Edit Group Pin", true),
			GraphNode.WireLayoutField => ("Adjust Wire Bend", true),
			"Title" => ("Rename Node", true),
			"Comment" when valueNode != null && document.FindNodeOrDefault( valueNode )?.Kind == "CommentNode" => ("Edit Comment", true),
			_ when MovedNodes != null => ("Move Nodes", true),
			_ => ("Edit Graph", false)
		};
		var edit = history.Begin( name, level, valueNode, Port, layoutOnly );
		try
		{
			document.ApplyBatch( Change );
			if ( history.HasPendingChanges ) return edit;
			history.Cancel();
			return null;
		}
		catch
		{
			history.Cancel();
			throw;
		}
	}
}
