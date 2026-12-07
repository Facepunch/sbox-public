// Draw the energy removed from wide, isolated highlights into the gathered lens layer.
#include "sbox/pass.slangh"
Mode( Default );
#include "sbox/post/dof_aperture.slangh"

StructuredBuffer<LensHighlight> Highlights < Attribute("Highlights"); >;
Texture2D Covered < Attribute("CoveredLayer"); >;
Texture2D Guide < Attribute("LayerGuide"); >;
bool IsFront < Attribute("IsFront"); >;

RenderState( CullMode, NONE );
RenderState( DepthEnable, false );
RenderState( DepthWriteEnable, false );
RenderState( BlendEnable, true );
RenderState( SrcBlend, ONE );
RenderState( DstBlend, ONE );

struct Sprite
{
    float4 position : SV_Position;
    nointerpolation float3 centerRadius : TEXCOORD0;
    nointerpolation float3 energy : TEXCOORD1;
};

[shader( "vertex" )] Sprite MainVs( uint vertex : SV_VertexID, uint instance : SV_InstanceID )
{
    static const float2 corners[] = { float2(-1,-1), float2(1,-1), float2(-1,1),
                                      float2(-1,1), float2(1,-1), float2(1,1) };
    LensHighlight h = Highlights[instance];
    float2 uv = ( h.positionRadius.xy + corners[vertex] * ( h.positionRadius.z * ApertureExtent() + 1.0f ) ) * InvDimensions;
    Sprite o;
    o.position = float4( uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f, 0, 1 );
    o.centerRadius = h.positionRadius.xyz;
    o.energy = h.energy.rgb;
    return o;
}

[shader( "pixel" )] float4 MainPs( Sprite i ) : SV_Target0
{
    float radius = i.centerRadius.z;
    float area;
    float distance = ApertureDistance( i.position.xy - i.centerRadius.xy, i.centerRadius.xy * InvDimensions, area );
    float mask = saturate( radius - distance + 0.5f );
    int3 pixel = int3( i.position.xy, 0 );
    float coverage = Covered.Load( pixel ).a;
    float receiverRadius = Guide.Load( pixel ).a / max( coverage, 1e-5f );
    float separation = IsFront ? receiverRadius - radius : radius - receiverRadius;
    mask *= 1.0f - coverage * smoothstep( 1.0f, 3.0f, separation );
    return float4( i.energy * ( mask / (area * radius * radius) ), 0 );
}
