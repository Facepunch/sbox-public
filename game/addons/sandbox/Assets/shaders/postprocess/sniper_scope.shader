// The sniper's scope overlay (SniperScopeEffect): black outside a circle with crosshair lines, revealed and blurred by attribute.
// HEADER: DevShader = true;

import sbox.post.v1;

[Blend( BlendMode.Alpha )]
public struct SniperScope : IPostProcess
{
	float BlurAmount = 1;
	float ScopeReveal = 1;
	float2 Offset;

	public float4 Shade( PostInput i )
	{
		float2 pos = i.Position.xy;

		float2 center = g_vViewportSize * 0.5f;
		center += Offset * g_vViewportSize.xy;

		float radius = g_vViewportSize.y * 0.45f * ScopeReveal;

		float d = sdCircle( pos - center, radius );

		// Crosshair lines
		d = max( d, 1.0 - sdBox( pos - center, float2( -1.0f, g_vViewportSize.y ) ) );
		d = max( d, 1.0 - sdBox( pos - center, float2( g_vViewportSize.x, -1.0f ) ) );

		d *= BlurAmount;
		d += 1.0f;

		d = saturate( d * BlurAmount );
		return float4( 0, 0, 0, d );
	}
}

float sdCircle( float2 p, float r )
{
	return length( p ) - r;
}

float sdBox( in float2 p, in float2 b )
{
	float2 d = abs( p ) - b;
	return length( max( d, 0.0 ) ) + min( max( d.x, d.y ), 0.0 );
}
