// The spawn menu's icon look (materials/default/hud_icon.vmat): bright edges from curvature and silhouette, screen-space hatching, alpha where neither is.

import sbox.pass.v1;

// visuals setup - configured from material editor for now but i might as well make it accessible from icon editor?
[Group( "Edges", 10 ), Order( 10 ), Range( 0, 64 )] float BendThreshold = 4.0;
[Group( "Edges", 10 ), Order( 20 ), Range( 0, 1 )] float BendStrength = 1.0;

[Group( "Edges", 10 ), Order( 30 ), Range( 0, 1 )] float RimThreshold = 0.75;
[Group( "Edges", 10 ), Order( 40 ), Range( 0, 1 )] float RimStrength = 1.0;

[Group( "Hatching", 20 ), Order( 10 ), Range( 2, 64 )] float HatchSpacing = 8.0;
[Group( "Hatching", 20 ), Order( 20 ), Range( 0, 32 )] float HatchWidth = 2.0;
[Group( "Hatching", 20 ), Order( 30 ), Range( 0, 180 )] float HatchAngle = 45.0;
[Group( "Hatching", 20 ), Order( 40 ), Range( 0, 1 )] float HatchOpacity = 1.0;
[Group( "Hatching", 20 ), Order( 50 ), Range( 0, 4 )] float HatchSoftness = 1.0;

float Hatch( float2 vPixel )
{
	float flAngle = radians( HatchAngle );
	float flAcross = dot( vPixel, float2( cos( flAngle ), sin( flAngle ) ) );
	float flDist = abs( frac( flAcross / HatchSpacing ) - 0.5f ) * HatchSpacing;
	float flHalfWidth = HatchWidth * 0.5f;
	float flHalfSoft = max( HatchSoftness * 0.5f, 0.0001f );
	return 1.0f - smoothstep( flHalfWidth - flHalfSoft, flHalfWidth + flHalfSoft, flDist );
}

float SharpStep( float flThreshold, float flValue )
{
	float flAA = max( fwidth( flValue ), 0.0001 );
	return smoothstep( flThreshold - flAA, flThreshold + flAA, flValue );
}

[shader( "vertex" )]
PixelInput MainVs( VertexInput i )
{
	PixelInput o = ProcessVertex( i );
	return FinalizeVertex( o );
}

[shader( "pixel" )]
float4 MainPs( PixelInput i ) : SV_Target0
{
	float3 vPositionWs = g_vCameraPositionWs + i.vPositionWithOffsetWs;
	float3 vNormalWs = normalize( i.vNormalWs );
	float3 vViewWs = CalculatePositionToCameraDirWs( vPositionWs );

	// curvature
	float flNormalDelta = max( length( ddx( vNormalWs ) ), length( ddy( vNormalWs ) ) );
	float flPosDelta = max( length( ddx( vPositionWs ) ), length( ddy( vPositionWs ) ) );
	float flCurvature = flNormalDelta / max( flPosDelta, 0.00001 );
	float flBend = SharpStep( BendThreshold, flCurvature ) * BendStrength;

	// rim
	float flRim = 1.0f - saturate( dot( vNormalWs, float3( 0, 0.2, 1 ) ) );
	float flSilhouette = SharpStep( RimThreshold, flRim ) * RimStrength;

	float flEdge = max( flBend, flSilhouette );

	float3 base = 0.4;
	float3 bright = base * 4;
	float flHatchMask = 1 - SharpStep( RimThreshold * 1.25f, flRim );
	float flHatch = Hatch( i.vPositionSs.xy ) * flHatchMask * HatchOpacity;

	// we only draw the mask and hatch, everything else is 0 alpha
	float flAlpha = max( 1 - flEdge, flHatch );
	float3 final = bright;

	return float4( final, flAlpha );
}
