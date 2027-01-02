using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Editor.ShaderGraph;

internal sealed partial class SurfaceCompiler
{
	internal sealed class FunctionSlots
	{
		public readonly Dictionary<(string Node, string Port), string> Body = new();
		// A call has its own uniform even when it currently follows the shared default.
		public Dictionary<string, (string LocalCall, ShaderInput Input)> Defaults;
	}

	private readonly FunctionSlots slots;

	private sealed record Function( string Name, string Output, int Width, NumberKind Kind, SurfaceCompiler Body )
	{
		public BoundTexture? Texture { get; init; }
		public bool ForwardsArgument => Name == null;
		public OrderedDictionary<string, ShaderInput> Arguments => Body.arguments;
		public FunctionSlots Slots => Body.slots;
	}

	// One compilation owns its dependency snapshots. Nested and repeated calls see the same files.
	private sealed class Library( Dictionary<string, IShaderGraph> documents = null )
	{
		public readonly Dictionary<string, IShaderGraph> Documents = documents ?? new( StringComparer.OrdinalIgnoreCase );
		public readonly Dictionary<(IShaderGraph, string, bool), Function> Outputs = new();
		// Different public outputs may expose the same typed socket inside a function.
		public Dictionary<(IShaderGraph Graph, OutputSocket Source, int Width, NumberKind Kind, bool Vertex), Function> SharedReturns;
		public readonly HashSet<IShaderGraph> Active = new();
		public readonly StringBuilder Methods = new();
		// Aliases and passthroughs emit no method and must not renumber later calls.
		public int MethodCount;
		public GraphDiagnostic Warning;

		public IShaderGraph Document( string asset, Func<string, IShaderGraph> read )
		{
			if ( asset != null && Documents.TryGetValue( asset, out var document ) ) return document;
			if ( !string.Equals( Path.GetExtension( asset ), ".shdrfunc", StringComparison.OrdinalIgnoreCase ) )
				throw new InvalidDataException( "Choose a .shdrfunc asset." );
			var path = GraphAssets.Resolve( asset );
			if ( !Documents.TryGetValue( path, out document ) )
				Documents[path] = document = read( path );
			// Alternate spellings share the same snapshot. Subsequent calls skip path resolution.
			Documents[asset] = document;
			return document;
		}
	}

	private Library library;
	private HashSet<GraphDiagnostic> textureWarnings;
	internal GraphDiagnostic FunctionWarning => library == null ? null : library.Warning ?? DependencyWarnings().FirstOrDefault();

	// Asset aliases and repeated calls share a snapshot. Report each function's warnings once.
	internal IEnumerable<GraphDiagnostic> DependencyWarnings()
	{
		if ( textureWarnings != null )
			foreach ( var warning in textureWarnings ) yield return warning;
		if ( library == null ) yield break;
		foreach ( var (path, document) in library.Documents.DistinctBy( pair => pair.Value ) )
		{
			if ( ReferenceEquals( document, graph ) ) continue;
			foreach ( var model in document.WarningNodes )
			{
				surface.Cancellation.ThrowIfCancellationRequested();
				NodeDefinition signature = null;
				if ( model.Kind == "SubgraphNode" && model.FunctionPath is {} asset &&
					library.Documents.TryGetValue( asset, out var body ) )
					signature = GraphDocument.ReadSignature( asset, body ).Definition;
				foreach ( var warning in model.Warnings( signature ) )
					yield return warning with { Asset = path };
			}
		}
	}
	private readonly string functionAsset;
	internal Func<string, IShaderGraph> ReadFunction { get; init; } = GraphAssets.ReadShaderGraph;
	private bool vertexStage;

	internal readonly record struct FunctionUsage( string[] Inputs, NodeDefinition Uniform, NodeDefinition Lighting );

	// A fresh compiler checks one return using the same stage and argument traversal as final emission.
	internal FunctionUsage FunctionInputs( GraphNode call, string output, Dictionary<string, IShaderGraph> documents, NodeDomain target, bool vertex )
	{
		domain = target;
		vertexStage = vertex;
		// Checks share parsed assets. Each candidate still compiles with its own material bindings.
		library = new( documents );
		ResolveFunction( call, output );
		if ( !TryGetFunction( call, output, out var function ) )
			throw GraphCompileException.At( call.Id, output, $"Missing output '{output}'." );
		return new( function.Arguments.Keys.ToArray(), function.Body.uniformDependency, function.Body.lightingDependency );
	}
	private readonly OrderedDictionary<string, ShaderInput> arguments;

	private SurfaceCompiler( IShaderGraph document, SurfaceCompiler caller, string asset = null ) : this( document, caller.preview )
	{
		functionAsset = asset;
		ReadFunction = caller.ReadFunction;
		surface = caller.surface;
		domain = caller.domain;
		library = caller.library;
		vertexStage = caller.vertexStage;
		arguments = new();
		Program = caller.Program?.Function();

		// Node IDs are local to a file. All returns, stages and aliases share its uniform slots.
		if ( preview && asset != null )
		{
			var bindings = surface.FunctionBindings ??= new( StringComparer.OrdinalIgnoreCase );
			var path = GraphAssets.Resolve( asset );
			if ( !bindings.TryGetValue( path, out slots ) ) bindings.Add( path, slots = new() );
			PreviewBindings = slots.Body;
		}
	}

	private bool TryGetFunction( GraphNode call, string output, out Function function )
	{
		function = null;
		return library != null && call.FunctionPath is {} asset &&
			library.Documents.TryGetValue( asset, out var document ) && library.Outputs.TryGetValue( (document, output, vertexStage), out function );
	}

	// Suspend a function at its first unresolved call. Resume it once the callee has emitted its method.
	private void ResolveFunction( GraphNode call, string output )
	{
		library ??= new();
		var stack = new Stack<(GraphNode Call, string Output, string Asset, IEnumerator<(GraphNode Call, string Output)> Body)>();
		void Push( GraphNode node, string port )
		{
			var path = node.FunctionPath;
			stack.Push( (node, port, path, CompileFunction( path, port ).GetEnumerator()) );
		}
		Push( call, output );
		try
		{
			while ( stack.TryPeek( out var frame ) )
			{
				if ( frame.Body.MoveNext() )
				{
					var next = frame.Body.Current;
					Push( next.Call, next.Output );
				}
				else stack.Pop().Body.Dispose();
			}
		}
		catch ( GraphCompileException e ) when ( e.Diagnostic.Asset == null )
		{
			var asset = stack.Peek().Asset;
			throw new GraphCompileException( e.Diagnostic with { Asset = asset, Message = $"{asset}: {e.Message}" } );
		}
		catch ( Exception e ) when ( e is not GraphCompileException && GraphDocument.IsFunctionReadError( e ) )
		{
			var frame = stack.Pop();
			frame.Body.Dispose();
			var error = GraphCompileException.At( frame.Call.Id, frame.Output, $"{frame.Asset}: {e.Message}" );
			if ( !stack.TryPeek( out var parent ) ) throw error;
			throw new GraphCompileException( error.Diagnostic with { Asset = parent.Asset, Message = $"{parent.Asset}: {error.Message}" } );
		}
		finally
		{
			while ( stack.TryPop( out var frame ) ) frame.Body.Dispose();
		}
	}

	private IEnumerable<(GraphNode Call, string Output)> CompileFunction( string asset, string output )
	{
		var document = library.Document( asset, ReadFunction );
		var key = (document, output, vertexStage);
		if ( library.Outputs.ContainsKey( key ) ) yield break;
		if ( !library.Active.Add( document ) ) throw new InvalidDataException( "Recursive function reference." );
		try
		{
			var result = document.MaterialOutput;
			if ( result?.Kind != "FunctionResult" )
				throw new InvalidDataException( "The shader function needs a Function Result node." );
			// A removed output leaves a broken wire in the caller. Let that graph report its input.
			if ( result.Returns.Find( output ) is not {} port ) yield break;
			if ( FunctionGraph.TextureKind( port.Type ) != null )
			{
				var body = new SurfaceCompiler( document, this, asset );
				var resource = body.TextureArgument( result, result.FunctionSockets.Parameter( output ), body );
				library.Outputs.Add( key, new Function( null, output, 0, default, body ) { Texture = resource } );
				yield break;
			}
			var (wire, width) = ReturnSocket( result, port );
			wire = TraceSource( document, wire ).Wire;
			var source = (document, wire.Source, width, port.Kind, vertexStage);
			var returns = result.Returns.HasMultiple ? library.SharedReturns ??= new() : null;
			if ( returns != null && returns.TryGetValue( source, out var shared ) )
			{
				library.Outputs[key] = shared;
				yield break;
			}

			var compiler = new SurfaceCompiler( document, this, asset );
			foreach ( var dependency in compiler.EmitDependencies( wire ) ) yield return dependency;
			var value = compiler.Read( wire );
			compiler.Program?.Return( value, width, port.Kind );
			string name = null;
			// Identity returns can pass through nested calls and reroutes. A width conversion still needs its expression.
			if ( port.Kind != NumberKind.Float || compiler.arguments.Count != 1 || compiler.body.Length != 0 || value != new Value( "arg0", width ) )
			{
				name = $"sg_external_{library.MethodCount++}";
				var context = PostProcess ? "PostInput" : vertexStage ? "WorldVertexInput" : "SurfaceInput<Varyings>";
				var varyings = vertexStage ? ", Varyings varyings" : "";
				var methods = library.Methods;
				methods.Append( $"    {port.Kind.SlangType( width )} {name}( {context} i{varyings}" );
				if ( compiler.lightingInput == MaterialInputs.Light ) methods.Append( ", LightSample light" );
				if ( compiler.lightingInput == MaterialInputs.Composite ) methods.Append( ", float4 shaded" );
				int index = 0;
				foreach ( var argument in compiler.arguments.Values )
				{
					methods.Append( $", {argument.SlangType} arg{index}" );
					if ( argument.TextureKind != null && PreviewProcessor ) methods.Append( $", float arg{index}_processor" );
					index++;
				}
				methods.Append( " )\n    {\n" ).Append( compiler.body );
				methods.AppendLine( $"        return {port.Kind.Argument( value.As( width ), width )};\n    }}" );
			}
			var function = new Function( name, output, width, port.Kind, compiler );
			returns?.Add( source, function );
			library.Outputs.Add( key, function );
		}
		finally { library.Active.Remove( document ); }
	}

	// The preview may display just one return. Validate every declared output as a function body.
	internal void ValidateFunction( string path, bool allowEmptyOutputs = false )
	{
		var result = graph.MaterialOutput;
		if ( result?.Kind != "FunctionResult" )
			throw new InvalidDataException( "The shader function needs a Function Result node." );
		FunctionGraph.ValidateInterface( graph, result, allowEmptyOutputs );
		library = new();
		library.Documents.Add( path, graph );
		library.Active.Add( graph );

		// Resolve the preview pass first so a broken sibling cannot hide a valid preview.
		var channels = result.PreviewChannels( MaterialInputs.For( domain, settings.Shading ) );
		if ( channels.TryGetValue( "Albedo", out var albedo ) )
			PreviewLighting = ValidateReturn( albedo );

		var outputs = result.Returns;
		for ( int i = 0; i < outputs.Count; i++ )
		{
			if ( outputs[i].Name != albedo.Name ) ValidateReturn( outputs[i] );
		}

		ShaderInput ValidateReturn( FunctionOutput output )
		{
			var compiler = new SurfaceCompiler( graph, this );
			if ( FunctionGraph.TextureKind( output.Type ) != null )
				compiler.TextureArgument( result, result.FunctionSockets.Parameter( output.Name ), compiler );
			else
				compiler.FunctionReturn( result, output );
			return compiler.lightingInput;
		}
	}

	private Value FunctionReturn( GraphNode result, FunctionOutput port )
	{
		var (wire, width) = ReturnSocket( result, port );
		return Cast( Read( wire ), width, port.Kind );
	}

	private static (Wire Wire, int Width) ReturnSocket( GraphNode result, FunctionOutput port )
	{
		var output = port.Name;
		if ( Link( result, output ) is not {} wire )
			throw GraphCompileException.At( result.Id, output, $"Connect the function output '{output}'." );
		var width = port.Width;
		if ( width == 0 ) throw GraphCompileException.At( result.Id, output, $"Unsupported function output type '{port.Type}'. Choose a type for '{port.DisplayName}' in Properties." );
		return (wire, width);
	}

	// A texture return is either an image owned by the function or a forwarded input.
	// Keep that binding at the call site instead of emitting a shader that returns a resource.
	private HashSet<OutputSocket> resolvingTextures;

	private BoundTexture FunctionTexture( GraphNode call, string output, string expected, ShaderInput forwarded = null )
	{
		var socket = new OutputSocket( call.Id, output );
		if ( !(resolvingTextures ??= new()).Add( socket ) ) throw FeedbackLoop( socket );
		try
		{
			if ( forwarded != null ) return TextureArgument( call, forwarded, this );
			if ( call.Kind == "SubgraphInput" )
				return TextureArgument( call, call.FunctionSockets.Parameter( "PreviewInput" ), this );

			ResolveFunction( call, output );
			if ( !TryGetFunction( call, output, out var function ) || function.Texture is not {} texture ||
				FunctionGraph.TextureKind( function.Body.graph.MaterialOutput.Returns.Find( output )?.Type ) != expected )
				throw GraphCompileException.At( call.Id, output, $"Expected a {FunctionGraph.TextureType( expected )} output." );

			if ( function.Arguments.Count == 0 ) return texture;
			return TextureArgument( call, function.Arguments.GetAt( 0 ).Value, function.Body );
		}
		finally
		{
			resolvingTextures.Remove( socket );
		}
	}

	// Passing a resource never evaluates the source node's UVs or emits a redundant sample.
	private BoundTexture TextureArgument( GraphNode call, ShaderInput input, SurfaceCompiler body )
	{
		var link = Link( call, input.Name );
		var (wire, node) = link is { } source ? TraceSource( graph, source, ReferencedNodes ) : default;
		if ( node != null ) ReferencedNodes?.Add( node.Id );

		if ( link == null || (node?.Kind == "Reroute" && wire.Source.Output == "Result") )
		{
			if ( input.TextureInput == null ) throw GraphCompileException.At( call.Id, input.Name, $"Connect a {input.SlangType} to '{input.Name}'." );
			return body.BindTexture( input.TextureInput, fallback: true );
		}

		if ( node?.Kind == "SubgraphNode" )
			return FunctionTexture( node, wire.Source.Output, input.TextureKind );

		var type = node?.Kind == null ? null : FunctionGraph.Describe( node, node.Kind );
		if ( type?.TextureOutput( wire.Source.Output ) != input.TextureKind )
			throw GraphCompileException.At( call.Id, input.Name, $"Connect a {input.SlangType} to '{input.Label ?? input.Name}'." );
		if ( type.TexturePort( wire.Source.Output ) is { ForwardAs: not null } forwarded )
			return FunctionTexture( node, wire.Source.Output, input.TextureKind, forwarded );
		if ( node.Kind == "SubgraphInput" )
			return arguments != null ? TextureParameter( node.FunctionArgument() ) : FunctionTexture( node, wire.Source.Output, input.TextureKind );
		if ( type.ReferenceKind != null )
		{
			if ( node.ParameterSource == null || graph.FindNodeOrDefault( node.ParameterSource ) is not {} owner || owner.Kind != type.ReferenceKind )
				throw GraphCompileException.At( node.Id, null, "Replace the missing texture reference from the blackboard." );
			ReferencedNodes?.Add( owner.Id );
			node = owner;
		}
		// Custom Slang owns its samples. A build-time image operation cannot be applied to
		// the function's result, which may combine several textures or only read dimensions.
		if ( call.Kind == "CustomSlang" && !preview && !PostProcess && !node.TextureAttribute )
		{
			var processor = TextureProcessor.Read( node );
			if ( processor != TextureProcessor.DefaultIndex && processor != NoProcessor )
				(surface.textureWarnings ??= new()).Add( new( "Warning",
					$"'{input.Name}' previews the source texture. {TextureProcessor.Options[processor]} runs when the material is built. For matching previews, set Processor to None and apply the operation in Slang.",
					call.Id, input.Name, functionAsset ) );
		}
		return BindTexture( node );
	}

	private Value InvokeFunction( GraphNode model, Function function )
	{
		if ( preview && library.Warning == null )
		{
			// Other returns may use inputs this return doesn't read. Consult the full interface
			// only when a saved wire is absent from the generated function's arguments.
			foreach ( var (port, source) in model.Inputs )
			{
				if ( source.Output == null || function.Arguments.ContainsKey( port ) ) continue;
				var asset = model.FunctionPath;
				if ( model.UnknownInputWires( GraphDocument.ReadSignature( asset, library.Documents[asset] ).Definition ).FirstOrDefault() is {} warning )
					library.Warning = warning with { Asset = functionAsset };
				break;
			}
		}
		// A malformed override block needs repair even when every argument is wired.
		if ( model.OverrideError is {} error ) throw GraphCompileException.At( model.Id, "DefaultValues", error );
		string Bind( string name, ShaderInput input )
		{
			if ( input.TextureKind != null )
			{
				var texture = TextureArgument( model, input, function.Body );
				return PreviewProcessor ? $"{texture.Resource}, {texture.Processor ?? Number( NoProcessor )}" : texture.Resource;
			}
			if ( Link( model, name ) is {} socket ) return input.Kind.Argument( Read( socket ).As( input.Width ), input.Width );
			var value = UnwiredOperand( model, input );
			// Local overrides can change without recompiling. Nested overrides belong to the compiled snapshot.
			if ( function.Slots != null && (this == surface || !model.HasOverride( input )) )
				(function.Slots.Defaults ??= new())[value.Expression] = (this == surface ? model.Id : null, input);
			return input.Kind.Argument( value.Code, input.Width );
		}
		if ( function.ForwardsArgument )
		{
			var parameter = function.Arguments.GetAt( 0 );
			return new( Bind( parameter.Key, parameter.Value ), function.Width );
		}

		// Dependencies have already been emitted. Reuse the buffer for each call in this body.
		var expression = Work.BeginExpression().Append( function.Name ).Append( "( i" );
		if ( vertexStage ) expression.Append( ", varyings" );
		if ( function.Body.lightingInput == MaterialInputs.Light ) expression.Append( ", light" );
		if ( function.Body.lightingInput == MaterialInputs.Composite ) expression.Append( ", shaded" );
		foreach ( var (name, argument) in function.Arguments ) expression.Append( ", " ).Append( Bind( name, argument ) );
		return new( function.Kind.AsFloat( expression.Append( " )" ).ToString(), function.Width ), function.Width );
	}

	internal static string FloatType( int width ) => width switch
	{
		1 => "float", 2 => "float2", 3 => "float3", 4 => "float4",
		_ => throw new ArgumentOutOfRangeException( nameof(width) )
	};
}
