// The terrain renderer supplies the maps and layer settings as draw attributes. The surface uses
// ShadingModelStandard::Shade conventions for lighting and fog.
import sbox.surface.v1;
import terrain.terrain_surface_layers;

/// Grid position within the meshlet.
public struct TerrainVertex
{
	float3 PositionAndLod : POSITION;
}

/// Layer filtering uses derivatives of terrain-local position.
public struct TerrainVaryings
{
	float3 LocalPosition;
}

[Features( FeatureSet.None ), ClipDistances( 1 )]
public struct Terrain : ISurface
{
	[Attribute( "D_GRID" ), Specialized] int TerrainGrid = 0;

	typealias VertexInput = TerrainVertex;
	typealias Varyings = TerrainVaryings;

	public SurfaceVertex BuildVertex( VertexInput v, VertexStageInput s, out Varyings varyings )
	{
		TerrainData terrain = TerrainInfo();
		Texture2D heightMap = TerrainTexture( terrain.HeightMapTexture );

		float lod;
		float3 local = Terrain_ClipmapMeshlet( v.PositionAndLod.xy, g_TerrainMeshlets[s.InstanceId], heightMap, terrain.UnitsPerTexel, lod );
		local.z *= terrain.HeightScale;

		if ( TerrainGrid == 0 && TerrainVertexDisplacement && !TerrainShadowPass && terrain.ControlMapTexture != 0 )
			local += TerrainDisplacement( local, terrain, heightMap );

		// Every pass clips the heightmap edge. The grid variant skips painted holes.
		float2 uv = TerrainLocalToUv( local.xy );
		float keep = min( min( uv.x, 1.0 - uv.x ), min( uv.y, 1.0 - uv.y ) );
		if ( TerrainGrid == 0 && TerrainHasHoles && terrain.ControlMapTexture != 0 && keep >= 0.0 )
		{
			float4 holeWeights;
			uint4 holeBits = TerrainGatherControlQuad( uv, holeWeights );
			float holes = 0.0;
			if ( CompactTerrainMaterial::Decode( holeBits.x ).IsHole ) holes += holeWeights.x;
			if ( CompactTerrainMaterial::Decode( holeBits.y ).IsHole ) holes += holeWeights.y;
			if ( CompactTerrainMaterial::Decode( holeBits.z ).IsHole ) holes += holeWeights.z;
			if ( CompactTerrainMaterial::Decode( holeBits.w ).IsHole ) holes += holeWeights.w;
			keep = min( keep, 0.5 - holes );
		}

		SurfaceVertex o = {};
		o.Position = mul( terrain.Transform, float4( local, 1.0 ) ).xyz;
		o.Normal = TerrainWorldNormal( uv, o.TangentU, o.TangentV );
		o.Uv = uv;
		o.ClipDistance.x = keep;
		varyings.LocalPosition = local;
		return o;
	}

	public void Evaluate( SurfaceInput<Varyings> i, inout SurfaceOutput o )
	{
		float2 local = i.Varyings.LocalPosition.xy;
		float2 uv = TerrainLocalToUv( local );
		float2 localDdx = i.VaryingsDdx.LocalPosition.xy;
		float2 localDdy = i.VaryingsDdy.LocalPosition.xy;

		TerrainSample p = TerrainSample::Init();
		if ( TerrainGrid != 0 )
		{
			TerrainProcGrid( local, localDdx, localDdy, p.Albedo, p.Roughness );
		}
		else if ( TerrainInfo().ControlMapTexture != 0 )
		{
			float4 weights;
			uint4 bits = TerrainGatherControlQuad( uv, weights );
			p = TerrainSplatControlQuad( local, localDdx, localDdy, bits, weights );
		}

		float3 tangentU, tangentV;
		float3 normal = TerrainWorldNormal( uv, tangentU, tangentV );

		o.Albedo = p.Albedo;
		o.Roughness = p.Roughness;
		o.Metalness = p.Metalness;
		o.AmbientOcclusion = p.AmbientOcclusion;
		o.Normal = TransformNormal( p.Normal, normal, tangentU, tangentV );
	}
}
