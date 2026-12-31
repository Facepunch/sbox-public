using System.Collections.Generic;
using System.Linq;

namespace Editor.ShaderGraph;

internal sealed partial class SurfaceCompiler
{
	/// <summary>Build matching pairs from the surface definition. Only connected result channels emit work.</summary>
	internal static NodeDefinition LayerBlend()
	{
		var channels = MaterialInputs.Lit.Parameters.Where( p => p.Name != "PositionOffset" ).ToArray();
		var mask = new ShaderInput( "Mask", 1, "0.5" ) { Description = "Zero selects layer A. One selects layer B." };
		var inputs = new List<ShaderInput> { mask };
		var pairs = new Dictionary<string, (ShaderInput A, ShaderInput B, SocketReads Reads)>();
		foreach ( var channel in channels )
		{
			ShaderInput Layer( string layer ) => new( layer + channel.Name, channel.Width, channel.Default )
			{
				Section = "Layer " + layer, Label = layer + " " + channel.Label, IsRgb = channel.IsRgb, Description = channel.Description
			};
			var a = Layer( "A" );
			var b = Layer( "B" );
			inputs.Add( a );
			inputs.Add( b );
			pairs.Add( channel.Name, (a, b, new( new[] { mask.Name, a.Name, b.Name } )) );
		}
		return new( "LayerBlend", inputs.Select( p => p.Name ).ToArray(), channels.Select( p => p.Name ).ToArray(), Emit,
			Parameters: inputs.ToArray(), Category: "Material", Title: "Blend Material Layers",
			InputWidths: inputs.Select( p => p.Width ).ToArray(), OutputWidths: channels.Select( p => p.Width ).ToArray() )
		{
			PortLabels = new() { [("AmbientOcclusion", true)] = "Ambient Occlusion" },
			Reads = output => pairs[output].Reads, IsPure = true, Aliases = ["Mix Shader", "Layer Blend"],
			Description = "Crossfade two sets of surface channels with a shared mask. Normals are tangent-space vectors."
		};

		Value Emit( SurfaceCompiler compiler, GraphNode node, string output )
		{
			var (a, b, _) = pairs[output];
			var weight = compiler.Operand( node, mask ).As( 1 );
			var mix = $"lerp( {compiler.Operand( node, a ).As( a.Width )}, {compiler.Operand( node, b ).As( b.Width )}, saturate( {weight} ) )";
			if ( output != "Normal" ) return new( mix, a.Width );

			// Opposing normals can cancel at the midpoint. Fall back to the unperturbed surface.
			var n = compiler.Local( new( mix, 3 ) ).Code;
			return new( $"dot( {n}, {n} ) > 0 ? normalize( {n} ) : float3( 0, 0, 1 )", 3 );
		}
	}
}
