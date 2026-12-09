// A compute shader. Run it with new ComputeShader( "shaders/<this file's name>.shader" ), dispatching enough 8x8 groups to
// cover the output: the last ones overhang it, so threads outside it return. Its globals bind by their names.
import sbox.compute.v1;

RWTexture2D<float4> Result;

[numthreads( 8, 8, 1 )]
[shader( "compute" )]
void MainCs( uint3 id : SV_DispatchThreadID )
{
	uint width, height;
	Result.GetDimensions( width, height );
	if ( id.x >= width || id.y >= height ) return;

	Result[id.xy] = float4( id.x & id.y, ( id.x & 15 ) / 15.0, ( id.y & 15 ) / 15.0, 0.0 );
}
