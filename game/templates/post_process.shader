// A post-process effect: the struct implementing IPostProcess is drawn over the view, its fields the draw's values by
// their names (set them on the pass's attributes), Shade called for each pixel.
import sbox.post.v1;

public struct Tint : IPostProcess
{
	float3 Color = 1;
	float Strength = 1;

	public float4 Shade( PostInput i )
	{
		float3 color = i.SceneColor( i.Uv );
		return float4( lerp( color, color * Color, Strength ), 1 );
	}
}
