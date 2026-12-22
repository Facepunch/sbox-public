namespace Editor.ShaderGraph;

public static class SurfaceNodes
{
	internal static readonly ShaderInput Normal = new( "Normal", 3, "i.Normal" ) { Description = "World-space normal. Leave empty to use the mesh normal." };
	internal static readonly ShaderInput View = new( "View", 3, "normalize( i.Camera - i.Position )" ) { Description = "Direction toward the viewer in world space. Defaults to the camera." };

	/// <summary>Generate a tangent-space normal from height. Connect the same UVs used to sample the height map. Negative strength inverts the relief.</summary>
	[ShaderNode( IsPure = true, Domain = NodeDomain.Surface ), Category( "Material" ), Alias( "Height to Normal", "Bump Map" )]
	public static ShaderFunction Bump() => new( 3,
		[new( "Height", 1 ), ShaderInput.Uv(), new( "Strength", 1, "0.01" )],
		"""
		float2 u = ddx( Coords ), v = ddy( Coords );
		float2 h = float2( ddx( Height ), ddy( Height ) );
		float determinant = u.x * v.y - u.y * v.x;
		if ( abs( determinant ) < 1e-12 ) return float3( 0, 0, 1 );
		float2 slope = float2( v.y * h.x - u.y * h.y, u.x * h.y - v.x * h.x ) / determinant;
		return normalize( float3( -Strength * slope, 1 ) );
		""" )
	{ UsesScreenDerivatives = true, Output = "Normal" };

	/// <summary>Move vertices along the normal. Height equal to Midlevel gives no motion. Connect Offset to Position Offset.</summary>
	[ShaderNode( IsPure = true, Domain = NodeDomain.Surface ), Category( "Material" ), Alias( "Height Displacement", "Vertex Offset" )]
	public static ShaderFunction Displacement() => new( 3,
		[new( "Height", 1, "0.5" ), new( "Midlevel", 1, "0.5" ), new( "Scale", 1, "1" ), Normal],
		"return Normal * ((Height - Midlevel) * Scale);" )
	{ Output = "Offset" };

	/// <summary>Decode a world-space vector displacement texture. Neutral gray produces zero offset. Connect to Position Offset.</summary>
	[ShaderNode( IsPure = true, Domain = NodeDomain.Surface ), Category( "Material" )]
	public static ShaderFunction VectorDisplacement() => new( 3,
		[new( "Vector", 3, "0.5" ), new( "Midlevel", 1, "0.5" ), new( "Scale", 1, "1" )],
		"return (Vector - Midlevel) * Scale;" )
	{ Output = "Offset" };

	/// <summary>Mask grazing angles on either side of a surface. Facing is zero head-on and one at the silhouette. Adjust Blend to change the falloff.</summary>
	[ShaderNode( IsPure = true, Domain = NodeDomain.Surface ), Category( "Input" ), Alias( "Facing", "Rim Mask" )]
	public static ShaderFunction LayerWeight() => new( 1, [new( "Blend", 1, "0.5" ), Normal, View],
		"""
		float cosine = saturate( abs( dot( Normal, View ) ) / max( length( Normal ) * length( View ), 1e-6 ) );
		float b = clamp( Blend, 0.001, 0.999 );
		return 1.0 - pow( cosine, b < 0.5 ? 2.0 * b : 0.5 / (1.0 - b) );
		""" )
	{ Output = "Facing" };

	/// <summary>Estimate reflection at an air-to-dielectric boundary using Schlick's approximation. Glass has an index of refraction near 1.5.</summary>
	[ShaderNode( IsPure = true, Domain = NodeDomain.Surface ), Category( "Material" ), Title( "Fresnel (IOR)" ), Alias( "Schlick", "Dielectric" )]
	public static ShaderFunction DielectricFresnel() => new( 1, [new( "IOR", 1, "1.5" ), Normal, View],
		"""
		float n = max( IOR, 1.0 );
		float r = (n - 1.0) / (n + 1.0);
		float cosTheta = saturate( abs( dot( Normal, View ) ) / max( length( Normal ) * length( View ), 1e-6 ) );
		return n == 1.0 ? 0.0 : lerp( r * r, 1.0, pow( 1.0 - cosTheta, 5.0 ) );
		""" );

	/// <summary>Pick upward-facing surfaces for snow, moss or dust. Direction controls the side that collects material.</summary>
	[ShaderNode( IsPure = true, Domain = NodeDomain.Surface ), Category( "Material" ), Alias( "Slope Mask", "Snow", "Dust" )]
	public static ShaderFunction DirectionMask() => new( 1,
		[Normal, new( "Direction", [0, 0, 1] ), new( "Threshold", 1, "0.5" ), new( "Softness", 1, "0.1" )],
		"""
		float cosine = dot( Normal, Direction ) / max( length( Normal ) * length( Direction ), 1e-6 );
		return smoothstep( Threshold, Threshold + max( Softness, 1e-5 ), cosine );
		""" );

	/// <summary>Blend two height fields into a transition mask. Use the result as the factor in Blend Material Layers.</summary>
	[ShaderNode( IsPure = true ), Category( "Material" ), Alias( "Height Lerp", "Height Blend" )]
	public static ShaderFunction HeightMask() => new( 1,
		[new( "HeightA", 1 ) { Label = "Height A" }, new( "HeightB", 1 ) { Label = "Height B" },
			new( "Factor", 1, "0.5" ), new( "Softness", 1, "0.1" )],
		"""
		float t = saturate( Factor );
		float difference = saturate( HeightB ) - saturate( HeightA );
		float bias = t + difference * t * (1.0 - t);
		float width = clamp( Softness, 0.00001, 1.0 ) * 0.5;
		return smoothstep( 0.5 - width, 0.5 + width, bias );
		""" );

	/// <summary>Scale a linear color for the Emission input. Strength above one produces HDR values.</summary>
	[ShaderNode( IsPure = true ), Category( "Material" ), Alias( "Glow", "Self Illumination" )]
	public static ShaderFunction Emission() => new( 3,
		[ShaderInput.Rgb( "Color", "1" ), new( "Strength", 1, "1" )],
		"return Color * max( 0.0, Strength );" );

	/// <summary>Highlight abrupt changes in the world normal. Strength controls the sensitivity to small changes across neighboring pixels.</summary>
	[ShaderNode( IsPure = true, Domain = NodeDomain.Surface ), Category( "Material" ), Alias( "Normal Outline", "Crease Mask" )]
	public static ShaderFunction NormalEdges() => new( 1, [Normal, new( "Strength", 1, "2" )],
		"return saturate( length( fwidth( Normal ) ) * Strength );" )
	{ UsesScreenDerivatives = true };

	/// <summary>Attenuate a light over distance. Power 2 gives inverse-square falloff. Radius prevents a singularity near the source.</summary>
	[ShaderNode( IsPure = true ), Category( "Material" ), Alias( "Attenuation", "Inverse Square" )]
	public static ShaderFunction LightFalloff() => new( 1,
		[new( "Distance", 1, "1" ), new( "Strength", 1, "1" ), new( "Radius", 1, "0.1" ), new( "Power", 1, "2" )],
		"return Strength / pow( max( abs( Distance ), max( Radius, 0.0001 ) ), clamp( Power, 0.0, 8.0 ) );" );
}
