using Editor.Mcp;
using System;
using System.Threading.Tasks;

namespace Editor.ShaderGraph;

public static partial class GraphTools
{
	/// <summary>Assign a function output to a material preview channel such as Albedo or Roughness.
	/// Inspect the function for availablePreviewChannels. This replaces the previous assignment to that channel. Omit channel to clear the output's assignment.</summary>
	[McpTool( "shadergraph_set_function_preview_channel" )]
	public static Task<string> SetFunctionPreviewChannel( string path, string revision, string output, string channel = null ) =>
		EditAsync( path, revision, doc => doc.SetFunctionPreviewChannel( output, channel ), port: "PreviewChannel" );

	private static NumberKind? PortKind( string kind ) => kind?.ToLowerInvariant() switch
	{
		null => null,
		"float" => NumberKind.Float,
		"int" => NumberKind.Int,
		"bool" => NumberKind.Bool,
		_ => throw new ArgumentException( "Choose Float, Int or Bool." )
	};

	/// <summary>Resize a function output by stable socket key. Omit kind to keep the current numeric type. Converting a texture to a numeric port requires kind.
	/// Float supports widths 1-4, Int 1-3 and Bool 1.
	/// A narrower return keeps the leading components. Widening repeats a scalar or pads a vector with zeros.</summary>
	[McpTool( "shadergraph_set_function_output_width" )]
	public static Task<string> SetFunctionOutputWidth( string path, string revision, string output, int width, string kind = null ) =>
		EditAsync( path, revision, doc => doc.SetFunctionOutputWidth( output, width, PortKind( kind ) ), port: "OutputType" );

	/// <summary>Rename a function output using its stable socket key. Existing calls retain their connections.</summary>
	[McpTool( "shadergraph_rename_function_output" )]
	public static Task<string> RenameFunctionOutput( string path, string revision, string output, string name ) =>
		EditAsync( path, revision, doc => doc.RenameFunctionOutput( output, name ), port: "OutputLabel" );

	/// <summary>Resize a SubgraphInput. Omit kind to keep the current numeric type. Converting a texture to a numeric port requires kind.
	/// Float supports widths 1-4, Int 1-3 and Bool 1.
	/// Existing caller wires and overrides stay on the same socket. Narrowing keeps the first channels, widening repeats a scalar or pads a vector with zeros.</summary>
	[McpTool( "shadergraph_set_function_input_width" )]
	public static Task<string> SetFunctionInputWidth( string path, string revision, string node, int width, string kind = null ) =>
		EditAsync( path, revision, doc => doc.SetFunctionInputWidth( doc.FindNode( node ), width, PortKind( kind ) ), node, "InputType" );

	/// <summary>Rename the visible input socket. Its connection key stays stable in existing and future callers.</summary>
	[McpTool( "shadergraph_rename_function_input" )]
	public static Task<string> RenameFunctionInput( string path, string revision, string node, string name ) =>
		EditAsync( path, revision, doc => doc.RenameFunctionInput( doc.FindNode( node ), name ), node, "InputLabel" );

	/// <summary>Group a function input under a collapsible heading on callers. Pass an empty section to ungroup it.</summary>
	[McpTool( "shadergraph_set_function_input_section" )]
	public static Task<string> SetFunctionInputSection( string path, string revision, string node, string section ) =>
		EditAsync( path, revision, doc => doc.SetFunctionInputSection( doc.FindNode( node ), section ), node, "InputSection" );

	/// <summary>Replace the asset referenced by one or more call nodes. Used socket names must exist in the replacement. The combined change cannot create or worsen an Append Vector overflow.</summary>
	[McpTool( "shadergraph_replace_function" )]
	public static async Task<string> ReplaceFunction( string path, string revision, string[] nodes, string function )
	{
		var reference = await GraphAssets.LoadFunctionAsync( GraphAssets.Resolve( path ), function );
		return await EditAsync( path, revision, doc => doc.ReplaceFunction( reference, nodes ) );
	}

	/// <summary>Create a .shdrfunc with one input wired to one output. Choose kind Float (default, width 1-4), Int (1-3) or Bool (1).</summary>
	[McpTool( "shadergraph_create_function" )]
	public static async Task<object> CreateFunctionAsync( string path, string input = "Input", string output = "Result", int width = 1, float[] defaults = null, string kind = null )
	{
		var doc = NewFunction( path, input, output, width, defaults, kind, out var inputNode );
		return new { revision = await GraphAssets.CreateAsync( GraphAssets.Resolve( path ), doc ), inputNode, outputNode = doc.MaterialOutput.Id };
	}

	public static object CreateFunction( string path, string input = "Input", string output = "Result", int width = 1, float[] defaults = null, string kind = null )
	{
		var doc = NewFunction( path, input, output, width, defaults, kind, out var inputNode );
		return new { revision = GraphAssets.Save( GraphAssets.Resolve( path ), doc, null ).Revision, inputNode, outputNode = doc.MaterialOutput.Id };
	}

	private static GraphDocument NewFunction( string path, string input, string output, int width, float[] defaults, string kind, out string inputNode )
	{
		if ( !path.EndsWith( ".shdrfunc", StringComparison.OrdinalIgnoreCase ) )
			throw new ArgumentException( "Use a .shdrfunc filename." );
		return GraphDocument.CreateFunction( input, output, width, defaults, out inputNode, PortKind( kind ) ?? NumberKind.Float );
	}

	/// <summary>Declare a numeric function input and return its node ID. Choose kind Float (default, width 1-4), Int (1-3) or Bool (1). Use the editor for texture inputs.
	/// Set exposeAs to wire it to a named output in the same edit, including the first output of an empty function.</summary>
	[McpTool( "shadergraph_add_function_input" )]
	public static async Task<object> AddFunctionInput( string path, string revision, string name, int width = 1, float[] defaults = null, string exposeAs = null, string kind = null )
	{
		string id = null;
		var next = await EditAsync( path, revision, doc =>
		{
			id = doc.AddFunctionInput( name, width, defaults, PortKind( kind ) ?? NumberKind.Float ).Id;
			if ( exposeAs != null ) doc.AddFunctionOutput( exposeAs, null, id, "Result" );
		} );
		return new { revision = next, id };
	}

	/// <summary>Remove a function output and its return wire by stable socket key. Existing caller assets retain their connections for repair.</summary>
	[McpTool( "shadergraph_remove_function_output" )]
	public static Task<string> RemoveFunctionOutput( string path, string revision, string output ) =>
		EditAsync( path, revision, doc => doc.RemoveFunctionOutput( output ), port: "FunctionOutputs" );

	/// <summary>Repair a function's output list. Preserve its declarations and wires, assign missing socket names and remove non-object entries.</summary>
	[McpTool( "shadergraph_repair_function_outputs" )]
	public static Task<string> RepairFunctionOutputs( string path, string revision ) =>
		EditAsync( path, revision, doc => doc.RepairFunctionOutputs() );

	/// <summary>Restore inherited defaults on a function call whose override table is malformed.</summary>
	[McpTool( "shadergraph_repair_function_overrides" )]
	public static Task<string> RepairFunctionOverrides( string path, string revision, string node ) =>
		EditAsync( path, revision, doc => doc.RepairFunctionOverrides( doc.FindNode( node ) ), node, "DefaultValues" );

	/// <summary>Expose a node output on a reusable function. Width and kind default to the source. Float supports widths 1-4, Int 1-3 and Bool 1.
	/// For a texture socket, omit both width and kind. Omit output to use the node's only socket or its Result socket.</summary>
	[McpTool( "shadergraph_add_function_output" )]
	public static Task<string> AddFunctionOutput( string path, string revision, string name, string fromNode, int? width = null, string output = null, string kind = null ) =>
		EditAsync( path, revision, doc => doc.AddFunctionOutput( name, width, fromNode, output, PortKind( kind ) ) );
}
