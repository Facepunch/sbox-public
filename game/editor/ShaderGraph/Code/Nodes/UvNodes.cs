using System;

namespace Editor.ShaderGraph;

public static class UvNodes
{
	private static readonly ShaderInput Center = new( "Center", 2, "0.5" ) { Description = "Pivot in UV space. The center of a texture is (0.5, 0.5)." };

	/// <summary>Scale, rotate in degrees about Center, then translate coordinates. Connect the output to a texture sampler.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/UV" ), Alias( "UV Transform", "Rotate UV", "UV Mapping" )]
	public static ShaderFunction Mapping() => new( 2,
		[ShaderInput.Uv(), new( "Scale", 2, "1" ), new( "Degrees", 1 ), new( "Offset", 2 ), Center],
		"""
		float2 p = (Coords - Center) * Scale;
		float s, c;
		sincos( radians( Degrees ), s, c );
		return float2( p.x * c - p.y * s, p.x * s + p.y * c ) + Center + Offset;
		""" );

	/// <summary>Scroll a texture at a rate in tiles per second. Connect Time to Seconds. Use a wrapping sampler for seamless repeats.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/UV" ), Title( "Pan UV" ), Alias( "Panner", "UV Scroll" )]
	public static ShaderFunction PanUv() => new( 2, [ShaderInput.Uv(), new( "Speed", [0.1f, 0] ), new( "Seconds", 1 )],
		"return Coords + Speed * Seconds;" );

	/// <summary>Repeat tiles with every other row and column reflected. Negative UVs mirror as well.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/UV" ), Title( "Mirror UV" ), Alias( "Mirrored Repeat" )]
	public static ShaderFunction MirrorUv() => new( 2, [ShaderInput.Uv(), new( "Tiling", 2, "2" )],
		"return 1.0 - abs( frac( Coords * Tiling * 0.5 ) * 2.0 - 1.0 );" );

	/// <summary>Sample the center of each grid cell. Cells gives the horizontal and vertical resolution.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/UV" ), Alias( "Pixelate UV", "Mosaic" )]
	public static ShaderFunction Pixelate() => new( 2, [ShaderInput.Uv(), new( "Cells", 2, "32" ) { IsIndex = true, IntegerDisplay = x => MathF.Round( MathF.Abs( x ) ) }],
		"""
		float2 grid = max( 1.0, round( abs( Cells ) ) );
		return (floor( Coords * grid ) + 0.5) / grid;
		""" );

	/// <summary>Repeat a wedge around the center. Mirror folds each wedge in half for a kaleidoscope pattern.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/UV" ), Alias( "Kaleidoscope", "Polar Repeat" )]
	public static ShaderFunction RadialTiling() => new( 2,
		[ShaderInput.Uv(), Center, new( "Segments", 1, "6" ) { IsIndex = true }, new( "Degrees", 1 )],
		"""
		float2 p = Coords - Center;
		float radius = length( p );
		if ( radius == 0.0 ) return Center;
		float sector = 6.2831853 / max( 1.0, round( Segments ) );
		float angle = (frac( (atan2( p.y, p.x ) - radians( Degrees )) / sector + 0.5 ) - 0.5) * sector;
		if ( Mirror ) angle = abs( angle );
		return Center + radius * float2( cos( angle ), sin( angle ) );
		""" )
	{ Toggle = new( "Mirror", false ) { Description = "Reflect both sides of each sector around its center line." } };

	/// <summary>Twist coordinates inside Radius. Degrees sets the rotation at the center and fades to zero at the boundary.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/UV" ), Alias( "Twist", "Swirl" )]
	public static ShaderFunction Twirl() => new( 2, [ShaderInput.Uv(), Center, new( "Radius", 1, "0.5" ), new( "Degrees", 1, "180" )],
		"""
		float2 p = Coords - Center;
		float angle = radians( Degrees ) * saturate( 1.0 - length( p ) / max( Radius, 0.00001 ) );
		float s, c;
		sincos( angle, s, c );
		return Center + float2( p.x * c - p.y * s, p.x * s + p.y * c );
		""" );

	/// <summary>Distort UVs radially. Positive strength pushes samples outward, negative strength pulls them inward.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/UV" ), Alias( "Spherize", "Barrel", "Pincushion" )]
	public static ShaderFunction LensDistortion() => new( 2, [ShaderInput.Uv(), Center, new( "Strength", 1, "0.25" )],
		"""
		float2 p = Coords - Center;
		return Coords + p * dot( p, p ) * Strength;
		""" );

	/// <summary>Offset UVs with a two-channel flow map. A mid-gray pixel leaves the coordinate unchanged.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/UV" ), Title( "Distort UV" ), Alias( "Flow Map", "Warp", "Refraction UV" )]
	public static ShaderFunction DistortUv() => new( 2, [ShaderInput.Uv(), new( "Flow", 2, "0.5" ), new( "Strength", 1, "0.1" )],
		"return Coords + (Flow * 2.0 - 1.0) * Strength;" );

	/// <summary>Convert a direction to latitude and longitude UVs for a panoramic texture. Positive Z is up.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/UV" ), Title( "Spherical UV" ), Alias( "Equirectangular", "Lat Long", "Panorama" )]
	public static ShaderFunction SphericalUv() => new( 2, [new( "Direction", [1, 0, 0] )],
		"""
		float azimuth = dot( Direction.xy, Direction.xy ) > 0 ? atan2( Direction.y, Direction.x ) : 0.0;
		float z = Direction.z / max( length( Direction ), 0.00001 );
		return float2( 0.5 + azimuth / 6.2831853, acos( clamp( z, -1.0, 1.0 ) ) / 3.14159265 );
		""" );
}
