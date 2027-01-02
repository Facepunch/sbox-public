// water: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: Description = "Lit water surface with waves, reflection and refraction";

#include "sbox/pass.slangh"

Mode( Forward );
Mode( Depth, S_MODE_DEPTH );
#include "sbox/common_features.slangh"
Feature( F_CAUSTICS, 0..1, "Caustics" );

// The material editor's view of the shader (docs/reference/borealis-standalone-modules.md, "Material editor")
#if MATERIAL_INPUTS
#include "sbox/common_features.slangh"
float CausticsBrightness < Default( 1 ); Range( 0, 16 ); UiGroup( "Caustics,40/20" ); >;
float CausticsContrast < Default( 1 ); Range( 0, 8 ); UiGroup( "Caustics,40/30" ); >;
float CausticsIntensity < Default( 1 ); Range( 0, 8 ); UiGroup( "Caustics,40/15" ); >;
float CausticsScale < Default( 1 ); Range( 0.01, 16 ); UiGroup( "Caustics,40/35" ); >;
float DetailSpeed < Default( 0.607 ); Range( 0, 10 ); UiGroup( "Detail,20/30" ); >;
float3 WaterFogColor < UiType( Color ); Default3( 0.01, 0.171, 0.262 ); UiGroup( "Through-Surface Fog,35/10" ); >;
float WaterFogDepthCurve < Default( 0.5 ); Range( 0.1, 4 ); UiGroup( "Through-Surface Fog,35/30" ); >;
float2 WaterFogDepthRange < Default2( 0, 128 ); Range2( 0, 0, 4096, 4096 ); UiGroup( "Through-Surface Fog,35/20" ); >;
float DetailScale < Default( 376.988 ); Range( 1, 4096 ); UiGroup( "Detail,20/20" ); >;
float DetailStrength < Default( 0.156 ); Range( 0, 4 ); UiGroup( "Detail,20/40" ); >;
float3 SurfaceColor < UiType( Color ); Default3( 0.01, 0.171, 0.262 ); UiGroup( "Surface,10/10" ); >;
float Opacity < Default( 0.5 ); Range( 0, 1 ); UiGroup( "Surface,10/20" ); >;
float g_fRoughness < Default( 0 ); Range( 0, 1 ); UiGroup( "Surface,10/30" ); >;
float3 UndersideColor < UiType( Color ); Default3( 0.01, 0.171, 0.262 ); UiGroup( "Underside,50/10" ); >;
float UndersideOpacity < Default( 0 ); Range( 0, 1 ); UiGroup( "Underside,50/20" ); >;
float RefractionStrength < Default( 1 ); Range( 0, 10 ); UiGroup( "Refraction,30/10" ); >;
bool g_bFogEnabled < Default( 1 ); UiGroup( "Fog,300" ); >;
BoolAttribute( NeedsLightProbe, false );
#endif

#define S_SPECULAR 1
#include "sbox/shared.slangh"
float3 Origin < Attribute( "Origin" ); >;
float3 AxisX < Attribute( "AxisX" ); Default3( 1, 0, 0 ); >;
float3 AxisY < Attribute( "AxisY" ); Default3( 0, 1, 0 ); >;
float3 SurfaceNormal < Attribute( "SurfaceNormal" ); Default3( 0, 0, 1 ); >;
float2 HalfSize < Attribute( "HalfSize" ); Default2( 1024, 1024 ); >;
bool WaterOcean < Attribute( "WaterOcean" ); Default( 0 ); >;
float3 GridCamera < Attribute( "GridCamera" ); >;
int ClipmapLevels < Attribute( "ClipmapLevels" ); Default( 0 ); >;
int ClipmapCells < Attribute( "ClipmapCells" ); Default( 64 ); >;
float ClipmapBaseCell < Attribute( "ClipmapBaseCell" ); Default( 4 ); >;
#include "sbox/water/waves.slangh"

// Snap each clipmap level to twice its cell size so alternate vertices align with the coarser grid.
float2 WaterClipmapCamera()
{
	return WaterLocal( GridCamera ).xy;
}

float WaterClipmapCell( int level )
{
	return ClipmapBaseCell * exp2( level );
}

float2 WaterClipmapCenter( float cell, float2 camera )
{
	float snap = cell * 2;
	return round( camera / snap ) * snap;
}

// Morph across the outer eighth of the level so the transition finishes at the coarser hole. Measure from the
// camera for smooth motion between grid snaps.
float WaterClipmapMorph( float2 point, float2 camera, float cell, int level )
{
	if ( level >= ClipmapLevels - 1 )
		return 0;

	float2 distance = abs( point - camera ) / cell;
	float range = ClipmapCells / 8.0;
	return saturate( (max( distance.x, distance.y ) - (ClipmapCells * 0.5 - range)) / range );
}

// Mesh spacing that wave filtering assumes at a point, matching the vertex shader's morphed footprint.
float WaterGridFootprintAtPoint( float2 point )
{
	if ( ClipmapLevels <= 0 )
		return 0;

	float2 camera = WaterClipmapCamera();
	float2 offset = abs( point - camera );
	float reach = max( offset.x, offset.y ) / (ClipmapCells * 0.5 * ClipmapBaseCell);
	int level = clamp( (int)ceil( log2( max( reach, 0.000001 ) ) ), 0, max( ClipmapLevels - 1, 0 ) );
	float cell = WaterClipmapCell( level );
	return cell * (1 + WaterClipmapMorph( point, camera, cell, level ));
}

struct VertexInput
{
	#include "sbox/common_vertex_input.slangh"
};

struct PixelInput
{
	#include "sbox/common_pixel_input.slangh"
	float2 waterPoint : TEXCOORD8;
	float2 waterRest : TEXCOORD9;
	// The underside mesh has reversed winding.
	nointerpolation float waterUnderside : TEXCOORD10;
};

#include "sbox/vertex.slangh"

[shader( "vertex" )] PixelInput MainVs( VertexInput i )
{
	// Evaluate waves before the other vertex attributes to shorten their live ranges.
	float3 vWaterWs = 0;
	float3 vWaterNormalWs = 0;
	float2 vWaterPoint = 0;
	float2 vWaterRest = 0;
	if ( ClipmapLevels > 0 )
	{
		int level = (int)i.vTexCoord2.x;
		float2 camera = WaterClipmapCamera();
		float cell = WaterClipmapCell( level );
		float2 center = WaterClipmapCenter( cell, camera );
		float2 p = center + i.vTexCoord.xy * cell;

		// Merge odd vertices with their even neighbours and match the coarser wave footprint to prevent cracks.
		float morph = WaterClipmapMorph( p, camera, cell, level );
		float2 index = round( center / cell ) + i.vTexCoord.xy;
		p -= (index - 2 * floor( index * 0.5 )) * cell * morph;
		float footprint = cell * (1 + morph);

		// Collapse excess cells onto the coarser hole boundary or the walls of a finite body.
		float2 lower = -1e30;
		float2 upper = 1e30;
		if ( level < ClipmapLevels - 1 )
		{
			float parentCell = cell * 2;
			float2 parentCenter = WaterClipmapCenter( parentCell, camera );
			float hole = (ClipmapCells / 4 + 1) * parentCell;
			lower = parentCenter - hole;
			upper = parentCenter + hole;
		}
		if ( !WaterOcean )
		{
			lower = max( lower, -HalfSize );
			upper = min( upper, HalfSize );
		}

		// Collapse unused levels and levels outside a finite pool to a point.
		p = level >= ClipmapLevels || any( lower > upper ) ? clamp( camera, -HalfSize, HalfSize ) : clamp( p, lower, upper );

		float3 offset;
		float2 slope;
		WaterWaves( p, footprint, offset, slope );
		if ( !WaterOcean )
		{
			// Pin boundary vertices and clamp displaced interior vertices to the pool walls.
			float2 displaced = p + offset.xy;
			float2 bounded = clamp( displaced, -HalfSize, HalfSize );
			bounded = lerp( bounded, p, step( HalfSize, abs( p ) ) );
			if ( any( bounded != displaced ) )
			{
				p = WaterRestPoint( bounded, footprint, offset, slope );
				offset.xy = bounded - p;
			}
		}

		vWaterWs = WaterWorld( float3( p + offset.xy, offset.z ) );
		vWaterNormalWs = normalize( SurfaceNormal - AxisX * slope.x - AxisY * slope.y );
		vWaterPoint = p + offset.xy;
		vWaterRest = p;
	}

	PixelInput o = ProcessVertex( i );
	o.waterUnderside = i.vTexCoord2.y;
	if ( ClipmapLevels > 0 )
	{
		o.vPositionWs = vWaterWs;
		o.vPositionPs = Position3WsToPs( o.vPositionWs );
		o.vNormalWs = vWaterNormalWs;
		o.waterPoint = vWaterPoint;
		o.waterRest = vWaterRest;
	}
	else
	{
		o.waterPoint = WaterLocal( o.vPositionWs ).xy;
		o.waterRest = o.waterPoint;
	}

	return FinalizeVertex( o );
}


// Use per-pixel DDGI/IBL instead of choosing one baked probe volume for the entire surface.
#define NEEDS_LIGHT_PROBE false
#define S_DIFFUSE_TWO_SIDED 1
#include "sbox/pixel.slangh"
#include "sbox/water/detail.slangh"
#include "sbox/water/overlays.slangh"

// A WaterBody draws the surface twice, the underside with flipped winding, so each draw shows one side.
RenderState( CullMode, BACK );

bool HasRefractionTexture < Attribute( "HasRefractionTexture" ); Default( 0 ); >;
bool HasPlanarReflection < Attribute( "HasPlanarReflection" ); Default( 0 ); >;
bool ReflectionEnabled < Attribute( "ReflectionEnabled" ); Default( 1 ); >;
Texture2D RefractionTexture < Attribute( "RefractionTexture" ); SrgbRead( false ); >;
// The scene's depth before the water drew: single-sample, viewport-sized, reverse-Z (zero is sky).
Texture2D RefractionDepthTextureWater < Attribute( "RefractionDepthTextureWater" ); SrgbRead( false ); >;
float4 RefractionViewport < Attribute( "RefractionViewport" ); Default4( 0, 0, 1, 1 ); >;
Texture2D PlanarReflectionTexture < Attribute( "PlanarReflectionTexture" ); SrgbRead( false ); >;
Texture2D PlanarReflectionDepthTexture < Attribute( "PlanarReflectionDepthTexture" ); SrgbRead( false ); >;
// Lit colour, and how much of it covers the captured scene behind: zero transmits it, one is opaque.
float3 SurfaceColor < UiType( Color ); Default3( 0.01, 0.171, 0.262 ); UiGroup( "Surface,10/10" ); >;
float Opacity < Default( 0.5 ); Range( 0, 1 ); UiGroup( "Surface,10/20" ); >;
float g_fRoughness < Default( 0 ); Range( 0, 1 ); UiGroup( "Surface,10/30" ); >;

float3 UndersideColor < UiType( Color ); Default3( 0.01, 0.171, 0.262 ); UiGroup( "Underside,50/10" ); >;
float UndersideOpacity < Default( 0 ); Range( 0, 1 ); UiGroup( "Underside,50/20" ); >;

float RefractionStrength < Default( 1 ); Range( 0, 10 ); UiGroup( "Refraction,30/10" ); >;

// WaterFogColor tints the refraction fog and supplies the default underwater colour.
// WaterBody uses UnderwaterFogColor underwater when OverrideUnderwaterFogColor is enabled.
float3 WaterFogColor < UiType( Color ); Default3( 0.01, 0.171, 0.262 ); UiGroup( "Through-Surface Fog,35/10" ); >;
float2 WaterFogDepthRange < Default2( 0, 128 ); Range2( 0, 0, 4096, 4096 ); UiGroup( "Through-Surface Fog,35/20" ); >;
float WaterFogDepthCurve < Default( 0.5 ); Range( 0.1, 4 ); UiGroup( "Through-Surface Fog,35/30" ); >;
// Retain CPU-only parameters in compiled materials, even though no GPU instruction reads them.
Float3Attribute( WaterFogColor, WaterFogColor );
FloatAttribute( WaterFogStart, WaterFogDepthRange.x );
FloatAttribute( WaterFogEnd, WaterFogDepthRange.y );
FloatAttribute( WaterFogDepthCurve, WaterFogDepthCurve );

// The caustics projector runs separately. The texture attribute retains its texture in the compiled material.
CreateInputTexture2D( Caustics, Linear, 8, "", "", "Caustics,40/10", Default3( 1, 1, 1 ) );
// The projector uses alpha as coverage; RGB-only packing would leave it at zero.
Texture2D g_tCaustics < Channel( RGBA, Box( Caustics ), Linear ); OutputFormat( BC7 ); SrgbRead( false ); >;
TextureAttribute( WaterCaustics, g_tCaustics );
float CausticsIntensity < Default( 1 ); Range( 0, 8 ); UiGroup( "Caustics,40/15" ); >;
float CausticsBrightness < Default( 1 ); Range( 0, 16 ); UiGroup( "Caustics,40/20" ); >;
float CausticsContrast < Default( 1 ); Range( 0, 8 ); UiGroup( "Caustics,40/30" ); >;
float CausticsScale < Default( 1 ); Range( 0.01, 16 ); UiGroup( "Caustics,40/35" ); >;
FloatAttribute( CausticsIntensity, CausticsIntensity );
FloatAttribute( CausticsBrightness, CausticsBrightness );
FloatAttribute( CausticsContrast, CausticsContrast );
FloatAttribute( CausticsScale, CausticsScale );

#include "sbox/water/lighting.slangh"
#include "sbox/forward_normals.slangh"

float WaterFresnel( float cosine )
{
	float eta = 1 / 1.333;
	float sinTransmitted2 = eta * eta * (1 - cosine * cosine);
	float transmitted = sqrt( 1 - sinTransmitted2 );
	float rs = (eta * cosine - transmitted) / max( eta * cosine + transmitted, 0.0001 );
	float rp = (eta * transmitted - cosine) / max( eta * transmitted + cosine, 0.0001 );
	return saturate( (rs * rs + rp * rp) * 0.5 );
}

// The opaque scene the refraction texture holds at a viewport uv: its depth along the view axis and world position.
// False on sky, where the depth buffer is empty.
bool WaterRefractionScene( float2 uv, out float viewDepth, out float3 world )
{
	viewDepth = 1e30;
	world = 0;
	uint width, height;
	RefractionDepthTextureWater.GetDimensions( width, height );
	int2 pixel = clamp( int2( ( RefractionViewport.xy + uv * RefractionViewport.zw ) * float2( width, height ) ), int2( 0, 0 ), int2( width - 1, height - 1 ) );
	float depth = saturate( ( RefractionDepthTextureWater.Load( int3( pixel, 0 ) ).r - g_flViewportMinZ ) / ( g_flViewportMaxZ - g_flViewportMinZ ) );
	if ( depth <= 0 )
		return false;

	// At the texel centre, so silhouettes don't get a false depth slope.
	float2 texelUv = ( ( float2( pixel ) + 0.5 ) / float2( width, height ) - RefractionViewport.xy ) / RefractionViewport.zw;
	float4 point = mul( g_matProjectionToView, float4( texelUv.x * 2 - 1, 1 - texelUv.y * 2, depth, 1 ) );
	if ( point.w <= 0.000001 )
		return false;

	float3 viewPoint = point.xyz / point.w;
	viewDepth = -viewPoint.z;
	world = g_vCameraPositionWs + Vector3VsToWs( viewPoint );
	return true;
}

// The material's through-surface fog at a scene point: the native height gradient measured
// down from the mean plane along world Z. A zero range disables it, and sky is the deepest water there is.
float WaterRefractionFog( bool hit, float3 world )
{
	float end = WaterFogDepthRange.y;
	if ( !( end > 0 ) )
		return 0;

	float start = clamp( WaterFogDepthRange.x, 0, end );
	float depth = hit ? Origin.z - world.z : 1e30;
	float gradient = end > start ? saturate( ( depth - start ) / ( end - start ) ) : ( depth >= end ? 1 : 0 );
	return pow( gradient, clamp( WaterFogDepthCurve, 0.1, 4 ) );
}

// Screen-space reflections read the normal and roughness from the water's own opaque pixels.
[shader( "pixel" )] ForwardOutput MainPs( PixelInput i )
{
	Material m = Material::Init( i );
	bool underwater = i.waterUnderside > 0.5;
	float2 point = i.waterPoint;
	float3 waveOffset;
	float2 gradient;
	float3 jacobian;
	WaterWaves( i.waterRest, length( fwidth( i.waterRest ) ), WATER_PIXEL_FADE, waveOffset, gradient, jacobian );
	gradient += WaterBumpSlope( point );
	float3 normal = normalize( SurfaceNormal - AxisX * gradient.x - AxisY * gradient.y );
	m.Normal = underwater ? -normal : normal;
	m.Roughness = max( 0.001, g_fRoughness );
	float4 overlay = SampleWaterOverlays( point, normal, m.Roughness );

	// Keep colour-pass bindings out of the depth variant.
#if ( S_MODE_DEPTH )
	return ForwardOut( DepthNormals::Output( m.Normal, m.Roughness, 1 ), 0 );
#else
	// Screen-space reflections trace the mean plane, a mirror view the wave ray reads below
	uint normals = ForwardNormalsPack( underwater ? -SurfaceNormal : SurfaceNormal, max( 0.001, g_fRoughness ) );
	float3 view = WaterSurfaceToEye( m.WorldPosition );
	float2 distortion = Vector3WsToVs( normal - SurfaceNormal ).xy * float2( 0.1, -0.1 );

	float2 uv = CalculateViewportUv( i.vPositionSs.xy );
	float fresnel = !underwater && ReflectionEnabled ? WaterFresnel( saturate( dot( m.Normal, view ) ) ) : 0;
	float reflectedCoverage = fresnel;
	float transmission = HasRefractionTexture ? 1 - saturate( underwater ? UndersideOpacity : Opacity ) : 0;
	float3 refraction = 0;
	float fogAmount = 0;
	if ( HasRefractionTexture )
	{
		// Distortion must not pull in something in front of the water: there the undistorted pixel is the scene behind.
		float2 refractUv = clamp( uv + distortion * RefractionStrength * (underwater ? 2.0 : 0.25), 0.001, 0.999 );
		float surfaceDepth = dot( m.WorldPosition - g_vCameraPositionWs, g_vCameraDirWs.xyz );
		float sceneDepth;
		float3 sceneWorld;
		bool sceneHit = WaterRefractionScene( refractUv, sceneDepth, sceneWorld );
		if ( sceneHit && sceneDepth < surfaceDepth - ( 1 + 0.005 * surfaceDepth ) )
		{
			refractUv = uv;
			sceneHit = WaterRefractionScene( refractUv, sceneDepth, sceneWorld );
		}

		refraction = RefractionTexture.SampleLevel( g_sBilinearClamp,
			RefractionViewport.xy + refractUv * RefractionViewport.zw, 0 ).rgb;
		if ( !underwater )
			fogAmount = WaterRefractionFog( sceneHit, sceneWorld );
	}
	float3 coveredColor = (underwater ? UndersideColor : SurfaceColor) * (1 - transmission) * (1 - overlay.a) + overlay.rgb;
	transmission *= 1 - overlay.a;
	m.Albedo = coveredColor * (1 - reflectedCoverage);
	m.Metalness = 0;
	m.AmbientOcclusion = 1;
	// The material's fog mixes into the copy, caustics included, and is lit by nothing: only the scene part carries the
	// copy's own scene fog.
	float transmittedCoverage = transmission * (1 - reflectedCoverage);
	float3 transmittedFog = WaterFogColor * fogAmount * transmittedCoverage;
	transmittedCoverage *= 1 - fogAmount;
	float3 transmitted = refraction * transmittedCoverage;

	Decals::Apply( m.WorldPosition, m );
	m.Roughness = max( 0.001, m.Roughness );
	CombinerInput lightingInput = ShadingModelStandard::MaterialToCombinerInput( m );
	float3 capturedReflection = 0;
	float captureWeight = 0;
	float3 reflection = 0;
	if ( !underwater && ReflectionEnabled )
	{
		// Use screen-space reflections when planar mode is off or the view has no matching capture.
		// The environment fills any missing sample coverage.
		if ( ReflectionMode != REFLECTION_MODE_PLANAR || !WaterHasPlanarReflection() )
		{
			float4 mirrored = Position4WsToPs( float4( reflect( reflect( -view, m.Normal ), SurfaceNormal ), 0 ) );
			float2 screenUv = mirrored.w > 0.0001 ? mirrored.xy / mirrored.w * float2( 0.5, -0.5 ) + 0.5 : uv;
			float4 screen = DynamicReflections::Sample( screenUv * g_vViewportSize, sqrt( saturate( m.Roughness ) ) );
			captureWeight = saturate( screen.a );
			capturedReflection = screen.rgb * captureWeight;
		}
		else
		{
			float2 reflectUv;
			if ( WaterPlanarReflectionUv( m.WorldPosition, view, m.Normal, reflectUv ) )
			{
				float4 planar = SampleWaterPlanarReflection( reflectUv );
				captureWeight = planar.a;
				capturedReflection = planar.rgb;
			}
		}
		reflection = capturedReflection;
		if ( captureWeight < 1 )
			reflection += SampleWaterEnvironment( m, view, m.Normal, m.Roughness ) * (1 - captureWeight);
	}
	return ForwardOut( WaterShade( m, lightingInput, reflection, capturedReflection, captureWeight, fresnel, transmitted, transmittedFog, transmittedCoverage, underwater ), normals );
#endif
}

