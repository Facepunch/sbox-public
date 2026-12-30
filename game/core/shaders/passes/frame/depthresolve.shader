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

		uint2 maxSourceCoord = uint2( max( sourceWidth, 1u ) - 1u, max( sourceHeight, 1u ) - 1u );

		#if !D_UPSCALE
		if ( QuarterDepthSourceViewport.z > 0.0f && QuarterDepthSourceViewport.w > 0.0f )
		{
			uint2 destCoord = uint2( max( vPositionPs.xy - g_vViewportOffset.xy, float2( 0.0f, 0.0f ) ) );
			uint2 destSize = max( uint2( g_vViewportSize.xy ), uint2( 1, 1 ) );
			int2 sourceOffset = int2( max( QuarterDepthSourceViewport.xy, float2( 0.0f, 0.0f ) ) );
			int2 sourceViewportSize = max( int2( QuarterDepthSourceViewport.zw ), int2( 1, 1 ) );
			int2 minViewportCoord = min( sourceOffset, int2( maxSourceCoord ) );
			int2 maxViewportCoord = clamp( sourceOffset + sourceViewportSize - int2( 1, 1 ), minViewportCoord, int2( maxSourceCoord ) );

			uint2 srcSizeU = uint2( sourceViewportSize );
			uint2 startOffset = ( destCoord * srcSizeU ) / destSize;
			uint2 endOffset = max( ( ( destCoord + uint2( 1, 1 ) ) * srcSizeU + destSize - uint2( 1, 1 ) ) / destSize, startOffset + uint2( 1, 1 ) );
			endOffset = min( endOffset, startOffset + uint2( 5, 5 ) );
			uint2 centerTap = uint2( clamp( sourceOffset + int2( ( startOffset + endOffset ) / 2 ), minViewportCoord, maxViewportCoord ) );

			floatx centerDepth;
			#if D_MSAA
			centerDepth = 0.0f;
			for ( uint sample = 0; sample < sampleCount; sample++ )
				centerDepth = max( centerDepth, g_tSourceDepth.Load( centerTap, sample ).r );
			#else
			centerDepth = g_tSourceDepth.Load( int3( centerTap, 0 ) ).r;
			#endif

			floatx depthFloor = centerDepth * 0.5f;
			floatx quarterResult = 1.0f;
			[unroll]
			for ( uint dy = 0; dy < 5; dy++ )
			{
				[unroll]
				for ( uint dx = 0; dx < 5; dx++ )
				{
					if ( startOffset.x + dx >= endOffset.x || startOffset.y + dy >= endOffset.y )
						continue;

					uint2 tapCoord = uint2( clamp( sourceOffset + int2( startOffset + uint2( dx, dy ) ), minViewportCoord, maxViewportCoord ) );
					#if D_MSAA
					for ( uint sample = 0; sample < sampleCount; sample++ )
					{
						floatx d = g_tSourceDepth.Load( tapCoord, sample ).r;
						if ( d >= depthFloor )
							quarterResult = min( quarterResult, d );
					}
					#else
					floatx d = g_tSourceDepth.Load( int3( tapCoord, 0 ) ).r;
					if ( d >= depthFloor )
						quarterResult = min( quarterResult, d );
					#endif
				}
			}

			return quarterResult > centerDepth ? centerDepth : quarterResult;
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

