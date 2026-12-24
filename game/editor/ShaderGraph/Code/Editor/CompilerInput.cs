using System;
using System.Collections.Generic;
using System.IO;

namespace Editor.ShaderGraph;

// One request owns its graph snapshots across source generation and diagnostics.
internal sealed class CompilerInput
{
	public readonly string Path;
	private IShaderGraph root;
	private Dictionary<string, IShaderGraph> Functions => field ??= new( StringComparer.OrdinalIgnoreCase );
	public string Revision { get; private set; }
	public string PendingEdit { get; }

	public CompilerInput( string path, bool projectOnly = true )
	{
		Path = GraphAssets.Resolve( path, projectOnly );
		var page = ShaderGraphWindow.FindOpenGraph( Path );
		root = page?.CaptureCompilerInput();
		Revision = page?.CurrentRevision;
		PendingEdit = page?.PendingEdit;
		// A disk dependency may itself call a draft. Only skip when the root has no calls at all.
		if ( page != null && !page.Document.HasFunctionCalls ) return;
		foreach ( var draft in ShaderGraphWindow.OpenFunctionDrafts() )
		{
			if ( draft == page ) continue;
			Functions.Add( draft.FilePath, draft.CaptureCompilerInput() );
		}
	}

	public IShaderGraph ReadFunction( string path )
	{
		if ( Functions.TryGetValue( path, out var graph ) ) return graph;
		return Functions[path] = GraphAssets.ReadShaderGraph( path );
	}

	public IShaderGraph Open( bool identifyRevision = false )
	{
		if ( root == null )
		{
			var asset = GraphAssets.ReadAsset( Path );
			root = GraphDocument.Parse( asset, prepareLayout: false );
			if ( identifyRevision ) Revision = GraphAssets.AssetRevision( asset );
		}
		if ( Path.EndsWith( ".shdrfunc", StringComparison.OrdinalIgnoreCase ) )
			Functions[Path] = root;
		return root;
	}

	internal IEnumerable<GraphDiagnostic> Warnings( GraphNode node )
	{
		var signature = node.Kind == "SubgraphNode" && node.Inputs.Count > 0
			? GraphDocument.ReadSignature( node.FunctionPath, open: ReadCall ).Definition : null;
		return node.Warnings( signature );
	}

	private IShaderGraph ReadCall( string asset ) => ReadFunction( GraphDocument.ResolveFunctionPath( asset ) );

	public string GenerateExport( string destination )
	{
		var document = Open();
		if ( document.MaterialOutput?.Kind == "FunctionResult" )
			throw new InvalidDataException( "Export a surface graph that calls the function." );
		return new SurfaceCompiler( document ) { ReadFunction = ReadFunction }.Generate( GraphAssets.SurfaceName( destination ) );
	}
}
