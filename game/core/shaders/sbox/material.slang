// The advanced import: the material record a draw reads and the bindless table by slot, for raw modules and for surfaces
// that read slots the engine writes to buffers of their own (docs/reference/borealis-slang-materials.md). A surface
// imports sbox.surface.v1, which doesn't export this.
module material;

__exported import sbox.material_textures;

// The bindless samplers (s15 in space 4), as Bindless.hlsl declares them: for slots the engine hands a surface in its own
// buffers (terrain's layers, a custom environment cubemap)
SamplerState g_MaterialSamplers[2048] : register( s15, space4 );

// The default GPU-driven bucket can contain many materials, so the vertex stage passes a flat record offset to the pixel
// stage.
// Buckets split by material can use a uniform per-draw offset for scalar loads.
ByteAddressBuffer g_SurfaceMaterials;
struct SurfaceDraw_t { uint MaterialOffset; };
[[vk::push_constant]] ConstantBuffer<SurfaceDraw_t> g_SurfaceDraw;

[vk::constant_id( 2 )] public const bool kMaterialOffsetPerPixel = true;

/// The draw's material record offset, for the vertex stage to read records with and pass on.
public uint DrawMaterialOffset()
{
	return g_SurfaceDraw.MaterialOffset;
}

/// The record offset the pixel stage reads: what the vertex stage passed on, or the draw's own.
public uint PixelMaterialOffset( uint fromVertex )
{
	return kMaterialOffsetPerPixel ? fromVertex : g_SurfaceDraw.MaterialOffset;
}

/// A material record at <offset>, as a surface or [Material] struct.
public T LoadMaterial<T>( uint offset )
{
	return g_SurfaceMaterials.Load<T>( offset );
}

/// This draw's material record, as a surface or [Material] struct (the per-draw form).
public T LoadMaterial<T>()
{
	return g_SurfaceMaterials.Load<T>( g_SurfaceDraw.MaterialOffset );
}

/// A texture of the bindless table by its slot (one the engine wrote to a buffer or attribute, as Bindless::GetTexture2D
/// reads it); slot + 1 is a colour texture's sRGB view.
public MaterialTexture2D BindlessTexture2D( uint slot )
{
	MaterialTexture2D texture;
	texture.Slot = slot;
	return texture;
}

/// A cube texture of the bindless table by its slot (Bindless::GetTextureCube).
public TextureCube BindlessTextureCube( uint slot )
{
	return g_MaterialTexturesCube[NonUniformResourceIndex( slot )];
}

/// A bindless sampler by its slot (Bindless::GetSampler): the slot must be uniform across the wave.
public SamplerState BindlessSampler( uint slot )
{
	return g_MaterialSamplers[slot];
}
