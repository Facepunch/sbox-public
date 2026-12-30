using System;
using System.Collections.Generic;

namespace Editor.ShaderGraph;

internal sealed partial class SurfaceCompiler
{
	private HashSet<string> objectSpaceVaryings;
	private bool usesMeshColor;
	private bool usesSecondaryUv;

	internal Value MeshColor( string output )
	{
		surface.usesMeshColor = true;
		var color = vertexStage ? "varyings.Color" : "i.Varyings.Color";
		return output == "RGB" ? new( color + ".rgb", 3 ) : new( color + ".a" );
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
	private static readonly ShaderToggle Secondary = new( "UseSecondaryCoord", false )
		{ Description = "Use the second set of mesh UVs. Only available for pixel shading.", VertexRestriction = "Secondary UVs are only available in the pixel stage. Use primary UVs for Position Offset." };
	internal static readonly NodeDefinition TextureCoordinateNode = new( "TextureCoord", [], ["Result"], (c, n, _) => c.TextureCoordinates( n ),
		ResultWidth: 2, Parameters: [Tiling], Category: "Input", Aliases: ["Texture Coordinate", "UV Map"], Toggle: Secondary )
		{ InlineSetting = Tiling, Description = "Choose a UV set and scale its texture coordinates with Tiling." };

	private Value TextureCoordinates( GraphNode node )
	{
		var hasMeshUv = !PostProcess && !vertexStage;
		// An editable preview can switch UV sets without changing its vertex layout.
		surface.usesSecondaryUv |= hasMeshUv && (preview || Secondary.Read( node ));
		var uv = vertexStage ? "i.Uv" : Select( node, Secondary, hasMeshUv ? "i.Uv2" : "float2( 0 )", "i.Uv" );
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
