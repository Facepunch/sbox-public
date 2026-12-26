namespace Editor.ShaderGraph;

internal static class LightingNodes
{
	internal const string MixedPasses = "Light Info and Shaded Color run in different passes. Use separate function outputs for Light and Composite Lighting.";

	internal static NodeDefinition AmbientLightColor => new( "AmbientLightColor", [], ["Color", "Blend"],
		(compiler, _, output) =>
		{
			if ( !compiler.PostProcess ) compiler.Import( "sbox/view_environment.slangh" );
			return output == "Color" ? new( "AmbientLightColor.rgb", 3 ) : new( "AmbientLightColor.a" );
		}, OutputWidths: [3, 1], Category: "Input", Title: "Ambient Light Color", Aliases: ["Sky Color", "Color Ambient Light"] )
		{
			IsContextInput = true, Icon = "wb_twilight",
			Description = "Read the view's ambient light from Color Ambient Light and the Sun's legacy Sky Color.",
			OutputDescriptions = new()
			{
				["Color"] = "Combined linear RGB before blending with light probes.",
				["Blend"] = "Ambient light weight from 0 (light probes) to 1 (flat ambient color)."
			}
		};

	internal static NodeDefinition LightInfo => new( "LightInfo", [], ["Direction", "Color", "Attenuation", "Visibility", "Sun"],
		(_, _, output) => output switch
		{
			"Sun" => new( "(light.Sun ? 1.0 : 0.0)" ),
			"Direction" or "Color" => new( $"light.{output}", 3 ),
			_ => new( $"light.{output}" )
		}, OutputWidths: [3, 3, 1, 1, 1], Category: "Input", Title: "Light Info" )
		{
			Domain = NodeDomain.Surface, PixelOnly = true, LightingInput = MaterialInputs.Light, Icon = "light_mode",
			Description = "Read the current light in the Light branch of an Advanced surface.",
			OutputDescriptions = new()
			{
				["Direction"] = "World-space direction from the pixel toward the light.",
				["Color"] = "Linear RGB including light modulators, before falloff and shadows.",
				["Attenuation"] = "Distance and cone falloff, including baked light strength.",
				["Visibility"] = "Shadow visibility from 0 in full shadow to 1 in full light.",
				["Sun"] = "1 for the directional light and 0 for local lights."
			}
		};

	internal static NodeDefinition ShadedColor => new( "ShadedColor", [], ["RGBA", "RGB", "Alpha"],
		(_, _, output) => output switch
		{
			"RGB" => new( "shaded.rgb", 3 ),
			"Alpha" => new( "shaded.a" ),
			_ => new( "shaded", 4 )
		}, OutputWidths: [4, 3, 1], Category: "Input", Title: "Shaded Color" )
		{
			Domain = NodeDomain.Surface, PixelOnly = true, LightingInput = MaterialInputs.Composite, Icon = "palette",
			Description = "Read the lit surface, including contributions from Light, in the Composite Lighting branch of an Advanced surface."
		};
}
