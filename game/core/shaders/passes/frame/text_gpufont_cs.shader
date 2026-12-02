// text_gpufont_cs: a standalone module, the whole shader for Borealis.Vulkan (docs/reference/borealis-standalone-modules.md).
// GpuFontText.cs dispatches this pass for bitmap text, scene text scopes and background-clip text masks.
// HEADER: DevShader = true;
// HEADER: Description = "GPU text rasterization from glyph outlines";

#include "sbox/pass.slangh"

Mode( Default );

#include "sbox/system.slangh"

#include "sbox/ui/text.slangh"

RWTexture2D<float4> TextOutput < Attribute( "TextOutput" ); >;

int MipLevel < Attribute( "MipLevel" ); >;
float4 BaseColor < Attribute( "BaseColor" ); >;			// what fully transparent texels hold, so filtering never drags in black

[numthreads( 8, 8, 1 )]
[shader( "compute" )] void MainCs( uint3 id : SV_DispatchThreadID )
{
	int2 size = int2( TextWidth, TextHeight );
	if ( any( int2( id.xy ) >= max( size >> MipLevel, 1 ) ) )
		return;

	float ps = (float)( 1 << MipLevel );
	float2 p = ( float2( id.xy ) + 0.5 ) * ps;

	TextOutput[id.xy] = TextComposite( p, ps, TextInstanceOffset, TextTileOffset, TextTilesX, size, BaseColor.rgb );
}

