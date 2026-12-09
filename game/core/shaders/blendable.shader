// ShaderVersion 1 packs roughness alongside the hemi-octahedral normal.
// HEADER: Version = 1;
import sbox.surface.v1;


public struct BlendablePaint
{
	public float4 Blend : TEXCOORD4;   // VertexPaintBlendParams: layers B, C and D's amounts
	public float4 Paint : TEXCOORD5;   // VertexPaintTintColor
}

// One blendable layer's textures and values. Each instance's inputs and keys carry its letter (ColorB, g_flTintColorB).
public struct BlendLayer
{
	[Channel( Mask.RGB, Inputs.Color ), Channel( Mask.A, Inputs.TintMask )] Texture2D Color;
	[Process( Inputs.Roughness, ImageOp.Inverse ), InputDefault( Inputs.Roughness, 0.5, 0.5, 0.5 ), Channel( Mask.RGBA, ChannelOp.HemiOctIsoRoughness, Inputs.Normal, Inputs.Roughness )] Texture2D Normal;
	[Channel( Mask.R, Inputs.Metalness ), Channel( Mask.G, Inputs.AmbientOcclusion ), Channel( Mask.B, Inputs.BlendMask )] Texture2D Rma;
	[Order( 80 ), Source( "g_flTintColor" ), Color] float3 TintColor = 1;
	[Order( 90 ), Range( 0.1, 1 )] float BlendSoftness = 0.5;
	[Order( 100 ), Range( 0, 10 )] float2 TexCoordScale = 1;
}

[Stream( Stream.VertexPaintBlend ), Stream( Stream.VertexPaintTint ), VertexLayout( VertexLayout.Common ), VertexPaint( ExtraLayers ), ShaderFlag( "SupportsMappingDimensions" )]
public struct Blendable : ISurface
{
	// Match the native default sampler for blendable materials.
	[Sampler( Filter.Anisotropic, Address.Wrap )] SamplerState g_BlendableFiltering;

	typealias Varyings = BlendablePaint;

	[Group( "Number Of Blendable Layers" ), Feature( "F_MULTIBLEND" ), Options( "1 Layers | 2 Layers | 3 Layers | 4 Layers" ), Range( 0, 3 )] int ExtraLayers;   // layers past A
	[Group( "Use Tint Masks In Vertex Paint" ), Feature( "F_USE_TINT_MASKS_IN_VERTEX_PAINT" )] bool TintMasksInVertexPaint;
	[Source( "ShaderVersion" )] int Version = 1;
	[Group( "Fog", 300 )] bool FogEnabled = true;

	// A is the base: it blends over nothing and keeps the mesh's texture coordinates
	[Group( "Material A", 10 ), Hide( BlendSoftness, TexCoordScale ), TextureAttribute( Color, "RepresentativeTexture" )] BlendLayer A;
	[Group( "Material B", 10 ), When( "ExtraLayers >= 1" ), Source( TexCoordScale, "g_vTexCoordScale2" )] BlendLayer B;
	[Group( "Material C", 10 ), When( "ExtraLayers >= 2" ), Source( TexCoordScale, "g_vTexCoordScale3" )] BlendLayer C;
	[Group( "Material D", 10 ), When( "ExtraLayers >= 3" ), Source( TexCoordScale, "g_vTexCoordScale4" )] BlendLayer D;

	// Meshes without vertex paint need a neutral tint.
	public void Vertex( inout WorldVertexInput v, inout Varyings values )
	{
		if ( values.Paint.w == 0 ) values.Paint = 1;
	}

	// Legacy RMA stores roughness in red and the blend mask in alpha.
	// Version 1 reads roughness from the normal map's blue channel and the mask from the RMA map's blue channel.
	SurfaceOutput Layer( SurfaceInput<Varyings> i, BlendLayer layer, out float mask )
	{
		float2 uv = i.Uv * layer.TexCoordScale;
		float4 c = i.Sample( layer.Color, uv, g_BlendableFiltering );
		float4 n = i.Sample( layer.Normal, uv, g_BlendableFiltering );
		float4 r = i.Sample( layer.Rma, uv, g_BlendableFiltering );

		SurfaceOutput m = SurfaceOutput.For( i );
		m.Albedo = c.rgb;

		// Both normal encodings share the world-space transform to limit register pressure during decal
		// shading.
		bool packed = Version >= 1;
		float2 d = float2( n.r + n.g - 1.00392163, n.r - n.g );
		float3 t = normalize( packed ? float3( d, 1.0 - abs( d.x ) - abs( d.y ) ) : 2.0 * n.rgb - 1.0 );
		t.y = -t.y;
		m.Normal = normalize( t.x * normalize( i.TangentU ) + t.y * normalize( i.TangentV ) + t.z * i.Normal );
		m.Roughness = packed ? n.b : r.r;
		m.Metalness = packed ? r.r : r.g;
		m.AmbientOcclusion = packed ? r.g : r.b;
		mask = packed ? r.b : r.a;

		m.TintMask = c.a;
		float3 tint = layer.TintColor * i.VertexTint.rgb;
		if ( TintMasksInVertexPaint ) tint *= i.Varyings.Paint.rgb;
		m.Albedo = lerp( m.Albedo, m.Albedo * tint, m.TintMask );
		return m;
	}

	// blendable.shader's ComputeBlendWeight
	static float Weight( float amount, float softness, float reveal )
	{
		float scaled = amount * ( 1.0 + softness * 2.0 ) - softness;
		return 1.0 - saturate( ( reveal - ( scaled - softness ) ) / ( softness * 2.0 ) );
	}

	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		float mask;
		o = Layer( i, A, mask );

		if ( ExtraLayers >= 1 && i.Varyings.Blend.r > 0.0 )
		{
			SurfaceOutput b = Layer( i, B, mask );
			o = SurfaceOutput.LerpBase( o, b, Weight( i.Varyings.Blend.r, B.BlendSoftness, mask ) );
		}

		if ( ExtraLayers >= 2 && i.Varyings.Blend.g > 0.0 )
		{
			SurfaceOutput c = Layer( i, C, mask );
			o = SurfaceOutput.LerpBase( o, c, Weight( i.Varyings.Blend.g, C.BlendSoftness, mask ) );
		}

		if ( ExtraLayers >= 3 && i.Varyings.Blend.b > 0.0 )
		{
			SurfaceOutput d = Layer( i, D, mask );
			o = SurfaceOutput.LerpBase( o, d, Weight( i.Varyings.Blend.b, D.BlendSoftness, mask ) );
		}

		if ( !TintMasksInVertexPaint ) o.Albedo *= i.Varyings.Paint.rgb;
		o.Opacity = 1;
	}
}
