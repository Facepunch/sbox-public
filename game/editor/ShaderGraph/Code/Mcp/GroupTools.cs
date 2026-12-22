using Editor.Mcp;
using System.Linq;
using System.Threading.Tasks;

namespace Editor.ShaderGraph;

public static partial class GraphTools
{
	/// <summary>Duplicate sibling nodes and their descendants in one edit. Only internal connections are copied.
	/// Omit both offsets to find a free row. With an explicit offset, a missing axis defaults to 32.
	/// Returns old-to-new IDs for wiring.</summary>
	[McpTool( "shadergraph_duplicate_nodes" )]
	public static async Task<object> DuplicateNodes( string path, string revision, string[] nodes, float? offsetX = null, float? offsetY = null )
	{
		System.Collections.Generic.Dictionary<string, string> ids = null;
		var next = await EditAsync( path, revision, doc => ids = doc.Duplicate( nodes, offsetX, offsetY ) );
		return new { revision = next, ids };
	}

	/// <summary>Collapse sibling nodes into a named, enterable group while retaining their original connections.</summary>
	[McpTool( "shadergraph_group" )]
	public static async Task<object> Group( string path, string revision, string name, string[] nodes )
	{
		string id = null;
		var next = await EditAsync( path, revision, doc => id = doc.Group( name, nodes ) );
		return new { revision = next, id };
	}

	/// <summary>Enter a group. Pins identify the child socket to pass to shadergraph_connect. Width is the declared component count.
	/// Output pins also report resolvedWidth for the current wiring (zero if unresolved). Inputs and outputs list the active crossing wires.</summary>
	[McpTool.ReadOnly( "shadergraph_inspect_group" )]
	public static Task<object> InspectGroupAsync( string path, string group ) =>
		InspectAsync( path, graph => DescribeGroup( graph, group ) );

	public static object InspectGroup( string path, string group ) => DescribeGroup( Read( path ), group );

	private static object DescribeGroup( GraphRead graph, string group )
	{
		var (doc, revision, unsaved, pendingEdit) = graph;
		var boundary = doc.Boundary( group );
		return new { revision, unsaved, pendingEdit, nodes = doc.Children( group ).ToArray(), boundary.Inputs, boundary.Outputs,
			inputPins = boundary.InputPins.ToArray(), outputPins = graph.OutputPins( boundary ), availablePins = boundary.Choices().ToArray() };
	}

	/// <summary>Expose or rename a child socket on a group. Omit name for an automatic label.
	/// Set visible=false to hide a disconnected pin. Connections keep their original child IDs.</summary>
	[McpTool( "shadergraph_set_group_pin" )]
	public static Task<string> SetGroupPin( string path, string revision, string group, string node, string port, bool output, string name = null, bool visible = true ) =>
		EditAsync( path, revision, doc => doc.SetGroupPort( group, node, port, output, name, visible ), port: GraphNode.GroupPortsField );

	/// <summary>Feed another free child input from an existing group input. Use the pin and destination IDs from inspect_group.
	/// Set connected=false to detach only the specified destination. Other branches keep their wiring.</summary>
	[McpTool( "shadergraph_link_group_input" )]
	public static Task<string> LinkGroupInput( string path, string revision, string group, string node, string port, string target, string input, bool connected = true ) =>
		EditAsync( path, revision, doc => doc.LinkGroupInput( group, node, port, target, input, connected ) );

	/// <summary>Move an existing group pin to another available child socket, retaining the external wiring and any custom label.</summary>
	[McpTool( "shadergraph_replace_group_pin" )]
	public static Task<string> ReplaceGroupPin( string path, string revision, string group, string node, string port, bool output, string newNode, string newPort ) =>
		EditAsync( path, revision, doc => doc.ReplaceGroupPort( group, node, port, new( newNode, newPort, output ) ) );

	/// <summary>Rename a group in place, preserving its children and exposed sockets.</summary>
	[McpTool( "shadergraph_rename_group" )]
	public static Task<string> RenameGroup( string path, string revision, string group, string name ) =>
		EditAsync( path, revision, doc => doc.RenameGroup( group, name ), group, "Title" );

	/// <summary>Dissolve a group and put its children back in the parent graph.</summary>
	[McpTool( "shadergraph_ungroup" )]
	public static Task<string> Ungroup( string path, string revision, string group ) =>
		EditAsync( path, revision, doc => doc.Ungroup( [group] ) );
}
