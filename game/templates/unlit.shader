// An unlit material shader: its colour as it is, with no lighting, in every pass the engine draws it in. Name it in a
// material as shaders/<this file's name>.shader. See docs/reference/borealis-slang-materials.md.
import sbox.surface.v1;

public struct NewUnlit : ISurface
{
	[Group( "Color" ), Opacity] Texture2D Color;
	[Group( "Color" ), Color] float3 Tint = 1;

	public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
	{
		float4 texel = i.Sample( Color, i.Uv );
		o.Albedo = texel.rgb * Tint * i.VertexTint.rgb;
		o.Opacity = texel.a;
		o.Unlit = true;
	}
};
