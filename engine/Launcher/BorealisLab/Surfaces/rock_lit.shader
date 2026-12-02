// rock.shader with a light term of its own: wrapped diffuse past the terminator, from every light the engine's light loop
// shades the pixel with. At zero WrapStrength it draws exactly as Rock does.
import sbox.surface.v1;

public struct RockLit : ISurface
{
	[Group( "Color" ), Srgb, Opacity] Texture2D Color;
	[Group( "Normal" )] Texture2D Normal;
	[Group( "Roughness" )] Texture2D Rma;
	[Group( "Color" )] float3 Tint = float3( 1, 1, 1 );
	[Group( "Roughness" ), Range( 0, 2 )] float RoughnessScale = 1;
	[Group( "Wrap" ), Range( 0, 1 )] float WrapAmount = 0.5;
	[Group( "Wrap" ), Range( 0, 2 )] float WrapStrength = 0;

	public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
	{
		float4 color = i.Sample( Color, i.Uv );
		float3 rma = i.Sample( Rma, i.Uv ).rgb;
		float2 n = i.Sample( Normal, i.Uv ).xy * 2 - 1;

		o.Albedo = color.rgb * Tint * i.VertexTint.rgb;
		o.Opacity = color.a;
		o.Roughness = saturate( rma.r * RoughnessScale );
		o.Metalness = rma.g;
		o.AmbientOcclusion = rma.b;
		o.Normal = i.ToWorld( float3( n, sqrt( saturate( 1 - dot( n, n ) ) ) ) );
	}

	public float3 Light( SurfaceOutput m, SurfaceInput i, LightSample light )
	{
		float ndl = dot( m.Normal, light.Direction );
		float wrapped = saturate( ( ndl + WrapAmount ) / ( 1.0 + WrapAmount ) );
		return m.Albedo * light.Color * max( wrapped - saturate( ndl ), 0.0 ) * WrapStrength * light.Attenuation * light.Visibility;
	}
}
