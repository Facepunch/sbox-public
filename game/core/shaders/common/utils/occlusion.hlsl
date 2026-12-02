#ifndef OCCLUSION_HLSL
#define OCCLUSION_HLSL

// Tests bounds against an occlusion depth chain: min (r) and max (g) depth per texel, as the scene's occlusion cull builds
// it. Viewport is the view's width and height in pixels, the chain's mip count, and log2 of a mip 0 texel's width in pixels.

// Chain texels under a box. Tested is 0 when the box can't be tested: it crosses the near plane, is off screen, or is
// too big for the top mip
struct Coverage
{
	uint Hidden;
	uint Tested;
};

bool IsHidden( Coverage coverage )
{
	return coverage.Tested > 0 && coverage.Hidden == coverage.Tested;
}

// Tests the box against the chain at the finest mip where it spans at most grid texels a side.
// Depth is reverse-Z, so the box's nearest depth is its largest and the farthest surface behind it is the chain's smallest.
// Precise, so testing the same box against the same chain in both passes always agrees.
Coverage TestBox( Texture2D<float2> chain, float4 viewport, float2 depthRange, float4x4 worldToProjection, float3 center, float3 extents, int grid )
{
	Coverage untested = { 0, 0 };
	precise float2 pixelMin = float2( 1e30, 1e30 );
	precise float2 pixelMax = float2( -1e30, -1e30 );
	precise float nearest = -1e30;

	[unroll]
	for ( int i = 0; i < 8; i++ )
	{
		float3 corner = center + extents * float3( ( i & 1 ) ? 1 : -1, ( i & 2 ) ? 1 : -1, ( i & 4 ) ? 1 : -1 );
		precise float4 clip = mul( worldToProjection, float4( corner, 1 ) );

		// Crosses the near plane
		if ( clip.w <= 0 )
			return untested;

		precise float3 ndc = clip.xyz / clip.w;
		precise float2 pixel = float2( ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5 ) * viewport.xy;
		pixelMin = min( pixelMin, pixel );
		pixelMax = max( pixelMax, pixel );
		nearest = max( nearest, ndc.z );
	}

	if ( any( pixelMax < 0 ) || any( pixelMin >= viewport.xy ) )
		return untested;

	float2 last = viewport.xy - 1;
	// Pad a pixel for TAA jitter
	int2 lo = (int2)clamp( floor( pixelMin ) - 1, 0, last );
	int2 hi = (int2)clamp( floor( pixelMax ) + 1, 0, last );

	// Pick the mip where the box spans at most grid texels
	float size = max( 1.0, max( hi.x - lo.x + 1, hi.y - lo.y + 1 ) );
	int firstLevel = (int)viewport.w;
	int level = clamp( (int)ceil( log2( size / ( grid - 1 ) ) ), firstLevel, firstLevel + (int)viewport.z - 1 );
	int mip = level - firstLevel;

	uint width, height, mips;
	chain.GetDimensions( mip, width, height, mips );

	int2 a = lo >> level;
	int2 b = hi >> level;
	if ( b.x >= (int)width || b.y >= (int)height || any( b - a >= grid ) )
		return untested;

	// Margin keeps coplanar surfaces visible
	precise float depth = depthRange.x + nearest * ( depthRange.y - depthRange.x );

	uint hidden = 0;
	[loop]
	for ( int y = a.y; y <= b.y; y++ )
	{
		[loop]
		for ( int x = a.x; x <= b.x; x++ )
			hidden += ( depth * 1.001 < chain.Load( int3( x, y, mip ) ).r ) ? 1 : 0;
	}

	Coverage coverage = { hidden, ( b.x - a.x + 1 ) * ( b.y - a.y + 1 ) };
	return coverage;
}

bool Occluded( Texture2D<float2> chain, float4 viewport, float2 depthRange, float4x4 worldToProjection, float3 center, float3 extents, int grid )
{
	return IsHidden( TestBox( chain, viewport, depthRange, worldToProjection, center, extents, grid ) );
}

#endif
