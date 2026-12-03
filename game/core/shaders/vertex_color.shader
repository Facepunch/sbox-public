// Vertex colour is converted from sRGB before interpolation. Lighting follows vr_shared_standard_ps_code.fxc
// with the geometric normal and zero roughness.
import sbox.surface.v1;


public struct VertexColorPaint
{
	public float4 Color : COLOR0;
}

[Features( FeatureSet.Sbox ), VertexLayout( VertexLayout.Standard ), Stream( Stream.Color ),
	AttributeExpression( "DoNotCastShadows", "F_DO_NOT_CAST_SHADOWS" ), ShaderFlag( "SupportsMappingDimensions" ), AttributeExpression( "renderbackfaces", "F_RENDER_BACKFACES" )]
public struct VertexColor : ISurface
{
	[Sampler( Filter.Trilinear, Address.Wrap )] SamplerState g_VertexColorTrilinear;

	typealias Varyings = VertexColorPaint;

	[Group( "Color" ), Opacity, Pack( TextureFormat.DXT1 ), Channel( Mask.RGB, Inputs.Color ), TextureAttribute( "RepresentativeTexture" )] Texture2D Color;
	[Group( "Color", 10, 20 ), Color] float3 ColorTint = float3( 1, 1, 1 );
	[Group( "Color", 10, 30 ), Range( 0, 1 )] float ModelTintAmount = 1;
	[Group( "Fade", 400, 10 ), Range( 1, 16 )] float FadeExponent = 1;
	[Group( "Texture Coordinates", 80, 10 ), Range( 0, 100 )] float2 TexCoordScale = float2( 1, 1 );
	[Group( "Texture Coordinates" ), Order( 20 ), Range( -1, 1 )] float2 TexCoordOffset;
	[Group( "Texture Coordinates" ), Order( 30 ), Range( -10, 10 )] float2 TexCoordScrollSpeed;
	[Group( "Metalness", 27, 20 ), Range( 0, 1 )] float Metalness;
	[Group( "Fog", 300 )] bool FogEnabled = true;
	[Group( "Ambient Occlusion", 40 ), Input( Inputs.AmbientOcclusion, "Ambient Occlusion", 40, 10 ), InputDefault( Inputs.AmbientOcclusion, 1.0, 1.0, 1.0 ), Pack( TextureFormat.ATI1N ), Channel( Mask.R, ChannelOp.Box3, Inputs.AmbientOcclusion )] Texture2D AmbientOcclusion;

	/// Interpolate in linear colour space.
	public void Vertex( inout WorldVertexInput v, inout Varyings values )
	{
		values.Color.rgb = SrgbGammaToLinear( values.Color.rgb );
	}

	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		float2 uv = i.Uv * TexCoordScale + TexCoordOffset + TexCoordScrollSpeed * i.Time;
		o.Albedo = i.Sample( Color, uv ).rgb * i.Varyings.Color.rgb * i.VertexTint.rgb;
		o.Opacity = pow( i.VertexTint.a, FadeExponent );
		o.Roughness = 0;
		o.Metalness = Metalness;
		o.AmbientOcclusion = i.Sample( AmbientOcclusion, uv, g_VertexColorTrilinear ).r;
	}
}
