HEADER
{
	DevShader = true;
	Description = "Clutter GPU frustum and occlusion culling";
}

MODES
{
	Default();
}

FEATURES
{
}

COMMON
{
	#include "system.fxc"
	#include "common.fxc"
	#include "transform_buffer.fxc" // TransformBufferData_t
}

CS
{
	#include "common/utils/occlusion.hlsl"

	// The phase of the view's occlusion cull the layer draws, as occlusion_cull_cs has them: 1 the early prepass, 2 the late
	// prepass, 3 the forward pass. 0 only frustum culls, as shadows do
	DynamicCombo( D_OCCLUSION_PHASE, 0..3, Sys( ALL ) );

	StructuredBuffer<TransformBufferData_t> AllInstances < Attribute( "AllInstances" ); >;
	StructuredBuffer<float4> AllInstanceSpheres < Attribute( "AllInstanceSpheres" ); >;
	int InstanceCount < Attribute( "InstanceCount" ); >;

	float ClutterModelRadius < Attribute( "ClutterModelRadius" ); >;

	// Survivors per LOD - each survivor appends its full transform to its bucket.
	AppendStructuredBuffer<TransformBufferData_t> VisibleLod0 < Attribute( "VisibleLod0" ); >;
	AppendStructuredBuffer<TransformBufferData_t> VisibleLod1 < Attribute( "VisibleLod1" ); >;
	AppendStructuredBuffer<TransformBufferData_t> VisibleLod2 < Attribute( "VisibleLod2" ); >;
	AppendStructuredBuffer<TransformBufferData_t> VisibleLod3 < Attribute( "VisibleLod3" ); >;

	float3 ClutterLodCameraPos     < Attribute( "ClutterLodCameraPos" ); >;
	float  ClutterLodTanHalfFov    < Attribute( "ClutterLodTanHalfFov" ); >;
	float  ClutterLodViewportWidth < Attribute( "ClutterLodViewportWidth" ); >;
	float  ClutterLodOrthoWidth    < Attribute( "ClutterLodOrthoWidth" ); >;
	int    ClutterLodCount         < Attribute( "ClutterLodCount" ); >;
	StructuredBuffer<float> ClutterLodSwitchDistances < Attribute( "ClutterLodSwitchDistances" ); >;

	// Debug: >1 narrows the cull frustum so culling is visible on-screen.
	float ClutterFrustumScale < Attribute( "ClutterFrustumScale" ); >;

	// Plain float4x4: attribute matrices are stored raw and read column-major, so the CPU uploads
	// the transpose and we consume it as mul( M, pos ). A row_major qualifier here breaks the planes.
	float4x4 ClutterWorldToProjection < Attribute( "ClutterWorldToProjection" ); >;

	// The view's occlusion depth: this frame's and last frame's, which NativeOcclusionCull binds on the view
	Texture2D<float2> OcclusionDepthChain < Attribute( "OcclusionDepthChain" ); SrgbRead( false ); >;
	float4 OcclusionViewport < Attribute( "OcclusionViewport" ); >;
	float2 OcclusionDepthRange < Attribute( "OcclusionDepthRange" ); >;
	float4x4 OcclusionWorldToProjection < Attribute( "OcclusionWorldToProjection" ); >;

	Texture2D<float2> OcclusionPreviousChain < Attribute( "OcclusionPreviousChain" ); SrgbRead( false ); >;
	float4 OcclusionPreviousViewport < Attribute( "OcclusionPreviousViewport" ); >;
	float2 OcclusionPreviousDepthRange < Attribute( "OcclusionPreviousDepthRange" ); >;
	float4x4 OcclusionPreviousWorldToProjection < Attribute( "OcclusionPreviousWorldToProjection" ); >;

	// r_occlusion_early 2: everything misses the early cull, so the late prepass draws all that's visible
	int OcclusionRejectEarly < Attribute( "OcclusionRejectEarly" ); >;

	// Most chain texels a side the test reads, as the scene's occlusion cull tests an instance
	#define OCCLUSION_GRID 2

	// Bounding-sphere frustum test - cheaper and slightly looser than an 8-corner OBB test.
	bool SphereInFrustum( float3 center, float radius )
	{
		float4x4 vp = ClutterWorldToProjection;

		bool ortho = abs( vp[3].x ) < 1e-5 && abs( vp[3].y ) < 1e-5 && abs( vp[3].z ) < 1e-5;
		float4 keepAll = float4( 0, 0, 0, 1 );

		// Scaling the X/Y rows narrows the cull frustum.
		float frustumScale = max( ClutterFrustumScale, 1e-3 );
		float4 rowX = vp[0] * frustumScale;
		float4 rowY = vp[1] * frustumScale;

		float4 planes[6] =
		{
			vp[3] + rowX, // left
			vp[3] - rowX, // right
			vp[3] + rowY, // bottom
			vp[3] - rowY, // top
			ortho ? keepAll : vp[2],             // near
			ortho ? keepAll : ( vp[3] - vp[2] ), // far
		};

		[unroll]
		for ( int i = 0; i < 6; i++ )
		{
			// Normalize for a true signed distance; the keepAll plane has a zero normal, so skip it.
			float len = length( planes[i].xyz );
			if ( len < 1e-6 )
				continue;

			float dist = ( dot( planes[i].xyz, center ) + planes[i].w ) / len;
			if ( dist < -radius )
				return false;
		}
		return true;
	}

	// Tested as the box around the sphere, so an instance's result doesn't depend on how it's turned
	bool HiddenLastFrame( float3 center, float radius )
	{
		// The mip count is zero without last frame's depth
		if ( OcclusionPreviousViewport.z == 0 )
			return false;

		return OcclusionRejectEarly != 0 || Occluded( OcclusionPreviousChain, OcclusionPreviousViewport, OcclusionPreviousDepthRange, OcclusionPreviousWorldToProjection, center, radius.xxx, OCCLUSION_GRID );
	}

	bool HiddenNow( float3 center, float radius )
	{
		return Occluded( OcclusionDepthChain, OcclusionViewport, OcclusionDepthRange, OcclusionWorldToProjection, center, radius.xxx, OCCLUSION_GRID );
	}

	// The late prepass draws only what the early one culled, so both have to agree on last frame's result: they test the
	// same depth, and the test is precise
	bool OcclusionCulled( float3 center, float radius )
	{
		#if D_OCCLUSION_PHASE == 1
			return HiddenLastFrame( center, radius );
		#elif D_OCCLUSION_PHASE == 2
			return !HiddenLastFrame( center, radius ) || HiddenNow( center, radius );
		#elif D_OCCLUSION_PHASE == 3
			return HiddenNow( center, radius );
		#else
			return false;
		#endif
	}

	// Matches the native LOD metric: screen coverage of a 0.5-radius sphere, then walk switch distances.
	int ComputeLod( float3 worldPos, float scale )
	{
		float dist = length( worldPos - ClutterLodCameraPos );
		float tanHalf = max( ClutterLodTanHalfFov, 1e-5 );
		// Orthographic coverage depends on the view width, not distance from the camera.
		float screen = ClutterLodOrthoWidth > 0.0
			? saturate( 1.0 / ClutterLodOrthoWidth )
			: saturate( 0.5 / max( dist * tanHalf, 1e-5 ) );
		float pixels = screen * ClutterLodViewportWidth;
		float metric = ( pixels > 0.0 ) ? ( 50.0 / pixels ) : 0.0;

		int lod = max( ClutterLodCount - 1, 0 );
		[loop]
		while ( lod > 0 )
		{
			float d = ClutterLodSwitchDistances[lod] * scale;
			if ( d > 0.0 && d < metric )
				break;
			lod--;
		}
		return lod;
	}

	void AppendLod( int lod, TransformBufferData_t t )
	{
		switch ( lod )
		{
			case 0: VisibleLod0.Append( t ); break;
			case 1: VisibleLod1.Append( t ); break;
			case 2: VisibleLod2.Append( t ); break;
			default: VisibleLod3.Append( t ); break;
		}
	}

	[numthreads( 64, 1, 1 )]
	void MainCs( uint3 vThreadId : SV_DispatchThreadID )
	{
		uint id = vThreadId.x;
		if ( id >= (uint)InstanceCount )
			return;

		float4 sphere = AllInstanceSpheres[id]; // xyz = world center, w = world radius
		if ( sphere.w < 0.0 ) // Free tile slot.
			return;

		if ( !SphereInFrustum( sphere.xyz, sphere.w ) || OcclusionCulled( sphere.xyz, sphere.w ) )
			return;

		// Only the full transform is fetched once an instance survives.
		float scale = ( ClutterModelRadius > 1e-6 ) ? ( sphere.w / ClutterModelRadius ) : 1.0;
		int lod = ComputeLod( sphere.xyz, scale );

		AppendLod( lod, AllInstances[id] );
	}
}
