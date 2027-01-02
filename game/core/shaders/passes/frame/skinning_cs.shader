// skinning_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Description = "Vertex Skinning CS";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"
#include "sbox/view.slangh"
#include "sbox/shading.slangh"
#include "sbox/math.slangh"
#include "sbox/utils/normal_transform.slangh"
#include "sbox/transform.slangh"

#include "sbox/vertex_decompress.slangh"
#include "sbox/encoding.slangh"

struct VS_INPUT
{
	uint4 vBlendIndices;
	float4 vBlendWeight;
	float nVertexIndex;
	uint nInstanceTransformID;
};

uint g_nMorphTextureAtlasWidth < Attribute( "MorphTextureAtlasWidth" ); >;

#include "sbox/instancing.slangh"
#include "sbox/morph.slangh"
#include "sbox/classes/deformation.slangh"

DynamicCombo( D_MORPH, 0..1, Sys( ALL ) );

ByteAddressBuffer g_inputVB < Attribute( "InputVB" ); >;
uint g_nInputVBOffset < Attribute( "InputVBOffset" ); >;	// Where its vertices start in g_inputVB: a rigid mesh's are in a shared page
RWByteAddressBuffer g_outputVB < Attribute( "OutputVB" ); >;

uint g_nVertexCount < Attribute( "VertexCount" ); >;
uint g_nBoneIdxOffset < Attribute( "BoneIdxOffset" ); >;
uint g_nVertexSizeInBytes < Attribute( "VertexSize" ); >;
uint g_nBoneIdxBits < Attribute( "BoneIdxBits" ); >;
uint g_nBoneWeightOffset < Attribute( "BoneWeightOffset" ); >;
uint g_nNormalOffset < Attribute( "NormalOffset" ); >;
uint g_nTangentSpaceOffset < Attribute( "TangentSpaceOffset" ); >;
uint g_nInstanceCount < Attribute( "InstanceCount" ); >;

struct InstanceParams_t
{
	uint nSrcBufferOffset;
	uint nDestBufferOffset;
	uint nTransformBufferOffset_BlendWeightCount;
	uint nMorphOffset;
	uint nVolumeOffset;
	uint nVolumeCount;
	uint nAnchorOffset;		// Rigidly deformed: its anchors, per bone, in g_deformationAnchors. 0 deforms as usual
	uint padding;
};

cbuffer Instances_t
{
	InstanceParams_t g_instances[256];
};

uint4 UnpackBytes( uint packed )
{
	return ( packed >> uint4( 0, 8, 16, 24 ) ) & 0xFF;
}

uint4 LoadBoneIndices( uint address )
{
	if ( g_nBoneIdxBits == 16 )
	{
		uint2 packed = g_inputVB.Load2( address );
		return uint4( packed.x & 0xFFFF, packed.x >> 16, packed.y & 0xFFFF, packed.y >> 16 );
	}

	uint packed = g_inputVB.Load( address );
	if ( g_nBoneIdxBits == 10 )
		return uint4( packed & 0x3FF, ( packed >> 10 ) & 0x3FF, packed >> 20 & 0x3FF, 0 );

	return UnpackBytes( packed );
}

float4 UnpackWeights( uint packed )
{
	return float4( UnpackBytes( packed ) ) * ( 1.0f / 255.0f );
}

float3x4 CalculateInstancingObjectToWorldMatrix( int nTransformBufferOffset, uint nBlendWeightCount, float4 vBlendWeight, uint4 nBlendIndices )
{
	float3x4 vMatObjectToWorld;

	if ( nBlendWeightCount == 0 )
	{
		vMatObjectToWorld = GetTransformMatrix( nTransformBufferOffset );
	}
	else if ( nBlendWeightCount == 1 )
	{
		int nBoneIndex = nTransformBufferOffset + 2 + int( nBlendIndices[ 0 ] ); // Skip translucency and morph matrices
		vMatObjectToWorld = GetTransformMatrix( nBoneIndex );
	}
	else
	{
		int nBoneIndex = nTransformBufferOffset + 2 + int( nBlendIndices[ 0 ] ); // Skip translucency and morph matrices
		vMatObjectToWorld = GetTransformMatrix( nBoneIndex );
		vMatObjectToWorld *= vBlendWeight.x;

		for ( uint nBone = 1; nBone < nBlendWeightCount; nBone++ )
		{
			nBoneIndex = nTransformBufferOffset + 2 + int( nBlendIndices[ nBone ] );
			vMatObjectToWorld += vBlendWeight[ nBone ] * GetTransformMatrix( nBoneIndex );
		}
	}

	return vMatObjectToWorld;
}

void CS_DecodeObjectSpaceNormalAndTangent( uint nBaseVertexOffset, out float3 vNormalOs, out float4 vTangentUOs_flTangentVSign )
{
	if ( g_nTangentSpaceOffset == 0xFFFFFFFF && !g_bUncompressedTangentFrame )
	{
		uint nPacked = g_inputVB.Load( nBaseVertexOffset + g_nNormalOffset );
		float4 vCompressedNormalOs = float4(
			( nPacked >> 0 )  & 0x3FF,
			( nPacked >> 10 ) & 0x3FF,
			( nPacked >> 20 ) & 0x3FF,
			( nPacked >> 30 ) & 0x3 );

		_DecompressNormalTangent( vCompressedNormalOs, vNormalOs, vTangentUOs_flTangentVSign );
	}
	else
	{
		vNormalOs = asfloat( g_inputVB.Load3( nBaseVertexOffset + g_nNormalOffset ) );

		if ( g_nTangentSpaceOffset < 0xFFFFFFFF )
		{
			vTangentUOs_flTangentVSign.xyzw = asfloat( g_inputVB.Load4( nBaseVertexOffset + g_nTangentSpaceOffset ) );
		}
		else
		{
			vTangentUOs_flTangentVSign.xyzw = float4( 0.0, 0.0, 1.0, 1.0 );
		}
	}
}

uint QuantizeFloatToUnorm( float fValue, uint N )
{
	float fScale = float( ( 1u << N ) - 1 );
	return uint( clamp( fValue, 0.f, 1.f ) * fScale + 0.5f );
}

void EncodeTangentSpace( float3 vNormal, float3 vTangent, float flTangentSign, inout CachedAnimatedVertex_t vert )
{
	float2 vOctNormal = OctohedralEncode( vNormal );
	float2 vOctTangent = OctohedralEncode( vTangent );

	// Encode to 16,16 for normal
	uint nOctNormal =
		( QuantizeFloatToUnorm( saturate( vOctNormal.x * .5 + .5 ), 16 ) << 0 ) |
		( QuantizeFloatToUnorm( saturate( vOctNormal.y * .5 + .5 ), 16 ) << 16);

	// Encode to 15,15,1 for tangent
	uint nOctTangent =
		( flTangentSign < 0.0 ? 0 : 1 ) |
		( QuantizeFloatToUnorm( saturate( vOctTangent.x * .5 + .5 ), 15 ) << 1 ) |
		( QuantizeFloatToUnorm( saturate( vOctTangent.y * .5 + .5 ), 15 ) << 16);

	vert.vPackedNormalTangentWs.x = nOctNormal;
	vert.vPackedNormalTangentWs.y = nOctTangent;
}

[numthreads( 64, 1, 1 )]
[shader( "compute" )] void MainCs( uint3 vThreadId : SV_DispatchThreadID, uint3 vGroupThreadId : SV_GroupThreadID, uint3 vGroupId: SV_GroupID )
{
	uint nVertexId = vThreadId.x;
	uint nInstanceId = vThreadId.y;

	if ( nVertexId >= g_nVertexCount )
	{
		return;
	}

	if ( nInstanceId >= g_nInstanceCount )
	{
		return;
	}

	InstanceParams_t inst = g_instances[ nInstanceId ];

	// Position starts at byte zero of each input vertex.
	uint nVertexBaseOffset = g_nInputVBOffset + (inst.nSrcBufferOffset + nVertexId) * g_nVertexSizeInBytes;
	float3 vPosOs = asfloat( g_inputVB.Load3( nVertexBaseOffset ) );

	float3 vNormalOs;
	float4 vTangentUOs_flTangentVSign;

	CS_DecodeObjectSpaceNormalAndTangent( nVertexBaseOffset, vNormalOs, vTangentUOs_flTangentVSign );

	float flWrinkle = 0.0;
	uint nTransformBufferOffset = inst.nTransformBufferOffset_BlendWeightCount >> 4;

	#if ( D_MORPH )
	{
		MorphSubrectData_t morphSubrect = CalculateMorphSubrectData( nTransformBufferOffset );
		Morph( vPosOs, vNormalOs.xyz, flWrinkle, nVertexId + inst.nMorphOffset, morphSubrect );
	}
	#endif

	uint4 nBoneIndices = g_nBoneIdxOffset == 0xFFFFFFFF ? 0 : LoadBoneIndices( nVertexBaseOffset + g_nBoneIdxOffset );
	float4 vBoneWeights = g_nBoneWeightOffset == 0xFFFFFFFF ? float4( 1, 0, 0, 0 ) : UnpackWeights( g_inputVB.Load( nVertexBaseOffset + g_nBoneWeightOffset ) );
	uint nBlendWeightCount = inst.nTransformBufferOffset_BlendWeightCount & 0xF;
	uint firstCount = min( nBlendWeightCount, 4u );

	#if D_DEFORMATION_VOLUME
	// A mesh with no weights moves as one piece, by its one anchor
	if ( inst.nAnchorOffset != 0 )
		Deformation::ApplyRigid( inst.nVolumeOffset, inst.nVolumeCount, inst.nAnchorOffset, nBlendWeightCount > 0 ? nBoneIndices : uint4( 0, 0, 0, 0 ), vBoneWeights, max( firstCount, 1u ), vPosOs );
	else
		Deformation::Apply( inst.nVolumeOffset, inst.nVolumeCount, vPosOs, vNormalOs, vTangentUOs_flTangentVSign );
	#endif

	CachedAnimatedVertex_t vert;

	float3x4 mObjToWorld = CalculateInstancingObjectToWorldMatrix( nTransformBufferOffset, firstCount, vBoneWeights, nBoneIndices );

	// Read the second group only on larger meshes. Ignore padding and skip its matrix fetches on lighter vertices.
	if ( nBlendWeightCount > 4 )
	{
		uint packed = g_inputVB.Load( nVertexBaseOffset + g_nBoneWeightOffset + 4 );
		packed &= 0xFFFFFFFFu >> ( ( 8 - nBlendWeightCount ) * 8 );
		if ( packed != 0 )
		{
			float4 weights = UnpackWeights( packed );
			uint4 indices = LoadBoneIndices( nVertexBaseOffset + g_nBoneIdxOffset + 4 * g_nBoneIdxBits / 8 );
			indices = select( weights > 0, indices, 0u );
			mObjToWorld += CalculateInstancingObjectToWorldMatrix( nTransformBufferOffset, 4, weights, indices );
			#if D_DEFORMATION_VOLUME
			if ( inst.nAnchorOffset != 0 )
				Deformation::ApplyRigid( inst.nVolumeOffset, inst.nVolumeCount, inst.nAnchorOffset, indices, weights, 4, vPosOs );
			#endif
		}
	}

	vert.vPosWs = mul( mObjToWorld, float4( vPosOs, 1.0f ) );
	vert.flMorphWrinkle = flWrinkle;

	float flTransformSign;
	float3 vNormalWs = TransformNormalInverseTranspose( vNormalOs.xyz, (float3x3)mObjToWorld, flTransformSign );
	float3 vTangentUWs = mul( mObjToWorld, float4( vTangentUOs_flTangentVSign.xyz, 0.0 ) );
	EncodeTangentSpace( vNormalWs, vTangentUWs, vTangentUOs_flTangentVSign.w * flTransformSign, vert );

	uint nBufferAddress = 24 * ( nVertexId + inst.nDestBufferOffset );
	g_outputVB.Store3( nBufferAddress, asuint( vert.vPosWs ) );
	g_outputVB.Store2( nBufferAddress + 12, vert.vPackedNormalTangentWs );
	g_outputVB.Store( nBufferAddress + 20, asuint( vert.flMorphWrinkle ) );
}

