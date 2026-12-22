namespace Editor.ShaderGraph;

public enum NormalBlendMode { Default, Reoriented }

public static class VectorMath
{
	/// <summary>Apply translation, then pitch/yaw/roll in degrees, then component-wise scale.</summary>
	[ShaderNode( IsPure = true ), Title( "Apply TRS" ), Category( "Transform" )]
	public static ShaderFunction ApplyTrs() => new( 3,
		[new( "Vector", 3 ), new( "Translation", 3 ), new( "Rotation", 3, DefaultKey: "DefaultAngles" ), new( "Scale", 3, "1" )],
		"""
		float3 s, c;
		sincos( radians( Rotation ), s, c );
		float3 v = Vector + Translation;
		v.yz = float2( c.z * v.y - s.z * v.z, s.z * v.y + c.z * v.z );
		v.xz = float2( c.x * v.x + s.x * v.z, c.x * v.z - s.x * v.x );
		v.xy = float2( c.y * v.x - s.y * v.y, s.y * v.x + c.y * v.y );
		return v * Scale;
		""" );

	/// <summary>Unpack a normal map in its own coordinate space. Use this for screen effects such as lens distortion.</summary>
	[ShaderNode( IsPure = true ), Category( "Transform" ), Alias( "Unpack Normal", "Normal Map" )]
	public static ShaderFunction DecodeNormal() => new( 3,
		[new( "Input", [0.5f, 0.5f, 1f] ) { Description = "Sample a normal map as linear RGB. A flat normal is (0.5, 0.5, 1)." }],
		"return DecodeNormal ? normalize( 2.0 * Input - 1.0 ) : Input;" )
		{ Toggle = SurfaceCompiler.Decode };

	/// <summary>Adjust the relief of a decoded tangent-space normal. Zero flattens the surface, one keeps the original and larger values deepen the detail.</summary>
	[ShaderNode( IsPure = true ), Category( "Transform" ), Alias( "Normal Intensity", "Flatten Normal" )]
	public static ShaderFunction NormalStrength() => new( 3,
		[new( "Normal", [0, 0, 1] ) { Description = "Connect a decoded normal in tangent space." },
		 new( "Strength", 1, "1" ) { Description = "Use 0 for a flat surface, 1 for the original depth or more than 1 for stronger relief." }],
		"return float3( Normal.xy * Strength, lerp( 1.0, Normal.z, saturate( Strength ) ) );" );

	/// <summary>Combine tangent-space normals. Reoriented blending rotates the detail normal into the base normal's frame.</summary>
	[ShaderNode( IsPure = true ), Category( "Transform" )]
	public static ShaderFunction NormalBlend() => new( 3, [new( "A", 3, "1" ), new( "B", 3, "1" )],
		"""
		if ( Mode == 0 ) return normalize( float3( A.xy + B.xy, A.z * B.z ) );
		float3 axis = A + float3( 0, 0, 1 );
		float3 detail = float3( -B.xy, B.z );
		if ( axis.z == 0 ) return float3( B.x, -B.yz );
		return axis * (dot( axis, detail ) / axis.z) - detail;
		""" ) { Choice = new ShaderChoice<NormalBlendMode>( "Mode" ) { Description = "Choose how the detail normal changes the base normal." } };

	/// <summary>Get a vector perpendicular to A and B. Swap the inputs to reverse its direction.</summary>
	[ShaderNode( IsPure = true ), Category( "Vector" )]
	public static ShaderIntrinsic CrossProduct() => new( "cross", [new( "A", 3 ), new( "B", 3 )], OperandWidth: 3 );

	/// <summary>Rotate a vector about a center using a right-handed angle in degrees. A zero axis leaves the vector in place.</summary>
	[ShaderNode( IsPure = true ), Title( "Vector Rotate" ), Category( "Vector" ), Alias( "Axis Angle", "Rotate Around Axis" )]
	public static ShaderFunction VectorRotate() => new( 3,
		[new( "Vector", 3 ), new( "Center", 3 ), new( "Axis", [0, 0, 1] ), new( "Degrees", 1 )],
		"""
		float lengthSquared = dot( Axis, Axis );
		if ( lengthSquared == 0 ) return Vector;
		float3 axis = Axis * rsqrt( lengthSquared );
		float3 offset = Vector - Center;
		float s, c;
		sincos( radians( Degrees ), s, c );
		return Center + offset * c + cross( axis, offset ) * s + axis * dot( axis, offset ) * (1 - c);
		""" );

	/// <summary>Sum the products of matching components. For unit vectors this gives 1 when aligned, 0 when perpendicular and -1 when opposed.</summary>
	[ShaderNode( IsPure = true ), Category( "Vector" )]
	public static ShaderIntrinsic DotProduct() => new( "dot", [new( "InputA", 1 ), new( "InputB", 1 )], ScalarResult: true );

	/// <summary>Project a vector onto a direction of any length. A zero direction yields zero.</summary>
	[ShaderNode( IsPure = true ), Title( "Project Vector" ), Category( "Vector" )]
	public static ShaderFunction ProjectVector() => new( 3, [new( "Vector", 3 ), new( "Direction", 3 )],
		"""
		float lengthSquared = dot( Direction, Direction );
		return lengthSquared > 0 ? Direction * (dot( Vector, Direction ) / lengthSquared) : float3( 0 );
		""" );

	/// <summary>Reflect an incident vector across a unit normal.</summary>
	[ShaderNode( IsPure = true ), Category( "Vector" ), Alias( "Reflect" )]
	public static ShaderIntrinsic Reflection() => new( "reflect",
		// Legacy DefaultA and DefaultB were inspector-only. Both unplugged operands evaluated to one.
		[new( "A", 3, "1", "Incident" ) { Label = "Incident" }, new( "B", 3, "1", "Normal" ) { Label = "Normal" }], OperandWidth: 3 );

	/// <summary>Angle in radians from the positive X axis to the vector (X, Y).</summary>
	[ShaderNode( IsPure = true ), Category( "Math" ), Alias( "atan2" )]
	public static ShaderIntrinsic Arctan2() => new( "atan2", [new( "Y", 1 ), new( "X", 1, "1" )] );

	/// <summary>Convert degrees to radians. A half turn is 180 degrees or pi radians.</summary>
	[ShaderNode( IsPure = true ), Title( "Degrees to Radians" ), Category( "Math" )]
	public static ShaderIntrinsic Radians() => new( "radians", [new( "Degrees", 1 )] );

	/// <summary>Convert radians to degrees. A full turn is 2 pi radians or 360 degrees.</summary>
	[ShaderNode( IsPure = true ), Title( "Radians to Degrees" ), Category( "Math" )]
	public static ShaderIntrinsic Degrees() => new( "degrees", [new( "Radians", 1 )] );

	/// <summary>Refract a unit incident direction through a unit normal. Ratio is the incident IOR divided by the transmitted IOR.</summary>
	[ShaderNode( IsPure = true ), Category( "Vector" ), Alias( "Refract" )]
	public static ShaderFunction Refraction() => new( 3,
		[new( "Incident", 3 ), new( "Normal", 3 ), new( "Ratio", 1, "1" )],
		"return refract( Incident, Normal, Ratio );" );
}
