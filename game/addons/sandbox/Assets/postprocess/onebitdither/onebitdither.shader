// The 1-Bit Dither post effect: the scene in two colours through a 4x4 ordered dither, in cells of PixelSize.
// HEADER: Description = "1-Bit Dither";

import sbox.post.v1;

static const int bayer[16] =
{
	 0,  8,  2, 10,
	12,  4, 14,  6,
	 3, 11,  1,  9,
	15,  7, 13,  5
};

public struct OneBitDither : IPostProcess
{
	[Attribute( "ColorBuffer" ), Srgb] Texture2D SceneColor;
	int PixelSize = 2;
	float Threshold = 0.5;
	float DitherAmount = 1;
	float4 Ink = float4( 0, 0, 0, 1 );
	float4 Paper = 1;

	public float4 Shade( PostInput i )
	{
		float scale = max( 1, PixelSize );
		uint2 cell = (uint2)floor( (i.Position.xy - g_vViewportOffset.xy) / scale );
		float2 center = min( (cell + 0.5) * scale, g_vViewportSize.xy - 0.5 );
		float4 scene = SceneColor.SampleLevel( g_sPointClamp, center * g_vInvViewportSize.xy, 0 );

		float brightness = SrgbLinearToGamma( saturate( GetLuminance( scene.rgb ) ).xxx ).r;
		float pattern = (bayer[(cell.y & 3) * 4 + (cell.x & 3)] + 0.5) / 16.0;
		float cutoff = saturate( Threshold ) + (pattern - 0.5) * saturate( DitherAmount );
		float3 color = brightness >= cutoff ? Paper.rgb : Ink.rgb;
		return float4( SrgbGammaToLinear( saturate( color ) ), scene.a );
	}
}
