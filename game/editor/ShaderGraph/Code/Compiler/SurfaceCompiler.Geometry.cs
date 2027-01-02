using Sandbox;
using System;
using System.Collections.Generic;

namespace Editor.ShaderGraph;

internal sealed partial class SurfaceCompiler
{
	private HashSet<string> objectSpaceVaryings;
	private bool usesMeshColor;
	private bool usesSecondaryUv;
	private bool usesThirdUv;
	private bool usesPaintTint;
	private bool usesPaintBlend;

	private bool HasMeshInputs => usesMeshColor || usesSecondaryUv || usesThirdUv || usesPaintTint || usesPaintBlend;

	private enum UvSet
	{
		[Title( "UV0" )] UV0,
		[Title( "UV2" )] UV2,
		[Title( "UV3" )] UV3
	}

	private static readonly ShaderChoice<UvSet> Channel = new( "Channel" )
		{ Description = "Select the first, second or third UV set on the mesh." };

	internal static readonly NodeDefinition UV2 = RawUv( UvSet.UV2 );
	internal static readonly NodeDefinition UV3 = RawUv( UvSet.UV3 );

	private static NodeDefinition RawUv( UvSet set ) => new( set.ToString(), [], ["Result"],
		(c, _, _) => new( c.MeshUv( set ), 2 ), ResultWidth: 2, Category: "Input", Title: set.ToString() )
		{
			Domain = NodeDomain.Surface,
			Description = $"Read the {(set == UvSet.UV2 ? "second" : "third")} set of mesh texture coordinates without applying tiling."
		};

	private string MeshUv( UvSet set )
	{
		if ( set == UvSet.UV0 ) return "i.Uv";
		if ( PostProcess || Sky ) return "float2( 0 )";

		if ( set == UvSet.UV2 ) surface.usesSecondaryUv = true;
		else surface.usesThirdUv = true;
		return (vertexStage ? "varyings." : "i.Varyings.") + set;
	}

	internal Value MeshColor( string output )
	{
		surface.usesMeshColor = true;
		var color = vertexStage ? "varyings.Color" : "i.Varyings.Color";
		return output == "RGB" ? new( color + ".rgb", 3 ) : new( color + ".a" );
	}

	internal static readonly NodeDefinition VertexPaintNode = new( "VertexPaint", [], ["Color", "Blend"],
		(c, _, output) => c.VertexPaint( output ), OutputWidths: [3, 4], Category: "Input", Title: "Vertex Paint" )
		{
			Domain = NodeDomain.Surface,
			Description = "Read the color and blend layers painted with the mesh editor's Vertex Paint tool.",
			OutputDescriptions = new()
			{
				["Color"] = "Painted color. Unpainted vertices are white.",
				["Blend"] = "Painted blend values. Red, green and blue hold the amounts of layers 1, 2 and 3. Unpainted vertices are zero."
			}
		};

	private Value VertexPaint( string output )
	{
		if ( output == "Color" )
		{
			surface.usesPaintTint = true;
			return new( vertexStage ? "(varyings.PaintTint.a == 0 ? float3( 1 ) : varyings.PaintTint.rgb)" : "i.Varyings.PaintTint.rgb", 3 );
		}

		surface.usesPaintBlend = true;
		return new( vertexStage ? "varyings.PaintBlend" : "i.Varyings.PaintBlend", 4 );
	}

	internal Value Sun( string output )
	{
		if ( !PostProcess ) return new( "i.Sun" + output, 3 );
		return new( output == "Color" ? "g_DirectionalLightColor.rgb" : "g_DirectionalLightDirection.xyz", 3 );
	}

	private void DeclareVaryings( string name )
	{
		header.AppendLine().AppendLine( $"public struct {name}" ).AppendLine( "{" );
		if ( usesMeshColor ) header.AppendLine( "    public float4 Color : COLOR0;" );
		if ( usesSecondaryUv ) header.AppendLine( "    public float2 UV2 : TEXCOORD1;" );
		if ( usesThirdUv ) header.AppendLine( "    public float2 UV3 : TEXCOORD2;" );
		if ( usesPaintBlend ) header.AppendLine( "    public float4 PaintBlend : TEXCOORD4;" );
		if ( usesPaintTint ) header.AppendLine( "    public float4 PaintTint : TEXCOORD5;" );
		// The vertex hook writes these fields. A semantic would request another mesh input.
		if ( objectSpaceVaryings != null )
			foreach ( var field in objectSpaceVaryings ) header.AppendLine( $"    public {FloatType( ObjectFieldWidth( field ) )} {field};" );
		header.AppendLine( "}" );
	}

	// Object-space geometry is already available at the vertex. Interpolate only fields a pixel reads.
	internal Value ObjectGeometry( string field )
	{
		if ( vertexStage ) return new( $"i.{field}", ObjectFieldWidth( field ) );
		(surface.objectSpaceVaryings ??= new()).Add( field );
		return new( $"i.Varyings.{field}", ObjectFieldWidth( field ) );
	}

	private static int ObjectFieldWidth( string field ) => field == "ObjectTangent" ? 4 : 3;

	internal Value ViewDirection() => new( vertexStage ? "normalize( i.Camera - i.Position )" : "i.View", 3 );

	internal Value TangentViewVector( GraphNode node )
	{
		string Axis( string socket, string fallback ) => ConnectedInput( node, socket )?.As( 3 ) ?? fallback;
		var incident = ConnectedInput( node, "WorldPosition" ) is {} position ? $"normalize( {position.As( 3 )} - i.Camera )" : $"-{ViewDirection().Code}";
		var u = Axis( "TangentUWs", "i.TangentU" );
		var v = Axis( "TangentVWs", "i.TangentV" );
		var normal = Axis( "WorldNormal", "i.Normal" );
		return new( $"mul( float3x3( {u}, {v}, normalize( {normal} ) ), {incident} )", 3 );
	}

	private static readonly ShaderInput FresnelPower = new( "Power", 1, "10" );
	internal static readonly NodeDefinition FresnelNode = new( "Fresnel", ["Normal", "Direction", "Power"], ["Result"],
		(c, n, _) => c.Fresnel( n ), InputWidths: [3, 3, 1], ResultWidth: 1, Parameters: [FresnelPower], Category: "Input" )
		{
			Domain = NodeDomain.Surface, Description = "Create a rim mask that grows stronger at grazing angles. Increase Power for a narrower rim.",
			InputDescriptions = new()
			{
				["Normal"] = "Surface normal in the same space as Direction. Defaults to the world-space mesh normal.",
				["Direction"] = "Direction toward the viewer. Defaults to the direction from the surface to the camera."
			}
		};

	private Value Fresnel( GraphNode node )
	{
		var normal = ConnectedInput( node, "Normal" )?.As( 3 ) ?? "i.Normal";
		var direction = ConnectedInput( node, "Direction" ) is {} vector ? $"normalize( {vector.As( 3 )} )" : ViewDirection().Code;
		var power = Operand( node, FresnelPower ).As( 1 );
		return new( $"pow( 1.0 - dot( normalize( {normal} ), {direction} ), {power} )" );
	}

	private static readonly ShaderInput Tiling = new( "Tiling", 2, "1", "Tiling" )
		{ ExactWidthError = "Enter two finite tiling values." };

	internal static readonly NodeDefinition TextureCoordinateNode = new( "TextureCoord", [], ["Result"], (c, n, _) => c.TextureCoordinates( n ),
		ResultWidth: 2, Parameters: [Tiling], Category: "Input", Aliases: ["Texture Coordinate", "UV Map"] )
		{ InlineSetting = Tiling, Choices = [Channel], Description = "Choose a UV set and scale its texture coordinates with Tiling." };

	private Value TextureCoordinates( GraphNode node )
	{
		var uv = SelectChoice( node, Channel, index => MeshUv( (UvSet)index ) );
		Span<float> components = stackalloc float[2];
		node.ReadValues( Tiling, components );
		if ( preview )
		{
			var field = BindPreview( node, Tiling.Name, components );
			// Legacy graphs treat near-zero tiling as identity (Vector2.IsNearZeroLength).
			return new( $"{uv} * (dot( {field}, {field} ) <= 1e-8 ? float2( 1 ) : {field})", 2 );
		}
		var scale = new Vector2( components[0], components[1] );
		if ( scale.IsNearZeroLength || scale == Vector2.One ) return new( uv, 2 );
		return new( $"{uv} * float2( {Number( scale.x )}, {Number( scale.y )} )", 2 );
	}
}
