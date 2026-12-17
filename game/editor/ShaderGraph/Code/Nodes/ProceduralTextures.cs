namespace Editor.ShaderGraph;

public static class ProceduralTextures
{
	/// <summary>Generate a brick mask. Mortar is measured in fractions of a brick and Offset staggers alternate rows.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture" ), Alias( "Brick Wall", "Tiles" )]
	public static ShaderFunction BrickTexture() => new( 1,
		[ShaderInput.Uv(), new( "Count", [5, 10] ), new( "Mortar", 2, "0.06" ), new( "Offset", 1, "0.5" ), new( "Feather", 1, "0.015" )],
		"""
		float2 cell = Coords * Count;
		cell.x += Offset * step( 0.5, frac( floor( cell.y ) * 0.5 ) );
		float2 edge = 0.5 - abs( frac( cell ) - 0.5 ) - saturate( Mortar ) * 0.5;
		float d = min( edge.x, edge.y );
		return Feather > 0.0 ? smoothstep( 0.0, Feather, d ) : step( 0.0, d );
		""" )
	{ Output = "Mask" };

	/// <summary>Build a colorful interference pattern. Depth controls the number of distortions, up to eight.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture" )]
	public static ShaderFunction MagicTexture() => new( 3,
		[new( "Vector", 3, "float3( i.Uv, 0.0 )" ), new( "Scale", 1, "5" ), new( "Distortion", 1, "1" ), new( "Depth", 1, "3" ) { DragStep = 1 }],
		"""
		float3 p = Vector * Scale;
		float3 phase = float3( p.x + p.y + p.z, p.x - p.y + p.z, p.z - p.x - p.y );
		float3 wave = sin( phase );
		int count = int( clamp( Depth, 0.0, 8.0 ) );
		for ( int i = 0; i < count; ++i )
		    wave = sin( phase + Distortion * (wave.yzx - wave.zxy) );
		return wave * 0.5 + 0.5;
		""" )
	{ Channels = "RGB" };

	/// <summary>Hash all three components independently of time. Feed in floored coordinates for a constant random value per tile.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/Noise" ), Alias( "Random", "Hash", "White Noise Texture" )]
	public static ShaderFunction WhiteNoise() => new( 1,
		[new( "Vector", 3, "float3( i.Uv, 0.0 )" ), new( "Seed", 1 )],
		"""
		uint3 v = asuint( Vector );
		uint h = v.x * 1597334677u ^ v.y * 3812015801u ^ v.z * 2798796415u ^ asuint( Seed );
		h = (h ^ (h >> 16)) * 2246822519u;
		h = (h ^ (h >> 13)) * 3266489917u;
		return float( (h ^ (h >> 16)) >> 8 ) / 16777216.0;
		""" );

	/// <summary>Smooth 3D value noise. Connect world or object position to wrap a pattern across UV seams.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/Noise" ), Title( "Value Noise 3D" ), Alias( "Volume Noise" )]
	public static ShaderFunction ValueNoise3D() => new( 1,
		[new( "Vector", 3, "float3( i.Uv, 0.0 )" ), new( "Scale", 1, "5" )],
		"""
		float3 p = Vector * Scale;
		float3 f = frac( p );
		f = f * f * (3.0 - 2.0 * f);
		float4 cell = dot( floor( p ), float3( 1, 157, 113 ) ) + float4( 0, 1, 157, 158 );
		float4 lo = frac( sin( cell ) * 43758.5453 );
		float4 hi = frac( sin( cell + 113.0 ) * 43758.5453 );
		float4 z = lerp( lo, hi, f.z );
		float2 y = lerp( z.xy, z.zw, f.y );
		return lerp( y.x, y.y, f.x );
		""" );

	/// <summary>Combine randomly placed Gaussian waves into directional noise. Frequency counts waves per cell. Spread varies their orientation in degrees.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/Noise" ), Alias( "Gabor Texture", "Directional Noise" )]
	public static ShaderFunction GaborNoise() => new( 1,
		[ShaderInput.Uv(), new( "Scale", 1, "5" ), new( "Frequency", 1, "2" ), new( "Degrees", 1 ), new( "Spread", 1, "20" )],
		"""
		float2 p = Coords * Scale;
		float sum = 0.0;
		for ( int y = -1; y <= 1; ++y )
		for ( int x = -1; x <= 1; ++x )
		{
		    float2 cell = floor( p ) + float2( x, y );
		    float3 r = frac( sin( cell.x * float3( 97, 127, 31 ) + cell.y * float3( 23, 89, 179 ) ) * 43758.5453 );
		    float2 delta = p - cell - r.xy;
		    float angle = radians( Degrees + Spread * (2.0 * r.z - 1.0) );
		    float phase = dot( delta, float2( cos( angle ), sin( angle ) ) ) * Frequency;
		    float envelope = saturate( 1.0 - dot( delta, delta ) );
		    sum += envelope * envelope * cos( 6.2831853 * (phase + r.z) );
		}
		return saturate( 0.5 + 0.4 * sum );
		""" );

	/// <summary>Trace borders between nearby Voronoi cells. Width is measured in cell units and Jitter scatters their centers.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/Noise" ), Alias( "Cracks", "Cell Edges" )]
	public static ShaderFunction VoronoiEdges() => new( 1,
		[ShaderInput.Uv(), new( "Scale", 1, "8" ), new( "Width", 1, "0.06" ), new( "Jitter", 1, "1" )],
		"""
		float2 p = Coords * Scale;
		float2 nearest = float2( 10 );
		for ( int y = -1; y <= 1; ++y )
		for ( int x = -1; x <= 1; ++x )
		{
		    float2 cell = floor( p ) + float2( x, y );
		    float2 r = frac( sin( cell.x * float2( 97, 127 ) + cell.y * float2( 23, 89 ) ) * 43758.5453 );
		    float2 d = cell + 0.5 + (r - 0.5) * saturate( Jitter ) - p;
		    float dist = dot( d, d );
		    nearest = float2( min( nearest.x, dist ), min( nearest.y, max( nearest.x, dist ) ) );
		}
		float2 dists = sqrt( nearest );
		return 1.0 - smoothstep( 0.0, max( Width, 0.00001 ), dists.y - dists.x );
		""" );

	/// <summary>Blend ground, horizon and zenith colors along a sky direction. Positive Z is up. Lower Power narrows the horizon band.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture" ), Alias( "Sky Texture", "Hemisphere Gradient" )]
	public static ShaderFunction SkyGradient() => new( 3,
		[new( "Direction", [0, 0, 1] ), new( "Zenith", [0.12f, 0.35f, 0.8f] ) { IsRgb = true },
			ShaderInput.Rgb( "Horizon", "0.9" ), ShaderInput.Rgb( "Ground", "0.08" ), new( "Power", 1, "0.5" )],
		"""
		float z = Direction.z / max( length( Direction ), 1e-6 );
		float t = pow( saturate( abs( z ) ), max( Power, 0.0001 ) );
		return lerp( Horizon, z >= 0.0 ? Zenith : Ground, t );
		""" );

	/// <summary>Draw a circular disc around a direction on the sky. Radius and Feather are angles in degrees. Use the mask for a sun, moon or spotlight.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/Masks" ), Alias( "Sun Disc", "Moon", "Cone Mask" )]
	public static ShaderFunction SunDisk() => new( 1,
		[new( "Direction", [0, 0, 1] ), new( "Axis", [0, 0, 1] ), new( "Radius", 1, "0.27" ), new( "Feather", 1, "0.05" )],
		"""
		float cosine = dot( Direction, Axis ) / max( length( Direction ) * length( Axis ), 1e-8 );
		float inner = cos( radians( clamp( Radius, 0.0, 180.0 ) ) );
		float outer = cos( radians( clamp( Radius + Feather, 0.0, 180.0 ) ) );
		return outer < inner ? smoothstep( outer, inner, cosine ) : step( inner, cosine );
		""" );
}
