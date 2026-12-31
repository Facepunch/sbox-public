using System.Collections.Generic;

namespace Editor.ShaderGraph;

internal sealed partial class SurfaceCompiler
{
	private static readonly string[] ProjectionInputs = ["Coords", "Normal"];
	private static readonly Dictionary<string, string> ProjectionHelp = new()
	{
		["Coords"] = "3D projection coordinates. Defaults to world position in meters.",
		["Normal"] = "Surface normal in projection space. Defaults to the world-space mesh normal."
	};
	internal static readonly NodeDefinition TriplanarColor = new( "TextureTriplanar", ProjectionInputs, ["Result", "R", "G", "B", "A"],
		(c, n, _) => c.Triplanar( n, false ),
		InputWidth: 3, OutputWidths: [4, 1, 1, 1, 1], Category: "Texture", Title: "Triplanar Texture" )
		{ HasImage = true, RequiresUniformFlow = true, Domain = NodeDomain.Surface, InputDescriptions = ProjectionHelp, ComponentSource = "Result", Description = "Project a texture along three axes and blend by surface orientation. Useful for meshes without UVs." };
	internal static readonly NodeDefinition TriplanarNormal = new( "NormapMapTriplanar", ProjectionInputs, ["Result"],
		(c, n, _) => c.Triplanar( n, true ), InputWidth: 3, ResultWidth: 3, Category: "Texture", Title: "Triplanar Normal Map" )
		{ HasImage = true, RequiresUniformFlow = true, Domain = NodeDomain.Surface, InputDescriptions = ProjectionHelp, Description = "Project a normal map along three axes and blend the normals across projection seams." };

	private Value Triplanar( GraphNode node, bool normalMap )
	{
		var position = ConnectedInput( node, "Coords" )?.As( 3 ) ?? Local( new( "i.Position / 39.3701", 3 ) ).Code;
		var normal = ConnectedInput( node, "Normal" )?.As( 3 ) ?? Local( new( "normalize( i.Normal )", 3 ) ).Code;
		var (texture, _, processor) = BindTexture( node );
		var sampler = surface.TextureSampler( node );
		return ProjectTexture( normalMap, position, normal, texture, processor, sampler );
	}

	// Generate the shared preview functions with the same projection math and mip gradients.
	internal static string ProjectionFunction( bool normalMap, bool vertex = false )
	{
		var compiler = new SurfaceCompiler( NodeDomain.OpaqueOrMasked ) { vertexStage = vertex };
		var result = compiler.ProjectTexture( normalMap, "position", "normal", "image", "processor", null );
		var name = (vertex ? "projectVertex" : "project") + (normalMap ? "Normal" : "Color");
		return $$"""
			float4 {{name}}( Texture2D image, float3 position, float3 normal, float processor, float4 settings )
			{
			{{compiler.body}}
			    return {{result.As( 4 )}};
			}
			""";
	}

	private Value ProjectTexture( bool normalMap, string position, string normal, string texture, string processor, Sampler? sampler )
	{
		var signs = Local( new( $"select( {normal} < 0, -1.0, 1.0 ) * float3( 1, 1, -1 )", 3 ) ).Code;
		var weights = Local( new( $"saturate( pow( abs( {normal} ), 4 ) )", 3 ) ).Code;
		var blend = Local( new( $"{weights} / max( dot( {weights}, float3( 1 ) ), 0.0001 )", 3 ) ).Code;
		surface.usesDerivatives |= !vertexStage;

		string Project( string axis, string plane )
		{
			surface.imageSamples++;
			var flip = $"float2( {signs}.{axis}, 1 )";
			var coords = $"{position}.{plane}";
			var planeUv = $"{coords} * {flip}";
			var uv = sampler?.Coordinates( planeUv ) ?? $"textureUV( {planeUv}, settings )";
			var state = sampler?.Name ?? "BindlessSampler( uint( settings.x ) )";
			// Differentiate before mirroring. A change of face orientation must not inflate the mip footprint.
			var sample = vertexStage ? $"{texture}.SampleLevel( {state}, {uv}, 0 )" :
				$"{texture}.SampleGrad( {state}, {uv}, ddx( {coords} ) * {flip}, ddy( {coords} ) * {flip} )";
			sample = ProcessPreviewSample( processor, sample );
			if ( !normalMap ) return sample;
			return $"DecodeNormal( {sample}.rgb ).xy * {flip}";
		}
		var x = Project( "x", "yz" );
		var y = Project( "y", "xz" );
		var z = Project( "z", "xy" );
		if ( !normalMap ) return new( $"{x} * {blend}.x + {y} * {blend}.y + {z} * {blend}.z", 4 );

		// Reorient each plane's normal perturbation onto the mesh normal before blending.
		return new( $"normalize( {normal} + float3( {normal}.x, {normal}.yz + {x} ) * {blend}.x" +
			$" + float3( {normal}.xz + {y}, {normal}.y ).xzy * {blend}.y" +
			$" + float3( {normal}.xy + {z}, {normal}.z ) * {blend}.z )", 3 );
	}
}
