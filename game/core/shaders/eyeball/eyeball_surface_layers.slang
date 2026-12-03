import sbox.surface.v1;

// Eye occlusion clamps at the projection edges.
[Sampler( Filter.Anisotropic, Address.Clamp, 8 )] SamplerState g_EyeballAnisoClamp;

[Attribute( "EyeOcclusionViewProj" )] float4x4 g_matEyeballOcclusionWorldToTexture;

struct EyeballLayers
{
	SurfaceOutput Surface;
	float3 IrisNormal;
	float2 IrisRoughness;
	float IrisReflectance;
	float IrisMask;
	float Occlusion;
}
