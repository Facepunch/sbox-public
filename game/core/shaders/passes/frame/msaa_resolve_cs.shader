// msaa_resolve_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Resolve multisampled HDR colour into one sample, each sample weighted by its tonemapped brightness (msaa_resolve.slangh).
// HEADER: DevShader = true;
// HEADER: Description = "Tonemap-weighted resolve of multisampled HDR colour";

#include "sbox/pass.slangh"

Mode( Default );

#include "passes/frame/msaa_resolve.slangh"

	Texture2DMS<float4> Source < Attribute( "ResolveSource" ); SrgbRead( false ); >;
	RWTexture2D<float4> Output < Attribute( "ResolveOutput" ); >;

	// x, y: the first source pixel, which goes to the output's first texel; z, w: the pixels resolved
	float4 Region < Attribute( "ResolveRegion" ); >;

	[numthreads( 8, 8, 1 )]
	[shader( "compute" )] void MainCs( uint2 vThreadId : SV_DispatchThreadID )
	{
		if ( vThreadId.x >= (uint)Region.z || vThreadId.y >= (uint)Region.w )
			return;

		uint nWidth, nHeight, nSamples;
		Source.GetDimensions( nWidth, nHeight, nSamples );

		// Four samples, the default, unrolled so their loads overlap
		const int2 vPixel = int2( vThreadId ) + int2( Region.xy );
		Output[vThreadId] = nSamples == 4 ? MsaaResolve( Source, vPixel, 4 ) : MsaaResolve( Source, vPixel, int( nSamples ) );
	}
