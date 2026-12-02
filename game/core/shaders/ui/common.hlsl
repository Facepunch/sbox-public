// A world panel is blended over the scene and writes no depth, so the screen-space ambient occlusion and contact shadows
// built from the opaque depth would show whatever is behind it on top of it.
#if ( D_WORLDPANEL )
	#define S_TRANSLUCENT 1
#endif

#include "system.fxc"
#include "vr_common.fxc" 

DynamicCombo( D_WORLDPANEL, 0..1, Sys( ALL ) );
DynamicCombo( D_NO_ZTEST, 0..1, Sys( ALL ) );

//-------------------------------------------------------------------------------------------------------------------------------------------------------------
struct VS_INPUT
{
	float4 vPositionSs					: POSITION < Semantic( PosXyz ); >;
	float4 vColor						: COLOR0 < Semantic( Color ); >;
	float2 vTexCoord					: TEXCOORD0 < Semantic( LowPrecisionUv ); >;
	uint nInstanceTransformID			: TEXCOORD13	< Semantic( InstanceTransformUv ); >;
};

//-------------------------------------------------------------------------------------------------------------------------------------------------------------
struct PS_INPUT
{
	float4 vColor				: COLOR0;
	float4 vTexCoord			: TEXCOORD0;
	float4 vPositionSs			: TEXCOORD1;
	float4 vPositionPanelSpace	: TEXCOORD2;
	float3 vPositionWs			: TEXCOORD3;
	float4 vPositionPs			: SV_Position;
};
  