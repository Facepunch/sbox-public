// rock.shader with a vertex stage of its own (BuildVertex): the engine's transform written out, the uv passed on as
// a Varying and read with its derivatives, and a clip plane at ClipHeight (below everything by default). Drawn against
// rock.shader, it must draw the same; with ClipHeight raised, only what's above it.
import sbox.surface.v1;

public struct RockStageVertex
{
	float3 Position : POSITION;
	float3 Normal : NORMAL;
	float2 Uv : TEXCOORD0;
	float4 Tangent : TANGENT;
}

public struct RockStageVaryings
{
	float2 Uv;
	nointerpolation uint Instance;
}

[ClipDistances( 1 )]
public struct RockStage : ISurface
{
	typealias VertexInput = RockStageVertex;
	typealias Varyings = RockStageVaryings;

	[Group( "Color" ), Srgb, Opacity] Texture2D Color;
	[Group( "Normal" )] Texture2D Normal;
	[Group( "Roughness" )] Texture2D Rma;
	[Group( "Color" )] float3 Tint = float3( 1, 1, 1 );
	[Group( "Roughness" ), Range( 0, 2 )] float RoughnessScale = 1;
	[Group( "Clip" )] float ClipHeight = -100000;

	public SurfaceVertex BuildVertex( VertexInput v, VertexStageInput s, out Varyings varyings )
	{
		SurfaceVertex o = {};
		o.Position = mul( s.ObjectToWorld, float4( v.Position, 1 ) );
		o.Normal = normalize( mul( (float3x3)s.ObjectToWorld, v.Normal ) );
		float3 u = mul( (float3x3)s.ObjectToWorld, v.Tangent.xyz );
		o.TangentU = normalize( u - o.Normal * dot( u, o.Normal ) );
		o.TangentV = cross( o.Normal, o.TangentU ) * v.Tangent.w;
		o.Uv = v.Uv;
		o.ClipDistance.x = o.Position.z - ClipHeight;

		varyings.Uv = v.Uv;
		varyings.Instance = s.InstanceId;
		return o;
	}

	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		// The colour with the Varying's own derivatives, the rest as rock.shader reads them
		float4 color = i.SampleGrad( Color, i.Varyings.Uv, i.VaryingsDdx.Uv, i.VaryingsDdy.Uv );
		float3 rma = i.Sample( Rma, i.Uv ).rgb;
		float2 n = i.Sample( Normal, i.Uv ).xy * 2 - 1;

		o.Albedo = color.rgb * Tint * i.VertexTint.rgb * ( i.Varyings.Instance == 0 ? 1.0 : 0.5 );
		o.Opacity = color.a;
		o.Roughness = saturate( rma.r * RoughnessScale );
		o.Metalness = rma.g;
		o.AmbientOcclusion = rma.b;
		o.Normal = i.ToWorld( float3( n, sqrt( saturate( 1 - dot( n, n ) ) ) ) );
	}
}
