namespace Editor.ShaderGraph;

public static class RangeMath
{
	/// <summary>Multiply Value by Scale, then add Offset. Scalar inputs apply to every channel.</summary>
	[ShaderNode( IsPure = true ), Title( "Multiply Add" ), Category( "Math" ), Alias( "Scale and Bias", "MAD" )]
	public static ShaderIntrinsic MultiplyAdd() => new( "mad", [
		new( "A", 1 ) { Label = "Value" },
		new( "B", 1, "1" ) { Label = "Scale", Description = "Multiply Value by this amount." },
		new( "C", 1 ) { Label = "Offset", Description = "Add this amount after scaling." }
	] );

	/// <summary>Quantize a value in steps of Increment using floor rounding. A zero increment returns zero.</summary>
	[ShaderNode( IsPure = true ), Category( "Math" ), Alias( "Quantize" )]
	public static ShaderFunction Snap() => new( 1,
		[new( "Value", 1 ), new( "Increment", 1, "1" )],
		"return Increment == 0 ? 0 : floor( Value / Increment ) * Increment;" );

	/// <summary>Repeat a value between Min (inclusive) and Max (exclusive). An empty range returns Min.</summary>
	[ShaderNode( IsPure = true ), Category( "Math" ), Alias( "Wrap Range" )]
	public static ShaderFunction Wrap() => new( 1,
		[new( "Value", 1 ), new( "Min", 1 ), new( "Max", 1, "1" )],
		"""
		float width = Max - Min;
		return width > 0 ? Min + width * frac( (Value - Min) / width ) : Min;
		""" );

	/// <summary>Reflect a repeating value between zero and the magnitude of Scale. A zero scale returns zero.</summary>
	[ShaderNode( IsPure = true ), Title( "Ping Pong" ), Category( "Math" ), Alias( "Triangle Wave" )]
	public static ShaderFunction PingPong() => new( 1,
		[new( "Value", 1 ), new( "Scale", 1, "1" )],
		"""
		float period = 2 * abs( Scale );
		if ( period == 0 ) return 0;
		float phase = fmod( abs( Value ), period );
		return min( phase, period - phase );
		""" );

	/// <summary>Round the union of two signed distance fields within the given distance.</summary>
	[ShaderNode( IsPure = true ), Title( "Smooth Minimum" ), Category( "Math" ), Alias( "Smooth Min", "Smooth Union" )]
	public static ShaderFunction SmoothMinimum() => SmoothExtremum( "min", "-" );

	/// <summary>Round the intersection of two signed distance fields within the given distance.</summary>
	[ShaderNode( IsPure = true ), Title( "Smooth Maximum" ), Category( "Math" ), Alias( "Smooth Max", "Smooth Intersection" )]
	public static ShaderFunction SmoothMaximum() => SmoothExtremum( "max", "+" );

	private static ShaderFunction SmoothExtremum( string operation, string sign ) => new( 1,
		[new( "A", 1 ), new( "B", 1 ), new( "Distance", 1, "0.5" )],
		$$"""
		float edge = {{operation}}( A, B );
		if ( Distance <= 0 ) return edge;
		float weight = saturate( 1.0 - abs( A - B ) / Distance );
		return edge {{sign}} weight * weight * weight * (Distance / 6.0);
		""" );
}
