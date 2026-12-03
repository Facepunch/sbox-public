// The duplicator's and mount fallback's preview: a translucent body with a drafting grid on the object's axes and bright rims, drawn where it's behind the scene (depth greater-or-equal).
// HEADER: Description = "Procedural blueprint preview with a transparent drafting grid and bright silhouette rims";

import sbox.pass.v1;

[Group( "Blueprint", 0 ), Order( 0 ), Color] float3 BlueprintColor = float3( 0.06, 0.3, 0.75 );
[Group( "Blueprint", 0 ), Order( 1 ), Color] float3 OutlineColor = float3( 0.3, 0.82, 1.0 );
[Group( "Blueprint", 0 ), Order( 2 ), Range( 0.0, 4.0 )] float Brightness = 1.5;
[Group( "Blueprint", 0 ), Order( 3 ), Range( 0.0, 1.0 )] float BodyOpacity = 0.045;
[Group( "Rim", 1 ), Order( 0 ), Range( 0.0, 1.0 )] float RimOpacity = 0.85;
[Group( "Rim", 1 ), Order( 1 ), Range( 1.0, 12.0 )] float RimPower = 4.0;
[Group( "Grid", 2 ), Order( 0 ), Range( 1.0, 128.0 )] float GridSpacing = 12.0;
[Group( "Grid", 2 ), Order( 1 ), Range( 0.0, 1.0 )] float GridOpacity = 0.18;
[Group( "Grid", 2 ), Order( 2 ), Range( 0.5, 3.0 )] float LineWidth = 0.7;
[Group( "Grid", 2 ), Order( 3 )] float3 GridScrollSpeed = float3( 1.0, 1.0, 2.0 );

extension PixelInput
{
	float3 vGridPosition : TEXCOORD8;
	float3 vGridNormal : TEXCOORD9;
}

[shader( "vertex" )]
PixelInput MainVs( VertexInput i )
{
	// Keep the standard skinning and instancing path for ragdolls and props.
	PixelInput o = ProcessVertex( i );

	// Push vertices forward a little to avoid preview model z-fighting in some cases 
	o.vPositionWs += o.vNormalWs * 0.02;
	o.vPositionPs = Position3WsToPs( o.vPositionWs );

	// Use one instance reference frame per draw, including skinned meshes.
	float3x4 objectToWorld = GetTransformMatrix( i.nInstanceTransformID );
	float3 origin = float3( objectToWorld[0][3], objectToWorld[1][3], objectToWorld[2][3] );
	float3x3 worldToGrid = transpose( (float3x3)objectToWorld );

	// Strip scale from the axes, but keep it in the vertex positions. This
	// anchors the grid to the model while preserving spacing in world units.
	worldToGrid[0] /= max( length( worldToGrid[0] ), 0.0001 );
	worldToGrid[1] /= max( length( worldToGrid[1] ), 0.0001 );
	worldToGrid[2] /= max( length( worldToGrid[2] ), 0.0001 );

	o.vGridPosition = mul( worldToGrid, o.vPositionWs - origin );
	o.vGridNormal = mul( worldToGrid, o.vNormalWs );

	return FinalizeVertex( o );
}

// Derivatives keep the drafting lines about one pixel wide at any distance.
// Fade unresolved cells instead of letting a distant grid shimmer.
float GridLines( float2 position, float spacing )
{
	float2 grid = position / spacing;
	float2 footprint = max( fwidth( grid ), 0.0001 );
	float2 distance = abs( frac( grid + 0.5 ) - 0.5 ) / footprint;
	float2 lines = 1.0 - smoothstep( LineWidth - 0.5, LineWidth + 0.5, distance );
	lines *= 1.0 - smoothstep( 0.25, 0.5, footprint );

	return max( lines.x, lines.y );
}

float DraftingGrid( float3 position, float3 weights, float spacing )
{
	return dot( weights, float3(
		GridLines( position.yz, spacing ),
		GridLines( position.zx, spacing ),
		GridLines( position.xy, spacing ) ) );
}

// Translucent, cast no shadows, drawn where it's behind the scene (the depth test, greater-or-equal, is the mesh passes')
[Blend( BlendMode.Alpha ), NoDepthWrite, Translucent, ShaderFlag( "DoNotCastShadows" )]
[shader( "pixel" )]
float4 MainPs( PixelInput i ) : SV_Target0
{
	float3 position = i.vPositionWithOffsetWs + g_vHighPrecisionLightingOffsetWs.xyz;
	float3 normal = normalize( i.vNormalWs );
	float3 view = CalculatePositionToCameraDirWs( position );

	// Grazing surfaces form the bright rim; broad faces stay nearly transparent.
	float rim = pow( 1.0 - saturate( abs( dot( normal, view ) ) ), RimPower );

	// Projection follows the object's axes instead of sliding as it moves.
	float3 weights = pow( abs( normalize( i.vGridNormal ) ), 4.0 );
	weights /= max( dot( weights, 1.0 ), 0.0001 );

	// Scroll in world units per second along the object's axes. Wrap at a
	// major cell to keep coordinates small; zero speed freezes the pattern.
	float spacing = max( GridSpacing, 0.001 );
	float3 scroll = frac( GridScrollSpeed * ( g_flTime / ( spacing * 4.0 ) ) ) * ( spacing * 4.0 );
	float3 gridPosition = i.vGridPosition - scroll;
	float minorGrid = DraftingGrid( gridPosition, weights, spacing );
	float majorGrid = DraftingGrid( gridPosition, weights, spacing * 4.0 );
	float grid = max( minorGrid * 0.45, majorGrid );

	float opacity = saturate( BodyOpacity + rim * RimOpacity + grid * GridOpacity );
	float3 color = lerp( BlueprintColor, OutlineColor, max( rim, grid * 0.6 ) );

	float3 tint = i.vVertexColor.rgb;
	float tinted = step( min( tint.r, min( tint.g, tint.b ) ), 0.999 );
	color = lerp( color, dot( color, float3( 0.2126, 0.7152, 0.0722 ) ) * tint * 2.0, tinted );

	return float4( color * Brightness, opacity * i.vVertexColor.a );
}
