// depthresolve: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Description = "Resolves a depth copy from one texture to another, doesnt care about dest format.";

#include "sbox/pass.slangh"

Mode( Forward );
Mode( Default );

#include "sbox/system.slangh"

#include "sbox/view.slangh"

struct VS_INPUT
{
	float3 vPositionOs : POSITION < Semantic( PosXyz ); >;
	float2 vTexCoord : TEXCOORD0 < Semantic( LowPrecisionUv ); >;
};

struct VS_OUTPUT
{
	float4 vPositionPs : SV_Position;
	float2 vTexCoord : TEXCOORD0;
};

[shader( "vertex" )] VS_OUTPUT MainVs( VS_INPUT i )
{
	VS_OUTPUT o;
	o.vPositionPs = float4( i.vPositionOs.xyz, 1.0 );
	o.vTexCoord = i.vTexCoord;
	return o;
}


#include "sbox/view.slangh"
#define floatx float


#if D_MSAA
	Texture2DMS<float>  g_tSourceDepth  < Attribute( "SourceDepth" ); >;
#else
	Texture2D<float>  g_tSourceDepth  < Attribute( "SourceDepth" ); >;
#endif

	float4 QuarterDepthSourceViewport < Attribute( "QuarterDepthSourceViewport" ); Default4( 0.0f, 0.0f, 0.0f, 0.0f ); >;
	float2 OutputToSourceScale < Attribute( "OutputToSourceScale" ); Default2( 1.0f, 1.0f ); >;

	[shader( "pixel" )] floatx MainPs( float4 vPositionPs : SV_Position, float2 vTexCoord : TEXCOORD0 ) : SV_Depth
	{
		DynamicCombo( D_MSAA, 0..1, Sys( ALL ) );
		DynamicCombo( D_UPSCALE, 0..1, Sys( ALL ) );

		uint sourceWidth, sourceHeight;
		#if D_MSAA
		uint sampleCount;
		g_tSourceDepth.GetDimensions( sourceWidth, sourceHeight, sampleCount );
		#else
		g_tSourceDepth.GetDimensions( sourceWidth, sourceHeight );
		#endif

		uint2 maxSourceCoord = uint2( sourceWidth - 1, sourceHeight - 1 );

		#if !D_UPSCALE
		if ( QuarterDepthSourceViewport.z > 0.0f && QuarterDepthSourceViewport.w > 0.0f )
		{
			uint2 destCoord = uint2( max( vPositionPs.xy - g_vViewportOffset.xy, float2( 0.0f, 0.0f ) ) );
			uint2 destSize = max( uint2( g_vViewportSize.xy ), uint2( 1, 1 ) );
			int2 sourceOffset = int2( max( QuarterDepthSourceViewport.xy, float2( 0.0f, 0.0f ) ) );
			int2 sourceViewportSize = max( int2( QuarterDepthSourceViewport.zw ), int2( 1, 1 ) );
			int2 minViewportCoord = min( sourceOffset, int2( maxSourceCoord ) );
			int2 maxViewportCoord = clamp( sourceOffset + sourceViewportSize - int2( 1, 1 ), minViewportCoord, int2( maxSourceCoord ) );
			int2 baseCoord = sourceOffset + int2( ( ( destCoord * 2 + 1 ) * uint2( sourceViewportSize ) + destSize ) / ( destSize * 2 ) ) - int2( 2, 2 );

			floatx quarterResult = 1.0f;
			[unroll]
			for ( int y = 0; y < 4; y++ )
			{
				[unroll]
				for ( int x = 0; x < 4; x++ )
				{
					uint2 tapCoord = uint2( clamp( baseCoord + int2( x, y ), minViewportCoord, maxViewportCoord ) );
					#if D_MSAA
					for ( uint sample = 0; sample < sampleCount; sample++ )
						quarterResult = min( quarterResult, g_tSourceDepth.Load( tapCoord, sample ).r );
					#else
					quarterResult = min( quarterResult, g_tSourceDepth.Load( int3( tapCoord, 0 ) ).r );
					#endif
				}
			}

			return quarterResult;
		}
		#endif

		#if D_UPSCALE
		uint2 sourceCoord = min( uint2( max( vPositionPs.xy - g_vViewportOffset.xy, float2( 0.0f, 0.0f ) ) * OutputToSourceScale ), maxSourceCoord );
		#else
		uint2 sourceCoord = min( uint2( vPositionPs.xy ), maxSourceCoord );
		#endif

		floatx result;
		#if D_MSAA
		#if D_UPSCALE
		result = 0.0f;
		for ( uint sample = 0; sample < sampleCount; sample++ )
			result = max( result, g_tSourceDepth.Load( sourceCoord, sample ).r );
		#else
		result = g_tSourceDepth.Load( sourceCoord, 0 ).r;
		#endif
		#else
		result = g_tSourceDepth.Load( int3( sourceCoord, 0 ) ).r;
		#endif
 
		return result;
	}

