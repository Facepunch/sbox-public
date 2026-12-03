// vertex_tint: standard PBR (colour, normal, roughness, metalness, ambient occlusion, tint mask) tinted by the mesh's
// vertex colours where the tint mask is white, so trimsheet props can colour their parts per vertex while sharing one
// material, with a detail normal blended over the normal map. A surface: the vertex colour is its Varyings, made linear
// per vertex and interpolated to Evaluate.
import sbox.surface.v1;

public struct VertexTintPaint
{
	public float4 Color : COLOR0;
}

[Features( FeatureSet.Common ), VertexLayout( VertexLayout.Common ), Stream( Stream.Color )]
public struct VertexTint : ISurface
{
	typealias Varyings = VertexTintPaint;

	[Srgb, Input( Inputs.Color, "Material", 10, 10 ), InputSpace( Inputs.Color, ColorSpace.Srgb ), Suffix( Inputs.Color, "_color" ), InputDefault( Inputs.Color, 1.0, 1.0, 1.0 ), Pack( TextureFormat.BC7 ), Channel( Mask.RGB, Inputs.Color )] Texture2D Color;
	[Input( Inputs.Normal, "Material", 10, 20 ), Process( Inputs.Normal, ImageOp.NormalizeNormals ), Suffix( Inputs.Normal, "_normal" ), InputDefault( Inputs.Normal, 0.5, 0.5, 1.0 ),
		Input( Inputs.TintMask, "Material", 10, 70 ), InputSpace( Inputs.TintMask, ColorSpace.Linear ), Suffix( Inputs.TintMask, "_tint" ), InputDefault( Inputs.TintMask, 1.0 ), Pack( TextureFormat.BC7 ), Channel( Mask.RGB, Inputs.Normal ), Channel( Mask.A, Inputs.TintMask )] Texture2D Normal;
	[Input( Inputs.NormalDetail, "Material", 10, 25 ), Process( Inputs.NormalDetail, ImageOp.NormalizeNormals ), Suffix( Inputs.NormalDetail, "_detail" ), InputDefault( Inputs.NormalDetail, 0, 0, 1 ), Pack( TextureFormat.BC7 ), Channel( Mask.RGB, Inputs.NormalDetail )] Texture2D NormalDetail;
	[Input( Inputs.Roughness, "Material", 10, 30 ), InputSpace( Inputs.Roughness, ColorSpace.Linear ), Suffix( Inputs.Roughness, "_rough" ), InputDefault( Inputs.Roughness, 0.5 ), Input( Inputs.Metalness, "Material", 10, 40 ), InputSpace( Inputs.Metalness, ColorSpace.Linear ), Suffix( Inputs.Metalness, "_metal" ), InputDefault( Inputs.Metalness, 1.0 ),
		Input( Inputs.AmbientOcclusion, "Material", 10, 50 ), InputSpace( Inputs.AmbientOcclusion, ColorSpace.Linear ), Suffix( Inputs.AmbientOcclusion, "_ao" ), InputDefault( Inputs.AmbientOcclusion, 1.0 ), Pack( TextureFormat.BC7 ), Channel( Mask.R, Inputs.Roughness ), Channel( Mask.G, Inputs.Metalness ), Channel( Mask.B, Inputs.AmbientOcclusion )] Texture2D Rma;

	[Group( "Material", 10, 26 ), Range( 0, 1 )] float DetailIntensity = 1;
	[Group( "Material", 10, 27 ), Range( 0.25, 8 )] float DetailScale = 2.5;
	[Group( "Material", 10, 31 ), Range( 0, 1 )] float RoughnessScale = 1;
	[Group( "Material", 10, 41 ), Range( 0, 1 )] float MetalnessScale = 1;

	/// The mesh's colour, linear, as the .shader's vertex stage made it.
	public void Vertex( inout WorldVertexInput v, inout Varyings values )
	{
		values.Color.rgb = SrgbGammaToLinear( values.Color.rgb );
	}

	/// Reoriented normal mapping of two tangent-space normals, both still encoded 0..1.
	static float3 BlendNormals( float3 n1, float3 n2 )
	{
		float3 t = n1 * float3( 2, 2, 2 ) + float3( -1, -1, 0 );
		float3 u = n2 * float3( -2, -2, 2 ) + float3( 1, 1, -1 );
		return normalize( t * dot( t, u ) - u * t.z );
	}

	/// An encoded normal's xy scaled by intensity, still encoded.
	static float3 AdjustNormalIntensity( float3 normal, float intensity )
	{
		normal = normal * 2 - 1;
		normal.xy *= intensity;
		return normal * 0.5 + 0.5;
	}

	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		float3 color = i.Sample( Color, i.Uv ).rgb;
		float4 normal = i.Sample( Normal, i.Uv );
		float3 rma = i.Sample( Rma, i.Uv ).rgb;
		float3 detail = AdjustNormalIntensity( i.Sample( NormalDetail, i.Uv * DetailScale ).rgb, DetailIntensity );

		// The .shader's vertex colour: the object's tint by the mesh's
		float3 tint = i.VertexTint.rgb * i.Varyings.Color.rgb;

		o.Albedo = lerp( color, color * tint, normal.a );
		o.Normal = TransformNormal( BlendNormals( normal.xyz, detail ), i.Normal, i.TangentU, i.TangentV );
		o.Roughness = rma.r * RoughnessScale;
		o.Metalness = rma.g * MetalnessScale;
		o.AmbientOcclusion = rma.b;
		o.TintMask = normal.a;
	}
}
