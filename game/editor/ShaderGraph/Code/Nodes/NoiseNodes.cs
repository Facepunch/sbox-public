namespace Editor.ShaderGraph;

public static class NoiseNodes
{
	// Unit scale preserves legacy graphs. An unconnected coordinate uses the mesh's first UV set.
	private static ShaderFunction Noise( string function ) => new( 1,
		[ShaderInput.Uv(), new( "Scale", 1, "1" )],
		$"return {function}( Coords * Scale );", "sbox/procedural.slangh" );

	/// <summary>Smoothly interpolate random values on a square grid.</summary>
	[ShaderNode, Category( "Texture/Noise" )]
	public static ShaderFunction ValueNoise() => Noise( "ValueNoise" );

	/// <summary>Signed, continuous gradient noise on a triangular grid.</summary>
	[ShaderNode, Category( "Texture/Noise" )]
	public static ShaderFunction SimplexNoise() => Noise( "Simplex2D" );

	/// <summary>Hash each coordinate into a scalar for a TV static pattern.</summary>
	[ShaderNode, Category( "Texture/Noise" )]
	public static ShaderFunction FuzzyNoise() => Noise( "FuzzyNoise" );

	/// <summary>Distance to the nearest cell point. Worley inverts the distance for bright cell centers.</summary>
	[ShaderNode, Category( "Texture/Noise" ), Alias( "Voronoi Texture", "Worley" )]
	public static ShaderFunction VoronoiNoise() => new( 1,
		[ShaderInput.Uv(),
		 new( "A", 1, "3.1415926", "AngleOffset" ) { Label = "Angle Offset" },
		 new( "B", 1, "10", "CellDensity" ) { Label = "Cell Density" }],
		"""
		float distanceToCell = VoronoiNoise( Coords, A, B );
		return Worley ? 1.0 - distanceToCell : distanceToCell;
		""", "sbox/procedural.slangh" ) { Toggle = new( "Worley", false ) { Description = "Invert the distance to the nearest cell so the centers become bright." } };

	/// <summary>Layer up to eight additional octaves of 2D simplex noise. Roughness controls the weight of each finer octave.</summary>
	[ShaderNode, Category( "Texture/Noise" ), Alias( "Noise Texture", "Fractal Brownian Motion", "fBM" )]
	public static ShaderFunction FractalNoise2D() => new( 1,
		[ShaderInput.Uv(), new( "Scale", 1, "5" ), new( "Detail", 1, "2" ), new( "Roughness", 1, "0.5" )],
		"""
		float2 uv = Coords * Scale;
		float sum = Simplex2D( uv );
		float weight = 1;
		float amplitude = 1;
		float detail = clamp( Detail, 0, 8 );
		float roughness = saturate( Roughness );
		for ( int octave = 0; octave < detail && roughness > 0; ++octave )
		{
		    uv *= 2;
		    amplitude *= roughness;
		    float contribution = amplitude * saturate( detail - octave );
		    sum += contribution * Simplex2D( uv );
		    weight += contribution;
		}
		return saturate( 0.5 + 0.5 * sum / weight );
		""", "sbox/procedural.slangh" );
}
