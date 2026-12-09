// ToolsViews keeps each draw's vertex stage. This pixel stage fits its pipeline layout because it needs only system
// inputs and no resources.
// ToolsPass selects wireframe (1), overdraw (2), quad overdraw (3) or shader IDs (4) through specialization constants.
// A standalone module: Borealis.Vulkan draws it from here alone. See docs/reference/borealis.md (Debug views).
#include "sbox/pass.slangh"

Mode( Default );

[vk::constant_id( 0 )] const uint kToolsPass = 0;
[vk::constant_id( 1 )] const uint kToolsColor = 0xffffffu;

float3 ToolsColor()
{
	return float3( ( kToolsColor >> 16 ) & 0xff, ( kToolsColor >> 8 ) & 0xff, kToolsColor & 0xff ) / 255.0;
}

// ToolsViewStage uses only the pixel entry and keeps the draw's vertex stage.
[shader( "vertex" )] float4 MainVs( uint nVertex : SV_VertexID ) : SV_Position
{
	float2 uv = float2( ( nVertex << 1 ) & 2, nVertex & 2 );
	return float4( uv * 2.0 - 1.0, 0.0, 1.0 );
}

[shader( "pixel" )] float4 MainPs( float4 vPositionSs : SV_Position, uint nCoverage : SV_Coverage ) : SV_Target0
{
	if ( kToolsPass == 2 )
		return float4( 0.12, 0.05, 0.015, 1.0 );

	if ( kToolsPass == 3 )
	{
		// Helper lanes cover no sample: the quad's live pixels are those with coverage
		uint live = nCoverage != 0 ? 1u : 0u;
		live += QuadReadAcrossX( live ) + QuadReadAcrossY( live ) + QuadReadAcrossDiagonal( live );
		float waste = saturate( ( 4.0 - float( live ) ) / 3.0 );
		return float4( lerp( float3( 0.02, 0.08, 0.03 ), float3( 0.2, 0.03, 0.01 ), waste ), 1.0 );
	}

	if ( kToolsPass == 4 )
	{
		// Depth slope distinguishes adjacent faces with the same shader ID.
		float slope = length( float2( ddx( vPositionSs.z ), ddy( vPositionSs.z ) ) ) / max( vPositionSs.z, 1e-6 );
		float shade = lerp( 1.0, 0.55, saturate( slope * 400.0 ) );
		return float4( ToolsColor() * shade, 1.0 );
	}

	return float4( ToolsColor(), 1.0 );
}
