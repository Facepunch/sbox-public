using Editor.Mcp;
using System;
using System.Threading.Tasks;

namespace Editor.ShaderGraph;

public static partial class GraphTools
{
	/// <summary>Check source generation and reachable image references, including every declared function output. Reports image issues alongside generation errors or unused-wire warnings.</summary>
	[McpTool.ReadOnly( "shadergraph_validate" )]
	public static Task<GraphDiagnostic[]> ValidateAsync( string path ) => GraphCheck.ValidateAsync( path );

	public static GraphDiagnostic[] Validate( string path )
	{
		try
		{
			var check = new GraphCheck( path );
			check.Generate();
			return check.Validate();
		}
		catch ( Exception e ) { return [GraphDiagnostic.From( e )]; }
	}

	public sealed record CompileResult( string Revision, bool Compiled, GraphDiagnostic[] Diagnostics, ShaderStatistics Statistics = null );

	/// <summary>Compile the final surface or post-process shader in Borealis without saving. For a function, validate all returns and compile the material preview.
	/// Supply a node ID to preview its sole output or Result, including disconnected nodes. Specify output to choose another socket. Returns the checked revision, errors and warnings. Statistics count generated locals, material image reads, bindings and specialization flags before GPU optimization. CompileMs includes queue and cache time. A successful compile can still have warnings.</summary>
	[McpTool.ReadOnly( "shadergraph_compile" )]
	public static async Task<CompileResult> Compile( string path, string node = null, string output = null )
	{
		GraphCheck check = null;
		try
		{
			check = new( path );
			var shader = await Task.Run( () => check.Generate( true, node, output ) );
			var diagnostics = await check.CompileAsync( shader );
			return new( check.Revision, !check.HasErrors, diagnostics, check.Statistics );
		}
		catch ( Exception e ) { return new( check?.Revision, false, [GraphDiagnostic.From( e )] ); }
	}
}
