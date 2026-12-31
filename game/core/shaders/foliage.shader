import sbox.surface.v1;

[StreamWhen( Stream.Color, "Animation == 1" ), ShaderFlagIf( "alphatest", "UseAlphaTest" ), ShaderFlagIf( "AnimatesVertices", "Animation" ),
	ShaderFlag( "VertexNeedsPropOrigin" ), AttributeExpression( "DoNotCastShadows", "F_DO_NOT_CAST_SHADOWS" ), ShaderFlag( "SupportsMappingDimensions" ),
	AttributeExpression( "renderbackfaces", "RenderBackfaces" )]
public struct Foliage : ISurface
{
	[Group( "Rendering" ), Feature( "F_ALPHA_TEST" ), AlphaTest] bool UseAlphaTest;
	[Group( "Foliage Animation" ), Feature( "F_FOLIAGE_ANIMATION" ), Options( "None | Vertex Color Based | Trunk Only" ), Range( 0, 2 )] int Animation;
	[Group( "Rendering" ), Feature( "F_TRANSMISSIVE" )] bool Transmissive;
	[Group( "Rendering" ), Feature( "F_GRAZING_FADE" )] bool GrazingFade;
	[Group( "Rendering" ), Feature( "F_RENDER_BACKFACES" ), TwoSided] bool RenderBackfaces;

	// The common inputs: colour with opacity, normal with tint mask, roughness/metalness/occlusion/transmission
	[Group( "Material", 10 ), Opacity, TextureAttribute( "RepresentativeTexture" )] Texture2D Color;
	[Group( "Material", 10 )] Texture2D Normal;
	[Group( "Material", 10 )] Rma Rma;
	[Group( "Material", 10, 90 ), Source( "g_flTintColor" ), Color] float3 TintColor = float3( 1, 1, 1 );
	[Group( "Fog", 300 )] bool FogEnabled = true;

	[Group( "Foliage" ), Range( 0, 1 ), ShowIf( "Transmissive != 0" )] float WrapAmount = 0.5;
	[Group( "Foliage" ), Range( 0, 1 ), ShowIf( "Transmissive != 0" )] float WrapStrength = 0.3;
	[Group( "Foliage" ), Range( 0, 2 )] float RimStrength = 0;
	[Group( "Foliage" ), Range( 1, 8 )] float RimPower = 4;
	[Group( "Foliage" ), Range( 0, 0.5 )] float AmbientBoost = 0;
	[Group( "Foliage" ), Range( 100, 2000 )] float DetailFadeDistance = 500;
	[Group( "Foliage" ), Range( 0, 1 )] float MinRoughness = 0.5;
	[Group( "Foliage" ), Range( 0, 0.5 )] float NormalVariation = 0.1;
	[Group( "Foliage" ), Range( 0, 1 )] float GrassNormalUp = 0;
	[Group( "Foliage" ), Range( 0, 1 )] float SpecularOcclusion = 0;   // Retained for material compatibility.

	[Group( "Material", 10 ), When( "Transmissive" ), Input( Inputs.TransmissiveColor, "Material", 10, 60 ), Channel( Mask.RGB, Inputs.TransmissiveColor )] Texture2D TransmissiveColor;
	[Group( "Transmissive" ), Range( 0, 10 ), ShowIf( "Transmissive != 0" )] float TransmissionScale = 1;

	// Relax the cutoff with distance to avoid popping between LODs.
	[Group( "Translucent" ), Range( 0.01, 0.99 ), ShowIf( "UseAlphaTest != 0" )] float AlphaTestReference = 0.5;
	[Group( "Translucent" ), Range( 0, 1 ), ShowIf( "UseAlphaTest != 0" )] float AntiAliasedEdgeStrength = 1;   // Retained for material compatibility.
	[Group( "Alpha Test" ), Range( 0, 5000 ), ShowIf( "UseAlphaTest != 0" )] float AlphaDistanceStart = 500;
	[Group( "Alpha Test" ), Range( 0, 10000 ), ShowIf( "UseAlphaTest != 0" )] float AlphaDistanceEnd = 2000;

	// Leaf cards fade out as they turn edge-on (F_GRAZING_FADE)
	[Group( "Grazing Fade" ), Range( 0, 1 ), ShowIf( "GrazingFade != 0" )] float GrazingFadeStart = 0.5;
	[Group( "Grazing Fade" ), Range( 0, 1 ), ShowIf( "GrazingFade != 0" )] float GrazingFadeEnd = 0.1;

	// Vertex red and green scale edge and branch bending. Blue sets the phase.
	[Group( "Foliage Animation", 10 ), Subgroup( "Detail" ), Range( 0.1, 5 ), ShowIf( "Animation == 1" )] float EdgeFrequency = 1;
	[Group( "Foliage Animation", 10 ), Subgroup( "Detail" ), Range( 0, 1 ), ShowIf( "Animation == 1" )] float EdgeAmplitude = 0.1;
	[Group( "Foliage Animation", 10 ), Subgroup( "Detail" ), Range( 0.1, 5 ), ShowIf( "Animation == 1" )] float BranchFrequency = 0.5;
	[Group( "Foliage Animation", 10 ), Subgroup( "Detail" ), Range( 0, 1 ), ShowIf( "Animation == 1" )] float BranchAmplitude = 0.1;
	[Group( "Foliage Animation", 20 ), Subgroup( "Trunk" ), Range( 0, 25 ), ShowIf( "Animation != 0" )] float SwayStrength = 1;
	[Group( "Foliage Animation", 20 ), Subgroup( "Trunk" ), Range( 0, 10 ), ShowIf( "Animation != 0" )] float SwaySpeed = 1;

	public void Evaluate( SurfaceInput i, inout SurfaceOutput o )
	{
		float4 color = i.Sample( Color, i.Uv );
		float4 normal = i.Sample( Normal, i.Uv );
		float4 rma = i.Sample( Rma, i.Uv );

		o.Albedo = color.rgb * TintColor * i.VertexTint.rgb;
		o.Opacity = color.a;
		o.Metalness = rma.g;
		o.Roughness = max( rma.r, MinRoughness );
		o.AmbientOcclusion = rma.b;
		o.ThinSurface = UseAlphaTest;
		o.TintMask = normal.a;

		o.Normal = i.NormalFromMap( normal.xyz );
		o.Normal = normalize( lerp( o.Normal, float3( 0, 0, 1 ), GrassNormalUp ) );

		if ( NormalVariation > 0.0 )
		{
			float2 cell = floor( i.Uv * 2.0 );
			float angle = frac( sin( dot( cell, float2( 12.9898, 78.233 ) ) ) * 43758.5453 ) * 6.283;
			o.Normal = normalize( o.Normal + i.TangentU * cos( angle ) * NormalVariation + i.TangentV * sin( angle ) * NormalVariation );
		}

		// Scale opacity so the pass cutoff falls at the material's distance-adjusted edge. The scale cancels in
		// derivative sharpening.
		float distance = saturate( ( i.ViewDistance - AlphaDistanceStart ) / max( AlphaDistanceEnd - AlphaDistanceStart, 0.001 ) );
		o.Opacity *= i.AlphaReference / max( lerp( AlphaTestReference, 0.1, distance ), 0.001 );

		// Apply the grazing fade to triangle coverage after the alpha cutoff.
		if ( GrazingFade )
			o.Coverage = saturate( ( abs( dot( i.FaceNormal, i.View ) ) - GrazingFadeEnd ) / max( GrazingFadeStart - GrazingFadeEnd, 0.001 ) );

		if ( RimStrength > 0.0 && i.ViewDistance < DetailFadeDistance * 10.0 )
			o.Emission += o.Albedo * pow( 1.0 - saturate( dot( o.Normal, i.View ) ), RimPower ) * RimStrength;

		if ( AmbientBoost > 0.0 )
			o.Emission += o.Albedo * AmbientBoost;

	}

	// Only the sun contributes wrap lighting and back-scattered transmission.
	public float3 SunLight( SurfaceOutput m, SurfaceInput i, LightSample light )
	{
		if ( !Transmissive ) return 0;

		const float boost = 1.5;
		float scatterShadow = lerp( 0.2, 1.0, light.Visibility );
		float3 result = 0;

		if ( WrapStrength > 0.0 )
		{
			float ndl = dot( m.Normal, light.Direction );
			float wrapped = saturate( ( ndl + WrapAmount ) / ( 1.0 + WrapAmount ) );
			result += m.Albedo * light.Color * max( wrapped - saturate( ndl ), 0.0 ) * WrapStrength * light.Attenuation * boost;
		}

		{
			float3 tint = i.Sample( TransmissiveColor, i.Uv ).rgb;
			float3 scatter = normalize( light.Direction + m.Normal * 0.2 );
			float backlit = pow( saturate( dot( i.View, -scatter ) ), 3.0 );
			result += m.Albedo * tint * light.Color * ( backlit + 0.1 ) * light.Attenuation * scatterShadow * TransmissionScale * boost;
		}

		return result;
	}

	// Trunk bending (common/trunk_bending.hlsl) then detail bending (foliage.shader's FoliageDetailBending)
	public float3 Displace( VertexSurfaceInput v )
	{
		float3 position = v.Position;
		if ( Animation == 0 ) return position;

		float bend = position.z * SwayStrength * 0.0001;
		bend *= bend;
		float windStrength = length( v.Wind );
		float3 windDirection = windStrength > 0.01 ? v.Wind / windStrength : float3( 1, 0, 0 );
		float sway = sin( v.Time * SwaySpeed ) + sin( v.Time * SwaySpeed * 0.7 ) * 0.5;
		position.xy += windDirection.xy * bend * ( windStrength + sway );

		const float4 frequencies = float4( 1.975, 0.793, 0.375, 0.193 );
		float branchPhase = v.MeshColor.b + dot( v.ObjectOrigin, 1 );
		float vertexPhase = dot( position, v.MeshColor.b + branchPhase );
		float2 phase = fmod( float2( vertexPhase, branchPhase ), 50000.0 );
		float4 waves = frac( ( v.Time * float2( EdgeFrequency, BranchFrequency ) + phase ).xxyy * frequencies ) * 2.0 - 1.0;
		waves = abs( frac( waves + 0.5 ) * 2.0 - 1.0 );
		waves = waves * waves * ( 3.0 - 2.0 * waves );
		float2 sum = waves.xz + waves.yw;

		float windIntensity = saturate( windStrength * 0.2 );
		float branchBend = 1.0 - abs( dot( normalize( v.Wind + 0.001 ), normalize( float3( position.xy, 0.0 ) + 0.001 ) ) );
		branchBend *= branchBend;

		position += sum.x * v.MeshColor.r * EdgeAmplitude * windIntensity * v.Normal;
		position += sum.y * v.MeshColor.g * BranchAmplitude * windIntensity * float3( 0, 0, 1 );
		position += sum.y * v.MeshColor.g * BranchAmplitude * branchBend * windIntensity * v.Wind;
		return position;
	}
}
