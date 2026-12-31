using System.Linq;

namespace Editor.ShaderGraph;

[Sandbox.SkipHotload]
internal static class MaterialInputs
{
	internal static readonly ShaderInput Albedo = ShaderInput.Rgb( "Albedo", "1" ) with { Description = "Supply the base color in linear RGB." };
	internal static readonly ShaderInput Opacity = new( "Opacity", 1, "1" ) { Description = "Use 0 for transparent and 1 for solid. Opaque surfaces ignore this value." };
	internal static readonly ShaderInput Emission = ShaderInput.Rgb( "Emission" ) with { Description = "Add light to the surface color, even in shadow. This does not illuminate nearby objects." };
	internal static readonly ShaderInput Roughness = new( "Roughness", 1, "1" ) { Description = "Control the spread of reflections, from sharp at 0 to broad at 1." };
	internal static readonly ShaderInput Metalness = new( "Metalness", 1 ) { Description = "Use 1 for exposed metal and 0 for materials such as paint, wood or plastic." };
	internal static readonly ShaderInput Occlusion = new( "AmbientOcclusion", 1, "1" ) { Label = "Ambient Occlusion", Description = "Reduce indirect light in crevices. Use 1 for fully exposed areas." };

	private static readonly ShaderInput Normal = new( "Normal", 3, "float3( 0, 0, 1 )" )
		{ Description = "Connect a tangent-space normal. Decode an encoded normal map before connecting it." };
	private static readonly ShaderInput Offset = new( "PositionOffset", 3, "float3( 0, 0, 0 )" )
		{ Label = "Position Offset", Description = "Move each vertex by a world-space offset. Pixel-only nodes cannot drive this input." };

	internal static readonly ShaderInput Light = new( "Light", 3, "" ) { Section = "Lighting", Label = "Per Light", Description = "Add RGB to the standard lighting for each light. Use Light Info for its direction, color, falloff and shadows." };
	internal static readonly ShaderInput Composite = new( "Composite", 4, "" ) { Section = "Lighting", Label = "Composite Lighting", Description = "Return the final RGBA color after lighting. Use Shaded Color to read the lit surface. RGB keeps the shaded alpha." };

	internal static readonly NodeDefinition Lit = new( "Result",
		["Albedo", "Emission", "Opacity", "Normal", "Roughness", "Metalness", "AmbientOcclusion", "PositionOffset"], [],
		InputWidths: [3, 3, 1, 3, 1, 1, 1, 3], Parameters: [Albedo, Opacity, Emission, Roughness, Metalness, Occlusion, Normal, Offset] );
	// A wire opts into the corresponding lighting path. Unused features cost no variants.
	private static readonly ShaderInput[] extra =
	[
		new( "SssMask", 1, "" ) { Section = "Subsurface", Label = "Mask", Description = "Wrap diffuse lighting beneath the surface. Supply a mask from zero to one." },
		new( "Transmission", 3, "" ) { Section = "Subsurface", Description = "Linear RGB light transmitted through the material." },
		new( "BentNormal", 3, "" ) { Section = "Lighting", Label = "Bent Normal", Description = "Tangent-space direction for indirect illumination." },
		new( "TwoLobeSpecularRatio", 1, "" ) { Section = "Specular", Label = "Second Specular", Description = "Fraction of specular light reflected by a second lobe." },
		new( "SecondLobeRoughness", 1, "" ) { Section = "Specular", Label = "Second Roughness", Description = "Multiplier on the main roughness for the second specular lobe." },
		Light, Composite
	];
	internal static readonly NodeDefinition Advanced = Lit with
	{
		Parameters = [.. Lit.Parameters, .. extra],
		Inputs = [.. Lit.Inputs, .. extra.Select( p => p.Name )],
		InputWidths = [.. Lit.InputWidths, .. extra.Select( p => p.Width )]
	};
	internal static readonly NodeDefinition Unlit = new( "Result", ["Albedo", "Opacity", "PositionOffset"], [], InputWidths: [3, 1, 3], Parameters: [Albedo, Opacity, Offset] );
	internal static readonly NodeDefinition Sky = new( "Result", ["Albedo"], [], InputWidths: [3],
		Parameters: [Albedo with { Label = "Color", Description = "Linear HDR sky color. Values above 1 can bloom." }] );
	internal static readonly NodeDefinition PostProcess = new( "Result", ["Albedo", "Opacity"], [], InputWidths: [3, 1],
		Parameters: [
			Albedo with { Label = "Color", Description = "The final RGB color written by the screen effect." },
			Opacity with { Label = "Alpha", Description = "The alpha channel written alongside the final color." }
		] );

	internal static NodeDefinition For( NodeDomain domain, ShadingModel shadingModel ) =>
		domain == NodeDomain.Sky ? Sky : domain == NodeDomain.PostProcess ? PostProcess : shadingModel switch
		{
			ShadingModel.Unlit => Unlit,
			ShadingModel.Advanced => Advanced,
			_ => Lit
		};
}
