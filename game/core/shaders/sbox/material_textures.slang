// The texture types a surface's fields are written with: a Texture2D or TextureCube field is a slot in the bindless table,
// so a material record can hold it (docs/reference/borealis-slang-materials.md). sbox.surface exports this module; the
// record and slot helpers are in sbox.material, the advanced import.
module material_textures;

// The engine compiler defines SBOX_SHADER_API for every stage. Provide a fallback for standalone compiles
// (docs/reference/shader-api.md).
#ifndef SBOX_SHADER_API
public static const int SBOX_SHADER_API = 1;
#endif

// Every sampled texture the device has, in the bindless set: t16 in space 4 is set 4, binding 62 with vfx's binding
// shifts, where the engine's Bindless.hlsl reads them (vk::binding isn't used: the shifts override it)
public Texture2D g_MaterialTextures2D[] : register( t16, space4 );

// The same table's cube textures
public TextureCube g_MaterialTexturesCube[] : register( t16, space4 );

// The filtering SurfaceInput.Sample reads material textures with: sbox/samplers.slangh's g_sAniso
public SamplerState g_MaterialFiltering < Filter( ANISOTROPIC ); MaxAniso( 8 ); >;

/// A material texture: its slot in the bindless table. Written Texture2D in a surface struct.
public struct MaterialTexture2D
{
	public uint Slot;

	public Texture2D Get() { return g_MaterialTextures2D[NonUniformResourceIndex( Slot )]; }
	public float4 Sample( SamplerState s, float2 uv ) { return Get().Sample( s, uv ); }
	public float4 SampleBias( SamplerState s, float2 uv, float bias ) { return Get().SampleBias( s, uv, bias ); }
	public float4 SampleLevel( SamplerState s, float2 uv, float lod ) { return Get().SampleLevel( s, uv, lod ); }
	public float4 SampleGrad( SamplerState s, float2 uv, float2 ddx, float2 ddy ) { return Get().SampleGrad( s, uv, ddx, ddy ); }
	public float4 Load( int3 location ) { return Get().Load( location ); }
	public uint2 Size()
	{
		uint width, height;
		Get().GetDimensions( width, height );
		return uint2( width, height );
	}
}

/// A material cube texture: its slot in the bindless table. Written TextureCube in a surface struct. A field nothing
/// set (slot 0 or 1, which hold the table's 2D default) reads black rather than a 2D view as a cube.
public struct MaterialTextureCube
{
	public uint Slot;

	public bool IsSet() { return Slot > 1; }
	public TextureCube Get() { return g_MaterialTexturesCube[NonUniformResourceIndex( Slot )]; }
	public float4 Sample( SamplerState s, float3 direction ) { return IsSet() ? Get().Sample( s, direction ) : 0; }
	public float4 SampleBias( SamplerState s, float3 direction, float bias ) { return IsSet() ? Get().SampleBias( s, direction, bias ) : 0; }
	public float4 SampleLevel( SamplerState s, float3 direction, float lod ) { return IsSet() ? Get().SampleLevel( s, direction, lod ) : 0; }
	public float4 SampleGrad( SamplerState s, float3 direction, float3 ddx, float3 ddy ) { return IsSet() ? Get().SampleGrad( s, direction, ddx, ddy ) : 0; }
	public uint2 Size()
	{
		if ( !IsSet() ) return 1;
		uint width, height;
		Get().GetDimensions( width, height );
		return uint2( width, height );
	}
}
