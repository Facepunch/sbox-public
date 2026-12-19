// envmap_filtering_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// HEADER: DevShader = true;
// HEADER: Description = "";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"

#include "sbox/envmap_filtering.slangh"

	DynamicCombo( D_QUALITY, 0..1, Sys( All ) );
	DynamicCombo( D_PASS, 0..2, Sys( All ) );
	
#if( D_PASS == 0)
	[numthreads( 8, 8, 6 )]
	[shader( "compute" )] void MainCs( uint3 vDispatchId : SV_DispatchThreadID )
	{
		DownsampleCubemap( vDispatchId );
	}
#elif( D_PASS == 1 )
	[numthreads( 64, 1, 1 )]
	[shader( "compute" )] void MainCs( uint3 vDispatchId : SV_DispatchThreadID )
	{
		FilterCubemapFast( vDispatchId );
	}
#else
	cbuffer EnvmapReprojection_t
	{
		float4x4 g_matReprojCurCubeToWorld;
		float4x4 g_matReprojPrevWorldToCube[ 6 ];
		float3 g_vReprojBoxMins;
		uint g_nReprojSize;
		float3 g_vReprojBoxMaxs;
		uint g_nReprojStaleFaceMask;
		uint g_nReprojProjectionMode;
		uint g_nReprojPad0;
		uint g_nReprojPad1;
		uint g_nReprojPad2;
	};

	float3 ReprojectBoxProjection( float3 vDirLocal, float3 vOriginLocal, float3 vBoxMins, float3 vBoxMaxs )
	{
		vOriginLocal = clamp( vOriginLocal, vBoxMins, vBoxMaxs );

		float3 vIntersect;
		[unroll]
		for ( int i = 0; i < 3; i++ )
		{
			float flIntersectA = ( vBoxMaxs[i] - vOriginLocal[i] ) / vDirLocal[i];
			float flIntersectB = ( vBoxMins[i] - vOriginLocal[i] ) / vDirLocal[i];
			vIntersect[i] = max( flIntersectA, flIntersectB );
		}

		vIntersect = select( vDirLocal != 0.0f, vIntersect, 3.402823466e+38f );
		float flDistance = min( vIntersect.x, min( vIntersect.y, vIntersect.z ) );
		return vOriginLocal + vDirLocal * flDistance;
	}

	float3 ReprojectSphereProjection( float3 vDirLocal, float3 vOriginLocal, float3 vBoxMins, float3 vBoxMaxs )
	{
		const float3 vCenter = ( vBoxMins + vBoxMaxs ) * 0.5f;
		const float3 vHalf = ( vBoxMaxs - vBoxMins ) * 0.5f;
		const float flRadiusSq = dot( vHalf, vHalf );

		float3 vFromCenter = vOriginLocal - vCenter;
		const float flDistanceSq = dot( vFromCenter, vFromCenter );
		if ( flDistanceSq > flRadiusSq && flDistanceSq > 0.0f )
			vFromCenter *= sqrt( flRadiusSq / flDistanceSq );

		const float a = max( dot( vDirLocal, vDirLocal ), 1e-12f );
		const float b = dot( vFromCenter, vDirLocal );
		const float c = min( dot( vFromCenter, vFromCenter ) - flRadiusSq, 0.0f );
		const float t = ( -b + sqrt( max( b * b - a * c, 0.0f ) ) ) / a;
		return vCenter + vFromCenter + vDirLocal * t;
	}

	uint ReprojectDominantCubeFace( float3 vDir )
	{
		float3 vAbs = abs( vDir );
		if ( vAbs.x >= vAbs.y && vAbs.x >= vAbs.z )
			return vDir.x >= 0.0f ? 0u : 1u;
		if ( vAbs.y >= vAbs.z )
			return vDir.y >= 0.0f ? 2u : 3u;
		return vDir.z >= 0.0f ? 4u : 5u;
	}

	void ReprojectStaleFaces( uint3 id )
	{
		if ( id.x >= g_nReprojSize || id.y >= g_nReprojSize || id.z >= 6u )
			return;
		if ( ( g_nReprojStaleFaceMask & ( 1u << id.z ) ) == 0u )
			return;

		float flInvSize = rcp( (float)g_nReprojSize );
		float2 vUv;
		vUv.x = ( (float)id.x * 2.0f + 1.0f ) * flInvSize - 1.0f;
		vUv.y = -( (float)id.y * 2.0f + 1.0f ) * flInvSize + 1.0f;

		float3 vDirCurCube;
		get_dir( vDirCurCube, vUv, (int)id.z );

		bool bUseParallax = g_nReprojProjectionMode != 2u && all( g_vReprojBoxMaxs > g_vReprojBoxMins );
		float3 vHitCurCube = vDirCurCube;
		if ( bUseParallax )
		{
			if ( g_nReprojProjectionMode == 1u )
				vHitCurCube = ReprojectSphereProjection( vDirCurCube, float3( 0.0f, 0.0f, 0.0f ), g_vReprojBoxMins, g_vReprojBoxMaxs );
			else
				vHitCurCube = ReprojectBoxProjection( vDirCurCube, float3( 0.0f, 0.0f, 0.0f ), g_vReprojBoxMins, g_vReprojBoxMaxs );
		}

		float flVecW = ( bUseParallax && dot( vHitCurCube, vHitCurCube ) > 1e-12f ) ? 1.0f : 0.0f;
		float3 vLocalOrDir = flVecW > 0.0f ? vHitCurCube : vDirCurCube;
		float3 vWorld = mul( g_matReprojCurCubeToWorld, float4( vLocalOrDir, flVecW ) ).xyz;

		float3 vDirPrev = mul( g_matReprojPrevWorldToCube[id.z], float4( vWorld, flVecW ) ).xyz;
		uint nPrevFace = ReprojectDominantCubeFace( vDirPrev );
		if ( nPrevFace != id.z )
		{
			float3 vDirPrevOther = mul( g_matReprojPrevWorldToCube[nPrevFace], float4( vWorld, flVecW ) ).xyz;
			if ( ReprojectDominantCubeFace( vDirPrevOther ) == nPrevFace )
				vDirPrev = vDirPrevOther;
		}

		if ( !all( isfinite( vDirPrev ) ) || dot( vDirPrev, vDirPrev ) < 1e-12f )
			vDirPrev = vDirCurCube;

		float4 vColor = Source.SampleLevel( LinearSampler, vDirPrev, 0.0f );
		vColor.rgb = select( isfinite( vColor.rgb ), max( vColor.rgb, 0.0f ), 0.0f );
		vColor.a = isfinite( vColor.a ) ? max( vColor.a, 0.0f ) : 1.0f;
		DownsampleOutput[int3( id )] = vColor;
	}

	[numthreads( 8, 8, 1 )]
	[shader( "compute" )] void MainCs( uint3 vDispatchId : SV_DispatchThreadID )
	{
		ReprojectStaleFaces( vDispatchId );
	}
#endif

