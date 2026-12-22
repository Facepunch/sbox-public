// The toolgun's snap grid (SnapGrid): cells, centre lines and the snapped corner on the surface aimed at, masked round the aim point.
// HEADER: Description = "Snap Grid Overlay";
// HEADER: DevShader = true;

import sbox.pass.v1;

struct GridVertex
{
	float3 vPositionWs : POSITION;
	uint nInstanceTransformID : TEXCOORD13;
};

struct GridVaryings
{
	float3 vPositionWs : TEXCOORD0;
	float4 vPositionSs : SV_Position;
};

float3 GridOrigin = 0;
float3 BoundsOrigin = 0;
float3 CenterOrigin = 0;
float3 GridRight = float3( 1, 0, 0 );
float3 GridUp = float3( 0, 0, 1 );

float3 SnapPoint = 0;
float3 SnapNormal = float3( 0, 0, 1 );
float3 AimPoint = 0;
float MaskRadius = 48.0;

float2 CellSpacing = 16;
float CellSize = 16.0;

float RoundSurface = 0;
float RoundRadius = 1;
float AngleStep = 0.392699;
float PlanarSurface = 0;
float MeshSurface = 0;

float Snapped = 0;

float SnapCornerX = 0;
float SnapCornerY = 0;

float4 GridColor = float4( 1.0, 1.0, 1.0, 0.5 );
float4 CornerColor = float4( 0.2, 0.6, 1.0, 1.0 );
float4 CenterLineColor = float4( 1.0, 1.0, 1.0, 0.85 );

float2 HalfExtents = 48.0;

// Inches the grid is drawn towards the camera, to cover the gap between a collision hull and its render mesh
float SurfaceBias = 4.0;

[shader( "vertex" )]
GridVaryings MainVs( GridVertex i )
{
	GridVaryings o;
	o.vPositionWs = i.vPositionWs;

	// The grid is built from collision triangles, which can sit inside the render mesh: draw it a fixed distance
	// nearer along the view ray, so it stays on screen where it was but passes the depth test against the mesh
	float3 toCamera = g_vCameraPositionWs - i.vPositionWs;
	float cameraDistance = length( toCamera );
	float bias = min( SurfaceBias, cameraDistance * 0.5 );
	o.vPositionSs = Position3WsToPs( i.vPositionWs + toCamera / max( cameraDistance, 0.0001 ) * bias );

	return o;
}

// Do not draw the reverse side of collision surfaces through thin props: back faces stay culled
[Blend( BlendMode.Alpha ), NoDepthWrite]
[shader( "pixel" )]
float4 MainPs( GridVaryings i ) : SV_Target0
{
	float3 p = i.vPositionWs;
	// Limit planar overlays to the selected level, not every parallel shelf.
	if ( PlanarSurface > 0.5 )
	{
		float3 planeNormal = normalize( cross( GridRight, GridUp ) );
		clip( CellSize * 0.5 - abs( dot( p - BoundsOrigin, planeNormal ) ) );
	}

	float3 offset = p - GridOrigin;
	float2 facePos = float2( dot( offset, GridRight ), dot( offset, GridUp ) );

	float radius = length( facePos );
	float angle = atan2( facePos.y, facePos.x );
	float2 cellUv = facePos / CellSpacing;
	if ( RoundSurface > 0.5 ) cellUv = float2( radius / CellSize, angle / AngleStep );

	float2 deriv = max( abs( ddx( cellUv ) ), abs( ddy( cellUv ) ) );
	float2 wrapped = abs( frac( cellUv ) - 0.5 );
	float2 lw = 1.0 * deriv;
	float2 cov = saturate( ( wrapped - ( 0.5 - lw ) ) / max( lw, 0.0001 ) );
	float grid = max( cov.x, cov.y );
	if ( RoundSurface > 0.5 )
	{
		float pixel = max( fwidth( radius ), 0.0001 );
		float spokeDistance = abs( sin( angle - round( angle / AngleStep ) * AngleStep ) ) * radius;
		float spokes = 1.0 - saturate( spokeDistance / pixel );
		float outerRing = 1.0 - saturate( abs( radius - RoundRadius ) / pixel );
		grid = max( max( cov.x, spokes ), outerRing ) * (1.0 - smoothstep( RoundRadius, RoundRadius + pixel, radius ));
	}

	// Rectangular fade: grid eases in from the bounds edge over half a cell.
	float3 boundsOffset = p - BoundsOrigin;
	float2 boundsPos = float2( dot( boundsOffset, GridRight ), dot( boundsOffset, GridUp ) );
	float2 edgeDist = HalfExtents - abs( boundsPos );
	float edgeFade = saturate( min( edgeDist.x, edgeDist.y ) / max( CellSize * 0.5, 0.001 ) );

	float dist = length( p - AimPoint );
	float aimFade = 1.0 - saturate( dist / ( MaskRadius * 0.3 ) );
	float gridFade = aimFade;
	gridFade = lerp( gridFade, 1.0, max( PlanarSurface, RoundSurface ) );
	grid *= gridFade;

	float mask = lerp( edgeFade, 1.0, MeshSurface );

	float2 cornerFace = float2( SnapCornerX, SnapCornerY ) * CellSpacing;
	float2 localUv = facePos - cornerFace;
	if ( RoundSurface > 0.5 )
	{
		float snapAngle = atan2( cornerFace.y, cornerFace.x );
		float deltaAngle = atan2( sin( angle - snapAngle ), cos( angle - snapAngle ) );
		localUv = float2( deltaAngle * max( radius, CellSize ), radius - length( cornerFace ) );
	}

	float2 facePosDdx = ddx( facePos );
	float2 facePosDdy = ddy( facePos );
	float2 px = max( abs( facePosDdx ), abs( facePosDdy ) );

	// Thicken the cross bar that lies along a center axis.
	float onCenterX = 1.0 - saturate( abs( SnapCornerX ) );
	float onCenterY = 1.0 - saturate( abs( SnapCornerY ) );
	float barW = lerp( px.x * 1.5, px.x * 2.5, onCenterX );
	float barH = lerp( px.y * 1.5, px.y * 2.5, onCenterY );

	float barX = saturate( ( barH - abs( localUv.y ) ) / max( barH, 0.0001 ) );
	float barY = saturate( ( barW - abs( localUv.x ) ) / max( barW, 0.0001 ) );

	// Fade each line segment away from the cursor along the line direction.
	float2 aimOffset2 = float2( dot( AimPoint - GridOrigin, GridRight ), dot( AimPoint - GridOrigin, GridUp ) );
	float fadeRadius = max( MaskRadius * 0.075, 0.001 );
	float fadeVert  = 1.0 - saturate( abs( facePos.y - aimOffset2.y ) / fadeRadius );
	float fadeHoriz = 1.0 - saturate( abs( facePos.x - aimOffset2.x ) / fadeRadius );

	float cross = saturate( barY * fadeVert + barX * fadeHoriz );
	if ( RoundSurface > 0.5 ) cross = saturate( barY + barX ) * (1.0 - saturate( length( facePos - cornerFace ) / fadeRadius ));

	float4 col = GridColor * grid;

	// --- Center axis lines & bounds edge lines (thicker) ---
	// Re-use facePosDdx/ddy (already computed above in world units).
	float2 thickLw = max( abs( facePosDdx ), abs( facePosDdy ) ) * 4.0;

	// Center: lines through the middle of the face (the grid origin on the world).
	float3 centerOffset = p - CenterOrigin;
	float2 centerPos = float2( dot( centerOffset, GridRight ), dot( centerOffset, GridUp ) );
	float2 centerLw = thickLw * 0.65;
	float centerX = saturate( ( centerLw.x - abs( centerPos.x ) ) / max( centerLw.x, 0.0001 ) );
	float centerY = saturate( ( centerLw.y - abs( centerPos.y ) ) / max( centerLw.y, 0.0001 ) );
	float centerLines = max( centerX, centerY ) * edgeFade * gridFade;

	// Bounds edges: lines at facePos == ±HalfExtents.
	float2 boundsEdgeDist = abs( HalfExtents - abs( boundsPos ) );
	float boundsX = saturate( ( thickLw.x - boundsEdgeDist.x ) / max( thickLw.x, 0.0001 ) );
	float boundsY = saturate( ( thickLw.y - boundsEdgeDist.y ) / max( thickLw.y, 0.0001 ) );
	float boundsLines = max( boundsX, boundsY ) * (1.0 - RoundSurface) * aimFade;

	float specialLines = saturate( centerLines + boundsLines );
	col = lerp( col, CenterLineColor, specialLines * CenterLineColor.a );

	// Blue corner cross draws on top.
	col = lerp( col, CornerColor, saturate( cross * 2.0 ) );

	// Ring round the snap point while snap is held, sized to the grid with a constant line width.
	float snapDist = length( p - SnapPoint );
	float worldPerPixel = max( length( float2( length( ddx( p ) ), length( ddy( p ) ) ) ), 0.0001 );
	float ring = 1.0 - saturate( abs( snapDist - CellSize * 0.35 ) / ( worldPerPixel * 1.5 ) );
	ring *= Snapped;
	col = lerp( col, float4( CornerColor.rgb, 1.0 ), ring );

	// Keep boundary snap markers visible instead of fading them out at the edge.
	col.a *= max( mask, max( boundsLines, max( cross, ring ) ) );

	if ( col.a < 0.002 ) discard;

	return col;
}
