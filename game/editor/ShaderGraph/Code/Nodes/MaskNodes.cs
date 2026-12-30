using System;

namespace Editor.ShaderGraph;

public static class MaskNodes
{
	// Signed distances are negative inside the shape. A zero feather gives a hard edge.
	private static ShaderFunction Shape( ShaderInput[] inputs, string distance ) => new( 1,
		[ShaderInput.Uv(), new( "Center", 2, "0.5" ), .. inputs, new( "Feather", 1, "0.005" )],
		$$"""
		float2 p = Coords - Center;
		{{distance}}
		return Feather > 0.0 ? 1.0 - smoothstep( -Feather, Feather, d ) : step( d, 0.0 );
		""" );

	/// <summary>Draw an ellipse in UV space. Radius sets the horizontal and vertical half sizes. Feather softens the boundary.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/Masks" ), Alias( "Circle", "Disk" )]
	public static ShaderFunction Ellipse() => Shape( [new( "Radius", 2, "0.4" )],
		"""
		float2 r = max( abs( Radius ), 0.00001 );
		float d = (length( p / r ) - 1.0) * min( r.x, r.y );
		""" );

	/// <summary>Draw a rectangle in UV space. Size is the full width and height. Radius rounds all four corners.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/Masks" ), Alias( "Rounded Rectangle", "Box", "Square" )]
	public static ShaderFunction Rectangle() => Shape( [new( "Size", 2, "0.8" ), new( "Radius", 1 )],
		"""
		float2 halfSize = abs( Size ) * 0.5;
		float r = clamp( Radius, 0.0, min( halfSize.x, halfSize.y ) );
		float2 q = abs( p ) - halfSize + r;
		float d = length( max( q, 0.0 ) ) + min( max( q.x, q.y ), 0.0 ) - r;
		""" );

	/// <summary>Draw a circular outline. Radius measures to the center of the stroke and Thickness is its full width.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/Masks" ), Alias( "Annulus", "Circle Outline" )]
	public static ShaderFunction Ring() => Shape( [new( "Radius", 1, "0.35" ), new( "Thickness", 1, "0.1" )],
		"float d = abs( length( p ) - Radius ) - max( Thickness, 0.0 ) * 0.5;" );

	/// <summary>Draw a regular polygon with three or more sides. Radius measures to a vertex. Rotation is in degrees.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/Masks" ), Alias( "Triangle", "Hexagon", "Pentagon" )]
	public static ShaderFunction Polygon() => Shape(
		[new( "Sides", 1, "6" ) { IsIndex = true }, new( "Radius", 1, "0.4" ), new( "Degrees", 1 )],
		"""
		float sector = 6.2831853 / max( 3.0, round( Sides ) );
		float angle = dot( p, p ) > 0.0 ? atan2( p.y, p.x ) - radians( Degrees ) : 0.0;
		float d = length( p ) * cos( angle - sector * round( angle / sector ) ) - Radius * cos( 0.5 * sector );
		""" );

	/// <summary>Draw a line between two points with rounded ends. Width and feather are measured in UV units.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/Masks" ), Alias( "Capsule", "Stroke" )]
	public static ShaderFunction LineSegment() => new( 1,
		[ShaderInput.Uv(), new( "Start", [0.15f, 0.15f] ), new( "End", [0.85f, 0.85f] ), new( "Width", 1, "0.05" ), new( "Feather", 1, "0.005" )],
		"""
		float2 axis = End - Start;
		float t = saturate( dot( Coords - Start, axis ) / max( dot( axis, axis ), 1e-10 ) );
		float d = length( Coords - Start - axis * t ) - max( Width, 0.0 ) * 0.5;
		return Feather > 0.0 ? 1.0 - smoothstep( -Feather, Feather, d ) : step( d, 0.0 );
		""" );

	/// <summary>Fade toward the corners. Inner and Outer set the radii of the clear center and fully dark edge.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/Masks" ), Alias( "Radial Fade" )]
	public static ShaderFunction Vignette() => new( 1,
		[ShaderInput.Uv(), new( "Center", 2, "0.5" ), new( "Inner", 1, "0.25" ), new( "Outer", 1, "0.7" )],
		"return 1.0 - smoothstep( Inner, max( Outer, Inner + 0.00001 ), length( Coords - Center ) );" );

	/// <summary>Repeat a line grid. Width is a fraction of a cell. Disable either axis by setting its count to zero.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/Masks" ), Alias( "Grid Lines", "Crosshatch" )]
	public static ShaderFunction Grid() => new( 1,
		[ShaderInput.Uv(), new( "Cells", 2, "8" ) { IsIndex = true, IntegerDisplay = MathF.Abs }, new( "Width", 1, "0.05" )],
		"""
		float2 edge = abs( frac( Coords * Cells + 0.5 ) - 0.5 );
		float d = min( Cells.x == 0 ? 1.0 : edge.x, Cells.y == 0 ? 1.0 : edge.y );
		return step( d, saturate( Width ) * 0.5 );
		""" );

	/// <summary>Convert a signed distance into a filled mask. Negative values are inside. Offset expands the shape.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/Masks" ), Title( "Distance Field Mask" ), Alias( "SDF", "Dissolve" )]
	public static ShaderFunction DistanceFieldMask() => new( 1,
		[new( "Distance", 1 ), new( "Offset", 1 ), new( "Feather", 1, "0.01" )],
		"return Feather > 0.0 ? 1.0 - smoothstep( Offset - Feather, Offset + Feather, Distance ) : step( Distance, Offset );" );

	/// <summary>Convert fractional opacity into a 4 by 4 Bayer pattern for masked surfaces. For one cell per pixel connect Screen Position XY to Coords and set Cells to 1.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/Masks" ), Alias( "Bayer", "Ordered Dither", "Dithered Opacity" )]
	public static ShaderFunction Dither() => new( 1, [new( "Opacity", 1, "0.5" ), ShaderInput.Uv(), new( "Cells", 2, "64" )],
		"""
		uint2 p = uint2( int2( floor( Coords * Cells ) ) ) & 3u;
		uint x = p.x ^ p.y;
		uint rank = ((x & 1u) << 3) | ((p.y & 1u) << 2) | (x & 2u) | (p.y >> 1);
		return step( (float( rank ) + 0.5) / 16.0, Opacity );
		""" )
	{ Output = "Mask" };

	/// <summary>Mark the surviving edge of a dissolve. Connect the same noise and threshold to Step for opacity. Use this band to drive emission.</summary>
	[ShaderNode( IsPure = true ), Category( "Texture/Masks" ), Alias( "Burn Edge" )]
	public static ShaderFunction DissolveEdge() => new( 1,
		[new( "Noise", 1 ), new( "Threshold", 1, "0.5" ), new( "Width", 1, "0.05" )],
		"""
		float d = Noise - Threshold;
		return d >= 0.0 && Width > 0.0 ? 1.0 - smoothstep( 0.0, Width, d ) : 0.0;
		""" );
}
