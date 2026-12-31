using System.Collections.Generic;
using System.Linq;

namespace Editor.ShaderGraph;

internal interface IShaderGraph
{
	SurfaceSettings Surface { get; }
	bool IsSubgraph { get; }
	bool UsesLegacyTextureKeys { get; }
	(string Name, string Description) FunctionInfo { get; }
	GraphNode MaterialOutput { get; }
	IEnumerable<GraphNode> Nodes { get; }
	IEnumerable<GraphNode> WarningNodes => Nodes;
	GraphNode FindNode( string id );
	GraphNode FindNodeOrDefault( string id );
}

/// <summary>A save or function preview owns its node list. Edits that leave the node IDs
/// in order can share the lookup table with every snapshot still being compiled.</summary>
internal sealed class GraphSnapshot : IShaderGraph
{
	private readonly GraphNode[] nodes;
	private readonly Dictionary<string, int> index;
	private readonly int outputCount;
	private readonly string output;

	public SurfaceSettings Surface { get; }
	public bool IsSubgraph { get; }
	public bool UsesLegacyTextureKeys { get; }
	public (string Name, string Description) FunctionInfo { get; }
	public IEnumerable<GraphNode> Nodes => nodes;
	public GraphNode MaterialOutput => outputCount switch
	{
		0 => null,
		1 => FindNode( output ),
		_ => throw GraphDocument.MultipleOutputs( output )
	};
	public GraphNode FindNode( string id ) => nodes[index[id]];
	public GraphNode FindNodeOrDefault( string id ) => index.TryGetValue( id, out var i ) ? nodes[i] : null;

	public GraphSnapshot( GraphDocument document, GraphSnapshot previous = null )
	{
		Surface = document.Surface;
		IsSubgraph = document.IsSubgraph;
		UsesLegacyTextureKeys = document.UsesLegacyTextureKeys;
		FunctionInfo = document.FunctionInfo;
		outputCount = document.OutputNodes.Count;
		if ( outputCount > 0 ) output = document.OutputNodes[0].Id;

		nodes = new GraphNode[document.NodeCount];
		bool sameOrder = previous?.nodes.Length == nodes.Length;
		int i = 0;
		foreach ( var node in document.NodeModels )
		{
			if ( sameOrder && previous.nodes[i].Id != node.Id ) sameOrder = false;
			var copy = sameOrder ? previous.nodes[i] : previous?.FindNodeOrDefault( node.Id );
			nodes[i++] = copy != null && copy.SnapshotRevision == node.SnapshotRevision && copy.Kind == node.Kind
				? copy : node.Snapshot( document.History.Recording );
		}

		if ( sameOrder ) index = previous.index;
		else
		{
			index = new( nodes.Length );
			for ( int j = 0; j < nodes.Length; ++j ) index.Add( nodes[j].Id, j );
		}
	}
}

/// <summary>The viewport owns its mutable graph. Only edited nodes cross to its worker after opening.</summary>
internal sealed class PreviewGraph : IShaderGraph
{
	private readonly Dictionary<string, GraphNode> nodes;
	private Dictionary<string, GraphDiagnostic> warnings;
	private int warningGeneration;
	public GraphDiagnostic FirstWarning
	{
		get
		{
			// Only the viewport needs this index. Build it on the worker, including after a node factory reload.
			var generation = GraphAssets.CompilerGeneration;
			if ( warnings == null || generation != warningGeneration )
			{
				warnings = new();
				foreach ( var (id, node) in nodes ) UpdateWarning( id, node );
				warningGeneration = generation;
			}
			return warnings.Values.FirstOrDefault();
		}
	}

	public SurfaceSettings Surface { get; private set; }
	public bool IsSubgraph { get; }
	public bool UsesLegacyTextureKeys { get; }
	public (string Name, string Description) FunctionInfo { get; }
	public IEnumerable<GraphNode> Nodes => nodes.Values;
	private readonly HashSet<string> materialOutputs = new();
	public GraphNode MaterialOutput => materialOutputs.Count switch
	{
		0 => null,
		1 => FindNode( materialOutputs.First() ),
		_ => throw GraphDocument.MultipleOutputs( materialOutputs.First() )
	};
	public GraphNode FindNode( string id ) => nodes[id];
	public GraphNode FindNodeOrDefault( string id ) => nodes.GetValueOrDefault( id );

	internal PreviewGraph( GraphSnapshot source )
	{
		Surface = source.Surface;
		IsSubgraph = source.IsSubgraph;
		UsesLegacyTextureKeys = source.UsesLegacyTextureKeys;
		FunctionInfo = source.FunctionInfo;
		nodes = source.Nodes.ToDictionary( node => node.Id, node => node.CopyForCompiler() );
		foreach ( var node in nodes.Values )
			if ( node.IsOutput ) materialOutputs.Add( node.Id );
	}

	// The preview displays one repair at a time. Recheck only nodes copied into this snapshot.
	private void UpdateWarning( string id, GraphNode node )
	{
		if ( node != null && node.Warnings().FirstOrDefault() is {} warning )
			warnings[id] = warning;
		else warnings.Remove( id );
	}

	public void Apply( SurfaceSettings surface, Dictionary<string, GraphNode> changes )
	{
		Surface = surface;
		foreach ( var (id, node) in changes )
		{
			if ( warnings != null ) UpdateWarning( id, node );
			if ( node == null ) nodes.Remove( id );
			else nodes[id] = node;
			if ( node?.IsOutput == true ) materialOutputs.Add( id );
			else materialOutputs.Remove( id );
		}
	}
}

// Compilers resolve each node on first use. Keep lazy node caches private to the request
// without copying disconnected branches when generating a single output.
internal sealed class WorkerGraph( GraphSnapshot snapshot ) : IShaderGraph
{
	private readonly Dictionary<GraphNode, GraphNode> copies = new();
	public SurfaceSettings Surface => snapshot.Surface;
	public bool IsSubgraph => snapshot.IsSubgraph;
	public bool UsesLegacyTextureKeys => snapshot.UsesLegacyTextureKeys;
	public (string Name, string Description) FunctionInfo => snapshot.FunctionInfo;
	public GraphNode MaterialOutput => Copy( snapshot.MaterialOutput );
	public IEnumerable<GraphNode> Nodes => snapshot.Nodes.Select( Copy );

	// Warning checks only read captured wires, return names and material metadata.
	// Don't populate the compiler's private node cache for disconnected branches.
	public IEnumerable<GraphNode> WarningNodes => snapshot.Nodes;
	public GraphNode FindNode( string id ) => Copy( snapshot.FindNode( id ) );
	public GraphNode FindNodeOrDefault( string id ) => Copy( snapshot.FindNodeOrDefault( id ) );

	private GraphNode Copy( GraphNode node )
	{
		if ( node == null ) return null;
		if ( copies.TryGetValue( node, out var copy ) ) return copy;
		return copies[node] = node.CopyForCompiler();
	}
}
