using Editor.Mcp;
using System.Threading.Tasks;

namespace Editor.ShaderGraph;

public static partial class GraphTools
{
	/// <summary>Render an unsaved graph or node output as a PNG. Set tile to see a flat UV square. Time is in seconds.</summary>
	[McpTool.ReadOnly( "shadergraph_render" )]
	public static async Task<McpResult> Render( string path, string node = null, string output = null, int size = 512, bool tile = false, float time = 0 )
	{
		var bytes = await SurfacePreview.Capture( GraphAssets.Resolve( path ), size, node, output, tile, time );
		return McpResult.Image( bytes, "image/png" );
	}

	/// <summary>Bake the graph or a chosen output to a new square PNG inside Assets. Size is 16 to 4096 pixels.</summary>
	[McpTool( "shadergraph_bake" )]
	public static Task<string> Bake( string path, string destination, int size = 1024, string node = null, string output = null, float time = 0 ) =>
		GraphAssets.Bake( GraphAssets.Resolve( path ), destination, size, node, output, time );
}
