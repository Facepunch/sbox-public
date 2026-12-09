// A material shader: Evaluate says what the surface is at each pixel, and the engine lights it and draws it in every pass
// (forward, depth, shadows). Name it in a material as shaders/<this file's name>.shader; the struct's fields are the
// material's values and textures, which the material editor shows. See docs/reference/borealis-slang-materials.md.
import sbox.surface.v1;

public struct NewMaterial : ISurface
{
	[Group( "Color" ), Opacity] Texture2D Color;
	[Group( "Color" ), Color] float3 Tint = 1;
	[Group( "Roughness" ), Range( 0, 1 )] float Roughness = 1;
	[Group( "Metalness" ), Range( 0, 1 )] float Metalness;

	public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
	{
		float4 texel = i.Sample( Color, i.Uv );
		o.Albedo = texel.rgb * Tint * i.VertexTint.rgb;
		o.Opacity = texel.a;
		o.Roughness = Roughness;
		o.Metalness = Metalness;
	}
};
