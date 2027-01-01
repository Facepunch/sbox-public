import sbox.surface.v1;
// The bindless table by slot, for the slots the engine writes to the surface's own buffers
import sbox.material;

// The engine's samplers (common_samplers.fxc), named for this module
[Sampler( Filter.Bilinear, Address.Clamp )] SamplerState TerrainBilinearClamp;
[Sampler( Filter.Point, Address.Clamp )] SamplerState TerrainPointClamp;

/// system.fxc's TextureDimensions2D.
int2 TerrainTextureSize( Texture2D texture, int level )
{
	int2 size;
	int levels;
	texture.GetDimensions( level, size.x, size.y, levels );
	return size;
}

#include "sbox/terrain/splat_format.slangh"
#define g_sBilinearClamp TerrainBilinearClamp
#define TextureDimensions2D TerrainTextureSize
#include "sbox/terrain/clipmap.slangh"
#undef g_sBilinearClamp
#undef TextureDimensions2D

// TerrainCommon.hlsl's layers
struct TerrainLayerData
{
	int ColorTexture;       // bcr: colour, roughness
	int NormalTexture;      // nho: normal, height, occlusion
	float UvScale;
	uint Flags;             // 1: no tiling, 2: far detail
	float Metalness;
	float HeightStrength;
	float NormalStrength;
	float DisplacementScale;

	bool NoTile() { return ( Flags & 1u ) != 0; }
	bool FarDetail() { return ( Flags & 2u ) != 0; }
};

[Attribute( "TerrainMaterials" )] StructuredBuffer<TerrainLayerData> TerrainLayers;
[Attribute( "VertexDisplacement" )] bool TerrainVertexDisplacement = false;
[Attribute( "DisplacementFadeDist" )] float TerrainDisplacementFadeDist;

// Set per draw: shadow passes skip vertex displacement (small relief isn't worth the extra taps there)
[Attribute( "TerrainShadowPass" )] bool TerrainShadowPass = false;

// Hole-free terrains skip the control-map gather in the vertex stage
[Attribute( "TerrainHasHoles" )] bool TerrainHasHoles = true;

// Draw a checkerboard until the terrain has layers.

static const float TerrainTileUnits = 32.0f;

TerrainMaps TerrainInfo() { return g_TerrainMaps[0]; }
Texture2D TerrainTexture( int slot ) { return BindlessTexture2D( uint( slot ) ).Get(); }

// The bindless table read as unsigned integers (bindless.slangh's g_bindless_Texture2DUint), for the R32_UINT control map: a
// float view of it isn't valid and can flush its bits
Texture2D<uint> TerrainBitsTextures[] : register( t16, space4 );
Texture2D<uint> TerrainControlBits( int slot ) { return TerrainBitsTextures[NonUniformResourceIndex( uint( slot ) )]; }
SamplerState TerrainLayerSampler() { return BindlessSampler( uint( TerrainInfo().Sampler ) ); }

/// The 0-1 heightmap and control map uv of a terrain-local position.
float2 TerrainLocalToUv( float2 local )
{
	TerrainMaps terrain = TerrainInfo();
	return local / ( terrain.Resolution * terrain.UnitsPerTexel );
}

/// The baked terrain-local geometric normal: flat up where it isn't built.
float3 TerrainSampleNormal( float2 uv )
{
	TerrainMaps terrain = TerrainInfo();
	if ( terrain.NormalTexture == 0 ) return float3( 0, 0, 1 );
	float3 n;
	n.xy = TerrainTexture( terrain.NormalTexture ).SampleLevel( TerrainBilinearClamp, Terrain_SurfaceUv( uv ), 0 ).xy * 2.0 - 1.0;
	n.z = sqrt( saturate( 1.0 - dot( n.xy, n.xy ) ) );
	return n;
}

/// The geometric normal and tangents in world space at a uv (Terrain::ApplyGeometricNormals).
float3 TerrainWorldNormal( float2 uv, out float3 tangentU, out float3 tangentV )
{
	TerrainMaps terrain = TerrainInfo();
	float3 local = TerrainSampleNormal( uv );
	float3 u = normalize( cross( local, float3( 0, -1, 0 ) ) );

	// Row-vector multiplication by the inverse applies its transpose to the normal
	float3 normal = normalize( mul( local, (float3x3)terrain.TransformInv ) );
	u = mul( terrain.Transform, float4( u, 0.0 ) ).xyz;
	tangentU = normalize( u - normal * dot( u, normal ) );
	float sign = determinant( (float3x3)terrain.Transform ) < 0.0f ? -1.0f : 1.0f;
	tangentV = normalize( cross( normal, tangentU ) ) * sign;
	return normal;
}

/// Terrain::GatherControlQuad returns raw control bits in bilinear weight order: (0,0), (1,0), (0,1), (1,1).
uint4 TerrainGatherControlQuad( float2 uv, out float4 weights )
{
	float2 corner = Terrain_ControlCorner( uv, weights );

	// Gather returns w=(0,0) z=(1,0) x=(0,1) y=(1,1); reordered to match the weights
	return TerrainControlBits( TerrainInfo().ControlTexture ).GatherRed( TerrainPointClamp, corner ).wzxy;
}

/// Terrain_Footprint: how much of a tile a pixel covers.
float TerrainFootprint( float2 tileDdx, float2 tileDdy )
{
	return sqrt( abs( tileDdx.x * tileDdy.y - tileDdx.y * tileDdy.x ) );
}

/// Terrain_FarTile: how much bigger a layer's tile is for a pixel that covers this much of it, with how much of the next size up,
/// four times bigger, is over it. A tile that's less than 64 pixels across is just noise.
float TerrainFarTile( float footprint, out float next )
{
	float level = max( log2( max( footprint, 1e-6 ) * 64.0 ) * 0.5, 0.0 );
	float whole = floor( level );
	next = saturate( ( level - whole ) * 3.0 );
	return exp2( whole * 2.0 );
}

/// Terrain_HeightBlendWeight: the overlay's share of a height-aware blend. The higher layer takes less paint to show. No
/// paint is all base and full paint is all overlay, whatever their heights.
float TerrainHeightBlendWeight( float t, float baseHeight, float overlayHeight, float sharpness, float footprint )
{
	// The paint that shows half of each, and how far either side of it they blend: everywhere when it isn't sharp at all.
	// Mips flatten the heights far away, so it reaches further there, about as far as the heights spread it up close.
	float middle = 0.5 + 0.5 * ( baseHeight - overlayHeight ) / max( max( baseHeight, overlayHeight ), 1e-4 );
	float reach = lerp( 1.0, 0.01, saturate( sharpness ) ) + 0.15 * saturate( footprint * 5.0 );
	float from = max( middle - reach, 0.0 );
	float to = min( middle + reach, 1.0 );
	return saturate( ( t - from ) / ( to - from ) );
}

/// Terrain_SampleSeamlessUV: a per-tile rotation and offset against visible tiling.
float2 TerrainSeamlessUv( float2 uv, out float2x2 rotation )
{
	float2 tile = floor( uv );
	float2 inner = frac( uv );
	float2 hash = frac( tile * float2( 443.897f, 441.423f ) );
	hash += dot( hash, hash.yx + 19.19f );
	hash = frac( ( hash.xx + hash.yx ) * hash.xy );

	float angle = hash.x * 6.28318530718;
	float c = cos( angle );
	float s = sin( angle );
	rotation = float2x2( c, -s, s, c );
	inner = mul( rotation, inner - 0.5 ) + 0.5;
	return tile + frac( inner + hash );
}

float2 TerrainSeamlessUv( float2 uv )
{
	float2x2 rotation;
	return TerrainSeamlessUv( uv, rotation );
}

/// One layer's or a blend's properties, the normal in tangent space.
struct TerrainSample
{
	float3 Albedo;
	float3 Normal;
	float Roughness;
	float AmbientOcclusion;
	float Metalness;

	/// common/material.hlsl's Material::Init() for these properties.
	static TerrainSample Init()
	{
		TerrainSample o;
		o.Albedo = 1;
		o.Normal = float3( 0, 0, 1 );
		o.Roughness = 1;
		o.AmbientOcclusion = 1;
		o.Metalness = 0;
		return o;
	}

	static TerrainSample Zero()
	{
		TerrainSample o;
		o.Albedo = 0;
		o.Normal = 0;
		o.Roughness = 0;
		o.AmbientOcclusion = 0;
		o.Metalness = 0;
		return o;
	}

	[mutating]
	void Add( TerrainSample s, float weight )
	{
		Albedo += s.Albedo * weight;
		Normal += s.Normal * weight;
		Roughness += s.Roughness * weight;
		AmbientOcclusion += s.AmbientOcclusion * weight;
		Metalness += s.Metalness * weight;
	}
};

/// Terrain_SampleTile: one layer at one size of tile.
TerrainSample TerrainSampleTile( TerrainLayerData layer, float2 layerUv, float2 layerDdx, float2 layerDdy, out float height )
{
	float2x2 rotation = float2x2( 1, 0, 0, 1 );
	if ( layer.NoTile() ) layerUv = TerrainSeamlessUv( layerUv, rotation );

	SamplerState filtering = TerrainLayerSampler();
	layerDdx = mul( rotation, layerDdx );
	layerDdy = mul( rotation, layerDdy );

	float4 bcr = TerrainTexture( layer.ColorTexture ).SampleGrad( filtering, layerUv, layerDdx, layerDdy );
	float4 nho = TerrainTexture( layer.NormalTexture ).SampleGrad( filtering, layerUv, layerDdx, layerDdy );

	float3 normal = ComputeNormalFromRGTexture( nho.rg );
	normal.xy = mul( rotation, normal.xy );
	normal.z *= layer.NormalStrength; // 1 / strength: flattening z steepens both slopes
	normal = normalize( normal );

	TerrainSample o = TerrainSample::Init();
	o.Albedo = SrgbGammaToLinear( bcr.rgb );
	o.Normal = normal;
	o.Roughness = bcr.a;
	o.AmbientOcclusion = nho.a;
	o.Metalness = layer.Metalness;
	height = nho.b * layer.HeightStrength;
	return o;
}

/// Terrain_SampleLayer: one layer at the tile uv, with its gradients. Its footprint is how much of its tile the pixel covers.
TerrainSample TerrainSampleLayer( TerrainLayerData layer, float2 tileUv, float2 tileDdx, float2 tileDdy, out float height, out float footprint )
{
	float scale = layer.UvScale;
	footprint = TerrainFootprint( tileDdx, tileDdy ) * scale;
	if ( !layer.FarDetail() ) return TerrainSampleTile( layer, tileUv * scale, tileDdx * scale, tileDdy * scale, height );

	float next;
	float bigger = TerrainFarTile( footprint, next );
	if ( next >= 1.0 ) bigger *= 4.0;
	scale /= bigger;
	footprint /= bigger;
	TerrainSample o = TerrainSampleTile( layer, tileUv * scale, tileDdx * scale, tileDdy * scale, height );
	if ( next > 0.0 && next < 1.0 )
	{
		float nextHeight;
		scale *= 0.25;
		TerrainSample over = TerrainSampleTile( layer, tileUv * scale, tileDdx * scale, tileDdy * scale, nextHeight );
		o.Albedo = lerp( o.Albedo, over.Albedo, next );
		o.Normal = lerp( o.Normal, over.Normal, next );
		o.Roughness = lerp( o.Roughness, over.Roughness, next );
		o.AmbientOcclusion = lerp( o.AmbientOcclusion, over.AmbientOcclusion, next );
		height = lerp( height, nextHeight, next );
	}
	return o;
}

/// Sample a pair of layers once, even if the four texels have different amounts of paint.
TerrainSample TerrainSplatCompact( float2 local, float2 localDdx, float2 localDdy, uint4 bits, float4 weights )
{
	CompactTerrainMaterial material = CompactTerrainMaterial::Decode( bits.x );
	// Keep the paint weights in one register across the two texture lookups.
	uint4 paint = ( bits >> 10 ) & 0xffu;
	uint packed = paint.x | ( paint.y << 8 ) | ( paint.z << 16 ) | ( paint.w << 24 );
	float2 tileUv = local / TerrainTileUnits;
	float2 tileDdx = localDdx / TerrainTileUnits;
	float2 tileDdy = localDdy / TerrainTileUnits;
	TerrainMaps terrain = TerrainInfo();

	float baseHeight, baseFootprint;
	TerrainSample base = TerrainSampleLayer( TerrainLayers[material.BaseTextureId], tileUv, tileDdx, tileDdy, baseHeight, baseFootprint );
	float blend = material.GetNormalizedBlend();
	if ( packed == 0 ) return base;

	float overlayHeight, overlayFootprint;
	TerrainSample overlay = TerrainSampleLayer( TerrainLayers[material.OverlayTextureId], tileUv, tileDdx, tileDdy, overlayHeight, overlayFootprint );
	if ( terrain.HeightBlending != 0 )
	{
		float s = terrain.HeightBlendSharpness;
		float footprint = ( baseFootprint + overlayFootprint ) * 0.5;
		blend = TerrainHeightBlendWeight( blend, baseHeight, overlayHeight, s, footprint );
		if ( packed != ( packed & 0xffu ) * 0x01010101u )
		{
			// Height blending is nonlinear. Interpolate the results, not the inputs.
			float3 other = float3( ( packed >> uint3( 8, 16, 24 ) ) & 0xffu ) / 255.0;
			blend = dot( weights, float4( blend,
				TerrainHeightBlendWeight( other.x, baseHeight, overlayHeight, s, footprint ),
				TerrainHeightBlendWeight( other.y, baseHeight, overlayHeight, s, footprint ),
				TerrainHeightBlendWeight( other.z, baseHeight, overlayHeight, s, footprint ) ) );
		}
	}

	TerrainSample o = base;
	o.Albedo = lerp( base.Albedo, overlay.Albedo, blend );
	o.Normal = lerp( base.Normal, overlay.Normal, blend );
	o.Roughness = lerp( base.Roughness, overlay.Roughness, blend );
	o.AmbientOcclusion = lerp( base.AmbientOcclusion, overlay.AmbientOcclusion, blend );
	o.Metalness = lerp( base.Metalness, overlay.Metalness, blend );
	return o;
}

/// Terrain_AddToStack.
void TerrainAddToStack( uint index, float weight, inout uint indices[4], inout float weights[4], inout int count )
{
	for ( int i = 0; i < count; i++ )
	{
		if ( indices[i] == index )
		{
			weights[i] += weight;
			return;
		}
	}

	if ( weight <= 0.001 ) return;
	if ( count < 4 )
	{
		indices[count] = index;
		weights[count] = weight;
		count++;
	}
}

/// Terrain_SplatStack accumulates layers one at a time to limit live samples. The common exponential height
/// factor cancels when weights are normalized, so the first layer can serve as the reference height.
TerrainSample TerrainSplatStack( float2 local, float2 localDdx, float2 localDdy, uint indices[4], float weights[4] )
{
	float2 tileUv = local / TerrainTileUnits;
	float2 tileDdx = localDdx / TerrainTileUnits;
	float2 tileDdy = localDdy / TerrainTileUnits;
	TerrainMaps terrain = TerrainInfo();

	float sum = weights[0] + weights[1] + weights[2] + weights[3];
	float scale = sum > 0 && sum != 1.0 ? 1.0 / sum : 1.0;
	float sharpness = terrain.HeightBlendSharpness * 10.0;

	// Rotate slots through .x to avoid dynamically indexed scratch storage.
	uint4 slotIndices = uint4( indices[0], indices[1], indices[2], indices[3] );
	float4 slotWeights = float4( weights[0], weights[1], weights[2], weights[3] );

	TerrainSample o = TerrainSample::Zero();
	float total = 0.0;
	float reference = 0.0;
	bool first = true;
	[loop]
	for ( int i = 0; i < 4; i++, slotIndices = slotIndices.yzwx, slotWeights = slotWeights.yzwx )
	{
		float weight = slotWeights.x * scale;
		if ( slotWeights.x <= 0.0f ) continue;

		float height, footprint;
		TerrainSample layer = TerrainSampleLayer( TerrainLayers[slotIndices.x], tileUv, tileDdx, tileDdy, height, footprint );
		if ( terrain.HeightBlending != 0 )
		{
			float sharpHeight = height * sharpness;
			if ( first ) reference = sharpHeight;
			first = false;
			weight *= exp2( sharpHeight - reference );
			total += weight;
		}

		o.Add( layer, weight );
	}

	if ( terrain.HeightBlending != 0 && total > 0.0 )
	{
		float inverse = 1.0 / total;
		o.Albedo *= inverse;
		o.Normal *= inverse;
		o.Roughness *= inverse;
		o.AmbientOcclusion *= inverse;
		o.Metalness *= inverse;
	}

	return o;
}

/// Terrain_SplatControlQuad: the layers of the four control texels around a pixel, blended bilinearly.
TerrainSample TerrainSplatControlQuad( float2 local, float2 localDdx, float2 localDdy, uint4 bits, float4 quadWeights )
{
	CompactTerrainMaterial mat00 = CompactTerrainMaterial::Decode( bits.x );
	CompactTerrainMaterial mat10 = CompactTerrainMaterial::Decode( bits.y );
	CompactTerrainMaterial mat01 = CompactTerrainMaterial::Decode( bits.z );
	CompactTerrainMaterial mat11 = CompactTerrainMaterial::Decode( bits.w );

	uint changes = ( bits.x ^ bits.y ) | ( bits.x ^ bits.z ) | ( bits.x ^ bits.w );
	if ( changes == 0 || ( TerrainInfo().HeightBlending != 0 && ( changes & 0x3ffu ) == 0 ) )
		return TerrainSplatCompact( local, localDdx, localDdy, bits, quadWeights );

	if ( TerrainInfo().HeightBlending != 0 )
	{
		// Merge weights for identical control texels before sampling each distinct stack.
		float4 cornerWeights = quadWeights;
		if ( bits.y == bits.x ) { cornerWeights.x += cornerWeights.y; cornerWeights.y = 0.0; }
		if ( bits.z == bits.x ) { cornerWeights.x += cornerWeights.z; cornerWeights.z = 0.0; }
		else if ( bits.z == bits.y ) { cornerWeights.y += cornerWeights.z; cornerWeights.z = 0.0; }
		if ( bits.w == bits.x ) { cornerWeights.x += cornerWeights.w; cornerWeights.w = 0.0; }
		else if ( bits.w == bits.y ) { cornerWeights.y += cornerWeights.w; cornerWeights.w = 0.0; }
		else if ( bits.w == bits.z ) { cornerWeights.z += cornerWeights.w; cornerWeights.w = 0.0; }

		// Rotate corners through .x to avoid dynamically indexed scratch storage.
		uint4 cornerBits = bits;
		TerrainSample o = TerrainSample::Zero();
		[loop]
		for ( int c = 0; c < 4; c++, cornerBits = cornerBits.yzwx, cornerWeights = cornerWeights.yzwx )
		{
			if ( cornerWeights.x > 0.0 ) o.Add( TerrainSplatCompact( local, localDdx, localDdy, cornerBits.xxxx, cornerWeights ), cornerWeights.x );
		}
		return o;
	}

	uint indices00[4], indices10[4], indices01[4], indices11[4];
	float weights00[4], weights10[4], weights01[4], weights11[4];
	mat00.GetMaterialStack( indices00, weights00 );
	mat10.GetMaterialStack( indices10, weights10 );
	mat01.GetMaterialStack( indices01, weights01 );
	mat11.GetMaterialStack( indices11, weights11 );

	// The four texels' stacks merged into the four heaviest layers (Terrain_MergeBilinearStacks)
	uint indices[4] = { 0, 0, 0, 0 };
	float weights[4] = { 0, 0, 0, 0 };
	int count = 0;
	for ( int k = 0; k < 4; k++ ) TerrainAddToStack( indices00[k], weights00[k] * quadWeights.x, indices, weights, count );
	for ( int k = 0; k < 4; k++ ) TerrainAddToStack( indices10[k], weights10[k] * quadWeights.y, indices, weights, count );
	for ( int k = 0; k < 4; k++ ) TerrainAddToStack( indices01[k], weights01[k] * quadWeights.z, indices, weights, count );
	for ( int k = 0; k < 4; k++ ) TerrainAddToStack( indices11[k], weights11[k] * quadWeights.w, indices, weights, count );

	// Sorted by layer index, for a consistent blend order
	for ( int pass = 0; pass < 3; pass++ )
	{
		for ( int i = 0; i < 3 - pass; i++ )
		{
			if ( indices[i] > indices[i + 1] && weights[i + 1] > 0 )
			{
				uint index = indices[i];
				indices[i] = indices[i + 1];
				indices[i + 1] = index;
				float weight = weights[i];
				weights[i] = weights[i + 1];
				weights[i + 1] = weight;
			}
		}
	}

	return TerrainSplatStack( local, localDdx, localDdy, indices, weights );
}

/// Terrain_ProcGrid: a box-filtered checkerboard for a terrain without layers, from the position's derivatives.
void TerrainProcGrid( float2 local, float2 localDdx, float2 localDdy, out float3 albedo, out float roughness )
{
	float2 p = local / 64;
	float2 w = ( abs( localDdx ) + abs( localDdy ) ) / 64 + 0.001;
	float2 i = 2.0 * ( abs( frac( ( p - 0.5 * w ) * 0.5 ) - 0.5 ) - abs( frac( ( p + 0.5 * w ) * 0.5 ) - 0.5 ) ) / w;
	float v = 0.5 - 0.5 * i.x * i.y;
	albedo = 0.7f + v * 0.3f;
	roughness = 0.8f + ( 1 - v ) * 0.2f;
}

/// The layers' displacement at a terrain-local position, along the baked normal (terrain.shader's vertex stage).
float3 TerrainDisplacement( float3 local, TerrainMaps terrain )
{
	// At a fixed terrain position, the displacement fade stays constant between camera grid snaps.
	float2 centre = roundToIncrement( g_vClipCameraLocal, terrain.UnitsPerTexel * 2.0f );
	float distance = max( abs( local.x - centre.x ), abs( local.y - centre.y ) );
	float t = saturate( distance / TerrainDisplacementFadeDist );
	float fade = 1.0 - t * t;
	if ( fade <= 0 ) return 0;

	float2 uv = TerrainLocalToUv( local.xy );
	CompactTerrainMaterial control = CompactTerrainMaterial::Decode( TerrainControlBits( terrain.ControlTexture ).Load( int3( Terrain_ControlTexel( uv ), 0 ) ) );

	TerrainLayerData base = TerrainLayers[control.BaseTextureId];
	SamplerState filtering = TerrainLayerSampler();
	float2 baseUv = ( ( local.xy + terrain.TilingOrigin ) / 32.0f ) * base.UvScale;
	if ( base.NoTile() ) baseUv = TerrainSeamlessUv( baseUv );
	float4 baseNho = TerrainTexture( base.NormalTexture ).SampleLevel( filtering, baseUv, 0 );
	float baseDisplacement = ( baseNho.b - 0.5f ) * 2.0f * base.DisplacementScale;

	float blend = control.GetNormalizedBlend();
	float total = baseDisplacement;
	if ( blend > 0.0f )
	{
		TerrainLayerData overlay = TerrainLayers[control.OverlayTextureId];
		float2 overlayUv = ( ( local.xy + terrain.TilingOrigin ) / 32.0f ) * overlay.UvScale;
		if ( overlay.NoTile() ) overlayUv = TerrainSeamlessUv( overlayUv );
		float4 overlayNho = TerrainTexture( overlay.NormalTexture ).SampleLevel( filtering, overlayUv, 0 );
		float overlayDisplacement = ( overlayNho.b - 0.5f ) * 2.0f * overlay.DisplacementScale;

		// Height-aware, as the colour and normal blend
		if ( terrain.HeightBlending != 0 && base.NormalTexture > 0 && overlay.NormalTexture > 0 )
			blend = TerrainHeightBlendWeight( blend, baseNho.b * base.HeightStrength, overlayNho.b * overlay.HeightStrength, terrain.HeightBlendSharpness, 0 );

		total = lerp( baseDisplacement, overlayDisplacement, blend );
	}

	return TerrainSampleNormal( uv ) * total * fade;
}
