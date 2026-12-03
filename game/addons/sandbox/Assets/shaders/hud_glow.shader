// The HUD's glow (HudCanvas): takes the HUD texture's HDR excess (GlowExtract) and blurs it along GlowStep.

import sbox.post.v1;

static const int Taps = 6;

public struct HudGlow : IPostProcess
{
	Texture2D GlowSource;
	float2 GlowStep; // uv size of one pixel of the glow texture
	float GlowReach; // how far the blur reaches, in glow texture pixels
	int GlowExtract = 0;

	public float4 Shade( PostInput i )
	{
		float2 uv = i.Uv;
		float2 vTapStep = GlowStep * max( GlowReach / Taps, 0.5 );

		float3 vSum = Fetch( uv );
		float flWeights = 1.0;

		[unroll]
		for ( int k = 1; k <= Taps; k++ )
		{
			float w = exp( -( k * k ) / ( 2.0 * 2.4 * 2.4 ) );
			vSum += ( Fetch( uv + vTapStep * k ) + Fetch( uv - vTapStep * k ) ) * w;
			flWeights += w * 2.0;
		}

		return float4( vSum / flWeights, 1.0 );
	}
}

float3 Fetch( float2 uv )
{
	float4 s = GlowSource.SampleLevel( g_sTrilinearClamp, uv, 0 );
	if ( GlowExtract == 0 ) return s.rgb;

	float3 c = s.a > 0.00001 ? SrgbGammaToLinear( s.rgb / s.a ) : 0;
	return max( c - 1.0, 0.0 ) * s.a;
}
