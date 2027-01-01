using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading;

namespace Editor.ShaderGraph;

/// <summary>
/// A single demand-driven pass from the material outputs. Emit each reachable socket once.
/// Local names follow evaluation order, so moving nodes or changing their IDs leaves code identical.
/// </summary>
// Recreate node declarations on hotload so their callbacks belong to the current assembly.
[Sandbox.SkipHotload]
internal sealed partial class SurfaceCompiler
{
	private readonly IShaderGraph graph;
	// Function bodies own their locals. Their material resources belong to the enclosing surface.
	private readonly SurfaceCompiler surface;
	private readonly bool preview;
	private SurfaceSettings settings;
	internal ShaderInput PreviewLighting { get; set; }
	private readonly bool legacyTextureKeys;
	internal CancellationToken Cancellation { get; init; }
	internal HashSet<string> ReferencedNodes { get; init; }
	internal SurfaceCompiler( IShaderGraph graph, bool preview = false )
	{
		(this.graph, this.preview, surface) = (graph, preview, this);
		settings = graph.Surface;
		domain = settings.Domain;
		legacyTextureKeys = !preview && graph.UsesLegacyTextureKeys;
	}
	// Keep the consumer's input for diagnostics, while caching generated values by source socket.
	private readonly record struct Wire( OutputSocket Source, GraphNode Consumer = null, string Input = null )
	{
		public GraphCompileException MissingOutput( string name ) => Consumer != null
			? GraphCompileException.At( Consumer.Id, Input, $"{name} has no output named '{Source.Output}'. Reconnect this input or disconnect the wire." )
			: GraphCompileException.At( Source.Node, Source.Output, $"Unknown output {name}.{Source.Output}. Reconnect its destination to an available socket." );
	}

	public readonly record struct Value( string Expression, int Width = 1, bool Padded = false )
	{
		// RGB and RGBA share preview storage. Arithmetic still uses the socket's declared width.
		public string Code => Padded ? $"{Expression}.xyz" : Expression;

		// A color channel and the same component from Split Vector are identical.
		public Value Component( int index )
		{
			if ( index >= Width ) return new( "0.0" );
			return Width == 1 ? this : new( $"{Expression}.{"xyzw"[index]}" );
		}

		public string As( int width )
		{
			if ( width == Width ) return Code;
			if ( width < Width ) return $"{Expression}.{"xyzw"[..width]}";
			if ( Padded ) return Expression;
			if ( Width == 1 ) return $"float{width}( {Code} )";
			// Widening a vector adds at most two zero components (float2 to float4).
			var padding = width - Width == 1 ? "0" : "0, 0";
			return $"{FloatType( width )}( {Code}, {padding} )";
		}
	}

	// A socket holds either emitted code or a preview constant waiting for its first use.
	// Both forms fit in one reference and a pair of small value fields.
	private readonly struct Slot
	{
		private readonly object source;
		private readonly int width;
		private readonly bool padded;
		public bool IsVisiting => source == null;

		public Slot( Value value ) => (source, width, padded) = (value.Expression, value.Width, value.Padded);
		public Slot( GraphNode constant, int width ) => (source, this.width) = (constant, width);

		public Value Read( SurfaceCompiler compiler, OutputSocket socket )
		{
			if ( source is string code ) return new( code, width, padded );
			var value = compiler.Constant( (GraphNode)source, width );
			compiler.Work.Values[socket] = new( value );
			return value;
		}
	}

	private Buffers Work { get => field ??= new(); set; }
	private GraphNode lastInputOwner;
	private int localCount;
	private int generatedLocals, imageSamples, samplerStates;

	// Count emitted operations across both stages and shared function bodies before lowering to SPIR-V.
	internal ShaderStatistics Statistics( double generationMs ) => new( generatedLocals, textures?.Count ?? 0,
		imageSamples, samplerStates, parameters?.Count ?? 0, staticSwitches, generationMs );
	private bool Sky => domain == NodeDomain.Sky;
	private bool usesDerivatives;
	private StringBuilder body => Work.Body;
	private StringBuilder fields => Work.Fields;
	private StringBuilder header => Work.Header;
	// Preview uniforms own up to four components, including while a material compile is in flight.
	internal readonly struct PreviewValue
	{
		public readonly int Width;
		public int AttributeWidth => Width == 3 ? 4 : Width;
		public readonly bool IsTextureColor;
		public readonly Vector4 Components;
		public readonly GraphNode.RampValue Ramp;

		public PreviewValue( Color color )
		{
			IsTextureColor = true;
			Components = color;
		}

		public PreviewValue( GraphNode.RampValue ramp ) => Ramp = ramp;

		public PreviewValue( ReadOnlySpan<float> values )
		{
			// Upload zero in the spare lane so widening float3 to float4 is free.
			Width = values.Length;
			var components = Vector4.Zero;
			for ( int i = 0; i < values.Length; ++i ) components[i] = values[i];
			Components = components;
		}
	}

	internal List<(string Field, PreviewValue Value)> PreviewValues => field ??= new();
	internal Dictionary<(string Node, string Port), string> PreviewBindings { get => field ??= new(); private set; }
	internal Dictionary<string, FunctionSlots> FunctionBindings { get; private set; }

	// Preserve the existing string escapes for material metadata. Plain names and paths need no copy.
	private static string Escape( string text ) => JavaScriptEncoder.Default.Encode( text );

	internal static string Number( float value )
	{
		// Most unconnected sockets use these literals. Preserve signed zero for shader arithmetic.
		if ( value == 0 ) return float.IsNegative( value ) ? "-0.0" : "0.0";
		if ( value == 1 ) return "1.0";
		if ( !float.IsFinite( value ) ) throw new InvalidDataException( "Expected a finite number." );
		var text = value.ToString( "R", CultureInfo.InvariantCulture );
		// Slang resolves an expression such as 1 / 2 before assigning it to a float.
		return text.Contains( '.' ) || text.Contains( 'E' ) ? text : text + ".0";
	}

	internal string Generate( string surfaceName = "GraphSurface" )
	{
		var material = graph.MaterialOutput
			?? throw new InvalidDataException( "Graph needs a Material output." );
		ReferencedNodes?.Add( material.Id );
		if ( material.Kind == "FunctionResult" )
		{
			previewReturns = material.PreviewChannels( MaterialInputs.For( domain, settings.Shading ) );
			// Route the Albedo preview through its required hook without changing other assignments.
			if ( PreviewLighting != null && previewReturns.TryGetValue( "Albedo", out var albedo ) )
			{
				if ( previewReturns.ContainsKey( PreviewLighting.Name ) )
					throw GraphCompileException.At( material.Id, albedo.Name, $"Clear the Albedo preview for '{albedo.DisplayName}'. Another output already previews {PreviewLighting.Label}." );
				settings = settings with { Shading = ShadingModel.Advanced };
				var channels = new Dictionary<string, FunctionOutput>( previewReturns ) { [PreviewLighting.Name] = albedo };
				channels.Remove( "Albedo" );
				previewReturns = channels;
			}
		}

		return Emit( surfaceName, material );
	}

	// Only collapse a surface to its color socket when no other input needs evaluation or validation.
	internal static bool ShowsAlbedoOnly( SurfaceSettings surface, GraphNode output ) =>
		surface is { Domain: NodeDomain.OpaqueOrMasked, Shading: ShadingModel.Unlit, Blend: BlendMode.Opaque } &&
		output is { Kind: "Result" } && output.Source( "PositionOffset" ) == null &&
		output.Source( "Opacity" ) == null && output.UsesDefault( MaterialInputs.Opacity );

	internal GraphShader BuildPreview( string node, string port )
	{
		var source = node == null ? Generate() : GenerateOutput( node, port );

		if ( Program != null ) return Program.Shader;

		// A single forward pass suffices for ordinary opaque surfaces. Displaced meshes
		// need matching depth vertices and translucent draws use a separate engine pass.
		if ( Sky || PostProcess || ReadsFrameBuffer || vertexStage || node == null && settings.Blend == BlendMode.Translucent )
			return new( source );

		return new( source, PreviewPass( node != null ) );
	}

	// A node preview starts traversal at the chosen socket, even on a disconnected branch.
	private string GenerateOutput( string node, string port )
	{
		ReferencedNodes?.Add( node );
		var model = graph.FindNode( node );

		previewSocket = new( node, port ?? DefaultPreviewOutput( model ) );
		return Emit( PostProcess ? "GraphEffect" : "GraphSurface", model );
	}

	private string Emit( string name, GraphNode root )
	{
		Work = Buffers.Rent();
		try
		{
			Work.Imports.AppendLine( "// Generated by ShaderGraph" );
			if ( Sky ) return GenerateSky( root );
			Import( PostProcess ? "sbox.post.v1" : "sbox.surface.v1" );
			return PostProcess ? GeneratePostProcess( name, root ) : GenerateSurface( name, root, previewSocket.HasValue );
		}
		finally
		{
			Work.Return();
			Work = null;
		}
	}

	private string DefaultPreviewOutput( GraphNode model )
	{
		var kind = model.RequireKind();
		ICollection<string> ports;
		var title = kind;
		if ( kind is "SubgraphNode" or "FunctionResult" )
		{
			var result = kind == "FunctionResult" ? model : (library ??= new()).Document( model.FunctionPath, ReadFunction ).MaterialOutput;
			if ( result == null ) throw GraphCompileException.At( model.Id, null, "The function needs a Function Result node." );
			ports = result.Returns.RequireNames( kind == "SubgraphNode" ? model.FunctionPath : null );
		}
		else
		{
			var definition = FunctionGraph.Describe( model, kind ) ?? throw GraphCompileException.At( model.Id, null, $"Unknown node type '{kind}'." );
			ports = definition.Outputs;
			title = definition.DisplayName;
		}
		return NodeDefinition.DefaultOutput( ports, title, out var error )
			?? throw GraphCompileException.At( model.Id, null, error );
	}

	private NodeDomain domain;

	internal bool PostProcess => domain == NodeDomain.PostProcess;

	private string GeneratePostProcess( string name, GraphNode material )
	{
		body.Append( "    public float4 Shade( PostInput i )\n    {\n" );
		var color = MaterialInput( material, MaterialInputs.Albedo );
		var opacity = MaterialInput( material, MaterialInputs.Opacity );
		if ( Program != null && !Program.Finish( false ) ) Program = null;
		body.Append( $"        return float4( {color}, {opacity} );\n    }}\n}}" );
		WriteTextureFields();
		header.AppendLine().AppendLine( $"public struct {name} : IPostProcess" ).AppendLine( "{" );
		return Finish();
	}

	private static readonly string[] legacyMaterialInputs = ["Emission", "Opacity", "Normal", "Roughness", "Metalness", "AmbientOcclusion"];

	private string GenerateSurface( string surfaceName, GraphNode material, bool inspectOutput )
	{
		body.Append( "    public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )\n    {\n" );
		Write( material, MaterialInputs.Albedo );
		if ( legacyTextureKeys )
			representativeTexture = textures?.Values.LastOrDefault( t => !t.Attribute );

		// Older .vmats identify unnamed textures by first use in the material's input order.
		if ( legacyTextureKeys && !inspectOutput && settings.Shading != ShadingModel.Unlit )
			foreach ( var port in legacyMaterialInputs )
				if ( Link( material, port ) is {} wire ) Read( wire );

		Write( material, MaterialInputs.Opacity, saturate: true );
		bool lit = !inspectOutput && settings.Shading != ShadingModel.Unlit;
		if ( !lit )
		{
			body.AppendLine( "        o.Unlit = true;" );
			body.AppendLine( "        o.Fog = false;" );
		}
		else
		{
			Write( material, MaterialInputs.Emission );
			Write( material, MaterialInputs.Roughness, saturate: true );
			Write( material, MaterialInputs.Metalness, saturate: true );
			Write( material, MaterialInputs.Occlusion, saturate: true );
			if ( settings.Shading == ShadingModel.Advanced ) WriteLighting( material );
			if ( HasMaterialWire( material, "Normal" ) )
			{
				var normal = ReadMaterialWire( material, "Normal" );
				Program?.Output( "Normal", normal );
				body.AppendLine( $"        o.Normal = TransformNormal( {normal.As( 3 )}, i.Normal, i.TangentU, i.TangentV );" );
			}
		}
		var blendMode = inspectOutput && !ReadsFrameBuffer ? BlendMode.Opaque : settings.Blend;
		if ( blendMode == BlendMode.Masked )
		{
			fields.AppendLine( "    [ParameterKey( \"AlphaTestReference\" ), Group( \"Translucent\" ), Range( 0.01, 0.99 )] float sg_alphaTestReference = 0.5;" );
			body.AppendLine( "        o.AlphaTestReference = sg_alphaTestReference;" );
		}
		body.Append( "    }\n" );
		if ( lit && settings.Shading == ShadingModel.Advanced )
		{
			WriteLightingHook( material, MaterialInputs.Light, "float3 Light( SurfaceOutput o, SurfaceInput<Varyings> i, LightSample light )" );
			WriteLightingHook( material, MaterialInputs.Composite, "float4 Composite( float4 shaded, SurfaceOutput o, SurfaceInput<Varyings> i )" );
		}
		if ( Program != null && !Program.Finish( lit, blendMode ) ) Program = null;
		WriteVertex( material );
		body.Append( '}' );
		WriteTextureFields();
		var hasVaryings = HasMeshInputs || objectSpaceVaryings != null;
		var varyings = hasVaryings ? surfaceName + "Varyings" : "NoVaryings";
		if ( hasVaryings ) DeclareVaryings( varyings );
		if ( !preview )
		{
			if ( settings.Faces == RenderFace.Dynamic )
				WriteSurfaceFeature( "RenderBackfaces", "Rendering", "TwoSided" );
			if ( blendMode == BlendMode.Translucent )
				WriteSurfaceFeature( "AdditiveBlend", "Blending", "Blend( BlendMode.Additive )" );
		}

		header.AppendLine();
		if ( !inspectOutput && settings.Shading == ShadingModel.Advanced )
		{
			if ( HasMaterialWire( material, "SssMask" ) ) header.AppendLine( "[Subsurface( SubsurfaceModel.Wrap )]" );
			if ( HasMaterialWire( material, "Transmission" ) ) header.AppendLine( "[Transmissive]" );
			if ( HasMaterialWire( material, "TwoLobeSpecularRatio" ) || HasMaterialWire( material, "SecondLobeRoughness" ) )
				header.AppendLine( "[TwoLobeSpecular]" );
		}
		if ( usesMeshColor ) header.AppendLine( "[Stream( Stream.Color )]" );
		if ( usesPaintTint ) header.AppendLine( "[Stream( Stream.VertexPaintTint ), ShaderFlag( \"VertexPaintUIPickColor\" )]" );
		if ( usesPaintBlend ) header.AppendLine( "[Stream( Stream.VertexPaintBlend ), ShaderFlag( \"VertexPaintUI4Layer\" )]" );
		if ( ReadsFrameBuffer ) header.AppendLine( "[ShaderFlag( \"bWantsFBCopyTexture\" )]" );
		if ( usesDerivatives ) header.AppendLine( "[ShaderFlag( \"ScreenDerivatives\" )]" );
		if ( !preview && settings.Faces == RenderFace.Both ) header.AppendLine( "[TwoSided]" );
		if ( blendMode == BlendMode.Masked ) header.AppendLine( "[AlphaTest]" );
		if ( blendMode == BlendMode.Translucent ) header.AppendLine( "[Blend( BlendMode.Alpha )]" );
		header.AppendLine( $"public struct {surfaceName} : ISurface" ).AppendLine( "{" );
		header.AppendLine( $"    typealias Varyings = {varyings};" );
		return Finish();
	}

	private void WriteSurfaceFeature( string name, string group, string state )
	{
		if ( parameters != null && parameters.TryGetValue( FeatureKey( name ), out var node ) )
			throw GraphCompileException.At( node.Id, "Name", $"The surface already uses '{name}'." );

		fields.AppendLine( $"    [Group( \"{group}\" ), Feature, {state}] bool {name};" );
	}

	private bool HasLightHook => settings.Shading == ShadingModel.Advanced && previewSocket == null &&
		graph.MaterialOutput is {} output && HasMaterialWire( output, MaterialInputs.Light.Name );
	private ShaderInput lightingInput;
	private NodeDefinition uniformDependency;
	private NodeDefinition lightingDependency;

	// Each function return requests its own implicit argument. Only the surface knows
	// which hook will call it, so carry that requirement through nested functions.
	private void RequireLighting( GraphNode node, string output, NodeDefinition dependency )
	{
		if ( arguments != null && lightingDependency == null )
		{
			lightingDependency = dependency;
			lightingInput = dependency.LightingInput;
			if ( lightingInput == MaterialInputs.Light && uniformDependency != null )
				throw GraphCompileException.At( node.Id, output, uniformDependency.LightRestriction );
		}
		if ( dependency.LightingInput != lightingInput )
			throw GraphCompileException.At( node.Id, output, arguments == null ? dependency.LightingError
				: LightingNodes.MixedPasses );
	}

	// A function can be shared by Evaluate and Light. Keep the restriction on
	// the compiled return so it also applies to cached and nested calls.
	private void RequireUniformFlow( GraphNode node, string output, NodeDefinition dependency )
	{
		if ( lightingInput == MaterialInputs.Light )
			throw GraphCompileException.At( node.Id, output, dependency.LightRestriction );
		uniformDependency ??= dependency;
	}

	private void WriteLightingHook( GraphNode material, ShaderInput port, string signature )
	{
		if ( !HasMaterialWire( material, port.Name ) ) return;
		Program = null;
		BeginStage();
		lightingInput = port;
		body.Append( "\n    public " ).Append( signature ).Append( "\n    {\n" );
		var value = ReadMaterialWire( material, port.Name );
		var result = port == MaterialInputs.Composite && value.Width < 4
			? $"float4( {value.As( 3 )}, shaded.a )"
			: value.As( port.Width );
		body.AppendLine( $"        return {result};" ).AppendLine( "    }" );
		lightingInput = null;
	}

	private void WriteLighting( GraphNode node )
	{
		string Input( string name, int width = 1, float fallback = 0 )
		{
			var value = ReadMaterialWire( node, name, fallback );
			Program?.Output( name, value );
			return value.As( width );
		}

		// Wrapped diffuse changes the lighting equation even when its mask is zero.
		if ( HasMaterialWire( node, "SssMask" ) )
		{
			Program = null;
			var mask = Input( "SssMask" );
			body.AppendLine( $"        o.SssMask = saturate( {mask} );" );
		}
		if ( HasMaterialWire( node, "Transmission" ) )
		{
			var transmission = Input( "Transmission", 3 );
			body.AppendLine( $"        o.Transmission = saturate( {transmission} );" );
			body.AppendLine( "        o.BackfaceTransmission = true;" );
		}
		if ( HasMaterialWire( node, "BentNormal" ) )
		{
			var bent = Input( "BentNormal", 3 );
			body.AppendLine( "        o.UseBentNormals = true;" );
			body.AppendLine( $"        o.BentNormal = TransformNormal( {bent}, i.Normal, i.TangentU, i.TangentV );" );
			body.AppendLine( "        o.BentDiffuseNormal = o.BentNormal;" );
		}
		if ( HasMaterialWire( node, "TwoLobeSpecularRatio" ) || HasMaterialWire( node, "SecondLobeRoughness" ) )
		{
			var ratio = Input( "TwoLobeSpecularRatio", fallback: 0.5f );
			var roughness = Input( "SecondLobeRoughness", fallback: 0.5f );
			body.AppendLine( $"        o.TwoLobeSpecularRatio = saturate( {ratio} );" );
			body.AppendLine( $"        o.SecondLobeRoughness = max( {roughness}, 0.0 );" );
		}
	}

	// The traversal discovers fields and functions as it emits code. Copy each section
	// straight into the finished shader without allocating a string for each stage.
	private string Finish()
	{
		if ( Program != null ) return null; // The live program already describes this graph.
		var methods = library?.Methods;
		int length = Work.Imports.Length + Work.Includes.Length + header.Length + fields.Length + (methods?.Length ?? 0) + body.Length;
		return string.Create( length, (Work, methods), static (text, parts) =>
		{
			var buffers = parts.Work;
			Copy( buffers.Imports, ref text );
			Copy( buffers.Includes, ref text );
			Copy( buffers.Header, ref text );
			Copy( buffers.Fields, ref text );
			if ( parts.methods != null ) Copy( parts.methods, ref text );
			Copy( buffers.Body, ref text );
		} );

		static void Copy( StringBuilder source, ref Span<char> destination )
		{
			source.CopyTo( 0, destination, source.Length );
			destination = destination[source.Length..];
		}
	}

	// Locals belong to a shader stage. Preview attributes belong to the whole material.
	private void BeginStage()
	{
		Work.ClearStage();
		localCount = 0;
	}

	private void WriteVertex( GraphNode material )
	{
		var displaced = previewSocket == null && HasMaterialWire( material, "PositionOffset" );
		if ( !displaced && objectSpaceVaryings == null && !usesPaintTint ) return;
		vertexStage = true;
		BeginStage();
		body.AppendLine( "    public void Vertex( inout WorldVertexInput i, inout Varyings varyings )" );
		body.AppendLine( "    {" );
		if ( objectSpaceVaryings != null )
			foreach ( var field in objectSpaceVaryings ) body.AppendLine( $"        varyings.{field} = i.{field};" );
		if ( usesPaintTint ) body.AppendLine( "        if ( varyings.PaintTint.a == 0 ) varyings.PaintTint = 1;" );
		if ( displaced )
		{
			Program?.BeginVertex();
			var displacement = ReadMaterialWire( material, "PositionOffset" );
			if ( Program != null && !Program.Displace( displacement ) ) Program = null;
			var offset = displacement.As( 3 );
			body.AppendLine( $"        i.Position += {offset};" );
		}
		body.AppendLine( "    }" );
	}

	// A function preview reads each return at its declared width and in its destination shader stage.
	private IReadOnlyDictionary<string, FunctionOutput> previewReturns;
	private OutputSocket? previewSocket;
	private bool HasMaterialWire( GraphNode node, string port ) => previewReturns?.ContainsKey( port ) ?? Link( node, port ) != null;
	private Value ReadMaterialWire( GraphNode node, string port, float fallback = 0 ) =>
		previewReturns == null ? Input( node, port, fallback ) :
		previewReturns.TryGetValue( port, out var output ) ? FunctionReturn( node, output ) : new( Number( fallback ) );

	// The vector and its scalar outputs share one inspection shader. Zero shows the vector.
	internal const string ChannelAttribute = "sg_ViewChannel";

	internal int PreviewChannel { get; private set; }

	private string InspectOutput( Wire source )
	{
		if ( !preview ) return Read( source ).As( 3 );

		var (wire, node) = TraceSource( graph, source, ReferencedNodes );
		if ( node?.Kind == "SubgraphNode" )
		{
			var result = (library ??= new()).Document( node.FunctionPath, ReadFunction ).MaterialOutput;
			if ( FunctionGraph.TextureKind( result?.Returns.Find( wire.Source.Output )?.Type ) is {} texture )
				return InspectTexture( node, texture, FunctionTexture( node, wire.Source.Output, texture ) );
		}
		if ( node?.Kind == "SubgraphInput" && node.FunctionSockets.Parameter( "PreviewInput" ) is { TextureKind: {} kind } previewInput )
			return InspectTexture( node, kind, TextureArgument( node, previewInput, this ) );

		var definition = node == null ? null : NodeCatalog.Find( node.RequireKind() );
		if ( definition?.TexturePort( wire.Source.Output ) is { ForwardAs: not null } forwarded )
			return InspectTexture( node, forwarded.TextureKind, FunctionTexture( node, wire.Source.Output, forwarded.TextureKind, forwarded ) );
		if ( definition?.TextureOutput( wire.Source.Output ) != null )
			wire = new Wire( new( node.Id, "Result" ) );
		PreviewChannel = definition?.PreviewChannel( wire.Source.Output ) ?? 0;
		if ( PreviewChannel > 0 )
		{
			ReferencedNodes?.Add( node.Id );
			var vector = definition.ComponentInput is {} input
				? Input( node, input )
				: Read( new Wire( new( node.Id, definition.ComponentSource ) ) );
			return InspectChannels( vector );
		}

		return InspectChannels( Read( wire ) );
	}

	private string InspectChannels( Value value )
	{
		Program?.Inspect( value );
		// Inspecting a Split output uses the same shader as inspecting its input.
		// A scalar displays as grayscale, but only its X component exists.
		WritePreviewAttribute( "float", ChannelAttribute );
		if ( value.Width == 1 ) return $"float3( {ChannelAttribute} <= 1 ? {value.Code} : 0.0 )";
		return $"({ChannelAttribute} == 0 ? {value.As( 3 )} : float3( {value.As( 4 )}[max( 0, int( {ChannelAttribute} ) - 1 )] ))";
	}

	private string MaterialInput( GraphNode node, ShaderInput port )
	{
		if ( previewSocket is {} socket )
		{
			if ( port != MaterialInputs.Albedo ) return Number( port.NumericDefault.Value );
			if ( node.Kind != "FunctionResult" ) return InspectOutput( new( socket ) );

			var output = node.Returns.Find( socket.Output )
				?? throw GraphCompileException.At( node.Id, socket.Output, $"Unknown function output '{socket.Output}'." );
			if ( FunctionGraph.TextureKind( output.Type ) is {} kind )
				return InspectTexture( node, kind, TextureArgument( node, node.FunctionSockets.Parameter( output.Name ), this ) );
			var result = FunctionReturn( node, output );
			Program?.Inspect( result );
			return result.As( port.Width );
		}

		if ( preview && ShowsAlbedoOnly( settings, node ) )
		{
			if ( port != MaterialInputs.Albedo ) return Number( port.NumericDefault.Value );
			return Link( node, port.Name ) is {} wire
				? InspectOutput( wire )
				: InspectChannels( UnwiredOperand( node, port ) );
		}

		var value = node.Kind == "Result" ? Operand( node, port ) : ReadMaterialWire( node, port.Name, port.NumericDefault.Value );
		Program?.Output( port.Name, value );
		return value.As( port.Width );
	}

	private void Write( GraphNode node, ShaderInput port, bool saturate = false )
	{
		// Resolving a socket can append declarations to body. Finish those before starting the assignment.
		var value = MaterialInput( node, port );
		if ( saturate ) value = $"saturate( {value} )";
		body.AppendLine( $"        o.{port.Name} = {value};" );
	}

	private static Wire? Link( GraphNode node, string port )
	{
		if ( node.Source( port ) is not {} source ) return null;
		if ( string.IsNullOrEmpty( source.Output ) )
			throw GraphCompileException.At( node.Id, port, $"{port} has no source socket. Reconnect it to a node output." );
		return new( source, node, port );
	}

	// Reroutes have no effect on a socket's identity. Resolve them before choosing
	// an inspection shader or looking up shared function returns. Keep the incoming
	// wire so a missing source still points to the exact input that needs repair.
	private (Wire Wire, GraphNode Node) TraceSource( IShaderGraph document, Wire wire, HashSet<string> referenced = null )
	{
		var node = document.FindNodeOrDefault( wire.Source.Node );
		if ( node?.Kind != "Reroute" ) return (wire, node);

		// A function can expose many outputs along the same chain. Resolve each
		// reroute once. An entry without a source is still on this path.
		var routes = surface.Work.Routes ??= new();
		int start = routes.Count;
		while ( node?.Kind == "Reroute" && wire.Source.Output == "Result" && Link( node, "Input" ) is {} input )
		{
			surface.Cancellation.ThrowIfCancellationRequested();
			if ( !routes.TryAdd( node, default ) )
			{
				var cached = routes[node];
				if ( cached.Source.Node == null ) throw FeedbackLoop( wire.Source );
				wire = cached;
				node = document.FindNodeOrDefault( wire.Source.Node );
				break;
			}
			referenced?.Add( node.Id );
			wire = input;
			node = document.FindNodeOrDefault( wire.Source.Node );
		}
		for ( int i = start; i < routes.Count; ++i ) routes.SetAt( i, wire );
		return (wire, node);
	}

	private static GraphCompileException FeedbackLoop( OutputSocket socket ) =>
		GraphCompileException.At( socket.Node, socket.Output, "A connection feeds back into this node. Disconnect one wire in the loop." );

	/// <summary>Read a wired value, or allow the node to supply a stage-specific default.</summary>
	internal Value? ConnectedInput( GraphNode node, string port ) =>
		Link( node, port ) is {} socket ? Read( socket ) : null;

	internal Value Input( GraphNode node, string port, float fallback = 0 ) =>
		ConnectedInput( node, port ) ?? DefaultInput( node, port, fallback );

	internal Value Operand( GraphNode node, ShaderInput input ) =>
		Link( node, input.Name ) is {} socket ? Read( socket ) : UnwiredOperand( node, input );

	internal const string ClockAttribute = "sg_preview_time";
	internal bool UsesClock { get; private set; }

	internal string TimeExpression()
	{
		if ( !preview ) return PostProcess ? "g_flTime" : "i.Time";
		if ( !surface.UsesClock )
		{
			surface.UsesClock = true;
			surface.WritePreviewAttribute( "float", ClockAttribute );
		}
		return ClockAttribute;
	}

	private Value Read( Wire wire )
	{
		var values = Work.Values;
		if ( !values.TryGetValue( wire.Source, out var slot ) || slot.IsVisiting )
		{
			foreach ( var dependency in EmitDependencies( wire ) )
				ResolveFunction( dependency.Call, dependency.Output );
			slot = values[wire.Source];
		}
		return slot.Read( this, wire.Source );
	}

	private Value UnwiredOperand( GraphNode node, ShaderInput input )
	{
		Span<float> components = stackalloc float[input.Width];
		var authored = node.ReadOverride( input, components );
		if ( authored == 0 && input.IsRequired )
			throw GraphCompileException.At( node.Id, input.Name, $"Connect the required input '{input.Name}'." );

		if ( authored == 0 && input.DefaultComponents.IsEmpty && input.DefaultError == null && (!preview || !input.IsEditable) )
			return new( input.DefaultCode, input.Width );

		var count = input.Resolve( node.Id, components, authored );
		if ( preview && input.NumericDefault.HasValue )
			return PreviewOperand( node, input.Name, components );
		var value = new Value( Literal( components[..count] ), count );
		return new( value.As( input.Width ), input.Width );
	}

	private Dictionary<string, string> customFunctions;

	// A signature can have many callers, but only one definition. Compare the generated
	// declarations so copies, imports and compiler snapshots follow the same rule.
	internal GraphDiagnostic CheckSlang( string node, string signature, string declaration )
	{
		customFunctions ??= new();
		if ( customFunctions.TryAdd( signature, declaration ) || customFunctions[signature] == declaration ) return null;
		return new( "Error", $"Another Custom Slang node defines {signature} differently. Rename this function or change its parameter types.", node, "Slang" );
	}

	private void Include( string path )
	{
		if ( !Work.Declarations.Add( path ) ) return;
		if ( Work.Includes.Length == 0 ) Work.Includes.AppendLine();
		Work.Includes.AppendLine( $"#include \"{path}\"" );
	}

	internal void Import( string module )
	{
		if ( module.EndsWith( ".slangh", StringComparison.Ordinal ) ) surface.Include( module );
		else if ( surface.Work.Declarations.Add( module ) ) surface.Work.Imports.AppendLine( $"import {module};" );
	}

	// Imports, helpers and sampler declarations belong to the surface, even inside a nested function.
	private void Declare( string name, string source, string module = null )
	{
		if ( !surface.Work.Declarations.Add( name ) ) return;
		if ( module != null ) Import( module );
		surface.header.AppendLine().AppendLine( source );
	}

	internal Value Call( string name, ShaderFunction function, string declaration, GraphNode node )
	{
		if ( function.Includes != null )
			foreach ( var path in function.Includes ) surface.Include( path );

		if ( function.CustomSignature is {} signature )
		{
			if ( surface.CheckSlang( node.Id, signature, declaration ) is {} conflict ) throw new GraphCompileException( conflict );
			Declare( signature, declaration );
		}
		else Declare( name, declaration, function.Module );
		// Bind options first to preserve preview uniform order. Their arguments follow the numeric inputs in Slang.
		var toggle = function.Toggle is {} setting ? ToggleCondition( node, setting ) : null;
		string choice = null;
		if ( function.Choice is {} option )
		{
			var index = option.Read( node );
			choice = preview ? $"int( {BindPreview( node, option.Name, [index] )} )" : index.ToString( CultureInfo.InvariantCulture );
		}

		var expression = Work.BeginExpression();
		expression.Append( function.CustomSignature == null ? "sg_" : ShaderFunction.CustomNamespace + "::" );
		expression.Append( name ).Append( "( " );
		var start = expression.Length;
		foreach ( var input in function.Inputs )
		{
			if ( input.TextureKind != null )
			{
				AppendArgument( TextureArgument( node, input, this ).Resource );
				continue;
			}
			var value = Operand( node, input ).As( input.Width );
			AppendArgument( input.Kind.Argument( value, input.Width ) );
		}
		if ( toggle != null ) AppendArgument( toggle );
		if ( choice != null ) AppendArgument( choice );
		if ( function.OutParameters != null )
		{
			foreach ( var (port, width, kind) in function.OutParameters )
			{
				var local = NewLocal( width );
				body.AppendLine( $"        {kind.SlangType( width )} {local.Code};" );
				Work.Values[new( node.Id, port )] = new( new Value( kind.AsFloat( local.Code, width ), width ) );
				AppendArgument( local.Code );
			}
			body.Append( "        " ).Append( expression ).AppendLine( " );" );
			return default;
		}
		return new( function.ResultKind.AsFloat( expression.Append( " )" ).ToString(), function.Width ), function.Width );

		void AppendArgument( string code )
		{
			if ( expression.Length != start ) expression.Append( ", " );
			expression.Append( code );
		}
	}

	private static Value DefaultInput( GraphNode node, string port, float fallback )
	{
		Span<float> components = stackalloc float[4];
		var width = node.ReadInputDefault( port, components );
		return width == 0 ? new( Number( fallback ) ) : new( Literal( components[..width] ), width );
	}

	private static string Literal( ReadOnlySpan<float> v ) => v.Length switch
	{
		1 => Number( v[0] ),
		2 => $"float2( {Number( v[0] )}, {Number( v[1] )} )",
		3 => $"float3( {Number( v[0] )}, {Number( v[1] )}, {Number( v[2] )} )",
		4 => $"float4( {Number( v[0] )}, {Number( v[1] )}, {Number( v[2] )}, {Number( v[3] )} )",
		_ => throw new ArgumentOutOfRangeException( nameof(v) )
	};

	private Value Local( Value expression, bool share = false )
	{
		if ( !share ) return DeclareLocal( expression );
		ref var local = ref CollectionsMarshal.GetValueRefOrAddDefault( Work.SharedLocals ??= new(), expression, out var found );
		if ( !found ) local = DeclareLocal( expression );
		return local;
	}

	private Value NewLocal( int width )
	{
		surface.generatedLocals++;
		return new( surface.Work.LocalName( localCount++ ), width );
	}

	private Value DeclareLocal( Value expression )
	{
		var local = NewLocal( expression.Width );
		body.AppendLine( $"        {FloatType( local.Width )} {local.Code} = {expression.Code};" );
		return local;
	}

	// Explicit postorder traversal keeps even very long chains off the C# call stack.
	// At the second visit every operand is ready, so lowering never needs to recurse.
	private IEnumerable<(GraphNode Call, string Output)> EmitDependencies( Wire root )
	{
		// A nested function has private locals and leaves its caller's stack entries in place.
		var values = Work.Values;
		var pending = surface.Work.Pending ??= new();
		int depth = pending.Count;
		var cancellation = surface.Cancellation;
		pending.Push( (root, null, null, null) );
		while ( pending.Count > depth )
		{
			cancellation.ThrowIfCancellationRequested();
			var item = pending.Pop();
			var socket = item.Wire.Source;
			if ( item.Node != null )
			{
				// A reroute forwards the entire slot, including a constant that has yet to be bound.
				if ( item.Node.Bypass.Length > 0 && item.Node.Source( item.Node.Bypass ) is {} bypass )
				{
					// Preserve a fixed output width even when bypassing a reduction such as Dot.
					var width = item.Definition.PortWidth( socket.Output, true );
					values[socket] = width == 0 ? values[bypass] : new Slot( Cast( values[bypass].Read( this, bypass ), width ) );
					continue;
				}
				if ( item.Definition?.Name == "Reroute" && item.Node.Source( "Input" ) is {} input )
				{
					values[socket] = values[input];
					continue;
				}
				// An alias reads the local for the first public output exposing this return.
				if ( item.Function is {} alias && alias.Output != socket.Output )
				{
					values[socket] = values[new( socket.Node, alias.Output )];
					continue;
				}
				if ( item.Definition?.ComponentSource is {} vector && socket.Output != vector )
				{
					var source = Read( new Wire( new( socket.Node, vector ) ) );
					// The full vector is the first port, followed by its components in order.
					var channel = Array.IndexOf( item.Definition.Outputs, socket.Output ) - 1;
					var scalar = source.Component( channel );
					Program?.Component( source, channel, scalar );
					values[socket] = new( scalar );
					continue;
				}
				var expression = item.Function != null ? InvokeFunction( item.Node, item.Function ) :
					item.Definition.Emit( this, item.Node, socket.Output );
				if ( item.Definition?.WritesOutputs == true )
				{
					Program = null;
					continue;
				}
				// These sockets name an existing value. Keep that value through chains of calls and reroutes.
				var forwardsValue = item.Function?.ForwardsArgument == true || item.Definition?.ComponentInput != null ||
					item.Definition?.Name == "Reroute" || (arguments != null && item.Definition?.Name == "SubgraphInput");
				// A node's own preview controls make its expression unique. Wired constants can be shared.
				var share = item.Definition?.IsPure == true && item.Node != lastInputOwner;
				var result = forwardsValue ? expression : Local( expression, share );
				if ( Program != null && !Program.Record( this, item.Node, item.Definition, socket.Output, expression, result, item.Function?.Body.Program ) ) Program = null;
				values[socket] = new( result );
				continue;
			}

			if ( !values.TryAdd( socket, default ) )
			{
				if ( !values[socket].IsVisiting ) continue;
				throw FeedbackLoop( socket );
			}

			// Shared consumers reuse the completed socket. Resolve its node only on the first visit.
			ReferencedNodes?.Add( socket.Node );
			var model = graph.FindNodeOrDefault( socket.Node );
			if ( model == null )
			{
				if ( item.Wire.Consumer == null ) throw new InvalidDataException( $"Unknown node '{socket.Node}'." );
				throw GraphCompileException.At( item.Wire.Consumer.Id, item.Wire.Input,
					$"{item.Wire.Input} references missing node '{socket.Node}'. Reconnect the input or disconnect it to use its default." );
			}
			var kind = model.RequireKind();
			if ( kind == "SubgraphNode" )
			{
				if ( !TryGetFunction( model, socket.Output, out var function ) )
				{
					yield return (model, socket.Output);
					if ( !TryGetFunction( model, socket.Output, out function ) )
						throw item.Wire.MissingOutput( model.CustomTitle ?? "Function" );
				}
				if ( function.Texture != null )
					throw GraphCompileException.At( model.Id, socket.Output, "Connect this texture to a texture input." );
				if ( function.Body.lightingDependency is {} lighting ) RequireLighting( model, socket.Output, lighting );
				if ( function.Body.uniformDependency is {} dependency ) RequireUniformFlow( model, socket.Output, dependency );
				pending.Push( (item.Wire, model, null, function) );
				if ( function.Output != socket.Output )
				{
					pending.Push( (new Wire( new( socket.Node, function.Output ) ), null, null, null) );
					continue;
				}
				for ( int i = 0; i < function.Arguments.Count; ++i )
				{
					var (port, input) = function.Arguments.GetAt( legacyTextureKeys ? function.Arguments.Count - 1 - i : i );
					if ( input.TextureKind != null ) continue;
					if ( Link( model, port ) is {} source ) pending.Push( (source, null, null, null) );
				}
				continue;
			}
			var op = FunctionGraph.Describe( model, kind ) ?? throw GraphCompileException.At( model.Id, socket.Output, $"ShaderGraph cannot generate {kind}. Replace it with a supported node." );
			if ( op.LightingInput != null ) RequireLighting( model, socket.Output, op );
			if ( !op.Supports( domain ) ) throw GraphCompileException.At( model.Id, socket.Output, op.DomainError );
			if ( vertexStage && op.RequiresPixel( socket.Output ) ) throw GraphCompileException.At( model.Id, socket.Output, $"{op.DisplayName}.{socket.Output} is available in the pixel stage. Disconnect it from Position Offset." );
			if ( op.TextureOutput( socket.Output ) != null )
				throw GraphCompileException.At( model.Id, socket.Output, "Use Result to read a sampled color." );
			if ( op.Emit == null || Array.IndexOf( op.Outputs, socket.Output ) < 0 )
				throw item.Wire.MissingOutput( kind );
			// Bind constants on first read, in the same order as socket defaults. Moving a value
			// across a wire can then reuse the displayed shader, including its uniform layout.
			if ( preview && op.ConstantWidth > 0 && socket.Output == "Result" )
			{
				values[socket] = new( model, op.ConstantWidth );
				continue;
			}
			if ( model.Bypass.Length > 0 && Link( model, model.Bypass ) is {} bypassWire )
			{
				pending.Push( (item.Wire, model, op, null) );
				pending.Push( (bypassWire, null, null, null) );
				continue;
			}
			if ( legacyTextureKeys && op.HasImage ) BindTexture( model );
			if ( op.RequiresUniformFlow ) RequireUniformFlow( model, socket.Output, op );
			surface.usesDerivatives |= op.UsesScreenDerivatives;
			if ( op.ReadsSceneColor && PostProcess ) surface.ReadsFrameBuffer = true;
			pending.Push( (item.Wire, model, op, null) );
			if ( kind == "SubgraphInput" && arguments != null ) continue;
			var reads = op.ReadsFor( socket.Output );
			if ( reads.SourceOutput is {} sourceOutput )
				pending.Push( (new Wire( new( socket.Node, sourceOutput ) ), null, null, null) );
			var inputs = reads.Inputs.Span;
			for ( int i = 0; i < inputs.Length; ++i )
			{
				var port = inputs[legacyTextureKeys ? inputs.Length - 1 - i : i];
				if ( Link( model, port ) is {} dependency ) pending.Push( (dependency, null, null, null) );
			}
		}
	}

	private Value Cast( Value source, int width, NumberKind kind = NumberKind.Float )
	{
		var value = kind.Argument( source.As( width ), width );
		var result = new Value( kind.AsFloat( value, width ), width );
		Program?.Cast( source, result, kind );
		return result;
	}

	internal Value FunctionInput( GraphNode node, ShaderInput fallback )
	{
		var width = fallback.Width;
		if ( width == 0 ) throw GraphCompileException.At( node.Id, "InputType", $"Unsupported function input type {node.Declaration.Type}." );
		if ( arguments != null )
		{
			var input = node.FunctionArgument();
			var parameter = new Value( input.Kind.AsFloat( $"arg{arguments.Count}", width ), width );
			if ( !arguments.TryAdd( input.Name, input ) )
				throw GraphCompileException.At( node.Id, input.Name, $"Duplicate function input {input.Name}." );
			Program?.Parameter( parameter, input );
			return parameter;
		}
		var value = Link( node, "PreviewInput" ) is {} socket ? Read( socket ) : UnwiredOperand( node, fallback );
		return Cast( value, width, fallback.Kind );
	}

	internal Value Constant( GraphNode node, int width )
	{
		var components = node.Constant( width );
		if ( arguments != null || graph.IsSubgraph || string.IsNullOrWhiteSpace( node.ParameterName ) )
			return preview ? PreviewOperand( node, null, components ) : new( Literal( components ), width );

		var literal = preview ? null : node.IsIntegerConstant ? IntegerLiteral( components ) : Literal( components );
		var field = MaterialParameter( node, node.ParameterName, width, literal );
		if ( preview ) return PreviewOperand( node, null, components );
		return new( node.IsIntegerConstant ? NumberKind.Int.AsFloat( field, width ) : field, width );
	}

	private static string IntegerLiteral( ReadOnlySpan<float> v ) => v.Length switch
	{
		1 => ((int)v[0]).ToString( CultureInfo.InvariantCulture ),
		2 => string.Create( CultureInfo.InvariantCulture, $"int2( {(int)v[0]}, {(int)v[1]} )" ),
		3 => string.Create( CultureInfo.InvariantCulture, $"int3( {(int)v[0]}, {(int)v[1]}, {(int)v[2]} )" ),
		_ => throw new ArgumentOutOfRangeException( nameof(v) )
	};

	internal string Select( GraphNode node, ShaderToggle toggle, string whenEnabled, string whenDisabled )
	{
		if ( !preview ) return toggle.Read( node ) ? whenEnabled : whenDisabled;
		return $"({ToggleCondition( node, toggle )} ? {whenEnabled} : {whenDisabled})";
	}

	private string ToggleCondition( GraphNode node, ShaderToggle toggle )
	{
		var enabled = toggle.Read( node );
		if ( !preview ) return enabled ? "true" : "false";
		return $"{BindPreview( node, toggle.Name, [enabled ? 1 : 0] )} != 0";
	}

	private Value PreviewOperand( GraphNode node, string port, ReadOnlySpan<float> values )
	{
		var value = new PreviewValue( values );
		return new( BindPreviewValue( node, port, value ), value.Width, Padded: value.Width != value.AttributeWidth );
	}

	private string BindPreview( GraphNode node, string port, ReadOnlySpan<float> value ) =>
		BindPreviewValue( node, port, new( value ) );

	private string BindPreviewValue( GraphNode node, string port, PreviewValue value )
	{
		ref var name = ref CollectionsMarshal.GetValueRefOrAddDefault( PreviewBindings, (node.Id, port), out var found );
		if ( found ) return name;
		if ( port != null ) lastInputOwner = node;
		return name = surface.DeclarePreviewValue( value );
	}

	// A ramp keeps its texture slot when ordinary uniforms are added or removed.
	private int rampCount;

	private string DeclarePreviewValue( PreviewValue value )
	{
		var name = value.Ramp == null ? Work.InputName( PreviewValues.Count ) : $"sg_ramp{rampCount++}";
		var type = value.Ramp == null ? FloatType( value.AttributeWidth ) : "Texture2D";
		if ( value.Ramp == null ) Program?.Uniform( name );
		else Program?.Texture( name, false );
		PreviewValues.Add( (name, value ) );
		WritePreviewAttribute( type, name );
		return name;
	}

	private void WritePreviewAttribute( string type, string name )
	{
		if ( Sky )
			fields.AppendLine( $"{type} {name} < Attribute( \"{name}\" ); >;" );
		else
			fields.AppendLine( $"    [Attribute( \"{name}\" )] {type} {name};" );
	}
}
