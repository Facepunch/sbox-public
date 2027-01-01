using Sandbox;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Editor.ShaderGraph;

/// <summary>Inputs needed by one output, or a sibling output whose computed value it reuses.</summary>
internal readonly record struct SocketReads( ReadOnlyMemory<string> Inputs, string SourceOutput = null );

// Dynamic sockets usually take the widest operand. A mixing factor never widens a result.
internal enum WidthRule { Widest, FirstPair, Append }

// Arithmetic sockets carry floats. Convert at typed function boundaries.
internal enum NumberKind { Float, Int, Bool }

internal static class ShaderNumbers
{
	internal static void ConvertDefault( this NumberKind kind, Span<float> values )
	{
		if ( kind == NumberKind.Bool ) values[0] = values[0] == 0 ? 0 : 1;
		if ( kind == NumberKind.Int )
			foreach ( ref var value in values )
				value = Math.Clamp( MathF.Truncate( value ), int.MinValue, MathF.BitDecrement( int.MaxValue ) );
	}

	internal static string SlangType( this NumberKind kind, int width ) => kind switch
	{
		NumberKind.Bool => "bool",
		NumberKind.Int => width == 1 ? "int" : $"int{width}",
		_ => SurfaceCompiler.FloatType( width )
	};

	internal static string Argument( this NumberKind kind, string value, int width ) => kind switch
	{
		NumberKind.Bool => $"({value} != 0.0)",
		NumberKind.Int => $"{kind.SlangType( width )}( {value} )",
		_ => value
	};

	internal static string AsFloat( this NumberKind kind, string value, int width ) =>
		kind == NumberKind.Float ? value : $"{SurfaceCompiler.FloatType( width )}( {value} )";
}

[Flags]
public enum NodeDomain { Any = 0, OpaqueOrMasked = 1, Translucent = 2, PostProcess = 4, Sky = 8, Surface = OpaqueOrMasked | Translucent, SceneColor = Translucent | PostProcess }

/// <summary>
/// One node's asset name, socket signature and shader expression. A node can emit a different
/// expression for each requested output. The compiler shares repeated uses of the same socket.
/// </summary>
internal sealed partial record NodeDefinition( string Name, string[] Inputs, string[] Outputs,
	Func<SurfaceCompiler, GraphNode, string, SurfaceCompiler.Value> Emit = null, int ConstantWidth = 0,
	int InputWidth = 0, int ResultWidth = 0, ShaderInput[] Parameters = null, string Category = "Math", string Title = null, int[] InputWidths = null, int[] OutputWidths = null, string[] Aliases = null, ShaderToggle Toggle = null )
{
	internal ShaderOperation Operation { get; init; }
	internal (string Signature, string Declaration)? Slang { get; init; }
	internal string[] UnaryOperations { get; init; }
	public string Description { get; init; }
	// Built-ins with implicit shader inputs can supply help without creating editable parameters.
	public Dictionary<string, string> InputDescriptions { get; init; }
	public Dictionary<string, string> OutputDescriptions { get; init; }

	// Keep help keyed by the saved socket name, independent of its label or group.
	internal string PortDescription( string key, bool output )
	{
		if ( !output )
		{
			var input = Parameter( key );
			if ( input?.Description != null || input is { IsEditable: true } ) return input.Description;
			return InputDescriptions?.GetValueOrDefault( key ) ?? Description;
		}
		if ( OutputDescriptions?.GetValueOrDefault( key ) is {} help ) return help;
		if ( ComponentSource == null && ComponentInput == null ) return Description;
		return key switch
		{
			"R" => "Red channel.", "G" => "Green channel.", "B" => "Blue channel.", "A" => "Alpha channel.",
			"X" => "First component.", "Y" => "Second component.", "Z" => "Third component.", "W" => "Fourth component.",
			_ => Description
		};
	}

	// Equal expressions may share a local only when evaluating the node has no shader-side effects.
	internal bool IsPure { get; init; }
	// The emitter populates the whole set of output slots instead of returning one expression.
	internal bool WritesOutputs { get; init; }
	internal static string DefaultOutput( ICollection<string> ports, string title, out string error )
	{
		error = null;
		if ( ports.Count == 1 ) return ports.First();
		if ( ports.Contains( "Result" ) ) return "Result";
		error = ports.Count == 0 ? $"{title} has no output sockets." : $"Choose an output on {title}: {string.Join( ", ", ports )}.";
		return null;
	}
	internal bool IsParameter => ConstantWidth > 0 || Name is "Branch" or "Boolean" or "MultiSwitch";
	internal string ReferenceKind { get; init; }
	internal bool CanCreate => ReferenceKind == null && (Emit != null || Name == "CommentNode");
	internal Dictionary<(string Key, bool Output), string> PortLabels { get; init; }
	internal ShaderInput Parameter( string key )
	{
		if ( Parameters != null )
			foreach ( var input in Parameters )
				if ( input.Name == key ) return input;
		return null;
	}
	// Numeric settings without a wire use the same controls as unplugged sockets.
	internal ShaderInput InlineSetting { get; init; }
	internal ShaderInput EditableInput( string key ) => Parameter( key ) is { IsEditable: true } input ? input : null;
	internal string PortLabel( string key, bool output ) =>
		PortLabels?.GetValueOrDefault( (key, output) ) ?? (output ? null : Parameter( key )?.Label) ?? key;

	// Most nodes read all their inputs. Multi-output nodes can describe a narrower dependency here.
	public Func<string, SocketReads> Reads { get; init; }
	/// <summary>Vector output whose other sockets expose individual XYZW or RGBA channels.</summary>
	public string ComponentSource { get; init; }
	/// <summary>Input whose components are exposed individually, without a full vector output.</summary>
	public string ComponentInput { get; init; }

	/// <summary>Zero shows the vector, 1-4 isolate XYZW or RGBA. Other outputs use their own shaders.</summary>
	public int? PreviewChannel( string output )
	{
		if ( ComponentSource == null && ComponentInput == null ) return null;
		// A forwarded resource need not match this node's numeric result.
		if ( TexturePort( output ) != null ) return null;
		if ( TextureOutput( output ) != null ) return 0;
		var index = Array.IndexOf( Outputs, output );
		if ( index < 0 ) return null;
		return ComponentInput == null ? index : index + 1;
	}

	public SocketReads ReadsFor( string output ) => ComponentSource is {} source && output != source
		? new( default, source ) : Reads?.Invoke( output ) ?? new( Inputs );

	// Only variable-width results transmit size changes to downstream sockets.
	internal WidthRule WidthRule { get; init; }
	internal ReadOnlySpan<string> WidthInputs => ResultWidth != 0 || OutputWidths != null || Outputs.Length != 1
		? [] : WidthRule == WidthRule.FirstPair ? Inputs.AsSpan( 0, 2 ) : Inputs;

	public bool UsesScreenDerivatives { get; init; }
	// Pixels can visit different lights, so the light loop cannot take screen derivatives.
	internal bool RequiresUniformFlow { get => field || UsesScreenDerivatives || ReadsSceneColor; init; }
	internal string LightRestriction => $"{DisplayName} needs screen derivatives. Use it outside the Lighting branch, for example in Composite Lighting.";
	// The preview can emit these inputs once per output without a graph node.
	internal bool IsContextInput { get; init; }
	internal ShaderInput LightingInput { get; init; }
	internal string LightingError => $"{DisplayName} is only available in the {LightingInput.Label} branch of an Advanced surface. Preview the graph output to see it.";
	public bool PixelOnly { get => field || UsesScreenDerivatives; init; }
	public string[] PixelOutputs { get; init; }
	public bool RequiresPixel( string output ) => PixelOnly || (PixelOutputs != null && Array.IndexOf( PixelOutputs, output ) >= 0);
	public bool ReadsSceneColor { get; init; }
	public bool HasImage { get; init; }

	internal ShaderInput[] TextureOutputs { get; init; }
	internal string TextureOutput( string port )
	{
		if ( port == "Texture" && (ReferenceKind ?? Name) is "TextureSampler" or "TextureCube" or "Texture3D" or "Texture2DArray" )
			return ReferenceKind ?? Name;

		return TexturePort( port )?.TextureKind;
	}

	internal ShaderInput TexturePort( string port )
	{
		if ( TextureOutputs != null )
			foreach ( var output in TextureOutputs )
				if ( (output.ForwardAs ?? output.Name) == port ) return output;
		return null;
	}

	internal NumberKind[] ReturnKinds { get; init; }

	internal NumberKind PortKind( string port, bool output )
	{
		if ( output && NodeCatalog.IsIntegerConstant( ReferenceKind ?? Name ) ) return NumberKind.Int;
		if ( Name == "SubgraphInput" ) return Parameter( "Default" )?.Kind ?? NumberKind.Float;
		if ( ReturnKinds != null && (output || Name == "FunctionResult") )
		{
			int index = Array.IndexOf( output ? Outputs : Inputs, port );
			if ( index >= 0 ) return ReturnKinds[index];
		}
		if ( !output && Parameter( port ) is {} input && input.Kind != NumberKind.Float ) return input.Kind;
		return BooleanSocket( port, output ) ? NumberKind.Bool : NumberKind.Float;
	}

	internal bool IsBoolean( string port, bool output ) => PortKind( port, output ) == NumberKind.Bool;

	private bool BooleanSocket( string port, bool output ) => Name switch
	{
		"Boolean" or "BooleanReference" or "Compare" or "Approximately" or "InRange" => output,
		"And" or "Or" or "Xor" or "Not" or "Nand" or "Nor" or "Xnor" or "Implication" or "NotImplication" => true,
		"Select" => !output && port == "Condition",
		_ => false
	};
	public ShaderChoice[] Choices { get => field ?? (HasImage ? SurfaceCompiler.TextureChoices : []); init; }
	public ShaderChoice FindChoice( string name )
	{
		foreach ( var choice in Choices )
			if ( choice.Name == name ) return choice;
		return null;
	}
	public NodeDomain Domain { get; init; }
	public bool Supports( NodeDomain domain ) => Domain == NodeDomain.Any || (Domain & domain) != 0;
	internal bool CanAddTo( GraphDocument document ) => Supports( document.Domain ) || (Name == "SceneColor" && document.HasSurfaceSettings);
	public string DomainError => Domain switch
	{
		NodeDomain.Surface | NodeDomain.Sky when Name == "CustomSlang" => "Post-process shaders cannot use #include. Put the calculation in the function body.",
		NodeDomain.Sky => $"{DisplayName} requires a sky graph.",
		NodeDomain.PostProcess => $"{DisplayName} requires a post-process graph.",
		NodeDomain.SceneColor => $"{DisplayName} requires a translucent surface or post-process graph.",
		_ => $"{DisplayName} requires a surface graph."
	};

	// A zero width accepts a scalar or vector and follows the operands during compilation.
	public int PortWidth( string port, bool output )
	{
		var widths = output ? OutputWidths : InputWidths;
		if ( widths == null ) return output ? ResultWidth : InputWidth;
		var index = Array.IndexOf( output ? Outputs : Inputs, port );
		return index >= 0 ? widths[index] : 0;
	}

	public string DisplayName { get; } = Title ?? Name.ToTitleCase();
}

[Sandbox.SkipHotload]
internal static class NodeCatalog
{
	private static readonly string[] Unary = ["Input"];
	private static readonly string[] Binary = ["A", "B"];
	private static readonly string[] TextureInputs = ["Coords"];

	private static readonly string[] Result = ["Result"];

	internal static bool IsIntegerConstant( string kind ) => kind is "Int" or "Int2" or "Int3";

	// Add an intrinsic with Math(), or give a node its own Emit callback for custom code.
	// The declared sockets drive canvas plugs, traversal, palette and headless tools.
	private static NodeDefinition[] DefineNodes() =>
	[
		MaterialInputs.Advanced,
		GraphNode.DefineSlang( GraphNode.DefaultSlang, "Custom Slang" ) with { Aliases = ["Code", "Expression"] },
		CameraNodes.Camera,
		LightingNodes.AmbientLightColor,
		LightingNodes.LightInfo,
		LightingNodes.ShadedColor,
		new( "SkyDirection", [], Result, (_, _, _) => new( "(-i.View)", 3 ), ResultWidth: 3, Category: "Input" )
		{ Domain = NodeDomain.Sky, Description = "Unit direction from the camera into the sky. Z is 1 overhead and 0 at the horizon." },
		new( "Sun", [], ["Direction", "Color"], (c, _, socket) => c.Sun( socket ), ResultWidth: 3, Category: "Input", Aliases: ["Directional Light"] )
		{
			IsContextInput = true, PixelOnly = true, Description = "Read the direction and color of the scene's directional light.",
			OutputDescriptions = new()
			{
				["Direction"] = "Direction of the scene's directional light in world space.",
				["Color"] = "RGB color of the scene's directional light."
			}
		},
		CameraNodes.ScreenPosition,
		CameraNodes.ScreenCoordinate,
		CameraNodes.Depth( linear: false ),
		CameraNodes.Depth( linear: true ),
		new( "FunctionResult", [], [] ),
		new( "Time", [], Result, (c, _, _) => new( c.TimeExpression() ), ResultWidth: 1, Category: "Input" )
		{ Description = "Elapsed shader time in seconds. Multiply by a rate to control animation speed." },
		new( "UV0", [], Result, (_, _, _) => new( "i.Uv", 2 ), ResultWidth: 2, Category: "Input", Title: "UV0" )
		{ Description = "Read the first set of texture coordinates without applying tiling." },
		new( "ViewportNode", [], ["ViewportSize", "ViewportInverseSize", "ViewportOffset", "ViewportMinZ", "ViewportMaxZ"],
			(c, _, socket) => socket switch
			{
				"ViewportSize" => new( c.PostProcess ? "g_vViewportSize" : "i.ViewportSize", 2 ),
				"ViewportInverseSize" => new( c.PostProcess ? "g_vInvViewportSize" : "rcp( i.ViewportSize )", 2 ),
				"ViewportOffset" => new( c.PostProcess ? "g_vViewportOffset" : "i.ViewportOffset", 2 ),
				"ViewportMinZ" => new( c.PostProcess ? "g_flViewportMinZ" : "i.DepthRange.x" ),
				_ => new( c.PostProcess ? "g_flViewportMaxZ" : "i.DepthRange.y" )
			}, OutputWidths: [2, 2, 2, 1, 1], Category: "Input", Title: "Viewport" )
		{
			IsContextInput = true, PixelOnly = true, Description = "Read the viewport size, inverse size, pixel offset and depth range. Use inverse size for one-pixel UV steps.",
			PortLabels = new()
			{
				[("ViewportSize", true)] = "Size", [("ViewportInverseSize", true)] = "Inverse Size",
				[("ViewportOffset", true)] = "Offset", [("ViewportMinZ", true)] = "Min Z", [("ViewportMaxZ", true)] = "Max Z"
			},
			OutputDescriptions = new()
			{
				["ViewportSize"] = "Width and height of the viewport in pixels.",
				["ViewportInverseSize"] = "UV step for one pixel along each axis. Use this to sample neighboring pixels.",
				["ViewportOffset"] = "Pixel offset of the viewport origin in the render target.",
				["ViewportMinZ"] = "Lower bound of the viewport depth range.",
				["ViewportMaxZ"] = "Upper bound of the viewport depth range."
			}
		},
		SurfaceCompiler.TextureCoordinateNode,
		SurfaceCompiler.UV2,
		SurfaceCompiler.UV3,
		SurfaceCompiler.TransformNormalNode,
		SurfaceCompiler.TransformDirectionNode,
		SurfaceCompiler.FresnelNode,
		new( "SceneColor", TextureInputs, ["Result", "Width", "Height", "TexelWidth", "TexelHeight"],
			(c, n, output) => c.SceneColor( n, output ), InputWidth: 2, OutputWidths: [3, 1, 1, 1, 1], Category: "Input" )
		{
			Domain = NodeDomain.SceneColor, PixelOnly = true, ReadsSceneColor = true, Choices = SurfaceCompiler.SceneAddressModes,
			ReturnKinds = [NumberKind.Float, NumberKind.Int, NumberKind.Int, NumberKind.Float, NumberKind.Float],
			Reads = output => output == "Result" ? new( TextureInputs ) : default,
			PortLabels = new() { [("TexelWidth", true)] = "Texel Width", [("TexelHeight", true)] = "Texel Height" },
			Description = "Read the scene color and texture dimensions. Adding this node makes a surface translucent.",
			InputDescriptions = new() { ["Coords"] = "Screen UVs from 0 to 1. Leave empty to sample the current pixel." }
		},
		TileAndOffset.Definition,
		SurfaceCompiler.ColorRamp,
		new( "ObjectPosition", [], Result, (c, _, _) => c.ObjectGeometry( "ObjectPosition" ), ResultWidth: 3, Category: "Input" )
		{ Domain = NodeDomain.Surface, Description = "Get the surface position relative to the model's origin, before the world transform." },
		new( "ObjectSpaceNormal", [], Result, (c, _, _) => c.ObjectGeometry( "ObjectNormal" ), ResultWidth: 3, Category: "Input" )
		{ Domain = NodeDomain.Surface, Description = "Read the surface normal in the model's local coordinate system." },
		new( "WorldNormal", [], Result, (_, _, _) => new( "i.Normal", 3 ), ResultWidth: 3, Category: "Input" )
		{ Domain = NodeDomain.Surface, Description = "Read the surface normal in world space. Use it to mask surfaces by slope." },
		new( "VertexColor", [], ["RGB", "Alpha"], (c, _, output) => c.MeshColor( output ), OutputWidths: [3, 1], Category: "Input" )
		{ Domain = NodeDomain.Surface, Description = "Read the vertex colors and alpha imported with a model, interpolated across each triangle." },
		SurfaceCompiler.VertexPaintNode,
		new( "Tint", [], ["RGBA"], (_, _, _) => new( "i.VertexTint", 4 ), ResultWidth: 4, Category: "Input" )
		{ Domain = NodeDomain.Surface, PixelOnly = true, Description = "Read the model tint, including alpha. Multiply it into the surface color to apply the tint." },
		new( "WorldTangent", [], ["U", "V"], (_, _, axis) => new( axis == "U" ? "i.TangentU" : "i.TangentV", 3 ), ResultWidth: 3, Category: "Input" )
		{ IsContextInput = true, Domain = NodeDomain.Surface, Description = "Get the world-space directions of increasing U and V on the surface." },
		new( "WorldPosition", [], Result, (c, _, _) => new( c.PostProcess ? "i.WorldPosition( i.Uv )" : "i.Position", 3 ), ResultWidth: 3, Category: "Input" )
		{ Description = "Get the world-space position at this point. Use it to align a pattern across objects." },
		new( "ViewDirection", [], Result, (c, _, _) => c.ViewDirection(), ResultWidth: 3, Category: "Input" )
		{ Domain = NodeDomain.Surface, Description = "Get the unit direction from the surface toward the camera in world space." },
		new( "TangentViewVector", ["WorldPosition", "WorldNormal", "TangentUWs", "TangentVWs"], Result,
			(c, n, _) => c.TangentViewVector( n ), InputWidth: 3, ResultWidth: 3, Category: "Input" )
		{
			Domain = NodeDomain.Surface, Description = "Express the direction from the camera to the surface in tangent space.",
			InputDescriptions = new()
			{
				["WorldPosition"] = "World-space point to view. Defaults to the current surface position.",
				["WorldNormal"] = "Surface normal in world space. Defaults to the mesh normal.",
				["TangentUWs"] = "Direction of increasing U in world space. Defaults to the mesh tangent.",
				["TangentVWs"] = "Direction of increasing V in world space. Defaults to the mesh bitangent."
			}
		},
		new( "IsFrontFace", [], Result, (_, _, _) => new( "(i.FrontFace ? 1.0 : 0.0)" ), ResultWidth: 1, Category: "Input" )
		{ Domain = NodeDomain.Surface, PixelOnly = true, Description = "Return 1 for a front-facing triangle and 0 for a back-facing triangle." },
		TextureLayout( cube: false ),
		TextureLayout( cube: true ),
		.. SurfaceCompiler.TextureOperations( "TextureSampler", "Texture", "Texture2D" ),
		.. SurfaceCompiler.TextureOperations( "TextureCube", "Texture Cube", "Texture Cube" ),
		.. SurfaceCompiler.TextureOperations( "Texture3D", "Volume Texture", "Volume Texture" ),
		.. SurfaceCompiler.TextureOperations( "Texture2DArray", "Texture Array", "Texture Array" ),
		new( "Texture3D", TextureInputs, ["Result", "R", "G", "B", "A", "Texture"], (c, n, _) => c.SampleVolume( n ),
			InputWidth: 3, OutputWidths: [4, 1, 1, 1, 1, 0], Category: "Texture", Title: "Volume Texture", Aliases: ["Texture3D", "UVW"] )
		{
			HasImage = true, RequiresUniformFlow = true, ComponentSource = "Result", Choices = SurfaceCompiler.VolumeChoices,
			Description = "Sample a 3D texture at UVW. Choose a volume for preview and set the named render attribute on the draw.",
			InputDescriptions = new() { ["Coords"] = "Normalized XYZ coordinates. Defaults to the middle slice." }
		},
		new( "Texture2DArray", ["Coords", "Slice"], ["Result", "R", "G", "B", "A", "Texture"], (c, n, _) => c.SampleVolume( n ),
			InputWidths: [2, 1], OutputWidths: [4, 1, 1, 1, 1, 0], Category: "Texture", Title: "Texture Array",
			Parameters: [ShaderInput.Uv(), SurfaceCompiler.ArraySlice] )
		{
			HasImage = true, RequiresUniformFlow = true, ComponentSource = "Result", Choices = SurfaceCompiler.SamplerChoices,
			Description = "Sample a slice of a 2D array. Supply the array by render attribute at runtime."
		},
		SurfaceCompiler.TriplanarColor,
		SurfaceCompiler.TriplanarNormal,
		new( "CommentNode", [], [], Category: "Utility", Title: "Comment" )
		{ Description = "Add a note to explain part of the graph. Comments have no effect on the shader." },
		new( "Reroute", Unary, Result, (c, n, _) => c.Input( n, "Input" ), Category: "Utility" )
		{ Description = "Route a wire through another point without changing its value." },
		ChannelNodes.Split,
		ChannelNodes.Combine,
		ChannelNodes.Append,
		ChannelNodes.Swizzle,
		ChannelNodes.ComponentMask,
		new( "OneMinus", ["In"], ["Out"], (c, n, _) =>
		{
			var input = c.Input( n, "In" );
			return new( $"1.0 - {input.Code}", input.Width );
		} )
		{ Description = "Subtract each component from 1. Use this to invert a mask." },
		Constant( "Float", 1, Result ),
		Constant( "Float2", 2, ["Result", "X", "Y"] ),
		Constant( "Float3", 3, ["Result", "X", "Y", "Z"] ),
		Constant( "Float4", 4, ["Result", "R", "G", "B", "A"] ),
		Constant( "Int", 1, Result ),
		Constant( "Int2", 2, ["Result", "X", "Y"] ),
		Constant( "Int3", 3, ["Result", "X", "Y", "Z"] ),
		Constant( "Color", 4, ["Result", "R", "G", "B", "A"], color: true ),
		Math( "Add", "+", "Add A and B component by component.", Binary, Infix: true ),
		Math( "Subtract", "-", "Subtract B from A. For positions, the result points from B to A.", Binary, Infix: true ),
		Math( "Multiply", "*", "Multiply matching components. Use a single number to scale a vector or color.", Binary, Infix: true ),
		Math( "Divide", "/", "Divide A by B component by component. Keep the divisor away from zero.", Binary, Infix: true ),
		Math( "Mod", "%", "Return the remainder after dividing A by B. Use a nonzero divisor.", Binary, Infix: true ),
		Math( "Abs", "abs", "Make negative components positive without changing their magnitude.", Unary ),
		Math( "Arccos", "acos", "Get the angle in radians whose cosine is the input. Use values from -1 to 1.", Unary ),
		Math( "Arcsin", "asin", "Get the angle in radians whose sine is the input. Use values from -1 to 1.", Unary ),
		Math( "Arctan", "atan", "Convert a slope to its angle in radians. Use Arctan 2 to preserve the quadrant.", Unary ),
		Math( "Sign", "sign", "Return -1, 0 or 1 for each negative, zero or positive component.", Unary ),
		Math( "Truncate", "trunc", "Discard the fractional part of each component, rounding toward zero.", Unary ),
		Math( "Sinh", "sinh", "Hyperbolic sine. Useful for exponential curves symmetric around the origin.", Unary ),
		Math( "Cosh", "cosh", "Hyperbolic cosine. Use it for hanging cable shapes.", Unary ),
		Math( "Tanh", "tanh", "Hyperbolic tangent. Softly limit signed values to the range from -1 to 1.", Unary ),
		Math( "Ceil", "ceil", "Round each component up to the next integer. Whole numbers stay unchanged.", Unary ),
		Math( "Cosine", "cos", "Get the cosine of an angle in radians. One full cycle is 2 pi.", Unary ),
		Math( "Floor", "floor", "Round each component down to an integer. For example, -0.2 becomes -1.", Unary ),
		Math( "Frac", "frac", "Subtract the floor to repeat a value from 0 up to, but excluding, 1.", Unary ),
		Math( "Normalize", "normalize", "Scale a nonzero vector to length 1 while keeping its direction.", Unary ),
		UnaryFunctions.Define( "DDX", "Horizontal Derivative", "Estimate how much the input changes across neighboring pixels horizontally.", true, UnaryFunctions.Precision, "ddx", "ddx_coarse", "ddx_fine" ),
		UnaryFunctions.Define( "DDY", "Vertical Derivative", "Estimate how much the input changes across neighboring pixels vertically.", true, UnaryFunctions.Precision, "ddy", "ddy_coarse", "ddy_fine" ),
		UnaryFunctions.Define( "DDXY", "Fwidth", "Add the absolute horizontal and vertical derivatives. Use this width to soften procedural edges.", true, null, "fwidth" ),
		UnaryFunctions.Define( "Exponential", "Exp", "Raise e or 2 to the input power.", false, UnaryFunctions.Exponent, "exp", "exp2" ),
		UnaryFunctions.Define( "BaseLog", "Logarithm", "Find the exponent that produces the input in the selected base. Use positive inputs.", false, UnaryFunctions.Logarithm, "log", "log2", "log10" ),
		Intrinsic( "Min", "min", "Choose the smaller value of each pair of components.", [new( "InputA", 1, DefaultKey: "DefaultA" ), new( "InputB", 1, DefaultKey: "DefaultB" )] ),
		Intrinsic( "Max", "max", "Choose the larger value of each pair of components.", [new( "InputA", 1, DefaultKey: "DefaultA" ), new( "InputB", 1, DefaultKey: "DefaultB" )] ),
		Intrinsic( "Power", "pow", "Raise A to the power B. Use a positive base for fractional exponents.", [new( "A", 1, "1" ), new( "B", 1, "1" )] ),
		Intrinsic( "Step", "step", "Return 0 below Edge and 1 at or above it. Use this for a sharp cutoff.", [new( "Edge", 1 ), new( "Input", 1 )] ),
		Intrinsic( "SmoothStep", "smoothstep", "Fade smoothly from 0 at Edge 1 to 1 at Edge 2. Keep Edge 2 above Edge 1.", [new( "Edge1", 1 ), new( "Edge2", 1 ), new( "Input", 1 )] ),
		Intrinsic( "Lerp", "lerp", "Interpolate from A at fraction 0 to B at 1. Values outside this range extrapolate.", [new( "A", 1 ), new( "B", 1, "1" ), new( "C", 1, "0.5", "Fraction" ) { Label = "Fraction" }], widthFromPair: true ),
		MapRange.Definition,
		SurfaceCompiler.BlendNode,
		SurfaceCompiler.CompareNode,
		SurfaceCompiler.ComparisonBranch,
		SurfaceCompiler.BooleanNode,
		SurfaceCompiler.SelectNode,
		GraphNode.DescribeSwitch( null ),
		SurfaceCompiler.LayerBlend(),
		Math( "Length", "length", "Measure the length of a vector or the absolute value of a number.", Unary, Scalar: true ),
		Math( "Distance", "distance", "Measure the straight-line distance between A and B.", Binary, Scalar: true, DefaultB: "0" ),
		Math( "Round", "round", "Round each component to the nearest integer.", Unary ),
		Math( "Saturate", "saturate", "Clamp each component to the range 0 to 1.", Unary ),
		Math( "Sine", "sin", "Get the sine of an angle in radians. One full cycle is 2 pi.", Unary ),
		Math( "Sqrt", "sqrt", "Take the square root of each component. Use nonnegative inputs.", Unary ),
		Math( "Tan", "tan", "Get the tangent of an angle in radians. Avoid odd multiples of pi over 2.", Unary )
	];

	internal static string ImageKind( string kind ) => kind switch
	{
		"TextureCube" or "TextureCubeReference" => "TextureCube",
		"Texture3D" or "Texture3DReference" or "Texture3DLOD" => "Texture3D",
		"Texture2DArray" or "Texture2DArrayReference" => "Texture2DArray",
		_ => "TextureSampler"
	};

	internal static NodeDefinition TextureLayout( bool cube ) => new NodeDefinition( cube ? "TextureCube" : "TextureSampler", TextureInputs,
		["Result", "R", "G", "B", "A", "Texture"], (c, n, _) => c.SampleTexture( n, cube ), InputWidth: cube ? 3 : 2,
		OutputWidths: [4, 1, 1, 1, 1, 0], Category: "Texture", Aliases: cube ? ["Cubemap", "Environment Texture"] : ["Image Texture", "Sample Texture 2D"] )
		{
			HasImage = true, ComponentSource = "Result",
			OutputDescriptions = new() { ["Texture"] = "Pass the image to a function without sampling it here." },
			InputDescriptions = new() { ["Coords"] = cube ? "3D lookup direction. Defaults to the direction toward the camera." : ShaderInput.UvDescription },
			Description = cube ? "Sample a cubemap with a 3D direction." : "Sample a 2D texture at UV coordinates. Use the individual channels for masks."
		};

	private static NodeDefinition Constant( string name, int width, string[] outputs, bool color = false ) =>
		new( name, [], outputs, (c, n, _) => c.Constant( n, width ), ConstantWidth: width, ResultWidth: width, OutputWidths: outputs.Select( p => p == "Result" ? width : 1 ).ToArray(),
			Category: color ? "Color" : "Input", Aliases: color ? ["Colour", "RGB", "RGBA", "HDR", "Tint"] : width == 1 ? ["Value", "Scalar"] : [$"Vector{width}"] )
		{
			ComponentSource = width > 1 ? "Result" : null, IsPure = true,
			Description = (IsIntegerConstant( name ) ? "Set whole numbers for indices and counts." :
				color ? "Pick an HDR color with alpha." : width == 1 ? "Set a number." : $"Set a {width}-component vector.")
				+ " Give it a name to expose it as a parameter."
		};

	// Scalar defaults become uniforms in the preview. Wired operands retain their vector width.
	private static NodeDefinition Intrinsic( string name, string slang, string description, ShaderInput[] ports, bool widthFromPair = false ) =>
		new ShaderIntrinsic( slang, ports ) { WidthFromPair = widthFromPair }.Define( name, default ) with { IsPure = true, Description = description };

	private static NodeDefinition Math( string name, string slang, string description, string[] inputs, bool Infix = false, bool Scalar = false, string DefaultB = "1" )
	{
		var ports = inputs.Select( (port, i) => new ShaderInput( port, 1, i == 0 ? "0" : DefaultB ) ).ToArray();
		return new ShaderIntrinsic( slang, ports, ScalarResult: Scalar ) { Infix = Infix }.Define( name, default ) with { IsPure = true, Description = description };
	}

	// The editor can initialize this type while enrolling assemblies, before their node factories are visible.
	private sealed record Catalog( Dictionary<string, NodeDefinition> ByName, NodeDefinition[] Creatable )
	{
		public readonly Lazy<PreviewKernel> SurfacePreview = new( () => new( false, Creatable ) );
		public readonly Lazy<PreviewKernel> PostPreview = new( () => new( true, Creatable ) );
		// Untyped legacy sockets use the same asset keys across all instances.
		public readonly Dictionary<string, string> DefaultKeys = ByName.Values.SelectMany( n => n.Inputs )
			.Distinct().ToDictionary( port => port, port => "Default" + port );
	}
	private static Lazy<Catalog> catalog = new( Build );
	private static Catalog Build()
	{
		var nodes = DefineNodes().ToDictionary( n => n.Name, StringComparer.Ordinal );
		// Only the blackboard can create references. Their source determines the socket layout.
		foreach ( var type in nodes.Values.ToArray() )
		{
			if ( !type.IsParameter && !type.HasImage ) continue;
			var reference = SurfaceCompiler.ReferenceType( type );
			// Imports and copies can see the reference before its owner. Keep all legal slots.
			if ( type.Name == "MultiSwitch" ) reference = reference with { Inputs = SwitchChoice.Slots };
			nodes.Add( reference.Name, reference );
		}
		foreach ( var (method, attribute) in EditorTypeLibrary.GetMethodsWithAttribute<ShaderNodeAttribute>() )
		{
			try
			{
				var name = attribute.AssetName ?? method.Name;
				var operation = method.InvokeWithReturn<ShaderOperation>( null );
				var node = operation.Define( name, method.GetDisplayInfo() );
				nodes.Add( name, node with
				{
					// A project extension must never change the shared shader for unrelated graphs.
					Operation = method.DeclaringType.TargetType.Assembly == typeof( NodeCatalog ).Assembly ? operation : null,
					Description = method.Description,
					OutputDescriptions = operation.OutputDescriptions,
					IsPure = attribute.IsPure,
					Domain = attribute.Domain,
					ReadsSceneColor = operation.ReadsSceneColor,
					UsesScreenDerivatives = operation.UsesScreenDerivatives
				} );
			}
			catch ( Exception e ) { Log.Warning( $"Cannot register shader node {method.Name}: {e.Message}" ); }
		}
		// Both searches use stable score ordering. Break ties before the picker takes its first 20.
		var creatable = nodes.Values.Where( n => n.CanCreate )
			.OrderBy( n => n.Category, StringComparer.Ordinal ).ThenBy( n => n.DisplayName, StringComparer.Ordinal )
			.ThenBy( n => n.Name, StringComparer.Ordinal ).ToArray();
		return new( nodes, creatable );
	}
	[EditorEvent.Hotload]
	private static void Refresh() => catalog = new( Build );
	internal static string DefaultKey( string port ) => catalog.Value.DefaultKeys.GetValueOrDefault( port ) ?? "Default" + port;
	public static NodeDefinition Find( string name ) => catalog.Value.ByName.GetValueOrDefault( name );
	internal static Lazy<PreviewKernel> Preview( bool post ) => post ? catalog.Value.PostPreview : catalog.Value.SurfacePreview;
	public static IEnumerable<NodeDefinition> Creatable => catalog.Value.Creatable;
	public static IEnumerable<NodeDefinition> ForGraph( GraphDocument document ) =>
		Creatable.Where( n => n.CanAddTo( document ) );
}
