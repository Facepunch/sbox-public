using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Editor.ShaderGraph;

[Sandbox.SkipHotload]
internal static class FunctionGraph
{
	internal static IEnumerable<string> Calls( IEnumerable<GraphNode> nodes ) =>
		nodes.Where( n => n.Kind == "SubgraphNode" ).Select( n => n.FunctionPath ?? throw new InvalidDataException( "Missing SubgraphPath." ) );

	// Each legacy spelling has its own default-value key, even when its Slang width is identical.
	private static readonly Dictionary<string, NodeDefinition> inputTypes = new (string Name, int Width)[]
	{
		("float", 1), ("Float", 1), ("Single", 1), ("Float2", 2), ("Vector2", 2),
		("Float3", 3), ("Vector3", 3), ("Vector4", 4), ("Color", 4),
		("Bool", 1), ("Int", 1), ("Int2", 2), ("Int3", 3),
		("Texture2D", 0), ("TextureCube", 0), ("Texture3D", 0), ("Texture2DArray", 0)
	}.ToDictionary( t => t.Name, t => DefineInput( t.Name, t.Width ) );
	// An unsupported type is unresolved. Its preview wire must not decide the function signature.
	private static readonly NodeDefinition unresolvedInput = DefineInput( "", 0 ) with { OutputWidths = [0] };

	internal static string TextureKind( string type ) => type is "Texture2D" or "TextureCube" or "Texture3D" or "Texture2DArray" ? NodeCatalog.ImageKind( type ) : null;
	internal static string TextureType( string kind ) => kind == "TextureSampler" ? "Texture2D" : kind;

	internal static NumberKind Kind( string type ) => type switch
	{
		"Bool" => NumberKind.Bool,
		"Int" or "Int2" or "Int3" => NumberKind.Int,
		_ => NumberKind.Float
	};

	private static NodeDefinition DefineInput( string type, int width )
	{
		if ( TextureKind( type ) is {} texture )
			return new( "SubgraphInput", ["PreviewInput"], ["Result"], Parameters: [new ShaderInput( "PreviewInput", 0 ) { TextureKind = texture }], OutputWidths: [0] )
			{
				TextureOutputs = [new ShaderInput( "Result", 0 ) { TextureKind = texture }],
				Description = "Receive a texture from the caller. Connect Preview Input to test it inside this function."
			};

		var fallback = new ShaderInput( "Default", width, type == "Color" ? "1" : "0", "Default" + type ) { Kind = Kind( type ) };
		return new( "SubgraphInput", ["PreviewInput"], ["Result"], (compiler, input, _) => compiler.FunctionInput( input, fallback ),
			InputWidth: width, ResultWidth: width, Parameters: width > 0 ? [fallback] : [] )
		{ Description = "Receive a value from the calling graph. Connect Preview Input to test it inside this function." };
	}

	internal static NodeDefinition InputSockets( string type ) => inputTypes.GetValueOrDefault( type, unresolvedInput );

	public static int PortWidth( string type ) => type == null ? 0 : inputTypes.GetValueOrDefault( type )?.ResultWidth ?? 0;

	internal static NodeDefinition DescribeInterface( IShaderGraph graph )
	{
		if ( graph.MaterialOutput is not { Kind: "FunctionResult" } result )
			throw new InvalidDataException( "The shader function needs a Function Result node." );
		var parameters = ValidateInterface( graph, result, allowEmptyOutputs: false );
		var (names, widths, labels, kinds, textures) = ReturnSockets( result.Returns, output: true );
		return new( "SubgraphNode", parameters.Select( p => p.Name ).ToArray(), names, Parameters: parameters, Title: graph.FunctionInfo.Name,
			InputWidths: parameters.Select( p => p.Width ).ToArray(), OutputWidths: widths ) { PortLabels = labels, ReturnKinds = kinds, TextureOutputs = textures, Description = graph.FunctionInfo.Description };
	}

	// The key survives texture renames. Each call can pass a different image to the same sampler.
	internal static string TextureSocket( string id ) => "Texture_" + id;
	internal static ShaderInput TextureArgument( GraphNode node ) => new( TextureSocket( node.Id ), 0 )
	{
		Label = node.TextureName, TextureInput = node, TextureKind = NodeCatalog.ImageKind( node.Kind ),
		Description = "Connect a Texture output or leave empty to use the function's image."
	};

	// Validating a function for save does not need the caller's pin lists or display labels.
	internal static ShaderInput[] ValidateInterface( IShaderGraph graph, GraphNode result, bool allowEmptyOutputs )
	{
		var used = new HashSet<string>();
		var parameters = new List<ShaderInput>();
		var inputs = graph.Nodes.Where( n => n.Kind == "SubgraphInput" ).OrderBy( n => n.Declaration.Order );
		foreach ( var node in inputs )
			Add( node, node.FunctionArgument( parameters.Count ) );

		foreach ( var node in graph.Nodes )
		{
			if ( node.Kind is null or "Texture3D" or "Texture2DArray" || NodeCatalog.Find( node.Kind )?.HasImage != true ) continue;
			if ( node.SelectedIndex( SurfaceCompiler.SourceChoice ) == (int)TextureSource.Input )
				Add( node, TextureArgument( node ) );
		}

		void Add( GraphNode node, ShaderInput input )
		{
			if ( !used.Add( input.Name ) ) throw GraphCompileException.At( node.Id, "InputName", $"Duplicate function input '{input.Name}'." );
			parameters.Add( input );
		}

		result.Returns.Validate( allowEmptyOutputs );
		return parameters.ToArray();
	}

	// Returns are inputs on the result node and outputs on every call to the function.
	private static (string[], int[], Dictionary<(string, bool), string>, NumberKind[], ShaderInput[]) ReturnSockets( FunctionReturns ports, bool output )
	{
		var names = new string[ports.NamedCount];
		var widths = new int[ports.NamedCount];
		var kinds = new NumberKind[ports.NamedCount];
		Dictionary<(string, bool), string> labels = null;
		List<ShaderInput> textures = null;
		int socket = 0;
		for ( int i = 0; i < ports.Count; i++ )
		{
			ref readonly var port = ref ports[i];
			if ( port.Name == null ) continue; // Keep readable ports visible during import repairs.
			if ( TextureKind( port.Type ) is {} texture )
				(textures ??= new()).Add( new( port.Name, 0 ) { TextureKind = texture, IsRequired = true } );
			names[socket] = port.Name;
			kinds[socket] = port.Kind;
			widths[socket++] = port.Width;
			if ( port.Label != null ) (labels ??= new())[(port.Name, output)] = port.Label;
		}
		return (names, widths, labels, kinds, textures?.ToArray());
	}

	public static NodeDefinition Describe( GraphNode node, string kind )
	{
		if ( kind == "CustomSlang" ) return node.CustomOperation;
		if ( kind == "MultiSwitch" ) return node.MultiSwitch;
		if ( kind == "ComponentMask" ) return ChannelNodes.DescribeMask( node );
		if ( kind == "Branch" && !string.IsNullOrWhiteSpace( node.ParameterName ) ) return SurfaceCompiler.ParameterBranch;
		return kind is "FunctionResult" or "SubgraphInput" ? node.FunctionSockets : NodeCatalog.Find( kind );
	}

	internal static NodeDefinition ReadSockets( GraphNode node )
	{
		if ( node.Kind == "SubgraphInput" )
			return InputSockets( node.Declaration.Type );

		var (names, widths, labels, kinds, textures) = ReturnSockets( node.Returns, output: false );
		return new( node.Kind, names, [], InputWidths: widths, Parameters: textures ) { PortLabels = labels, ReturnKinds = kinds };
	}
}
