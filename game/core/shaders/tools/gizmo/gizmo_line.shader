// gizmo_line: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Each instance supplies two line ends, with the second end's semantics offset by four. ExpandPrimitives draws a
// four-vertex strip per line.

// HEADER: DevShader = true;
// HEADER: CompileTargets = ( IS_SM_50 && ( PC || VULKAN ) );
// HEADER: Description = "Wireframe for tools";

#include "sbox/pass.slangh"

Mode( Default );
Mode( Forward );

Feature( F_NO_ZTEST, 0..1 );

#include "sbox/system.slangh" // This should always be the first include in COMMON
#include "sbox/view.slangh"
#include "sbox/math.slangh"
#include "sbox/shading.slangh"

struct VS_INPUT
{
	float3 vPositionOs			: POSITION < Semantic( PosXyz ); >;
	float3 vNormalOs			: NORMAL < Semantic( OptionallyCompressedTangentFrame ); >;
	float3 vFirstLineVertPosWs	: TEXCOORD0 < Semantic( uvw ); >;
	float4 vColor				: COLOR0 < Semantic( Color ); >;
	float4 vOtherVertexPosWs	: TANGENT0 < Semantic( uvw ); >;

	float3 vPositionOs1			: POSITION4;
	float3 vNormalOs1			: NORMAL4;
	float4 vColor1				: COLOR4;

	uint nInstanceTransformID : TEXCOORD13 < Semantic( InstanceTransformUv ); >;
};

struct PS_INPUT
{
	float3 vNormalWs			: TEXCOORD0;
	float4 vColor				: COLOR0;

	// Used for dashed/dotted lines
	float4 vFirstLineVertPosPs	: TANGENT0;
	float4 vThisVertPosPs		: TEXCOORD3;
	float3 vPositionWs			: TEXCOORD2;

	// Screen-linear distances in pixels. The x component is the offset from the centerline and y is the half-width.
	noperspective float2 vAcross	: TEXCOORD4;

	float4 vPositionPs : SV_Position;
	property float4 vPositionSs { get { return vPositionPs; } }
};

#include "sbox/instancing.slangh"
#include "sbox/lighting.slangh"

float g_LineThickness < Attribute("LineThickness"); Default( 1.0 ); >;
float g_DepthBiasAmount < Default( 0.0 ); >;

// Keep this include last to preserve the dynamic combo's constant layout.
#include "sbox/ffd.slangh"

void LineEnd( float3x4 matObjectToWorld, float3 vPositionOs, float3 vNormalOs, float4 vColor, out float3 vPositionWs, out float3 vNormalWs, out float4 vLinearColor )
{
	DeformationParameters_t deformParams = ComputeDeformationWeight( vPositionOs.xyz );
	vPositionOs = ComputeDeformedPosition( vPositionOs.xyz, deformParams );
	vPositionWs = mul( matObjectToWorld, float4( vPositionOs, 1.0 ) );
	vNormalWs = normalize( mul( matObjectToWorld, float4( vNormalOs.xyz, 0.0 ) ) );
	vLinearColor = float4( SrgbGammaToLinear( vColor.rgb ), vColor.a );
}

[shader( "vertex" )] PS_INPUT MainVs( VS_INPUT i, uint nCorner : SV_VertexID )
{
	ExpandPrimitives( LINES, 4, TRIANGLE_STRIP );

	float3x4 matObjectToWorld = GetTransformMatrix( i.nInstanceTransformID );

	float3 vPositionWs0, vNormalWs0, vPositionWs1, vNormalWs1;
	float4 vColor0, vColor1;
	LineEnd( matObjectToWorld, i.vPositionOs, i.vNormalOs, i.vColor, vPositionWs0, vNormalWs0, vColor0 );
	LineEnd( matObjectToWorld, i.vPositionOs1, i.vNormalOs1, i.vColor1, vPositionWs1, vNormalWs1, vColor1 );

	float4 vPositionPs0 = Position3WsToPs( vPositionWs0.xyz );
	float4 vPositionPs1 = Position3WsToPs( vPositionWs1.xyz );

	// Clip segments that cross w = 0.01 before dividing by w.
	const float flNearPlaneW = 0.01;
	bool bPos0 = vPositionPs0.w < flNearPlaneW;
	bool bPos1 = vPositionPs1.w < flNearPlaneW;

	if ( bPos0 != bPos1 )
	{
		float flT = ( flNearPlaneW - vPositionPs0.w ) / ( vPositionPs1.w - vPositionPs0.w );
		float4 vCorrectedPosPs = lerp( vPositionPs0, vPositionPs1, flT );

		if ( bPos0 )
			vPositionPs0 = vCorrectedPosPs;
		else
			vPositionPs1 = vCorrectedPosPs;
	}

	float2 vLineNormal2D = ( vPositionPs1.xy / vPositionPs1.w ) - ( vPositionPs0.xy / vPositionPs0.w );
	vLineNormal2D.xy /= 2.0 * g_vInvViewportSize.xy;	// Convert to pixel space
	vLineNormal2D.xy = normalize( float2( 1.0, -1.0 ) * vLineNormal2D.yx );	// Length of normal is one screen pixel
	vLineNormal2D.xy *= 2.0 * g_vInvViewportSize.xy;	// Back to projective space

	bool bEnd1 = ( nCorner & 1 ) != 0;
	float flExtrudeDirectionSign = nCorner < 2 ? 1.0 : -1.0;
	float flLineThickness = 0.5 * g_LineThickness;

	// Half a pixel wider each side than the line, for its antialiased edge
	float flHalfWidth = flLineThickness + 0.5;

	PS_INPUT o;
	o.vPositionPs.xyzw = bEnd1 ? vPositionPs1.xyzw : vPositionPs0.xyzw;
	o.vPositionPs.xy += flExtrudeDirectionSign * flHalfWidth * vLineNormal2D.xy * o.vPositionPs.w;
	o.vAcross = float2( flExtrudeDirectionSign * flHalfWidth, flLineThickness );
	o.vNormalWs.xyz = bEnd1 ? vNormalWs1.xyz : vNormalWs0.xyz;
	o.vColor.rgba = bEnd1 ? vColor1.rgba : vColor0.rgba;

	o.vFirstLineVertPosPs.xyzw = Position3WsToPs( vPositionWs0.xyz );
	o.vThisVertPosPs.xyzw = o.vPositionPs.xyzw;

	float flProjDepth = saturate( o.vPositionPs.z / o.vPositionPs.w );
	float flBiasAmount = lerp( g_DepthBiasAmount * 0.00001f, 0.00001f, flProjDepth );
	// The expanded strip keeps the centreline depth, so a sloping face can occlude
	// its own edge. Allow one half-width in depth, in perspective and ortho views.
	float flPixelScale = 2.0 * g_vInvViewportSize.y / max( abs( g_matViewToProjection[1][1] ), 1e-6 );
	float flDepthSlope = abs( g_matViewToProjection[2][2] - flProjDepth * g_matViewToProjection[3][2] );
	flBiasAmount = max( flBiasAmount, flLineThickness * flPixelScale * flDepthSlope );
	o.vPositionPs.z += min( flBiasAmount, 1.0 - flProjDepth ) * o.vPositionPs.w;

	o.vPositionWs.xyz = bEnd1 ? vPositionWs1.xyz : vPositionWs0.xyz;
	return o;
}

#include "sbox/encoding.slangh"

RenderState( FillMode, SOLID );

// Clear stencil so stencil-tested overlays skip the line.
RenderState( StencilEnable, true );
RenderState( StencilPassOp, REPLACE );
RenderState( StencilRef, 0 );
RenderState( CullMode, NONE );

RenderState( DepthWriteEnable, false );
RenderState( BlendEnable, true );
RenderState( SrcBlend, SRC_ALPHA );
RenderState( DstBlend, INV_SRC_ALPHA );

#if ( D_NO_ZTEST || S_NO_ZTEST )
	RenderState( DepthEnable, false );
#else
	RenderState( DepthEnable, true );
#endif

// Pattern values are 0 for solid, 1 for dashed and 2 for dotted.
float g_flPatternType < Attribute( "PatternType" );  Default( 0.0 ); >;
float4 g_tint < Attribute( "g_tint" );  Default4( 1, 1, 1, 1 ); >;

struct PS_OUTPUT
{
	float4 vColor : SV_Target0;
};

// Fade over one pixel centred on the edge, as in ui/hud/line.shader, to preserve line width without MSAA.
float LineCoverage( float2 vAcross )
{
	return saturate( vAcross.y + 0.5 - abs( vAcross.x ) );
}

bool RejectDottedLinePixel( PS_INPUT i )
{
	float flGapDist = 0;

	if ( g_flPatternType == 1 ) // dashed
	{
		flGapDist = 16.0;
	}
	else if ( g_flPatternType == 2 ) // dotted
	{
		flGapDist = 3.0;
	}

	float4 v1 = i.vFirstLineVertPosPs;
	float4 v2 = i.vThisVertPosPs;

	float2 vScreenPos1;
	vScreenPos1.x = v1.x / v1.w / g_vInvViewportSize.x;
	vScreenPos1.y = v1.y / v1.w / g_vInvViewportSize.y;

	float2 vScreenPos2;
	vScreenPos2.x = v2.x / v2.w / g_vInvViewportSize.x;
	vScreenPos2.y = v2.y / v2.w / g_vInvViewportSize.y;

	float flDistMultiplier = 1.0;
	float dist = length( vScreenPos2 - vScreenPos1 ) * flDistMultiplier;

	if ( flGapDist != 0.0 )
	{
		return fmod( dist, flGapDist * 2.0 ) > flGapDist;
	}

	return false;
}

[shader( "pixel" )] PS_OUTPUT MainPs( PS_INPUT i )
{
	StaticCombo( S_NO_ZTEST, F_NO_ZTEST, Sys( ALL ) );
	DynamicCombo( D_NO_ZTEST, 0..1, Sys( ALL ) );

	if ( RejectDottedLinePixel( i ) )
	{
		clip( -1.0 );
	}

	PS_OUTPUT o;
	o.vColor = i.vColor * g_tint;
	o.vColor.a *= LineCoverage( i.vAcross );
	return o;
}
