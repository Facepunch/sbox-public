// tools_selection_mask: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// Match CMapView::PreRenderSetup: R/G hold all/visible selections, B/A hold all/visible prefabs and instances.

#include "sbox/pass.slangh"

Mode( Forward );
Mode( Default );

#include "sbox/common_features.slangh"

#include "sbox/shared.slangh"

DynamicCombo( D_COMPOSITE, 0..1, Sys( ALL ) );

#if ( D_COMPOSITE )

struct VertexInput
{
	float3 vPositionSs : POSITION < Semantic( PosXyz ); >;
};

struct PixelInput
{
	float4 vPosition : SV_Position;
};

#else

struct VertexInput
{
	#include "sbox/common_vertex_input.slangh"
};

struct PixelInput
{
	#include "sbox/common_pixel_input.slangh"
};

#endif


#if ( D_COMPOSITE )
[shader( "vertex" )] PixelInput MainVs( VertexInput i )
{
	PixelInput o;
	o.vPosition = float4( i.vPositionSs, 1.0 );
	return o;
}
#else
#include "sbox/vertex.slangh"

[shader( "vertex" )] PixelInput MainVs( VertexInput i )
{
	PixelInput o = ProcessVertex( i );
	return FinalizeVertex( o );
}
#endif


#include "sbox/view.slangh"

RenderState( DepthEnable, false );
RenderState( DepthWriteEnable, false );
RenderState( CullMode, NONE );
RenderState( BlendEnable, true );

#include "sbox/classes/depth.slangh"

#if ( D_COMPOSITE )

RenderState( SrcBlend, ONE );
RenderState( DstBlend, INV_SRC_ALPHA );

Texture2D g_tSelectionMask < Attribute( "SelectionMask" ); SrgbRead( false ); >;
float g_flSelectionOutline < Attribute( "SelectionOutline" ); Default( 0.0 ); >;
float4 g_vOutlineColorA < Attribute( "OutlineColorA" ); Default4( 1.0, 1.0, 1.0, 1.0 ); >;
float4 g_vOccludedColorA < Attribute( "OccludedColorA" ); Default4( 1.0, 1.0, 1.0, 0.25 ); >;
float4 g_vOutlineColorB < Attribute( "OutlineColorB" ); Default4( 1.0, 1.0, 1.0, 1.0 ); >;
float4 g_vOccludedColorB < Attribute( "OccludedColorB" ); Default4( 1.0, 1.0, 1.0, 0.25 ); >;
float4 g_vSelectionTint < Attribute( "SelectionTint" ); Default4( 0.0, 0.0, 0.0, 0.0 ); >;
float4 g_vPrefabTint < Attribute( "PrefabTint" ); Default4( 0.0, 0.0, 0.0, 0.0 ); >;
float g_flDepthOutline < Attribute( "DepthOutline" ); Default( 0.0 ); >;
float g_flActiveInstance < Attribute( "ActiveInstance" ); Default( 0.0 ); >;
Texture2D g_tEnabledMask < Attribute( "EnabledMask" ); SrgbRead( false ); >;
float4 g_vEnabledTint < Attribute( "EnabledTint" ); Default4( 0.0, 0.0, 0.0, 0.0 ); >;

float4 MaskAt( int2 vPixel, int2 vMax )
{
	return g_tSelectionMask.Load( int3( clamp( vPixel, int2( 0, 0 ), vMax ), 0 ) );
}

// Convert view-space Z to reversed depth using the perspective formula, even in orthographic views.
float ProjectedDepthAt( int2 vPixel, int2 vMax )
{
	float flZ = max( Depth::GetLinear( float2( clamp( vPixel, int2( 0, 0 ), vMax ) ) + 0.5 ), g_flNearPlane );
	return saturate( g_flNearPlane * ( g_flFarPlane - flZ ) / ( flZ * ( g_flFarPlane - g_flNearPlane ) ) );
}

// Opposite depth deltas cancel on a planar slope.
float DepthOutlineSample( float flCenter, int2 vPixel, int2 vOffset, int2 vMax )
{
	float flDeltaA = ProjectedDepthAt( vPixel + vOffset, vMax ) - flCenter;
	float flDeltaB = ProjectedDepthAt( vPixel - vOffset, vMax ) - flCenter;
	float flDepthRange = g_flFarPlane - g_flNearPlane;
	float flMaskSub = ( flDepthRange / 50000 ) * flCenter;
	float flMaskMult = flDepthRange * flCenter;
	return saturate( ( ( flDeltaA + flDeltaB ) / max( flCenter, 1e-6 ) - flMaskSub ) * flMaskMult - 0.1 );
}

float DepthOutlineAt( int2 vPixel, int2 vMax )
{
	float flCenter = ProjectedDepthAt( vPixel, vMax );
	float flSum = DepthOutlineSample( flCenter, vPixel, int2( 1, 0 ), vMax ) + DepthOutlineSample( flCenter, vPixel, int2( 0, 1 ), vMax )
		+ DepthOutlineSample( flCenter, vPixel, int2( 1, 1 ), vMax ) + DepthOutlineSample( flCenter, vPixel, int2( -1, 1 ), vMax );
	return saturate( flSum * 0.25 );
}

[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
{
	uint nWidth, nHeight;
	g_tSelectionMask.GetDimensions( nWidth, nHeight );
	int2 vMax = int2( nWidth, nHeight ) - 1;
	int2 vPixel = int2( i.vPosition.xy );

	float4 vMask = MaskAt( vPixel, vMax );
	float4 vSum = MaskAt( vPixel + int2( 0, 1 ), vMax ) + MaskAt( vPixel + int2( 0, -1 ), vMax )
		+ MaskAt( vPixel + int2( 1, 0 ), vMax ) + MaskAt( vPixel + int2( -1, 0 ), vMax )
		+ MaskAt( vPixel + int2( -1, 1 ), vMax ) + MaskAt( vPixel + int2( -1, -1 ), vMax )
		+ MaskAt( vPixel + int2( 1, 1 ), vMax ) + MaskAt( vPixel + int2( 1, -1 ), vMax );

	// Outline the visible channels so occluders cut the silhouette where they cover a selection.
	float4 vInner = saturate( vMask * ( vSum * 0.25 - 1.0 ) );
	float4 vOuter = saturate( vSum * 0.25 );
	float2 vOutline = vOuter.ga * ( 1.0 - vInner.ga );

	if ( g_flDepthOutline > 0.0 && any( vInner.ga > 0.0 ) )
	{
		vOutline += DepthOutlineAt( vPixel, vMax ) * vInner.ga;
	}
	float4 vColorA = lerp( g_vOccludedColorA, g_vOutlineColorA, vOuter.g );
	float4 vColorB = lerp( g_vOccludedColorB, g_vOutlineColorB, vOuter.a );
	float4 vOutlineColor = vOutline.r > vOutline.g ? vColorA : vColorB;
	float flOutline = vOutlineColor.a * max( vOutline.r, vOutline.g ) * g_flSelectionOutline;

	// Selection stencil takes precedence over prefab stencil.
	float4 vTint = vMask.g > 0.5 ? g_vSelectionTint : vMask.a > 0.5 ? g_vPrefabTint : float4( 0, 0, 0, 0 );

	// Active instances replace selection stencil. Only uncovered pixels receive the enabled tint.
	if ( g_flActiveInstance > 0.0 )
	{
		bool bEnabled = g_tEnabledMask.Load( int3( vPixel, 0 ) ).r > 0.5;
		float flCovered = g_flSelectionOutline > 0.0 ? max( max( vMask.r, vMask.g ), max( vMask.b, vMask.a ) ) : max( vMask.g, vMask.a );
		vTint = bEnabled ? float4( 0, 0, 0, 0 ) : flCovered > 0.5 ? vTint : g_vEnabledTint;
	}

	float4 vColor;
	vColor.rgb = vOutlineColor.rgb * flOutline * ( 1.0 - vTint.a ) + vTint.rgb * vTint.a;
	vColor.a = 1.0 - ( 1.0 - flOutline ) * ( 1.0 - vTint.a );
	clip( vColor.a - 0.001 );
	return vColor;
}

#else

RenderState( SrcBlend, ONE );
RenderState( DstBlend, ONE );
RenderState( BlendOp, MAX );
RenderState( SrcBlendAlpha, ONE );
RenderState( DstBlendAlpha, ONE );
RenderState( BlendOpAlpha, MAX );

float4 g_vSelectionAny < Attribute( "SelectionAny" ); Default4( 1.0, 0.0, 0.0, 0.0 ); >;
float4 g_vSelectionVisible < Attribute( "SelectionVisible" ); Default4( 0.0, 1.0, 0.0, 0.0 ); >;

[shader( "pixel" )] float4 MainPs( PixelInput i ) : SV_Target0
{
	// Bias the visibility test by the depth slope. At constant depth the bias is zero and equal depths fail.
	float flObjectDepth = i.vPositionSs.z + fwidth( i.vPositionSs.z );
	float flSceneDepth = Depth::GetNormalized( i.vPositionSs.xy - g_vViewportOffset );
	float flVisible = flSceneDepth - flObjectDepth < 0.0 ? 1.0 : 0.0;
	return g_vSelectionAny + g_vSelectionVisible * flVisible;
}

#endif

