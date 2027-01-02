// WaterBody supplies refraction and requests a reflection plane, and the view selects and publishes the planar capture.
// Morphed cell spacing filters vertex displacement, while the pixel footprint filters wave normals.
import sbox.surface.v1;
import water.water_surface_shading;

public struct WaterVertex
{
	float3 Position : POSITION;
	float2 Cell : TEXCOORD0;     // within its level, from the level's centre
	float2 Level : TEXCOORD1;    // x: the clipmap level; y: one on the underside mesh (the same surface, winding flipped)
}

public struct WaterVaryings
{
	float2 Point;
	float2 Rest;
	nointerpolation float Underside;
}

[Hide, Features( FeatureSet.None ), DiffuseTwoSided]
public struct Water : ISurface
{
	public typealias VertexInput = WaterVertex;
	public typealias Varyings = WaterVaryings;

	[Group( "Surface" )] float3 SurfaceColor = float3( 0.01, 0.171, 0.262 );
	[Group( "Surface" ), Range( 0, 1 )] float Opacity = 0.5;
	[Group( "Surface" ), Range( 0, 1 ), Source( "g_fRoughness" )] float Roughness = 0.02;

	[Group( "Underside" )] float3 UndersideColor = float3( 0.01, 0.171, 0.262 );
	[Group( "Underside" ), Range( 0, 1 )] float UndersideOpacity = 0;

	[Group( "Refraction" ), Range( 0, 10 )] float RefractionStrength = 1;

	// The fog of the scene seen through the surface, from the mean plane down: it starts at the range's x, is full at its y
	// and follows the curve. A zero range disables it. WaterBody reads the same keys.
	[Group( "Through-Surface Fog" )] float3 WaterFogColor = float3( 0.01, 0.171, 0.262 );
	[Group( "Through-Surface Fog" )] float2 WaterFogDepthRange = float2( 0, 128 );
	[Group( "Through-Surface Fog" ), Range( 0.1, 4 )] float WaterFogDepthCurve = 0.5;

	// Detail normals are linear tangent-space normals. DetailScale is the largest layer's width in inches.
	[Group( "Detail" )] Texture2D DetailNormal;
	[Group( "Detail" ), Range( 1, 4096 )] float DetailScale = 376.988;
	[Group( "Detail" ), Range( 0, 4 )] float DetailStrength = 0.156;

	public SurfaceVertex BuildVertex( VertexInput v, VertexStageInput s, out Varyings varyings )
	{
		SurfaceVertex o = {};
		varyings.Underside = v.Level.y;
		float3 meshNormal = v.Level.y > 0.5 ? -SurfaceNormal : SurfaceNormal;
		o.TangentU = AxisX;
		o.TangentV = cross( meshNormal, AxisX );
		o.Uv = v.Cell;

		if ( ClipmapLevels > 0 )
		{
			int level = (int)v.Level.x;
			float2 camera = WaterClipmapCamera();
			float cell = WaterClipmapCell( level );
			float2 center = WaterClipmapCenter( cell, camera );
			float2 p = center + v.Cell * cell;

			// Merge odd vertices with even neighbours and match the coarser wave footprint to prevent cracks.
			float morph = WaterClipmapMorph( p, camera, cell, level );
			float2 index = round( center / cell ) + v.Cell;
			p -= ( index - 2 * floor( index * 0.5 ) ) * cell * morph;
			float footprint = cell * ( 1 + morph );

			// Collapse excess cells onto the coarser hole boundary or the walls of a finite body.
			float2 lower = -1e30;
			float2 upper = 1e30;
			if ( level < ClipmapLevels - 1 )
			{
				float parentCell = cell * 2;
				float2 parentCenter = WaterClipmapCenter( parentCell, camera );
				float hole = ( ClipmapCells / 4 + 1 ) * parentCell;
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

			o.Position = WaterWorld( float3( p + offset.xy, offset.z ) );
			o.Normal = normalize( SurfaceNormal - AxisX * slope.x - AxisY * slope.y );
			varyings.Point = p + offset.xy;
			varyings.Rest = p;
		}
		else
		{
			o.Position = mul( s.ObjectToWorld, float4( v.Position, 1 ) );
			o.Normal = meshNormal;
			varyings.Point = WaterLocal( o.Position ).xy;
			varyings.Rest = varyings.Point;
		}

		return o;
	}

	/// Smaller detail bands scroll more slowly in world space.
	/// Toksvig: how much slope variance a filtered unit normal texel averaged away
	float Toksvig( float3 texel )
	{
		float len = length( texel * 2 - 1 );
		return max( 1 - len, 0 ) / max( len, 0.001 );
	}

	float2 BumpSlope( SurfaceInput<Varyings> i, float2 point, float2 dx, float2 dy, inout float variance )
	{
		float strength = clamp( DetailStrength, 0, 4 );
		if ( !( strength > 0 ) ) return 0;

		float scale = clamp( DetailScale, 1, 4096 );
		float2 phaseOffset = 0;
		float2 slope = 0;
		float totalWeight = 0;
		float lost = 0;
		[unroll]
		for ( int layer = 0; layer < DetailLayers; layer++ )
		{
			float weight = DetailWeights[layer];
			float2 uv = ( point + phaseOffset ) / scale;
			float2 travel = DetailDirections[layer] * DetailTime / sqrt( scale );
			float3 firstTexel = DetailNormal.SampleGrad( WaterDetailFiltering, uv + travel, dx / scale, dy / scale ).rgb;
			float2 first = firstTexel.rg - 0.5;

			// Limit warp to avoid folding the texture. Offset the phases so the samples differ even at time
			// zero.
			float2 warp = first * ( DetailWarp * 0.1 * weight );
			float3 secondTexel = DetailNormal.SampleGrad( WaterDetailFiltering, uv - travel + float2( 0.37, 0.61 ) + warp, dx / scale, dy / scale ).rgb;
			float2 second = secondTexel.rg - 0.5;
			slope += ( first + second ) * weight;
			lost += ( Toksvig( firstTexel ) + Toksvig( secondTexel ) ) * weight * weight;
			phaseOffset += warp * scale * weight * DetailPhaseScale;
			totalWeight += weight;
			scale *= DetailPhaseScale;
		}

		// The texel's slope is half its normal's xy
		float factor = strength * 0.3 / max( totalWeight, 0.001 );
		variance += lost * factor * factor * 0.25;
		return slope * factor;
	}

	/// The wave normal, and the roughness widened by the wave and detail slopes too small for the pixel to resolve
	float3 WaveNormal( SurfaceInput<Varyings> i, out float roughness )
	{
		float3 waveOffset;
		float2 gradient;
		float3 jacobian;
		float footprint = length( abs( i.VaryingsDdx.Rest ) + abs( i.VaryingsDdy.Rest ) );
		WaterWaves( i.Varyings.Rest, footprint, WaterPixelFade, waveOffset, gradient, jacobian );
		float variance = WaterWaveSlopeVariance( footprint, WaterPixelFade );
		gradient += BumpSlope( i, i.Varyings.Point, i.VaryingsDdx.Point, i.VaryingsDdy.Point, variance );
		float alpha = max( 0.001, Roughness );
		alpha *= alpha;
		roughness = saturate( sqrt( sqrt( alpha * alpha + variance ) ) );
		float3 normal = normalize( SurfaceNormal - AxisX * gradient.x - AxisY * gradient.y );

		// And where the normal curves fast across pixels, as the standard model's AdjustRoughnessByGeometricNormal
		float3 dx = ddx( normal );
		float3 dy = ddy( normal );
		roughness = max( roughness, pow( saturate( max( dot( dx, dx ), dot( dy, dy ) ) ), 0.333 ) );
		return normal;
	}

	/// The alpha-tested depth pass uses opacity for sample coverage.
	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		float3 normal = WaveNormal( i, o.Roughness );
		o.Normal = i.Varyings.Underside > 0.5 ? -normal : normal;
	}

	public float4 Shade<L : ISurfaceLighting>( SurfaceInput<Varyings> i, L lighting, inout SurfaceOutput o )
	{
		bool underwater = i.Varyings.Underside > 0.5;
		float3 normal = WaveNormal( i, o.Roughness );
		o.Normal = underwater ? -normal : normal;
		float4 overlay = SampleWaterOverlays( i.Varyings.Point, normal, o.Roughness );

		float3 position = i.Position;
		float3 view = WaterSurfaceToEye( i, position );
		float2 distortion = lighting.WorldToView( normal - SurfaceNormal ).xy * float2( 0.1, -0.1 );
		float2 uv = lighting.ViewportUv();

		float4 undersideReflection = 0;
		if ( underwater && ReflectionEnabled ) undersideReflection = WaterScreenReflection( lighting, view, o.Normal, o.Roughness );
		float reflectance = ReflectionEnabled ? WaterReflectance( saturate( dot( o.Normal, view ) ), o.Roughness, underwater ) : 0;
		float reflectedCoverage = reflectance * ( underwater ? saturate( undersideReflection.a ) : 1 );
		float transmission = HasRefractionTexture ? 1 - saturate( underwater ? UndersideOpacity : Opacity ) : 0;
		float3 refraction = 0;
		float fogAmount = 0;
		if ( HasRefractionTexture )
		{
			// Distortion must not pull in something in front of the water: there the undistorted pixel is the scene behind.
			float2 refractUv = clamp( uv + distortion * RefractionStrength * ( underwater ? 2.0 : 0.25 ), 0.001, 0.999 );
			float surfaceDepth = dot( position - i.Camera, i.CameraDirection );
			float sceneDepth;
			float3 sceneWorld;
			bool sceneHit = WaterRefractionScene( i, lighting, refractUv, sceneDepth, sceneWorld );
			if ( sceneHit && sceneDepth < surfaceDepth - ( 1 + 0.005 * surfaceDepth ) )
			{
				refractUv = uv;
				sceneHit = WaterRefractionScene( i, lighting, refractUv, sceneDepth, sceneWorld );
			}

			refraction = RefractionTexture.SampleLevel( WaterBilinearClamp, RefractionViewport.xy + refractUv * RefractionViewport.zw, 0 ).rgb;
			if ( !underwater ) fogAmount = WaterRefractionFog( sceneHit, sceneWorld, WaterFogDepthRange, WaterFogDepthCurve );
		}

		float3 coveredColor = ( underwater ? UndersideColor : SurfaceColor ) * ( 1 - transmission ) * ( 1 - overlay.a ) + overlay.rgb;
		transmission *= 1 - overlay.a;
		// The material's fog mixes into the copy, caustics included, and is lit by nothing: only the scene part carries the
		// copy's own scene fog.
		float transmittedCoverage = transmission * ( 1 - reflectedCoverage );
		float3 transmittedFog = WaterFogColor * fogAmount * transmittedCoverage;
		transmittedCoverage *= 1 - fogAmount;
		float3 transmitted = refraction * transmittedCoverage;

		SurfaceOutput lit = o;
		lit.Albedo = coveredColor * ( 1 - reflectedCoverage );
		lit.Metalness = 0;
		lit.AmbientOcclusion = 1;
		lit = lighting.ApplyDecals( lit );
		lit.Roughness = max( 0.001, lit.Roughness );
		SurfaceLight light = lighting.LightMaterialWithSpecular( lit, float3( 0.02037, 0.02037, 0.02037 ) );

		// The reflection: the planar capture, else screen-space reflections, with the environment where they found nothing
		float3 capturedReflection = 0;
		float captureWeight = 0;
		float3 reflection = 0;
		if ( ReflectionEnabled )
		{
			if ( underwater || ReflectionMode != ReflectionModePlanar || !WaterHasPlanarReflection() )
			{
				float4 screen = underwater ? undersideReflection : WaterScreenReflection( lighting, view, lit.Normal, lit.Roughness );
				captureWeight = saturate( screen.a );
				capturedReflection = screen.rgb * captureWeight;
			}
			else
			{
				float2 reflectUv;
				if ( WaterPlanarReflectionUv( lighting, position, view, lit.Normal, reflectUv ) )
				{
					float4 planar = SampleWaterPlanarReflection( lighting, i.Camera, reflectUv );
					captureWeight = planar.a;
					capturedReflection = planar.rgb;
				}
			}

			reflection = capturedReflection;
			if ( !underwater && captureWeight < 1 ) reflection += SampleWaterEnvironment( lighting, view, lit.Normal, lit.Roughness ) * ( 1 - captureWeight );
		}

		// Next frame's screen-space reflections trace the mean plane, so the waves can't desync them (WaterScreenReflection)
		o.Normal = underwater ? -SurfaceNormal : SurfaceNormal;
		o.Roughness = max( 0.001, Roughness );

		float3 diffuse = ( light.Diffuse * lerp( 1, light.DiffuseOcclusion, light.DirectDiffuseOcclusion ) + light.IndirectDiffuse * light.DiffuseOcclusion ) * light.DiffuseColor;
		float3 directSpecular = underwater ? 0 : light.Specular * lerp( 1, light.SpecularOcclusion, light.DirectSpecularOcclusion );
		float3 selectedFactor = reflectance * light.SpecularOcclusion;

		// Emissive decals stay visible without scene lights
		float3 indirectSpecular = reflection * selectedFactor;
		float3 color = diffuse + directSpecular + indirectSpecular + transmitted + transmittedFog + lit.Emission;
		if ( !lighting.FogEnabled() ) return float4( color, 1 );

		// Analytic fog is affine (A*C+B). Exclude captured radiance and coverage that already contain fog.
		float3 reflectedCapture = capturedReflection * selectedFactor;
		float3 reflectedCoverageColor = captureWeight * selectedFactor;
		// The scene copy is the main view's own, so it holds the scene's fog and volumetric fog all the way down
		float3 remote = transmitted + reflectedCapture;
		float3 remoteCoverage = transmittedCoverage + reflectedCoverageColor;
		float3 foggedRemote = ( RefractionHasSceneFog ? transmitted : 0 ) + reflectedCapture;
		float3 foggedCoverage = ( RefractionHasSceneFog ? transmittedCoverage : 0 ) + reflectedCoverageColor;
		float3 scatter = lighting.Fog( 0 );
		float3 fogTransmission = lighting.Fog( 1 ) - scatter;
		float3 foggedColor = fogTransmission * ( color - foggedRemote ) + scatter * ( 1 - foggedCoverage ) + foggedRemote;

		// Both captures already contain volumetric fog, whatever their analytic override, except planar reflection views
		bool planar = !underwater && ReflectionMode == ReflectionModePlanar && WaterHasPlanarReflection();
		float3 volumeRemote = foggedRemote + fogTransmission * ( remote - foggedRemote ) - ( planar ? reflectedCapture : 0 );
		float3 volumeCoverage = foggedCoverage + fogTransmission * ( remoteCoverage - foggedCoverage ) - ( planar ? reflectedCoverageColor : 0 );
		float3 volumeScatter = lighting.VolumetricFog( 0 );
		float3 volumeLocal = lighting.VolumetricFog( foggedColor - volumeRemote );
		return float4( volumeLocal + volumeRemote - volumeScatter * volumeCoverage, 1 );
	}
}
