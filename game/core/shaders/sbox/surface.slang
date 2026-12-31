// A surface material: a surface struct implementing ISurface, whose Evaluate fills the properties at a sample. The engine
// builds its passes and supplies vertex processing, lighting and render state; optional hooks it finds on the struct take
// over parts of them (docs/reference/borealis-slang-materials.md). Authors import sbox.surface.v1, which states the
// contract level they wrote against.
module surface;

__exported import sbox.material_textures;

/// What Evaluate fills. The engine initialises it before Evaluate runs: the defaults below, Normal the geometric normal,
/// AlphaTestReference the material's cutoff.
public struct SurfaceOutput
{
	public float3 Albedo = 1;
	public float Metalness = 0;
	public float Roughness = 1;
	public float3 Emission = 0;
	public float3 Normal = float3( 0, 0, 1 );   // world space
	public float AmbientOcclusion = 1;
	public float Opacity = 1;
	public float3 Transmission = 0;
	public float TintMask = 1;

	// Alpha-tested MSAA passes use Coverage for fractional sample coverage. Other passes clip below 0.5.
	public float Coverage = 1;

	// How much the occlusion darkens direct diffuse and specular light, the alpha test's cutoff and edge strength, the
	// scale of the uv the [Opacity] texture is sampled at (for alpha to coverage's mip compensation), and whether lights
	// behind the surface light its Transmission
	public float AmbientOcclusionDirectDiffuse = 0;
	public float AmbientOcclusionDirectSpecular = 1;
	public float AlphaTestReference = 0.5;
	public float AntiAliasedEdgeStrength = 1;
	public float2 OpacityUvScale = 1;
	public bool BackfaceTransmission = false;

	/// Cap screen-space occlusion on thin surfaces such as leaves and grass. Can vary per pixel.
	public bool ThinSurface = false;

	// Factors on the diffuse and specular colours the lighting uses (generic.shader's specular switched off, and the share
	// its self-illumination mask takes off both)
	public float DiffuseScale = 1;
	public float SpecularScale = 1;

	// Drawn as its diffuse colour and emission, unlit
	public bool Unlit = false;

	// Disable specular explicitly to remove grazing-angle Fresnel reflections, which persist even with zero specular colour.
	public bool Specular = true;

	// Off for a surface the depth prepass doesn't hold: screen-space reflections were traced from the surface behind it
	public bool ScreenReflections = true;

	// Blended additively: fog thins it, its alpha by the fog's transmittance, instead of colouring it
	public bool Additive = false;

	public bool Fog = true;

	// A multiplying overlay (static_overlay.shader's blend modes 3 mod2x, 5 multiply, 6 mod then add; 0 for none): fogged
	// as an overlay, then faded by its opacity towards the colour that leaves what's behind it as it is
	public int OverlayMode = 0;

	// Read where the surface's lighting capabilities are on ([Subsurface], [TwoLobeSpecular], [AmbientOcclusionColorBleed],
	// [Transmissive]): the blurred normal subsurface scattering is lit with (zero for Normal), a factor on the curvature it
	// takes from the normal's screen derivatives, and where it scatters; the second specular lobe's share and its roughness
	// as a factor of Roughness; the colour occlusion bleeds; how Transmission falls off. Bent normals, where set, light the
	// indirect terms
	public float3 SssNormal = 0;
	public float SssCurvatureScale = 1;
	public float SssMask = 1;
	public MaterialTexture2D SssFalloff;   // the lookup the scattering is lit through (skin's diffuse falloff)
	public float TwoLobeSpecularRatio = 0;
	public float SecondLobeRoughness = 1;
	public float3 AmbientOcclusionColorBleed = 1;
	public float3 TransmissiveFalloff = 0;
	public bool UseBentNormals = false;
	public float3 BentNormal = float3( 0, 0, 1 );
	public float3 BentDiffuseNormal = float3( 0, 0, 1 );

	/// Blend the base properties of two outputs (albedo, emission, opacity, tint mask, the normal renormalized, roughness,
	/// metalness, occlusion and transmission); everything else is a's.
	public static SurfaceOutput LerpBase( SurfaceOutput a, SurfaceOutput b, float amount )
	{
		SurfaceOutput o = a;
		o.Albedo = lerp( a.Albedo, b.Albedo, amount );
		o.Emission = lerp( a.Emission, b.Emission, amount );
		o.Opacity = lerp( a.Opacity, b.Opacity, amount );
		o.TintMask = lerp( a.TintMask, b.TintMask, amount );
		o.Normal = normalize( lerp( a.Normal, b.Normal, amount ) );
		o.Roughness = lerp( a.Roughness, b.Roughness, amount );
		o.Metalness = lerp( a.Metalness, b.Metalness, amount );
		o.AmbientOcclusion = lerp( a.AmbientOcclusion, b.AmbientOcclusion, amount );
		o.Transmission = lerp( a.Transmission, b.Transmission, amount );
		return o;
	}

	/// What the engine starts Evaluate from: the defaults, the geometric normal and the material's alpha cutoff.
	public static SurfaceOutput For<V>( SurfaceInput<V> i )
	{
		SurfaceOutput o = {};
		o.Normal = i.Normal;
		o.AlphaTestReference = i.AlphaReference;
		return o;
	}

	/// The common inputs (Material.CommonInputs.hlsl's textures), from For( i ): albedo and opacity, tinted by the tint
	/// colour and the vertex tint; the normal map with its tint mask; roughness, metalness, occlusion and transmission.
	public static SurfaceOutput FromCommonInputs<V>( SurfaceInput<V> i, MaterialTexture2D color, MaterialTexture2D normal, MaterialTexture2D rma, float3 tint )
	{
		float4 c = i.Sample( color, i.Uv );
		float4 n = i.Sample( normal, i.Uv );
		float4 r = i.Sample( rma, i.Uv );

		SurfaceOutput o = For( i );
		o.Albedo = c.rgb * tint * i.VertexTint.rgb;
		o.Opacity = c.a;
		o.Metalness = r.g;
		o.Roughness = r.r;
		o.AmbientOcclusion = r.b;
		o.Transmission = r.a;
		o.TintMask = n.a;
		o.Normal = i.NormalFromMap( n.rgb );
		return o;
	}
}

/// common/utils/normal.hlsl's DecodeNormal, for converted shaders.
public float3 DecodeNormal( float3 encoded )
{
	return normalize( 2.0 * encoded - 1.0 );
}

/// common/utils/normal.hlsl's TransformNormal (the tools' y flip, normalized tangents), for converted shaders.
public float3 TransformNormal( float3 tangentNormal, float3 normal, float3 tangentU, float3 tangentV )
{
	tangentNormal.y = -tangentNormal.y;
	return normalize( tangentNormal.x * normalize( tangentU ) + tangentNormal.y * normalize( tangentV ) + tangentNormal.z * normal );
}

/// math_general.fxc's ComputeNormalFromRGTexture: a two-channel normal map's texel as a tangent-space normal.
public float3 ComputeNormalFromRGTexture( float2 texel )
{
	float2 xy = texel * 2.0 - 1.0;
	return float3( xy, sqrt( saturate( 1.0 - dot( xy, xy ) ) ) );
}

/// math_general.fxc's sRGB conversions, for converted shaders.
public float3 SrgbGammaToLinear( float3 c )
{
	float3 linearSegment = c / 12.92;
	float3 expSegment = pow( ( c / 1.055 ) + ( 0.055 / 1.055 ), float3( 2.4, 2.4, 2.4 ) );
	return float3( c.r <= 0.04045 ? linearSegment.r : expSegment.r, c.g <= 0.04045 ? linearSegment.g : expSegment.g, c.b <= 0.04045 ? linearSegment.b : expSegment.b );
}

public float3 SrgbLinearToGamma( float3 c )
{
	float3 linearSegment = c * 12.92;
	float3 expSegment = 1.055 * pow( c, float3( 1.0 / 2.4, 1.0 / 2.4, 1.0 / 2.4 ) ) - 0.055;
	return float3( c.r <= 0.0031308 ? linearSegment.r : expSegment.r, c.g <= 0.0031308 ? linearSegment.g : expSegment.g, c.b <= 0.0031308 ? linearSegment.b : expSegment.b );
}

// Set by the pass's pipeline: off in raster passes (hardware derivatives), on in a visibility-buffer resolve, which
// supplies the uv gradients
[vk::constant_id( 1 )] public const bool kSampleWithGradients = false;

/// A surface's Varyings when it names none.
public struct NoVaryings
{
}

/// What a surface is evaluated at. Raster passes build it from interpolants. Read textures through Sample, SampleGrad and
/// SampleLevel, so divergent light loops can supply gradients.
public struct SurfaceInput<V = NoVaryings>
{
	public float3 Position;          // world
	public float3 Normal;            // world, geometric: turned to the viewer on a back face (the tangents aren't)
	public float3 TangentU;          // world
	public float3 TangentV;          // world
	public float2 Uv;
	public float2 Uv2;               // the second uv set where the vertex layout streams it unconditionally; else zero
	public float4 VertexTint;        // the draw's tint and alpha (an instance's colour and fade), not the mesh's vertex colour
	public float3 Camera;            // the camera's world position
	public float Time;               // the view's time, in seconds
	public float4 ScreenPosition;    // SV_Position
	public float2 ScreenUv;          // ScreenPosition.xy over the viewport: 0..1 across the view, for screen-space textures
	public float3 View;              // world, towards the camera
	public float ViewDistance;       // to the main view's camera, in its shadow views too, so distance fades agree
	public float3 FaceNormal;        // world, the triangle's own (flat), from derivatives
	public float AlphaReference;     // the alpha test's cutoff (the material's), for surfaces that move it
	public float2 UvDdx;             // Uv's screen gradients, taken in uniform control flow
	public float2 UvDdy;
	public bool Gradients;           // no hardware derivatives here (Light's loop): Sample reads Uv with UvDdx and UvDdy

	// The surface's own interpolants (its Varyings), and their screen gradients taken in uniform control flow (zero for
	// integer fields), so they hold inside branches
	public V Varyings;
	public V VaryingsDdx;
	public V VaryingsDdy;

	// Refraction inputs. Unused fields and their depth reads are stripped.
	public bool FrontFace;           // the pixel is on a front face (only two-sided materials draw back faces)
	public float3 PositionFromOrigin;  // world, from the lighting origin (the main view's camera, in its shadow views too): ViewDistance is its length
	public float3 CameraDirection;   // world, the camera's forward
	public bool Orthographic;        // the view's projection is orthographic: view rays are parallel, along CameraDirection
	public float4x4 WorldToProjection;   // world to clip space; a direction (w 0) relative to the camera projects as a point relative to it
	public float3 ScenePosition;     // world: where the view ray through the pixel meets the opaque scene behind it (the depth buffer), as RecoverWorldPosFromProjectedDepthAndRay finds it
	public float2 FrameBufferUvScale;  // ScreenUv to the frame-buffer copy's uv (it may be larger than the view)
	public bool Skybox;              // True in the 3D skybox view, where world reprojection does not apply.
	public float ToneMapScale;       // the view's tone map scalar (g_flToneMapScalarLinear): what the frame's exposure multiplies by
	public float2 ViewportSize;      // the view's size in pixels
	public float2 ViewportOffset;    // where the view starts in its render target, in pixels (ScreenPosition counts from the target's corner)
	public float2 DepthRange;        // the viewport's depth range (min and max), what the depth buffer's values span
	public float NearPlane;          // the view's near and far planes, in world units
	public float FarPlane;
	public float4x4 ProjectionToView;    // clip space to view space (the inverse projection)
	public float3 SunDirection;      // world: the way the sun's light travels (towards the scene)
	public float3 SunColor;          // the sun's colour, black where the view has no sun

	/// A texture at uv. Where there are no hardware derivatives (Light's loop, the GPU-driven resolve) it reads with Uv's
	/// gradients, UvDdx and UvDdy: exact for Uv and an offset of it, a mip off for a scaled one. SampleGrad is exact.
	public float4 Sample( MaterialTexture2D texture, float2 uv )
	{
		return Sample( texture, uv, g_MaterialFiltering );
	}

	/// The same with a sampler of the surface's own (a module global, its state from its [Sampler]).
	public float4 Sample( MaterialTexture2D texture, float2 uv, SamplerState filtering )
	{
		if ( kSampleWithGradients || Gradients ) return texture.SampleGrad( filtering, uv, UvDdx, UvDdy );
		return texture.Sample( filtering, uv );
	}

	/// A cube texture in a direction. Where there are no hardware derivatives it's read at its top mip: read it with
	/// SampleGrad there.
	public float4 Sample( MaterialTextureCube texture, float3 direction )
	{
		return Sample( texture, direction, g_MaterialFiltering );
	}

	public float4 Sample( MaterialTextureCube texture, float3 direction, SamplerState filtering )
	{
		if ( kSampleWithGradients || Gradients ) return texture.SampleLevel( filtering, direction, 0 );
		return texture.Sample( filtering, direction );
	}

	/// With explicit gradients, right everywhere (Light's loop too): a transformed uv's (i.Uv * scale with i.UvDdx * scale
	/// and i.UvDdy * scale), a varying's (i.VaryingsDdx), a cube direction's.
	public float4 SampleGrad( MaterialTexture2D texture, float2 uv, float2 ddx, float2 ddy )
	{
		return texture.SampleGrad( g_MaterialFiltering, uv, ddx, ddy );
	}

	public float4 SampleGrad( MaterialTexture2D texture, float2 uv, float2 ddx, float2 ddy, SamplerState filtering )
	{
		return texture.SampleGrad( filtering, uv, ddx, ddy );
	}

	public float4 SampleGrad( MaterialTextureCube texture, float3 direction, float3 ddx, float3 ddy )
	{
		return texture.SampleGrad( g_MaterialFiltering, direction, ddx, ddy );
	}

	public float4 SampleGrad( MaterialTextureCube texture, float3 direction, float3 ddx, float3 ddy, SamplerState filtering )
	{
		return texture.SampleGrad( filtering, direction, ddx, ddy );
	}

	/// At a mip level (a blurred read: skin's diffuse normal).
	public float4 SampleLevel( MaterialTexture2D texture, float2 uv, float level )
	{
		return texture.SampleLevel( g_MaterialFiltering, uv, level );
	}

	public float4 SampleLevel( MaterialTexture2D texture, float2 uv, float level, SamplerState filtering )
	{
		return texture.SampleLevel( filtering, uv, level );
	}

	public float4 SampleLevel( MaterialTextureCube texture, float3 direction, float level )
	{
		return texture.SampleLevel( g_MaterialFiltering, direction, level );
	}

	public float4 SampleLevel( MaterialTextureCube texture, float3 direction, float level, SamplerState filtering )
	{
		return texture.SampleLevel( filtering, direction, level );
	}

	/// vr_common.fxc's CalculateMipLevel: the mip level a texture is read at, at the mesh's uv (from UvDdx and UvDdy).
	public float MipLevel( MaterialTexture2D texture )
	{
		float2 size = float2( texture.Size() );
		float2 dx = UvDdx * size.x;
		float2 dy = UvDdy * size.y;
		return 0.5 * log2( max( dot( dx, dx ), dot( dy, dy ) ) );
	}

	/// A tangent-space normal to world space.
	public float3 ToWorld( float3 tangentNormal )
	{
		return normalize( tangentNormal.x * TangentU + tangentNormal.y * TangentV + tangentNormal.z * Normal );
	}

	/// A normal map's texel in world space, as common/material.hlsl's Material::From reads it (DecodeNormal, then
	/// TransformNormal's y flip for the tools' tangent convention on normalized tangents).
	public float3 NormalFromMap( float3 texel )
	{
		float3 t = normalize( 2.0 * texel - 1.0 );
		t.y = -t.y;
		return normalize( t.x * normalize( TangentU ) + t.y * normalize( TangentV ) + t.z * Normal );
	}

	/// Decode a hemi-octahedral normal from the red and green channels and transform it to world space.
	public float3 NormalFromHemiOctahedron( float2 texel )
	{
		float2 d = float2( texel.x + texel.y - 1.00392163, texel.x - texel.y );
		float3 t = normalize( float3( d, 1.0 - abs( d.x ) - abs( d.y ) ) );
		t.y = -t.y;
		return normalize( t.x * normalize( TangentU ) + t.y * normalize( TangentV ) + t.z * Normal );
	}
}

/// A surface material. Evaluate is the one required member; the engine finds the optional hooks on the struct by name and
/// checks each against its signature (docs/reference/borealis-slang-materials.md, "Hooks"). Varyings is NoVaryings unless
/// the struct names its own (typealias Varyings = MyVaryings;).
public interface ISurface
{
	associatedtype Varyings;
	void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o );
}

/// What Displace gets: the mesh's vertex in object space, before the engine transforms (and skins) it.
public struct VertexSurfaceInput
{
	public float3 Position;          // object space
	public float3 Normal;            // object space
	public float4 MeshColor;         // the mesh's vertex colour (COLOR0); (0, 0, 0, 1) when it has none
	public float3 ObjectOrigin;      // world
	public float3 Wind;              // world: the view's wind direction times its strength
	public float Time;
}

/// What Vertex gets: the vertex after the engine has moved it to world space (and skinned it). Vertex may move Position and
/// turn Normal and the tangents.
public struct WorldVertexInput
{
	public float3 Position;          // world
	public float3 Normal;            // world
	public float2 Uv;                // the mesh's first uv
	public float3 ObjectOrigin;      // world
	public float3 Camera;            // the camera's world position
	public float3 Wind;              // world: the view's wind direction times its strength
	public float Time;
	public MaterialTexture2D BlueNoise;   // the view's blue noise texture (vr_lighting.fxc's g_tBlueNoise)
	public float3 ObjectPosition;    // object space, the mesh's (before skinning)

	// The tangent frame: in world space after the engine's transform (and skinning), and the mesh's own in object space.
	// Together they carry an object-space direction through skinning (citizen_eye's gaze axes)
	public float3 TangentU;          // world
	public float3 TangentV;          // world
	public float3 ObjectNormal;      // object space, the mesh's
	public float4 ObjectTangent;     // object space, the mesh's: tangent U, and V's sign in w
}

/// One light, as Light and SunLight get it.
public struct LightSample
{
	public float3 Direction;         // towards the light
	public float3 Color;             // the light's colour, with its modulators
	public float Attenuation;        // distance and cone falloff
	public float Visibility;         // shadow: 1 unshadowed
	public bool Sun;                 // the directional light
}

/// One layer of a surface that lights its own layers (ShadeLayers), as it asks the engine to light it.
public struct LightLayer
{
	public float3 Normal;               // world: specular light and the lights' N.L
	public float3 DiffuseNormal;        // world: diffuse light's, with [Subsurface] (the combiner's subsurface normal)
	public float2 Roughness;            // the engine raises it by the geometric normal's curvature
	public float3 SpecularColor;
	public float DiffuseWrap = 0;       // SUBSURFACE_SCATTERING_WRAP: how far diffuse light wraps past the terminator,
	public float DiffuseWrapExponent = 1;   // and its falloff's exponent (0 and 1: the combiner's default)
	public float3 Offset = 0;           // world: lit from this far off the pixel (lifting lighting off a coarse shadow mesh)
	public bool GeometricRoughness = true;   // raise Roughness by the geometric normal's curvature; off for a surface that filters its own
	public bool Direct = true;          // the lights
	public bool Indirect = true;        // lightmaps, probes, the environment and screen-space reflections
}

/// The light a layer receives: diffuse before the surface's diffuse colour, specular with its specular colour.
public struct LayerLight
{
	public float3 Diffuse;
	public float3 IndirectDiffuse;
	public float3 Specular;
	public float3 IndirectSpecular;
	public float DiffuseOcclusion;      // the scene's occlusion of indirect diffuse light (screen-space and baked), not applied
	public float SpecularOcclusion;     // and of indirect specular light along the layer's normal, not applied
}

/// The engine's lighting service for ShadeLayers.
public interface ILayerLighting
{
	/// Light one layer using the surface's lighting capabilities. Derivatives are captured before branching, so Light can
	/// run inside a branch. Each call is a light-loop traversal of its own.
	LayerLight Light( LightLayer layer );

	/// Where the opaque scene is at a pixel of the view (from the depth prepass), in world space: for a surface's own
	/// screen-space occlusion.
	float3 ScenePosition( float2 pixel );
}

/// What BuildVertex gets besides its own vertex input: the vertex and instance, the draw's transform and the view.
public struct VertexStageInput
{
	public uint VertexId;            // SV_VertexID
	public uint InstanceId;          // the instance within the draw (SV_InstanceID): 0 for the first, also in instanced draws
	public uint Instance;            // its transform's slot (TEXCOORD13), kept for surfaces written against it: the instance in
	                                 // the draw is InstanceId
	public float3x4 ObjectToWorld;   // the draw's object transform (its instance's)
	public float3 Camera;            // the camera's world position
	public float3 CameraDirection;   // world, the camera's forward
	public float3 Wind;              // world: the view's wind direction times its strength
	public float Time;               // the view's time, in seconds
}

/// What BuildVertex returns: where the vertex is, and the engine's interpolants the pixel stage builds SurfaceInput from.
/// The engine projects Position itself, so every pass places the vertex the same way.
public struct SurfaceVertex
{
	public float3 Position;                       // world
	public float3 Normal = float3( 0, 0, 1 );     // world: SurfaceInput.Normal, the geometric normal
	public float3 TangentU = float3( 1, 0, 0 );   // world
	public float3 TangentV = float3( 0, 1, 0 );   // world
	public float2 Uv = 0;
	public float2 Uv2 = 0;
	public float4 VertexTint = 1;                 // SurfaceInput.VertexTint

	// With [ClipDistances( n )] on the surface struct, the first n are clip distances: the rasterizer cuts the triangle
	// where one is negative, in every pass (holes, the edge of a heightmap), so no pixel shader discards
	public float4 ClipDistance = 1;
}

/// The engine's lighting at the pixel for an output, as the standard shading model (common/shadingmodel.hlsl) computes it.
public struct SurfaceLight
{
	public float3 Diffuse;              // the lights' diffuse light, before the diffuse colour
	public float3 IndirectDiffuse;      // lightmaps, probes, the ambient
	public float3 Specular;             // the lights' specular light, with the specular colour
	public float3 IndirectSpecular;     // the environment's and screen-space reflections, with the specular colour
	public float3 DiffuseOcclusion;     // of indirect diffuse light: the scene's and the output's, not applied
	public float3 SpecularOcclusion;    // of indirect specular light, not applied
	public float DirectDiffuseOcclusion;    // how far DiffuseOcclusion darkens direct diffuse light (0: not at all)
	public float DirectSpecularOcclusion;   // how far SpecularOcclusion darkens direct specular light
	public float3 DiffuseColor;         // Diffuse colour derived from albedo and metalness.
	public float3 SpecularColor;
	public float2 Roughness;            // the output's, raised by the shading normal's curvature

	/// The standard shading model's sum of these with the output's emission, before fog.
	public float3 Color( SurfaceOutput o )
	{
		float3 diffuse = ( Diffuse * lerp( 1, DiffuseOcclusion, DirectDiffuseOcclusion ) + IndirectDiffuse * DiffuseOcclusion ) * DiffuseColor;
		float3 specular = Specular * lerp( 1, SpecularOcclusion, DirectSpecularOcclusion ) + IndirectSpecular * SpecularOcclusion;
		return diffuse + o.Emission + specular;
	}
}

/// The engine's lighting and view service for Shade: standard lighting, individual layers, reflections, decals and fog.
public interface ISurfaceLighting : ILayerLighting
{
	/// Every light, the environment and the probes on an output, as the standard shading model lights it.
	SurfaceLight LightMaterial( SurfaceOutput o );

	/// The same with a specular colour of the surface's own instead of the one from albedo and metalness (water's 2%).
	SurfaceLight LightMaterialWithSpecular( SurfaceOutput o, float3 specularColor );

	/// Apply the pixel's decals to colour, normal, roughness and emission before lighting.
	SurfaceOutput ApplyDecals( SurfaceOutput o );

	/// Screen-space reflections at the pixel for a roughness: colour, and how much of the reflection they found.
	float4 ScreenReflection( float roughness );
	/// The same at a 0..1 viewport uv of its own (a reflection read along another ray than the pixel's).
	float4 ScreenReflection( float2 uv, float roughness );

	/// The environment (probes, sky) reflected about a normal at a roughness, before any specular colour.
	float3 Environment( float3 normal, float roughness );

	/// Whether the view fogs (g_bFogEnabled), and its distance and volumetric fog over a colour at the pixel.
	bool FogEnabled();
	float3 Fog( float3 color );
	float3 VolumetricFog( float3 color );

	/// The view's transforms: a world position to clip space, a world direction to clip space (relative to the camera),
	/// and directions between world and view space.
	float4 ProjectPosition( float3 position );
	float4 ProjectDirection( float3 direction );
	float3 WorldToView( float3 direction );
	float3 ViewToWorld( float3 direction );

	/// The pixel's 0..1 position in the view's viewport (for screen-space textures the engine binds: a capture).
	float2 ViewportUv();
}
