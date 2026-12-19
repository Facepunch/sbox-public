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
	[numthreads( 8, 8, 1 )]
	[shader( "compute" )] void MainCs( uint3 vDispatchId : SV_DispatchThreadID )
	{
		ReprojectStaleFaces( vDispatchId );
	}
#endif

