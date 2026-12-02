// sort_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Description = "Bitonic sort";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/shared.slangh"

#define GROUP_SIZE 256
#define MAX_DIM_GROUPS 1024
#define MAX_DIM_THREADS ( GROUP_SIZE * MAX_DIM_GROUPS )
#define FLT_MAX 3.402823466e+38f;

RWStructuredBuffer<uint> SortBuffer < Attribute( "SortBuffer" ); >;
RWStructuredBuffer<float> DistanceBuffer < Attribute( "DistanceBuffer" ); >;
int Count < Attribute( "Count" ); >;
int Block < Attribute( "Block" ); >;
int Dim < Attribute( "Dim" ); >;

DynamicCombo( D_CLEAR, 0..1, Sys( ALL ) );

// The local sort uses the same compare-exchange order as the multi-dispatch sort so equal distances keep the same
// ordering.
DynamicCombo( D_LOCAL, 0..1, Sys( ALL ) );
DynamicComboRule( Allow1( D_CLEAR, D_LOCAL ) );

#define LOCAL_MAX 2048
groupshared uint gs_Index[LOCAL_MAX];
groupshared float gs_Distance[LOCAL_MAX];

[numthreads( GROUP_SIZE, 1, 1 ) ]
[shader( "compute" )] void MainCs( uint2 dispatchId : SV_DispatchThreadID )
{
	uint currentIndex = dispatchId.x + dispatchId.y * MAX_DIM_THREADS;

	#if ( D_LOCAL )
	{
		uint count = min( (uint)Count, (uint)LOCAL_MAX );
		uint thread = dispatchId.x;
		for ( uint i = thread; i < count; i += GROUP_SIZE )
		{
			uint index = SortBuffer[i];
			gs_Index[i] = index;
			gs_Distance[i] = DistanceBuffer[index];
		}
		GroupMemoryBarrierWithGroupSync();

		for ( uint dim = 2; dim <= count; dim <<= 1 )
		{
			for ( uint block = dim >> 1; block > 0; block >>= 1 )
			{
				for ( uint i = thread; i < count; i += GROUP_SIZE )
				{
					uint compareIndex = i ^ block;
					if ( compareIndex >= count || compareIndex < i )
						continue;

					float distanceA = gs_Distance[i];
					float distanceB = gs_Distance[compareIndex];
					bool ascending = ( i & dim ) == 0;
					float comparison = ( distanceA - distanceB ) * ( ascending ? 1 : -1 );
					if ( comparison > 0 )
					{
						uint indexA = gs_Index[i];
						gs_Index[i] = gs_Index[compareIndex];
						gs_Index[compareIndex] = indexA;
						gs_Distance[i] = distanceB;
						gs_Distance[compareIndex] = distanceA;
					}
				}
				GroupMemoryBarrierWithGroupSync();
			}
		}

		for ( uint i = thread; i < count; i += GROUP_SIZE )
			SortBuffer[i] = gs_Index[i];
	}
	#elif ( D_CLEAR )
	{
		if ( currentIndex >= Count )
			return;

		SortBuffer[currentIndex] = currentIndex;
		DistanceBuffer[currentIndex] = FLT_MAX;
	}
	#else
	{
		uint compareIndex = currentIndex ^ Block;
		if ( currentIndex >= Count || compareIndex >= Count || compareIndex < currentIndex )
			return;

		uint indexA = SortBuffer[currentIndex];
		uint indexB = SortBuffer[compareIndex];

		float distanceA = DistanceBuffer[indexA];
		float distanceB = DistanceBuffer[indexB];

		bool ascending = ( currentIndex & Dim ) == 0;
		float comparison = ( distanceA - distanceB ) * ( ascending ? 1 : -1 );

		if ( comparison > 0 )
		{
			SortBuffer[currentIndex] = indexB;
			SortBuffer[compareIndex] = indexA;
		}
	}
	#endif
}

