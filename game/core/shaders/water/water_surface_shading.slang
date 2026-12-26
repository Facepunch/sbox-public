import sbox.surface.v1;
// The bindless table by slot, for the slots the engine writes to the surface's own buffers
import sbox.material;

[Attribute( "Origin" )] float3 Origin;
[Attribute( "AxisX" )] float3 AxisX = float3( 1, 0, 0 );
[Attribute( "AxisY" )] float3 AxisY = float3( 0, 1, 0 );
[Attribute( "SurfaceNormal" )] float3 SurfaceNormal = float3( 0, 0, 1 );
[Attribute( "HalfSize" )] float2 HalfSize = float2( 1024, 1024 );
[Attribute( "WaterOcean" )] bool WaterOcean = false;
[Attribute( "GridCamera" )] float3 GridCamera;
[Attribute( "ClipmapLevels" )] int ClipmapLevels = 0;
[Attribute( "ClipmapCells" )] int ClipmapCells = 64;
[Attribute( "ClipmapBaseCell" )] float ClipmapBaseCell = 4;

// The waves, shared with water.shader (they read the plane above)
#include "sbox/water/waves.slangh"

// Expose the wave filter to importers, which cannot see the macro.
static const float2 WaterPixelFade = WATER_PIXEL_FADE;

[Attribute( "HasRefractionTexture" )] bool HasRefractionTexture = false;
[Attribute( "HasPlanarReflection" )] bool HasPlanarReflection = false;
[Attribute( "ReflectionEnabled" )] bool ReflectionEnabled = true;
[Attribute( "RefractionTexture" )] Texture2D RefractionTexture;
// The scene's depth before the water drew: single-sample, viewport-sized, reverse-Z (zero is sky).
[Attribute( "RefractionDepthTextureWater" )] Texture2D RefractionDepthTexture;
[Attribute( "RefractionViewport" )] float4 RefractionViewport = float4( 0, 0, 1, 1 );
[Attribute( "RefractionHasSceneFog" )] bool RefractionHasSceneFog = true;
[Attribute( "PlanarReflectionTexture" )] Texture2D PlanarReflectionTexture;
[Attribute( "PlanarReflectionDepthTexture" )] Texture2D PlanarReflectionDepthTexture;
[Attribute( "PlanarReflectionPlane" )] float4 PlanarReflectionPlane;
[Attribute( "PlanarReflectionProjectionToView" )] float4x4 PlanarReflectionProjectionToView;
[Attribute( "PlanarReflectionDepthUvScaleBias" )] float4 PlanarReflectionDepthUvScaleBias = float4( -1, 1, 1, 0 );
[Attribute( "PlanarReflectionViewport" )] float4 PlanarReflectionViewport = float4( 0, 0, 1, 1 );
[Attribute( "PlanarReflectionDepthRange" )] float2 PlanarReflectionDepthRange = float2( 0, 1 );
[Attribute( "ReflectionWaterHalfSize" )] float2 ReflectionWaterHalfSize;
[Attribute( "ReflectionWaterInfinite" )] bool ReflectionWaterInfinite = false;

// Matches WaterBody.ReflectionMode
static const int ReflectionModePlanar = 1;
static const int ReflectionModeScreenSpace = 2;
[Attribute( "ReflectionMode" )] int ReflectionMode = 2;

[Attribute( "HasEnvironment" )] bool HasEnvironment = false;
[Attribute( "EnvironmentTextureIndex" )] int EnvironmentTextureIndex;
[Attribute( "EnvironmentTextureFormat" )] int EnvironmentTextureFormat = 0;
[Attribute( "EnvironmentTint" )] float3 EnvironmentTint = float3( 1, 1, 1 );
[Attribute( "EnvironmentAxisX" )] float3 EnvironmentAxisX = float3( 1, 0, 0 );
[Attribute( "EnvironmentAxisY" )] float3 EnvironmentAxisY = float3( 0, 1, 0 );
[Attribute( "EnvironmentAxisZ" )] float3 EnvironmentAxisZ = float3( 0, 0, 1 );

// Matches sky.shader's F_TEXTURE_FORMAT2; custom cubemaps stay linear HDR
static const int WaterSkyRgb = 1;
static const int WaterSkyYcocg = 2;
static const int WaterSkyRgbm = 4;
static const int WaterSkyRgbmu = 5;

// The overlays projected onto the surface (WaterOverlay.Data)
struct WaterOverlayData
{
	float4 U;
	float4 V;
	float4 Tint;
	float4 Settings;    // texture slot, roughness, normal distortion in inches, transmission
};

[Attribute( "WaterOverlays" )] StructuredBuffer<WaterOverlayData> WaterOverlays;
[Attribute( "WaterOverlayCount" )] int WaterOverlayCount = 0;

// The detail normals' clock (the body's own, keeping the phase when the speed changes)
[Attribute( "DetailTime" )] float DetailTime = 0;

[Engine( EngineResource.BrdfLookup )] Texture2D WaterBrdfLookup;

[Sampler( Filter.Bilinear, Address.Clamp )] SamplerState WaterBilinearClamp;
[Sampler( Filter.Trilinear, Address.Clamp )] SamplerState WaterTrilinearClamp;
[Sampler( Filter.Anisotropic, Address.Wrap, 8 )] SamplerState WaterDetailFiltering;
[Sampler( Filter.Anisotropic, Address.Clamp, 8 )] SamplerState WaterOverlayFiltering;

// Layer weights and directions are fixed. The material controls scale, speed and strength.
static const float DetailWarp = 0.35;
static const float DetailPhaseScale = 0.4;
static const float3 DetailWeights = { 0.6, 0.35, 0.15 };
static const int DetailLayers = 3;
static const float2 DetailDirections[3] = { float2( 1, 0 ), float2( -0.5, 0.8660254 ), float2( -0.5, -0.8660254 ) };

// Snap each clipmap level to twice its cell size so alternate vertices align with the coarser grid.
float2 WaterClipmapCamera() { return WaterLocal( GridCamera ).xy; }
float WaterClipmapCell( int level ) { return ClipmapBaseCell * exp2( level ); }

float2 WaterClipmapCenter( float cell, float2 camera )
{
	float snap = cell * 2;
	return round( camera / snap ) * snap;
}

// Each inner level morphs across its outer eighth, measured from the camera. The outermost level never morphs.
float WaterClipmapMorph( float2 point, float2 camera, float cell, int level )
{
	if ( level >= ClipmapLevels - 1 ) return 0;
	float2 distance = abs( point - camera ) / cell;
	float range = ClipmapCells / 8.0;
	return saturate( ( max( distance.x, distance.y ) - ( ClipmapCells * 0.5 - range ) ) / range );
}

// The mesh spacing wave filtering assumes at a point, matching the vertex stage's morphed footprint.
float WaterGridFootprintAtPoint( float2 point )
{
	if ( ClipmapLevels <= 0 ) return 0;
	float2 camera = WaterClipmapCamera();
	float2 offset = abs( point - camera );
	float reach = max( offset.x, offset.y ) / ( ClipmapCells * 0.5 * ClipmapBaseCell );
	int level = clamp( (int)ceil( log2( max( reach, 0.000001 ) ) ), 0, max( ClipmapLevels - 1, 0 ) );
	float cell = WaterClipmapCell( level );
	return cell * ( 1 + WaterClipmapMorph( point, camera, cell, level ) );
}

/// Exact dielectric Fresnel, with the critical angle and total internal reflection from below.
/// Directional reflectance at a roughness, water's Fresnel over the lobe: what the reflection takes and transmission doesn't
float WaterReflectance( float cosine, float roughness, bool underwater )
{
	uint width, height;
	WaterBrdfLookup.GetDimensions( width, height );
	float2 terms = WaterBrdfLookup.SampleLevel( WaterTrilinearClamp, float2( max( cosine, 1.5 / width ), roughness ), 0 ).rg;
	terms *= terms;
	float schlick = 0.02037 + 0.97963 * pow( 1 - cosine, 5 );
	return saturate( ( 0.02037 * terms.x + terms.y ) * WaterFresnel( cosine, underwater ) / max( schlick, 0.0001 ) );
}

float WaterFresnel( float cosine, bool underwater )
{
	float eta = underwater ? 1.333 : 1 / 1.333;
	float sinTransmitted2 = eta * eta * ( 1 - cosine * cosine );
	if ( sinTransmitted2 >= 1 ) return 1;
	float transmitted = sqrt( 1 - sinTransmitted2 );
	float rs = ( eta * cosine - transmitted ) / max( eta * cosine + transmitted, 0.0001 );
	float rp = ( eta * transmitted - cosine ) / max( eta * transmitted + cosine, 0.0001 );
	return saturate( ( rs * rs + rp * rp ) * 0.5 );
}

/// Towards the eye along the active projection (parallel in an orthographic one).
float3 WaterSurfaceToEye<V>( SurfaceInput<V> i, float3 position )
{
	return i.Orthographic ? -normalize( i.CameraDirection ) : normalize( i.Camera - position );
}

/// The opaque scene the refraction texture holds at a viewport uv: its depth along the view axis and world position.
/// False on sky, where the depth buffer is empty.
bool WaterRefractionScene<V, L : ISurfaceLighting>( SurfaceInput<V> i, L lighting, float2 uv, out float viewDepth, out float3 world )
{
	viewDepth = 1e30;
	world = 0;
	uint width, height;
	RefractionDepthTexture.GetDimensions( width, height );
	int2 pixel = clamp( int2( ( RefractionViewport.xy + uv * RefractionViewport.zw ) * float2( width, height ) ), int2( 0, 0 ), int2( width - 1, height - 1 ) );
	float depth = saturate( ( RefractionDepthTexture.Load( int3( pixel, 0 ) ).r - i.DepthRange.x ) / ( i.DepthRange.y - i.DepthRange.x ) );
	if ( depth <= 0 ) return false;

	// At the texel centre, so silhouettes don't get a false depth slope
	float2 texelUv = ( ( float2( pixel ) + 0.5 ) / float2( width, height ) - RefractionViewport.xy ) / RefractionViewport.zw;
	float4 point = mul( i.ProjectionToView, float4( texelUv.x * 2 - 1, 1 - texelUv.y * 2, depth, 1 ) );
	if ( point.w <= 0.000001 ) return false;

	float3 viewPoint = point.xyz / point.w;
	viewDepth = -viewPoint.z;
	world = i.Camera + lighting.ViewToWorld( viewPoint );
	return true;
}

/// The material's through-surface fog at a scene point: the native height gradient measured down from
/// the mean plane along world Z. A zero range disables it, and sky is the deepest water there is.
float WaterRefractionFog( bool hit, float3 world, float2 range, float curve )
{
	float end = range.y;
	if ( !( end > 0 ) ) return 0;

	float start = clamp( range.x, 0, end );
	float depth = hit ? Origin.z - world.z : 1e30;
	float gradient = end > start ? saturate( ( depth - start ) / ( end - start ) ) : ( depth >= end ? 1 : 0 );
	return pow( gradient, clamp( curve, 0.1, 4 ) );
}

/// The planar capture must match the body's water plane.
bool WaterHasPlanarReflection()
{
	return HasPlanarReflection && dot( PlanarReflectionPlane.xyz, SurfaceNormal ) > 0.9999 && abs( dot( Origin, PlanarReflectionPlane.xyz ) - PlanarReflectionPlane.w ) <= 1;
}

/// Reconstruct capture view space using its inverse reverse-Z projection. Sky and out-of-bounds samples have no
/// position.
bool WaterPlanarViewPosition( float2 colorUv, out float3 position )
{
	position = 0;
	if ( any( colorUv < 0 ) || any( colorUv > 1 ) ) return false;

	float2 depthUv = colorUv * PlanarReflectionDepthUvScaleBias.xy + PlanarReflectionDepthUvScaleBias.zw;
	float2 viewportUv = ( depthUv - PlanarReflectionViewport.xy ) / PlanarReflectionViewport.zw;
	if ( any( viewportUv < 0 ) || any( viewportUv > 1 ) ) return false;

	uint width, height;
	PlanarReflectionDepthTexture.GetDimensions( width, height );
	int2 pixel = clamp( int2( depthUv * float2( width, height ) ), int2( 0, 0 ), int2( width - 1, height - 1 ) );
	float depth = saturate( ( PlanarReflectionDepthTexture.Load( int3( pixel, 0 ) ).r - PlanarReflectionDepthRange.x ) / ( PlanarReflectionDepthRange.y - PlanarReflectionDepthRange.x ) );
	if ( depth <= 0 ) return false;

	// At the texel centre, so silhouettes don't get a false depth slope
	float2 sampleUv = ( float2( pixel ) + 0.5 ) / float2( width, height );
	sampleUv = ( sampleUv - PlanarReflectionViewport.xy ) / PlanarReflectionViewport.zw;
	float4 point = mul( float4( sampleUv * float2( 2, -2 ) + float2( -1, 1 ), depth, 1 ), PlanarReflectionProjectionToView );
	if ( point.w <= 0.000001 ) return false;
	position = point.xyz / point.w;
	return true;
}

/// How much of the reflected path lies beyond the surface at a capture uv: zero at contact, one at infinity.
float WaterPlanarDistortionWeight( float2 colorUv, float surfaceDepth )
{
	float3 point;
	if ( !WaterPlanarViewPosition( colorUv, point ) ) return 1;
	return saturate( 1 - surfaceDepth / max( -point.z, 0.0001 ) );
}

/// Reflect the wave ray through the mean plane to match the mirrored camera. Capture depth anchors nearby
/// reflections to the surface.
bool WaterPlanarReflectionUv<L : ISurfaceLighting>( L lighting, float3 position, float3 view, float3 normal, out float2 uv )
{
	float3 reflected = reflect( -view, normal );
	float3 captureDirection = reflect( reflected, SurfaceNormal );
	float4 projected = lighting.ProjectDirection( captureDirection );
	uv = 0;

	// Use the fallback when a steep wave reflects the ray behind the capture.
	if ( projected.w <= 0.0001 ) return false;

	uv = projected.xy / projected.w * float2( 0.5, -0.5 ) + 0.5;
	if ( HasPlanarReflection )
	{
		float3 mirroredPosition = position - 2 * dot( position - Origin, SurfaceNormal ) * SurfaceNormal;
		float4 surface = lighting.ProjectPosition( mirroredPosition );
		if ( surface.w > 0.0001 )
		{
			float2 baseUv = surface.xy / surface.w * float2( 0.5, -0.5 ) + 0.5;
			float weight = WaterPlanarDistortionWeight( baseUv, surface.w );
			float2 candidateUv = lerp( baseUv, uv, weight );

			// Use the nearer depth at silhouettes so a sky sample cannot restore full distortion.
			weight = min( weight, WaterPlanarDistortionWeight( candidateUv, surface.w ) );
			uv = lerp( baseUv, uv, weight );
		}
	}

	return true;
}

/// Screen-space reflections trace the mean plane (Shade keeps its normal), which makes them a mirror view of the screen:
/// the wave ray reads it where the camera looks along that ray reflected through the plane.
float2 WaterMirrorUv<L : ISurfaceLighting>( L lighting, float3 ray, float2 fallback )
{
	float4 projected = lighting.ProjectDirection( reflect( ray, SurfaceNormal ) );
	return projected.w > 0.0001 ? projected.xy / projected.w * float2( 0.5, -0.5 ) + 0.5 : fallback;
}

/// The lobe spreads the ray by about two alpha in the plane of incidence, which a grazing view stretches into streaks down the
/// screen far longer than any mip: tent-weighted taps along it, the mip covering the narrow axis.
float4 WaterScreenReflection<L : ISurfaceLighting>( L lighting, float3 view, float3 normal, float roughness )
{
	float3 ray = reflect( -view, normal );
	float2 uv = WaterMirrorUv( lighting, ray, lighting.ViewportUv() );
	float3 tilt = SurfaceNormal - ray * dot( SurfaceNormal, ray );
	tilt *= 2 * roughness * roughness * rsqrt( max( dot( tilt, tilt ), 1e-8 ) );
	float2 axis = WaterMirrorUv( lighting, normalize( ray + tilt ), uv ) - uv;
	float4 sum = 0;
	[unroll]
	for ( int tap = -2; tap <= 2; tap++ )
	{
		float4 screen = lighting.ScreenReflection( saturate( uv + axis * ( tap * 0.5 ) ), roughness );
		sum += float4( screen.rgb * screen.a, screen.a ) * ( 3 - abs( tap ) );
	}
	return float4( sum.rgb / max( sum.a, 1e-4 ), sum.a / 9 );
}

/// Whether what the capture saw at a uv is above the water there (submerged hits fade out by half an inch).
float WaterPlanarVisibility<L : ISurfaceLighting>( L lighting, float3 camera, float2 uv )
{
	float3 point;
	if ( !HasPlanarReflection || !WaterPlanarViewPosition( uv, point ) ) return 1;

	float3 mirrored = camera + lighting.ViewToWorld( point * float3( -1, 1, 1 ) );
	float3 world = mirrored - 2 * dot( mirrored - Origin, SurfaceNormal ) * SurfaceNormal;
	float3 local = WaterLocal( world );
	if ( !ReflectionWaterInfinite && any( abs( local.xy ) > ReflectionWaterHalfSize ) ) return 1;

	// Most hits lie outside the wave envelope and need no wave solve
	if ( local.z >= WaveHeight - 0.125 ) return 1;
	if ( local.z <= -WaveHeight - 0.5 ) return 0;
	float height = WaveHeight > 0 ? WaterHeightLowerBound( local.xy, WaterGridFootprintAtPoint( local.xy ) ) : 0;
	return smoothstep( -0.5, -0.125, local.z - height );
}

/// Premultiplied filtering keeps submerged colours from bleeding across silhouettes. Alpha carries valid
/// coverage for the environment blend.
float4 SampleWaterPlanarReflection<L : ISurfaceLighting>( L lighting, float3 camera, float2 uv )
{
	uint width, height, levels;
	PlanarReflectionTexture.GetDimensions( 0, width, height, levels );
	float2 halfTexel = 0.5 / float2( width, height );
	uv = clamp( uv, halfTexel, 1 - halfTexel );
	float2 texel = uv * float2( width, height ) - 0.5;
	int2 basePixel = int2( floor( texel ) );
	float2 fraction = frac( texel );
	float4 result = 0;
	[unroll]
	for ( int y = 0; y < 2; y++ )
	{
		[unroll]
		for ( int x = 0; x < 2; x++ )
		{
			int2 pixel = clamp( basePixel + int2( x, y ), int2( 0, 0 ), int2( width - 1, height - 1 ) );
			float4 color = PlanarReflectionTexture.Load( int3( pixel, 0 ) );
			float weight = ( x == 0 ? 1 - fraction.x : fraction.x ) * ( y == 0 ? 1 - fraction.y : fraction.y );
			float2 sampleUv = ( float2( pixel ) + 0.5 ) / float2( width, height );
			float coverage = step( 0.5, color.a ) * WaterPlanarVisibility( lighting, camera, sampleUv );
			result += float4( color.rgb * coverage, coverage ) * weight;
		}
	}

	return result;
}

/// The reflected environment: the scene's probes, or the body's own sky cubemap (rotated, its encoding decoded, tinted).
float3 SampleWaterEnvironment<L : ISurfaceLighting>( L lighting, float3 view, float3 normal, float roughness )
{
	if ( !HasEnvironment ) return lighting.Environment( normal, roughness );

	float3 ray = reflect( -view, normal );
	float3 direction = float3( dot( ray, EnvironmentAxisX ), dot( ray, EnvironmentAxisY ), dot( ray, EnvironmentAxisZ ) );
	uint width, height, levels;
	BindlessTextureCube( uint( EnvironmentTextureIndex ) ).GetDimensions( 0, width, height, levels );

	// The engine's GGX-prefiltered mip selection
	float mip = sqrt( saturate( roughness ) ) * levels;
	bool srgb = EnvironmentTextureFormat >= WaterSkyRgb && EnvironmentTextureFormat <= WaterSkyRgbmu;
	float4 texel = BindlessTextureCube( uint( EnvironmentTextureIndex + ( srgb ? 1 : 0 ) ) ).SampleLevel( WaterTrilinearClamp, direction, mip );
	float3 color = texel.rgb;
	if ( EnvironmentTextureFormat == WaterSkyYcocg )
	{
		float scale = texel.b * ( 255.0 / 8.0 ) + 1;
		float co = ( texel.r - 0.5 * 256.0 / 255.0 ) / scale;
		float cg = ( texel.g - 0.5 * 256.0 / 255.0 ) / scale;
		color = SrgbGammaToLinear( float3( texel.a + co - cg, texel.a + cg, texel.a - co - cg ) );
	}
	else if ( EnvironmentTextureFormat == WaterSkyRgbm || EnvironmentTextureFormat == WaterSkyRgbmu )
	{
		float3 linear = texel.rgb * 6.0 * texel.a;
		color = linear * linear;
	}

	return max( color * EnvironmentTint, 0 );
}

/// Accumulate premultiplied overlays in authored order. Each warped UV needs its own raster derivatives.
float4 SampleWaterOverlays( float2 point, float3 normal, inout float roughness )
{
	float4 result = 0;
	float2 normalOffset = float2( dot( normal, AxisX ), dot( normal, AxisY ) );
	for ( int index = 0; index < WaterOverlayCount; index++ )
	{
		WaterOverlayData overlay = WaterOverlays[index];
		float2 uv = float2( dot( overlay.U.xy, point ) + overlay.U.z, dot( overlay.V.xy, point ) + overlay.V.z );
		float2 offset = normalOffset * overlay.Settings.z;
		float2 warped = uv + float2( dot( overlay.U.xy, offset ), dot( overlay.V.xy, offset ) );

		// Derivatives before the divergent footprint rejection
		float2 dx = ddx( warped );
		float2 dy = ddy( warped );
		if ( any( uv < 0 ) || any( uv > 1 ) || any( warped < 0 ) || any( warped > 1 ) ) continue;

		float4 texel = BindlessTexture2D( uint( (int)overlay.Settings.x + 1 ) ).SampleGrad( WaterOverlayFiltering, warped, dx, dy );
		float coverage = saturate( texel.a * overlay.Tint.a );
		float opacity = coverage * ( 1 - overlay.Settings.w );
		result.rgb = lerp( result.rgb, texel.rgb * overlay.Tint.rgb, opacity );
		result.a = opacity + result.a * ( 1 - opacity );
		roughness = lerp( roughness, overlay.Settings.y, coverage );
	}

	return result;
}
