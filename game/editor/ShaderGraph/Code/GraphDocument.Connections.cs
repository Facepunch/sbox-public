using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace Editor.ShaderGraph;

internal readonly record struct OutputSocket( string Node, string Output );

internal sealed partial class GraphDocument
{
	// Preserve a missing output name so damaged wires can be diagnosed at their input.
	internal static OutputSocket? ReadSource( JsonNode wire ) =>
		(wire as JsonObject)?["Identifier"]?.ToString() is { Length: > 0 } id ? new( id, wire["Output"]?.ToString() ) : null;

	internal static JsonObject WireField( string kind, string port, JsonNode value ) =>
		value is JsonObject field && IsWirePort( kind, port ) ? field : null;

	// An imported call's override table can itself contain arguments named Identifier and Output.
	internal static bool IsWirePort( string kind, string port )
	{
		if ( port == GraphNode.WireLayoutField ) return false;
		if ( kind == "SubgraphNode" ) return !ReservedPortName( port );

		if ( port is "Name" or "IsAttribute" or "UI" or "Min" or "Max" && ParameterPrefix( kind ) != null ) return false;

		// A malformed option is still an option, even if its object looks like a wire.
		if ( kind != null && NodeCatalog.Find( kind ) is {} definition &&
			(definition.ConstantWidth > 0 && port == "Value" || kind == "ColorRamp" && port == "Gradient" ||
				definition.HasImage && port is "UI" or "Sampler" or "Image" or "Texture" ||
				definition.Toggle?.Name == port || definition.FindChoice( port ) is { SettingsKey: null } ||
				(kind == "Branch" && SurfaceCompiler.ParameterBranch.Toggle.Name == port)) ) return false;
		return true;
	}

	internal readonly record struct GraphWire( string Source, string Output, string Target, string Input );

	// Include damaged endpoints so each operation can handle a missing output explicitly.
	private IEnumerable<GraphWire> Wires( string from = null )
	{
		foreach ( var (target, node) in byId )
			foreach ( var (input, source) in node.Inputs )
				if ( from == null || source.Node == from )
					yield return new( source.Node, source.Output, target, input );
	}

	internal IEnumerable<GraphWire> OutputWires( string from = null ) => Wires( from ).Where( wire => wire.Output is { Length: > 0 } );

	// Check the full declaration so temporarily hidden inputs (e.g. an unlit surface's normal) survive.
	internal IEnumerable<GraphDiagnostic> UnusedWires( GraphNode node ) =>
		node.UnknownInputWires( node.Kind == "SubgraphNode" ? Describe( node ) : null );

	/// <summary>Find missing endpoints and incompatible vector sizes after an import or function change.</summary>
	public string BrokenSource( GraphNode node, string port )
	{
		if ( node.Source( port ) is not {} socket ) return null;
		if ( !byId.TryGetValue( socket.Node, out var source ) ) return $"Source node '{socket.Node}' is missing.";
		if ( socket.Output is not { Length: > 0 } output ) return "The wire has no source socket.";
		var definition = Describe( source, out var error );
		if ( definition == null ) return error ?? $"No socket definition is available for {source.Kind}.";
		if ( !definition.Outputs.Contains( output ) ) return $"{source.CustomTitle ?? definition.DisplayName} has no output named '{output}'.";
		var total = AppendOverflow( node );
		if ( total == 0 ) return null;
		var width = ConnectionWidth( source.Id, output, definition.PortWidth( output, true ) );
		if ( width <= 1 ) return null; // A scalar can't be shortened.
		return port == "A" ? ChannelNodes.AppendError( width, total - width ) : ChannelNodes.AppendError( total - width, width );
	}

	/// <summary>Offer only outputs that would pass the same checks as a new wire on the canvas.</summary>
	internal IEnumerable<(string Port, string Label)> ReplacementOutputs( GraphNode node, string input )
	{
		if ( node.Source( input ) is not {} wire || !byId.TryGetValue( wire.Node, out var source ) ||
			Describe( source ) is not {} definition ) yield break;

		foreach ( var port in definition.Outputs )
			if ( port != wire.Output && ConnectionError( node.Id, input, source.Id, port ) == null )
				yield return (port, definition.PortLabel( port, true ));
	}

	// Use the instance's current ports: material settings and function signatures can change them.
	private static string MissingPort( string node, string direction, string requested, string[] available )
	{
		if ( available.Length == 0 ) return $"{node} has no {direction} sockets.";
		return $"{node} has no {direction} named '{requested}'. Available {direction}s: {string.Join( ", ", available )}.";
	}

	/// <summary>Walk upstream from the proposed source. Reaching the target would close a loop.</summary>
	public string ConnectionError( string target, string input, string source, string output ) =>
		TryConnectInput( target, input, source, output, null, apply: false );

	private string CheckConnection( string target, string input, string source, ref string output, bool restoreExisting )
	{
		var model = FindNode( target );
		var destination = Describe( model, out var targetError );
		// Extraction redirects existing wires, including material and branch inputs hidden by their current settings.
		if ( restoreExisting && destination?.Inputs.Contains( input ) != true )
			destination = NodeCatalog.Find( model.RequireKind() );
		if ( destination?.Inputs.Contains( input ) != true )
		{
			if ( string.IsNullOrEmpty( source ) )
			{
				if ( destination == null && model.Source( input ) is { Output: not null } ) return null;
				foreach ( var warning in model.UnknownInputWires( destination ) )
					if ( warning.Socket == input ) return null;
			}
			return targetError ?? (destination == null ? $"No socket definition is available for {model.Kind}."
				: MissingPort( destination.DisplayName, "input", input, destination.Inputs ));
		}
		if ( string.IsNullOrEmpty( source ) ) return null;
		var sourceNode = FindNode( source );
		if ( ResolveOutput( sourceNode, ref output, !restoreExisting, out var origin ) is {} sourceError )
			return sourceError;

		var texture = destination.Parameter( input )?.TextureInput;
		var resource = origin.TextureOutput( output );
		if ( texture != null && resource != NodeCatalog.ImageKind( texture.Kind ) )
			return texture.Kind == "TextureCube" ? "Connect a cubemap Texture output." : "Connect a 2D Texture output.";
		if ( resource != null && texture == null ) return "Use Result for sampled colors. Texture connects to function texture inputs.";
		var limit = WidthLimit( model, input );
		if ( limit == 0 ) return "Append Vector needs a valid input on each side. Repair the other input or reduce it to three components or fewer.";
		if ( limit < 4 && ConnectionWidth( source, output, origin.PortWidth( output, true ) ) > limit )
			return limit switch
			{
				1 => "Append Vector would exceed four components. Choose a single channel or use Split Vector first.",
				2 => "Append Vector would exceed four components. Choose an output with at most two components.",
				_ => "Append Vector would exceed four components. Choose an output with at most three components."
			};
		return SourceError( sourceNode, output, model, input );
	}

	// A picker opened from an output has no destination yet. Validate its source once,
	// before listing nodes that could consume it.
	internal string SourceError( GraphNode sourceNode, string output, GraphNode model = null, string input = null )
	{
		ScanDependencies( sourceNode, model );
		if ( model?.DependencyVisit == dependencyVisit )
			return $"Connecting {sourceNode.Kind}.{output} to {model.Kind}.{input} would create a cycle. Choose a source that does not depend on this node.";
		var source = sourceNode.Id;
		bool vertex = model != null && upstreamHasPixelNode && FeedsVertex( model.Id, input );
		if ( !vertex && (upstreamDomains & Domain) != 0 ) return null;
		// Hovering another socket in the same stage doesn't change the source dependencies.
		if ( checkedSource != (source, output, vertex) )
		{
			sourceErrorMessage = TraceSockets( new OutputSocket( source, output ), Domain, vertex )?.Message;
			checkedSource = (source, output, vertex);
		}
		return sourceErrorMessage;
	}

	private string ResolveOutput( GraphNode node, ref string socket, bool allowDefault, out NodeDefinition definition )
	{
		definition = Describe( node, out var error );
		if ( definition == null ) return error ?? $"No socket definition is available for {node.Kind}.";
		if ( socket == null && allowDefault )
		{
			socket = NodeDefinition.DefaultOutput( definition.Outputs, definition.DisplayName, out var choiceError );
			return choiceError;
		}
		return definition.Outputs.Contains( socket ) ? null : error ?? MissingPort( definition.DisplayName, "output", socket, definition.Outputs );
	}

	private void InvalidateConnectionTypes( bool widthsChanged = true )
	{
		if ( widthsChanged && constraints != null ) constraints.Dirty = true;
		vertexInputs = null;
		checkedSource = default;
	}

	internal void InvalidateNodeDefinitions()
	{
		InvalidateConnectionTypes();
		InvalidateFunctionStages();
		dependencySource = null;
		signatures.Clear();
		appends = nodes.Where( n => n.Kind == ChannelNodes.Append.Name ).ToHashSet();
	}

	private GraphNode dependencySource;
	private bool upstreamHasPixelNode;
	private NodeDomain upstreamDomains;
	private long dependencyVisit;
	private readonly Stack<GraphNode> pendingNodes = new();

	// Continue the same upstream search as the drag moves across sockets. A visit number
	// on each node avoids building or clearing a set of every upstream ID on each drag.
	private void ScanDependencies( GraphNode source, GraphNode target = null )
	{
		if ( dependencySource != source )
		{
			dependencySource = source;
			upstreamHasPixelNode = false;
			upstreamDomains = NodeDomain.Surface | NodeDomain.PostProcess;
			pendingNodes.Clear();
			source.DependencyVisit = ++dependencyVisit;
			pendingNodes.Push( source );
		}
		while ( target?.DependencyVisit != dependencyVisit && pendingNodes.TryPop( out var node ) )
		{
			if ( node.Kind == "SubgraphNode" )
			{
				upstreamHasPixelNode = true;
				upstreamDomains &= ~NodeDomain.OpaqueOrMasked;
			}
			else if ( node.Kind != null && FunctionGraph.Describe( node, node.Kind ) is {} type )
			{
				upstreamHasPixelNode |= type.PixelOnly || type.PixelOutputs != null || type.Toggle?.VertexRestriction != null;
				if ( type.Domain != NodeDomain.Any ) upstreamDomains &= type.Domain;
			}
			foreach ( var (_, wire) in node.Inputs )
			{
				if ( wire.Output == null || !byId.TryGetValue( wire.Node, out var upstream ) || upstream.DependencyVisit == dependencyVisit ) continue;
				upstream.DependencyVisit = dependencyVisit;
				pendingNodes.Push( upstream );
			}
		}
	}

	private HashSet<(string Node, string Port)> vertexInputs;
	private (string Node, string Port, bool Vertex) checkedSource;
	private string sourceErrorMessage;
	private readonly record struct FunctionCheck( string[] Inputs, string VertexError = null, string OpaqueError = null );
	private readonly Dictionary<(string Asset, string Output), FunctionCheck> functionChecks = new();
	private Dictionary<string, IShaderGraph> stageDocuments;
	private HashSet<string> stagePaths;

	// Prepare signatures and stage checks on the file worker. A draft or file change
	// invalidates the parsed functions before the preview can take ownership.
	private void PrepareFunctionChecks( IEnumerable<GraphNode> calls )
	{
		var surface = Domain != NodeDomain.PostProcess && MaterialOutput?.Kind == "Result";
		foreach ( var call in calls )
		{
			if ( surface ) stageDocuments ??= new( System.StringComparer.OrdinalIgnoreCase );
			if ( Describe( call ) is not {} definition || !surface ) continue;
			foreach ( var output in definition.Outputs ) CheckFunction( call, output );
		}
	}

	internal Dictionary<string, IShaderGraph> TakeOpeningFunctions()
	{
		var functions = stageDocuments;
		stageDocuments = null;
		return functions;
	}

	internal void InvalidateFunctionStages( string path = null )
	{
		if ( path != null && stagePaths?.Contains( path ) != true ) return;
		functionChecks.Clear();
		stagePaths = null;
		stageDocuments = null;
		vertexInputs = null;
		checkedSource = default;
	}

	// A vertex-safe function can also run on an opaque surface. For pixel-only returns,
	// check opaque shading separately so derivatives stay legal but Scene Color does not.
	private FunctionCheck CheckFunction( GraphNode call, string output )
	{
		var key = (call.FunctionPath, output);
		if ( functionChecks.TryGetValue( key, out var result ) ) return result;

		stageDocuments ??= new( System.StringComparer.OrdinalIgnoreCase );
		string[] Probe( NodeDomain domain, bool vertex, out string error )
		{
			error = null;
			var compiler = new SurfaceCompiler( this ) { ReadFunction = ReadStageDocument };
			try { return compiler.FunctionInputs( call, output, stageDocuments, domain, vertex ); }
			catch ( GraphCompileException e ) { error = e.Message; return null; }
		}

		var inputs = Probe( NodeDomain.Translucent, true, out var vertexError );
		string opaqueError = null;
		if ( vertexError != null ) inputs = Probe( NodeDomain.OpaqueOrMasked, false, out opaqueError );
		result = new( inputs, vertexError, opaqueError );
		return functionChecks[key] = result;
	}

	private GraphDocument ReadStageDocument( string path )
	{
		// A missing nested function is a dependency too. Creating it must clear the cached error.
		(stagePaths ??= new( System.StringComparer.OrdinalIgnoreCase )).Add( path );
		if ( stageDocuments.TryGetValue( path, out var document ) ) return (GraphDocument)document;
		var function = resolveFunctionDraft?.Invoke( path ) ?? GraphAssets.ReadShaderGraph( path );
		stageDocuments[path] = function;
		return function;
	}

	// Every candidate in a picker shares the same vertex input set. Include unplugged
	// inputs too: wiring one would make its source part of the vertex shader.
	internal bool FeedsVertex( string node, string port )
	{
		if ( vertexInputs == null )
		{
			vertexInputs = new();
			if ( Domain != NodeDomain.PostProcess && MaterialOutput is {} result )
			{
				void Add( string input )
				{
					vertexInputs.Add( (result.Id, input) );
					if ( result.Source( input ) is {} source ) TraceSockets( source, Domain, vertex: true, vertexInputs );
				}
				if ( result.Kind == "Result" ) Add( "PositionOffset" );
				else if ( result.Kind == "FunctionResult" )
					foreach ( var output in result.Returns.Declared )
						if ( output.Channel == "PositionOffset" && output.Name is {} key ) Add( key );
			}
		}
		return vertexInputs.Contains( (node, port) );
	}

	// Seed all inputs together so shared subgraphs are checked once per edit.
	private Stack<OutputSocket> pendingSockets;
	private HashSet<OutputSocket> visitedSockets;

	private void CheckInputs( GraphNode node, System.ReadOnlySpan<string> ports, NodeDomain domain, bool vertex )
	{
		var pending = pendingSockets ??= new();
		pending.Clear();
		foreach ( var port in ports )
			if ( node.Source( port ) is {} source ) pending.Push( source );

		if ( pending.Count > 0 && TraceSockets( pending, domain, vertex ) is {} issue )
			throw new GraphCompileException( issue );
	}

	private GraphDiagnostic TraceSockets( OutputSocket source, NodeDomain domain, bool vertex,
		HashSet<(string Node, string Port)> inputs = null )
	{
		var pending = pendingSockets ??= new();
		pending.Clear();
		pending.Push( source );
		return TraceSockets( pending, domain, vertex, inputs );
	}

	// Follow only inputs read by this output. Hidden branch inputs and unused channels
	// must not prevent a valid connection or a change of surface settings.
	private GraphDiagnostic TraceSockets( Stack<OutputSocket> pending, NodeDomain domain, bool vertex,
		HashSet<(string Node, string Port)> inputs = null )
	{
		var visited = visitedSockets ??= new();
		visited.Clear();
		while ( pending.TryPop( out var step ) )
		{
			if ( !visited.Add( step ) || FindNodeOrDefault( step.Node ) is not {} model || Describe( model ) is not {} definition ) continue;
			if ( !definition.Outputs.Contains( step.Output ) ) continue;
			if ( inputs == null && !definition.Supports( domain ) )
				return new( "Warning", $"{definition.DomainError} Disconnect it or change the surface settings.", step.Node, step.Output );
			if ( vertex && inputs == null && definition.RequiresPixel( step.Output ) )
				return new( "Warning", $"{definition.DisplayName}.{step.Output} is available in the pixel stage and cannot feed Position Offset.", step.Node, step.Output );
			if ( vertex && definition.Toggle is { VertexRestriction: {} restriction } toggle )
			{
				if ( inputs == null && model.Selected( toggle ) == true ) return new( "Warning", restriction, step.Node, toggle.Name );
				inputs?.Add( (step.Node, toggle.Name) );
			}
			var reads = definition.ReadsFor( step.Output );
			if ( definition.Name == "SubgraphNode" && (vertex || domain == NodeDomain.OpaqueOrMasked) )
			{
				var function = CheckFunction( model, step.Output );
				var error = vertex ? function.VertexError : function.OpaqueError;
				if ( inputs == null && error != null ) return new( "Warning", error, step.Node, step.Output );
				if ( function.Inputs != null ) reads = new( function.Inputs );
			}
			if ( reads.SourceOutput is {} sibling ) pending.Push( new( step.Node, sibling ) );
			foreach ( var port in reads.Inputs.Span )
			{
				inputs?.Add( (step.Node, port) );
				if ( model.Source( port ) is { Output: not null } endpoint )
					pending.Push( endpoint );
			}
		}
		return null;
	}

	internal void SetWire( GraphNode target, string port, OutputSocket? source )
	{
		if ( source == null && target.Bypass == port ) target.SetBypass( this, null );
		History.SetWire( this, target, port, source );
	}

	public void Connect( string target, string input, string source, string output ) =>
		ConnectInput( target, input, source, output );

	private void ConnectInput( string target, string input, string source, string output, string level = null )
	{
		if ( TryConnectInput( target, input, source, output, level, apply: true ) is {} error )
			throw new InvalidDataException( error );
	}

	/// <summary>Split the visible wire in one edit. Normal connection rules also propagate a shared group pin.</summary>
	internal GraphNode InsertReroute( GraphNode target, string port, Vector2 position )
	{
		if ( string.IsNullOrWhiteSpace( port ) || target.Source( port ) is not {} source )
			throw new InvalidDataException( "Choose a connected input." );
		// The wire is visible on the innermost canvas containing both endpoints.
		var origin = FindNode( source.Node );
		var level = target.GroupId;
		while ( level != null && !Inside( level, origin ) ) level = FindGroup( level ).GroupId;

		var node = AddNode( "Reroute", level, position );
		ConnectInput( node.Id, "Input", source.Node, source.Output, level );
		ConnectInput( target.Id, port, node.Id, "Result", level );
		if ( History.PendingEdit is {} edit ) edit.VisibleNodes = (level, [], [node.Id]);
		return node;
	}

	/// <summary>Reconnect every destination, including hidden inputs, before removing the relay.</summary>
	internal void DissolveReroute( GraphNode node )
	{
		if ( node.Kind != "Reroute" || node.Source( "Input" ) is not {} source )
			throw new InvalidDataException( "Choose a reroute with a connected input." );
		foreach ( var wire in Wires( node.Id ) )
			RestoreConnection( wire.Target, wire.Input, source.Node, source.Output );
		RemoveSelection( [node.Id] );
	}

	// The caller already enumerated each destination, including temporarily inactive sockets.
	private void RestoreConnection( string target, string input, string source, string output )
	{
		if ( CheckConnection( target, input, source, ref output, restoreExisting: true ) is {} reason ) throw new InvalidDataException( reason );
		SetWire( FindNode( target ), input, new( source, output ) );
	}
}
