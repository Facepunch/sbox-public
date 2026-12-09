// cs_compress_dxt5: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Copyright (c) Valve Corporation, All rights reserved. ======================================================================================================

// HEADER: DevShader = true;
// HEADER: CompileTargets = ( IS_SM_40 || IS_SM_50 );
// HEADER: Description = "Compute shader DXT5 texture compression";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"

#define DISPATCH_2x1 0		// Process 2x1 DXT5 blocks (32 threads)
#define DISPATCH_2x2 1		// Process 2x2 DXT5 blocks (64 threads)
#define DISPATCH_TIP 2		// Process "tip" of mip chain (just three DXT5 blocks: the 4x4, 2x2 and 1x1 mip levels)

	DynamicCombo( D_DISPATCH_MODE, 0..2, Sys( ALL ) );
	DynamicCombo( D_PERCEPTUAL_ERROR_METRIC, 0..1, Sys( ALL ) );
	DynamicCombo( D_ENDPOINT_OPTIMIZATION, 0..1, Sys( ALL ) );

#if D_DISPATCH_MODE == DISPATCH_2x1
#define NUM_BLOCKS 2
#else
#define NUM_BLOCKS 4
#endif

	Texture2D g_tSrc < Attribute( "SrcTex" ); SrgbRead( false ); > ;

#if ( D_DISPATCH_MODE == DISPATCH_TIP )
	RWTexture2D<uint4> OutputDXT5Texture_4x4 < Attribute( "OutputDXT5Texture_4x4" ); > ;
	RWTexture2D<uint4> OutputDXT5Texture_2x2 < Attribute( "OutputDXT5Texture_2x2" ); > ;
	RWTexture2D<uint4> OutputDXT5Texture_1x1 < Attribute( "OutputDXT5Texture_1x1" ); > ;
#else
	RWTexture2D<uint4> OutputDXT5Texture < Attribute( "OutputDXT5Texture" ); > ;
#endif

	static const float s_midpoints5[32] = {
		0.015686f, 0.047059f, 0.078431f, 0.111765f, 0.145098f, 0.176471f, 0.207843f, 0.241176f, 0.274510f, 0.305882f, 0.337255f, 0.370588f, 0.403922f, 0.435294f, 0.466667f, 0.5f,
		0.533333f, 0.564706f, 0.596078f, 0.629412f, 0.662745f, 0.694118f, 0.725490f, 0.758824f, 0.792157f, 0.823529f, 0.854902f, 0.888235f, 0.921569f, 0.952941f, 0.984314f, 1000000.f
	};

	static const float s_midpoints6[64] = {
		0.007843f, 0.023529f, 0.039216f, 0.054902f, 0.070588f, 0.086275f, 0.101961f, 0.117647f, 0.133333f, 0.149020f, 0.164706f, 0.180392f, 0.196078f, 0.211765f, 0.227451f, 0.245098f,
		0.262745f, 0.278431f, 0.294118f, 0.309804f, 0.325490f, 0.341176f, 0.356863f, 0.372549f, 0.388235f, 0.403922f, 0.419608f, 0.435294f, 0.450980f, 0.466667f, 0.482353f, 0.500000f,
		0.517647f, 0.533333f, 0.549020f, 0.564706f, 0.580392f, 0.596078f, 0.611765f, 0.627451f, 0.643137f, 0.658824f, 0.674510f, 0.690196f, 0.705882f, 0.721569f, 0.737255f, 0.754902f,
		0.772549f, 0.788235f, 0.803922f, 0.819608f, 0.835294f, 0.850980f, 0.866667f, 0.882353f, 0.898039f, 0.913725f, 0.929412f, 0.945098f, 0.960784f, 0.976471f, 0.992157f, 1000000.f
	};

	struct BlockEndpoints
	{
		uint e0_565;
		uint e1_565;
	};

	struct BlockPalette
	{
		float3 p[4];
	};

	uint g_nMipLevel < Attribute( "MipLevel" ); > ;

	groupshared uint gs_values[NUM_BLOCKS][16];
	groupshared uint gs_maxAlpha[NUM_BLOCKS];
	groupshared uint gs_minAlpha[NUM_BLOCKS];
	groupshared uint gs_color_indices[NUM_BLOCKS];
	groupshared uint gs_alpha_indices[NUM_BLOCKS][2];	// Bitfield for alpha block (48 bits, spread across two "banks")

	groupshared BlockEndpoints gs_endpoints[NUM_BLOCKS];
	groupshared uint gs_blockError[NUM_BLOCKS][2];
	groupshared bool gs_solidColor[NUM_BLOCKS];

	uint3 ColorToColor565_Rounded( float3 rgb )
	{
		uint r = uint( saturate( rgb.r ) * 31.0 );
		uint g = uint( saturate( rgb.g ) * 63.0 );
		uint b = uint( saturate( rgb.b ) * 31.0 );

		r += ( rgb.x > s_midpoints5[r] );
		g += ( rgb.y > s_midpoints6[g] );
		b += ( rgb.z > s_midpoints5[b] );

		return uint3( r, g, b );
	}

	uint Color565ToPacked565( uint3 _565 )
	{
		return ( _565.r << 11 ) | ( _565.g << 5 ) | ( _565.b );
	}

	uint3 ColorPacked565ToColor888_Expand( uint _565 )
	{
		uint r = (_565 >> 11) & 31;
		uint g = (_565 >> 5 ) & 63;
		uint b = (_565 >> 0 ) & 31;

		r = (r << 3) | (r >> 2);
		g = (g << 2) | (g >> 4);
		b = (b << 3) | (b >> 2);

		return uint3( r, g, b );
	}

	float3 Color888ToColor( uint3 c )
	{
		return float3( c.r, c.g, c.b ) * (1.0 / 255.0);
	}

	BlockPalette EvaluateBlockPalette( BlockEndpoints be )
	{
		uint c0 = be.e0_565;
		uint c1 = be.e1_565;

		uint3 p[4];
		p[0] = ColorPacked565ToColor888_Expand( c0 );
		p[1] = ColorPacked565ToColor888_Expand( c1 );

		// DXT5 uses the four-colour palette for either endpoint order.
		{
			// AMD's interpolation avoids integer division.
			p[2].r = (43 * p[0].r + 21 * p[1].r + 32) >> 6;
			p[2].g = (43 * p[0].g + 21 * p[1].g + 32) >> 6;
			p[2].b = (43 * p[0].b + 21 * p[1].b + 32) >> 6;

			p[3].r = (43 * p[1].r + 21 * p[0].r + 32) >> 6;
			p[3].g = (43 * p[1].g + 21 * p[0].g + 32) >> 6;
			p[3].b = (43 * p[1].b + 21 * p[0].b + 32) >> 6;
		}

		BlockPalette bp;
		for ( uint i = 0; i < 4; ++i )
		{
			bp.p[i] = Color888ToColor( p[i] );
		}
		return bp;
	}

	void PackInputRGB( uint blockNum, uint blockThread, uint3 rgbInput )
	{
		gs_values[blockNum][blockThread] = ( ( rgbInput.x << 16 ) & 0x00FF0000 ) | ( ( rgbInput.y << 8 ) & 0x0000FF00 ) | ( rgbInput.z & 0x000000FF );
	}

	uint3 UnpackInputRGB( uint blockNum, uint idx )
	{
		uint c = gs_values[blockNum][idx];
		return uint3( ( c >> 16 ) & 0x000000FF, ( c >> 8 ) & 0x000000FF, c & 0x000000FF );
	}

	void InitGroupSharedStorage( uint blockNum )
	{
		gs_color_indices[blockNum] = 0;
		gs_alpha_indices[blockNum][0] = 0;
		gs_alpha_indices[blockNum][1] = 0;
		gs_minAlpha[blockNum] = 0xFFFFFFFF;
		gs_maxAlpha[blockNum] = 0;
		gs_blockError[blockNum][0] = 0;
		gs_blockError[blockNum][1] = 0;
	}

    // Skip endpoint optimization for nearly uniform blocks.
	bool ComputeBlockEndpoints( uint blockNum )
	{
		uint i;

		uint3 umax = uint3( 0, 0, 0 );
		uint3 umin = uint3( 255, 255, 255 );
		for ( i = 0; i < 16; i++ )
		{
			uint3 ucolor = UnpackInputRGB( blockNum, i );
			umin = min( umin, ucolor );
			umax = max( umax, ucolor );
		}

		float3 max = umax * ( 1.0 / 255.0 );
		float3 min = umin * ( 1.0 / 255.0 );

		float bias = (8.0f / 255.0f) / 16.0f;
		float3 inset = saturate( (max - min) / 16.0f - (bias) );

		max = saturate( max - inset );
		min = saturate( min + inset );

		bool bSolidColorBlock = all( ( max - min ) < .01 );

		float3 center = ( min + max ) * .5f;
		float cov_xz = 0.0f;
		float cov_yz = 0.0f;
		for ( i = 0; i < 16; i++ )
		{
			float3 color = UnpackInputRGB( blockNum, i ) * (1.f / 255.f);
			float3 t = color - center;
			cov_xz += t.x * t.z;
			cov_yz += t.y * t.z;
		}

		float x0 = max.x;
		float y0 = max.y;
		float x1 = min.x;
		float y1 = min.y;

		if ( cov_xz < 0 )
		{
			float tmp = x1;
			x1 = x0;
			x0 = tmp;
		}
		if ( cov_yz < 0 )
		{
			float tmp = y1;
			y1 = y0;
			y0 = tmp;
		}

		max = float3( x0, y0, max.z );
		min = float3( x1, y1, min.z );

		uint c0 = Color565ToPacked565( ColorToColor565_Rounded( max ) );
		uint c1 = Color565ToPacked565( ColorToColor565_Rounded( min ) );

		// The encoder stores the larger packed endpoint first.
		if ( c0 < c1 ) 
		{ 
			uint tmp = c0; 
			c0 = c1; 
			c1 = tmp;
		}

		BlockEndpoints be;
		be.e0_565 = c0;
		be.e1_565 = c1;
		gs_endpoints[blockNum] = be;

		return bSolidColorBlock;
	}

	void OptimizeBlockEndpoints( uint blockNum )
	{
		float alpha2_sum = 0.0f;
		float beta2_sum = 0.0f;
		float alphabeta_sum = 0.0f;
		float3 alphax_sum = 0;
		float3 betax_sum = 0;

		for ( uint i = 0; i < 16; i++ )
		{
			float3 color = UnpackInputRGB( blockNum, i ) * (1.f / 255.f);
			const uint bits = gs_color_indices[blockNum] >> (2 * i);

			float beta = float( bits & 1 );
			if ( bits & 2 ) beta = (1 + beta) / 3.0f;
			float alpha = 1.0f - beta;

			alpha2_sum += alpha * alpha;
			beta2_sum += beta * beta;
			alphabeta_sum += alpha * beta;
			alphax_sum += alpha * color;
			betax_sum += beta * color;
		}

		float denom = alpha2_sum * beta2_sum - alphabeta_sum * alphabeta_sum;
		if ( abs( denom ) > 1e-4 )
		{
			float factor = 1.0f / denom;

			float3 c0 = saturate( (alphax_sum * beta2_sum - betax_sum * alphabeta_sum) * factor );
			float3 c1 = saturate( (betax_sum * alpha2_sum - alphax_sum * alphabeta_sum) * factor );

			uint e0 = Color565ToPacked565( ColorToColor565_Rounded( c0 ) );
			uint e1 = Color565ToPacked565( ColorToColor565_Rounded( c1 ) );

			if ( e0 != e1 )
			{
				// The encoder stores the larger packed endpoint first.
				if ( e0 < e1 )
				{
					uint tmp = e0;
					e0 = e1;
					e1 = tmp;
				}

				BlockEndpoints be;
				be.e0_565 = e0;
				be.e1_565 = e1;
				gs_endpoints[blockNum] = be;
			}
		}
	}

	//
	// Calculate the color index directly from the results of comparing the sums of
	// absolute differences between the texel color and the four available colors
	// See: "Real-Time DXT Compression" by J.M.P. van Waveren, May 20th 2006
	// http://mrelusive.com/publications/papers/Real-Time-Dxt-Compression.pdf
	//
	float ComputeColorIndex( uint blockNum, uint blockThread, float3 rgbInput )
	{
		BlockPalette bp = EvaluateBlockPalette( gs_endpoints[ blockNum ] );

		float3 err0 = bp.p[0] - rgbInput;
		float3 err1 = bp.p[1] - rgbInput;
		float3 err2 = bp.p[2] - rgbInput;
		float3 err3 = bp.p[3] - rgbInput;

		#if ( D_PERCEPTUAL_ERROR_METRIC != 0 )
			float3 errorWeights = float3( 0.3, 0.6, 0.15 );	 // Give blue extra weight relative to luminance.
		#else
			float3 errorWeights = float3( 1, 1, 1 );
		#endif

		float d0 = dot( err0*err0, errorWeights );
		float d1 = dot( err1*err1, errorWeights );
		float d2 = dot( err2*err2, errorWeights );
		float d3 = dot( err3*err3, errorWeights );

		uint b0 = d0 > d3;
		uint b1 = d1 > d2;
		uint b2 = d0 > d2;
		uint b3 = d1 > d3;
		uint b4 = d2 > d3;

		uint x0 = b1 & b2;
		uint x1 = b0 & b3;
		uint x2 = b0 & b4;

		uint bits = x2 | ( ( x0 | x1 ) << 1 );

		InterlockedOr( gs_color_indices[blockNum], bits << ( blockThread << 1 ) );

		return min( min( d0, d1 ), min( d2, d3 ) );
	}

	//
	// Determine bias and emit alpha index
	// Given the choice of gs_maxAlpha / gs_minAlpha, these indices are optimal:
	// http://fgiesen.wordpress.com/2009/12/15/dxt5-alpha-block-index-determination/
	//
	void ComputeAlphaIndex( uint blockNum, uint blockThread, uint alpha )
	{
		uint dist = gs_maxAlpha[blockNum] - gs_minAlpha[blockNum];
		uint dist4 = dist * 4;
		uint dist2 = dist * 2;
		int bias = ( dist < 8 ) ? ( dist - 1 ) : ( dist / 2 + 2 );
		bias -= gs_minAlpha[blockNum] * 7;

		int a = alpha * 7 + bias;

		// Select index.  This is a "linear scale" lerp factor between 0 (val = min) and 7 (val = max).
		int t = ( a >= ( int )dist4 ) ? -1 : 0;
		int ind = t & 4;
		a -= dist4 & t;

		t = ( a >= ( int )dist2 ) ? -1 : 0;
		ind += t & 2;
		a -= dist2 & t;
		ind += ( a >= ( int )dist );

		// Turn linear scale into DXT index (0/1 are extremal pts)
		ind = -ind & 7;
		ind ^= ( 2 > ind );

		if ( blockThread == 5 )
		{
			InterlockedOr( gs_alpha_indices[blockNum][0], uint( ( ind & 1 ) << 15 ) );	// Thread 5's alpha index spans both banks.
			InterlockedOr( gs_alpha_indices[blockNum][1], uint( ( ind & 7 ) >> 1 ) );
		}
		else
		{
			uint bank = ( blockThread < 5 ) ? 0 : 1;
			uint shiftBits = ( blockThread < 5 ) ? ( blockThread * 3 ) : ( ( ( blockThread - 6 ) * 3 ) + 2 );
			InterlockedOr( gs_alpha_indices[blockNum][bank], uint( ( ind & 7 ) << shiftBits ) );
		}
	 }

#if D_DISPATCH_MODE == DISPATCH_2x1
	[numthreads( 8, 4, 1)]
#elif D_DISPATCH_MODE == DISPATCH_2x2
	[numthreads( 8, 8, 1)]
#else // DISPATCH_TIP
	[numthreads( 64, 1, 1)]
#endif
	[shader( "compute" )] void MainCs( uint threadID : SV_GroupIndex, uint3 groupID : SV_GroupID, uint3 inputTexelAddress : SV_DispatchThreadID )
	{
		// Each thread reads one texel. The 8-wide group covers two 4x4 blocks per four rows.

		uint blockNum = ( ( threadID & 0x04 ) >> 2 ) | ( ( threadID & 0x20 ) >> 4 );
		uint blockThread = threadID - ( ( threadID & 0x18 ) >> 1 ) - ( ( blockNum & 0x01 ) << 2 ) - ( ( blockNum & 0x02 ) << 4 );

		if ( blockThread == 0 )
		{
			InitGroupSharedStorage( blockNum );
		}

		uint4 rgbaInput = uint4( 0xFF, 0x00, 0x00, 0xFF );
		int nMipLevel = g_nMipLevel;
		int u = inputTexelAddress.x;
		int v = inputTexelAddress.y;

		// One group encodes the 4x4, 2x2 and 1x1 mip levels. Block 3 skips only the final output texture store.
		#if ( D_DISPATCH_MODE == DISPATCH_TIP )
		{
			nMipLevel += clamp( blockNum, 0, 2 );

			if ( blockNum == 0 )						// 4x4 mip level
			{
				u = blockThread % 4;
				v = blockThread / 4;
			}
			else if ( blockNum == 1 )					// 2x2 mip level
			{
				u = ( blockThread % 4 ) / 2;
				v = blockThread / 8;
			}
			else										// 1x1 mip level
			{
				u = v = 0;
			}
		}
		#endif

		float4 srcTexel = g_tSrc.Load( int3( u, v, nMipLevel ) );
		rgbaInput = uint4( saturate( srcTexel ) * 255.0f );
		PackInputRGB( blockNum, blockThread, rgbaInput.xyz );

		GroupMemoryBarrierWithGroupSync();							// -----  Colors loaded

		InterlockedMin( gs_minAlpha[blockNum], rgbaInput.w );
		InterlockedMax( gs_maxAlpha[blockNum], rgbaInput.w );

		if ( blockThread == 0 )										// -----  blockThread zero begins block-wide computation
		{
			gs_solidColor[blockNum] = ComputeBlockEndpoints( blockNum );
		}

		GroupMemoryBarrierWithGroupSync();							// -----  Min/Max Alpha computed and blockThread 0 has completed per-block computation into groupshared storage

		float baseError = ComputeColorIndex( blockNum, blockThread, srcTexel.rgb );
		ComputeAlphaIndex( blockNum, blockThread, rgbaInput.w );

		GroupMemoryBarrierWithGroupSync();							// -----  Threads have computed their individual indices

		#if ( D_ENDPOINT_OPTIMIZATION )
		{
			BlockEndpoints prevEndpoints = gs_endpoints[blockNum];
			uint prevIndices = gs_color_indices[blockNum];

			if ( !gs_solidColor[blockNum] )
			{
				InterlockedAdd( gs_blockError[blockNum][0], uint( baseError * 10000.f ) );

				if ( blockThread == 0 )
				{
					OptimizeBlockEndpoints( blockNum );
				}
			}

			GroupMemoryBarrierWithGroupSync();

			if ( !gs_solidColor[blockNum] )
			{
				float optimizedError = ComputeColorIndex( blockNum, blockThread, srcTexel.rgb );
				InterlockedAdd( gs_blockError[blockNum][1], uint( optimizedError * 10000.f ) );
			}

			GroupMemoryBarrierWithGroupSync();

			if ( blockThread == 0 && !gs_solidColor[blockNum] )
			{
				if ( gs_blockError[blockNum][1] > gs_blockError[blockNum][0] ) 
				{
					gs_endpoints[blockNum] = prevEndpoints;
					gs_color_indices[blockNum] = prevIndices;
				}

			}
		}
		#endif

		if ( blockThread == 0 )
		{
			uint4 outputBlock;
			outputBlock.x = gs_maxAlpha[blockNum] | ( gs_minAlpha[blockNum] << 8 ) | ( gs_alpha_indices[blockNum][0] << 16 );
			outputBlock.y = gs_alpha_indices[blockNum][1];
			outputBlock.z = ( gs_endpoints[blockNum].e1_565 << 16 ) | gs_endpoints[blockNum].e0_565;
			outputBlock.w = gs_color_indices[blockNum];

			#if ( D_DISPATCH_MODE == DISPATCH_TIP )
			{
				if ( blockNum == 0 )
				{
					OutputDXT5Texture_4x4[ uint2( 0, 0 ) ] = outputBlock;
				}
				else if ( blockNum == 1 )
				{
					OutputDXT5Texture_2x2[ uint2( 0, 0 ) ] = outputBlock;
				}
				else if ( blockNum == 2 )
				{
					OutputDXT5Texture_1x1[ uint2( 0, 0 ) ] = outputBlock;
				}
				// blockNum == 3 generates no output by design
			}
			#else
			{
				OutputDXT5Texture[groupID.xy * uint2( 2, NUM_BLOCKS / 2 ) + uint2( blockNum & 0x01, ( blockNum & 0x02 ) >> 1 )] = outputBlock;
			}
			#endif
		}
	}

