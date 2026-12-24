namespace Editor.ShaderGraph;

public static class VectorUtilities
{
	/// <summary>Select one channel with a numeric index. Indices 0 to 3 read X through W. A fractional index rounds down.</summary>
	[ShaderNode( IsPure = true ), Category( "Channel" ), Alias( "Get Vector Component", "Channel Select" )]
	public static ShaderFunction VectorComponent() => new( 1, [new( "Vector", 4 ), new( "Index", 1 ) { DragStep = 1 }],
		"return Vector[int( clamp( Index, 0.0, 3.0 ) )];" );

	/// <summary>Measure the smaller angle between two vectors in degrees. A zero-length vector returns zero.</summary>
	[ShaderNode( IsPure = true ), Category( "Vector" ), Alias( "Angle Between" )]
	public static ShaderFunction VectorAngle() => new( 1, [new( "A", [1, 0, 0] ), new( "B", [0, 1, 0] )],
		"""
		float scale = length( A ) * length( B );
		return scale > 0.0 ? degrees( acos( clamp( dot( A, B ) / scale, -1.0, 1.0 ) ) ) : 0.0;
		""" );

	/// <summary>Return a unit direction or the supplied fallback if the input has negligible length.</summary>
	[ShaderNode( IsPure = true ), Category( "Vector" )]
	public static ShaderFunction SafeNormalize() => new( 3, [new( "Vector", 3 ), new( "Fallback", [0, 0, 1] )],
		"""
		float d = dot( Vector, Vector );
		return d > 1e-12 ? Vector * rsqrt( d ) : Fallback;
		""" );

	/// <summary>Project onto a plane by removing the component parallel to its normal.</summary>
	[ShaderNode( IsPure = true ), Category( "Vector" ), Alias( "Reject Vector", "Vector Rejection" )]
	public static ShaderFunction ProjectOnPlane() => new( 3, [new( "Vector", 3 ), new( "Normal", [0, 0, 1] )],
		"return Vector - Normal * (dot( Vector, Normal ) / max( dot( Normal, Normal ), 1e-12 ));" );

	/// <summary>Flip Normal when Incident lies on the positive side of Reference. Use the ray direction toward the surface.</summary>
	[ShaderNode( IsPure = true ), Category( "Vector" ), Alias( "Faceforward" )]
	public static ShaderFunction FaceForward() => new( 3,
		[new( "Normal", [0, 0, 1] ), new( "Incident", [0, 0, -1] ), new( "Reference", [0, 0, 1] )],
		"return dot( Incident, Reference ) < 0.0 ? Normal : -Normal;" );

	/// <summary>Limit the length of a vector while preserving its direction. Shorter vectors remain unchanged.</summary>
	[ShaderNode( IsPure = true ), Category( "Vector" ), Alias( "Clamp Magnitude" )]
	public static ShaderFunction LimitLength() => new( 3, [new( "Vector", 3 ), new( "Maximum", 1, "1" )],
		"return Vector * saturate( Maximum / max( length( Vector ), 1e-12 ) );" );

	/// <summary>Squared distance between two points. Compare against a squared radius to avoid a square root.</summary>
	[ShaderNode( IsPure = true ), Category( "Vector" )]
	public static ShaderFunction DistanceSquared() => new( 1, [new( "A", 3 ), new( "B", 3 )],
		"return dot( B - A, B - A );" );

	/// <summary>Map a direction from signed components to a display color. Use this to store normals in a linear texture.</summary>
	[ShaderNode( IsPure = true ), Category( "Transform" ), Alias( "Pack Normal" )]
	public static ShaderFunction EncodeNormal() => new( 3, [new( "Normal", [0, 0, 1] )],
		"return Normal * 0.5 + 0.5;" )
	{ Channels = "RGB" };

	/// <summary>Recover positive Z from the red and green channels of a two-channel normal texture.</summary>
	[ShaderNode( IsPure = true ), Category( "Transform" ), Title( "Reconstruct Normal Z" ), Alias( "BC5", "Derive Normal Z" )]
	public static ShaderFunction ReconstructNormalZ() => new( 3, [new( "RG", 2, "0.5" )],
		"""
		float2 xy = RG * 2.0 - 1.0;
		return normalize( float3( xy, sqrt( saturate( 1.0 - dot( xy, xy ) ) ) ) );
		""" );

	/// <summary>Calculate a unit normal from three triangle positions. Swap B and C to reverse the winding. Degenerate triangles return zero.</summary>
	[ShaderNode( IsPure = true ), Category( "Vector" ), Alias( "Triangle Normal" )]
	public static ShaderFunction FaceNormal() => new( 3, [new( "A", 3 ), new( "B", [1, 0, 0] ), new( "C", [0, 1, 0] )],
		"""
		float3 n = cross( B - A, C - A );
		float d = dot( n, n );
		return d > 0.0 ? n * rsqrt( d ) : float3( 0 );
		""" );
}
