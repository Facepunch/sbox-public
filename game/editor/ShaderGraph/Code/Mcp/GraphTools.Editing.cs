using Editor.Mcp;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Editor.ShaderGraph;

public static partial class GraphTools
{
	/// <summary>Create a Textured Surface, Rim Light, Weathered Metal, Line, Sprite or Screen Tint graph.</summary>
	[McpTool( "shadergraph_create_from_template" )]
	public static Task<string> CreateFromTemplate( string path, string template )
	{
		if ( !path.EndsWith( ".shdrgrph", StringComparison.OrdinalIgnoreCase ) ) throw new ArgumentException( "Choose a .shdrgrph file." );
		return GraphAssets.CreateAsync( GraphAssets.Resolve( path ), GraphTemplates.Create( template ) );
	}

	/// <summary>Save the surface and create a material using its shader defaults. Never overwrites a material.</summary>
	[McpTool( "shadergraph_create_material" )]
	public static async Task<object> CreateMaterial( string path, string revision, string destination = null )
	{
		var graph = GraphAssets.Resolve( path );
		if ( !Read( graph, false ).Document.CanCreateMaterial ) throw new ArgumentException( "Choose a surface or sky graph." );
		var next = await SaveAsync( graph, revision );
		var file = await GraphAssets.CreateMaterial( graph, destination );
		return new { revision = next, file };
	}

	/// <summary>Supply one Slang function for a CustomSlang node. Surface and sky graphs allow quoted #include directives above it. Return bool, float through float4 or int through int3, or use void with named out parameters of those types. Inputs also accept Texture2D, Texture3D, TextureCube and Texture2DArray.</summary>
	[McpTool( "shadergraph_set_slang" )]
	public static Task<string> SetSlang( string path, string revision, string node, string source ) =>
		EditAsync( path, revision, doc => doc.FindNode( node ).SetSlang( doc, source ), node, "Slang" );

	/// <summary>Find direct and nested callers of a saved function in project assets.</summary>
	[McpTool.ReadOnly( "shadergraph_find_usages" )]
	public static Task<string[]> FindUsages( string path )
	{
		var file = GraphAssets.Resolve( path );
		return Task.Run( () => GraphAssets.FindUsages( file ) );
	}

	/// <summary>List unreachable operations. Keep declarations, comments and public inputs.</summary>
	[McpTool( "shadergraph_find_unused" )]
	public static object FindUnused( string path )
	{
		var graph = Read( path, false );
		return new { revision = graph.Revision, nodes = graph.Document.UnusedNodes().Select( n => n.Id ).ToArray() };
	}

	/// <summary>Remove unreachable operations in the document in one undo step.</summary>
	[McpTool( "shadergraph_remove_unused" )]
	public static Task<string> RemoveUnused( string path, string revision ) =>
		EditAsync( path, revision, doc => { if ( doc.UnusedNodes() is { Length: > 0 } nodes ) doc.Remove( nodes ); } );

	/// <summary>Pass the first connected input through a single-output operation, keeping its connections.</summary>
	[McpTool( "shadergraph_mute" )]
	public static Task<string> Mute( string path, string revision, string node, bool muted = true ) =>
		EditAsync( path, revision, doc => doc.SetMuted( doc.FindNode( node ), muted ) );

	/// <summary>Replace an operation while keeping its wired ports. Returns the replacement's ID.</summary>
	[McpTool( "shadergraph_replace_node" )]
	public static async Task<object> ReplaceNode( string path, string revision, string node, string type )
	{
		string id = null;
		var next = await EditAsync( path, revision, doc => id = doc.ReplaceNode( doc.FindNode( node ), type ).Id );
		return new { revision = next, id };
	}

	/// <summary>Insert a disconnected node on the wire feeding target.input.</summary>
	[McpTool( "shadergraph_insert_on_wire" )]
	public static Task<string> InsertOnWire( string path, string revision, string node, string target, string input ) =>
		EditAsync( path, revision, doc => doc.InsertOnWire( doc.FindNode( node ), doc.FindNode( target ), input ) );
}
