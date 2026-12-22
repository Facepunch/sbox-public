namespace Editor.ShaderGraph;

public static class NumericNodes
{
	/// <summary>Return one divided by the input. A zero input returns zero.</summary>
	[ShaderNode( IsPure = true ), Category( "Math" ), Alias( "1/x" )]
	public static ShaderFunction Reciprocal() => new( 1, [new( "Input", 1, "1" )],
		"return Input == 0.0 ? 0.0 : 1.0 / Input;" );

	/// <summary>Return one divided by the square root. Nonpositive inputs return zero.</summary>
	[ShaderNode( IsPure = true ), Category( "Math" ), Alias( "RSqrt", "Inverse Sqrt" )]
	public static ShaderFunction InverseSquareRoot() => new( 1, [new( "Input", 1, "1" )],
		"return Input > 0.0 ? rsqrt( Input ) : 0.0;" );

	/// <summary>Divide two numbers. Use Fallback when the denominator approaches zero.</summary>
	[ShaderNode( IsPure = true ), Category( "Math" )]
	public static ShaderFunction SafeDivide() => new( 1,
		[new( "A", 1 ), new( "B", 1, "1" ), new( "Fallback", 1 ), new( "Epsilon", 1, "0.000001" )],
		"return abs( B ) <= abs( Epsilon ) ? Fallback : A / B;" );

	/// <summary>Repeat a value with the sign of the divisor. With B set to 1, -0.25 wraps to 0.75.</summary>
	[ShaderNode( IsPure = true ), Category( "Math" ), Alias( "Floor Mod", "Positive Modulo" )]
	public static ShaderFunction FlooredModulo() => new( 1, [new( "A", 1 ), new( "B", 1, "1" )],
		"return B == 0.0 ? 0.0 : A - B * floor( A / B );" );

	/// <summary>Find the exponent that raises Base to Value. Invalid bases or nonpositive values return zero.</summary>
	[ShaderNode( IsPure = true ), Category( "Math" ), Title( "Logarithm (Custom Base)" )]
	public static ShaderFunction CustomLogarithm() => new( 1, [new( "Value", 1, "1" ), new( "Base", 1, "2" )],
		"return Value > 0.0 && Base > 0.0 && Base != 1.0 ? log( Value ) / log( Base ) : 0.0;" );

	/// <summary>Find the fraction between A and B. Values outside the interval extrapolate. Equal endpoints return zero.</summary>
	[ShaderNode( IsPure = true ), Category( "Math" ), Alias( "Unlerp" )]
	public static ShaderFunction InverseLerp() => new( 1, [new( "A", 1 ), new( "B", 1, "1" ), new( "Value", 1 )],
		"return A == B ? 0.0 : (Value - A) / (B - A);" );

	/// <summary>Return 1 when A and B differ by at most the supplied tolerance. Useful for selecting material IDs.</summary>
	[ShaderNode( IsPure = true ), Category( "Logic" ), Alias( "Compare Epsilon", "Near Equal" )]
	public static ShaderFunction Approximately() => new( 1, [new( "A", 1 ), new( "B", 1 ), new( "Tolerance", 1, "0.001" )],
		"return abs( A - B ) <= abs( Tolerance ) ? 1.0 : 0.0;" );

	/// <summary>Return 1 inside an inclusive interval. Endpoints can be in either order.</summary>
	[ShaderNode( IsPure = true ), Category( "Logic" ), Alias( "Between" )]
	public static ShaderFunction InRange() => new( 1, [new( "Value", 1 ), new( "A", 1 ), new( "B", 1, "1" )],
		"return Value >= min( A, B ) && Value <= max( A, B ) ? 1.0 : 0.0;" );

	/// <summary>Ease smoothly from zero to one, with zero first and second derivatives at the endpoints.</summary>
	[ShaderNode( IsPure = true ), Category( "Math" ), Alias( "Quintic" )]
	public static ShaderFunction SmootherStep() => new( 1, [new( "From", 1 ), new( "To", 1, "1" ), new( "Value", 1 )],
		"""
		float t = From == To ? step( From, Value ) : saturate( (Value - From) / (To - From) );
		return t * t * t * (t * (t * 6.0 - 15.0) + 10.0);
		""" );

	/// <summary>Repeat a pulse every cycle. Duty sets the fraction of the cycle spent on. Connect Time to Phase to animate.</summary>
	[ShaderNode( IsPure = true ), Category( "Math" ), Alias( "Square Wave", "Strobe" )]
	public static ShaderFunction Pulse() => new( 1, [new( "Phase", 1 ), new( "Frequency", 1, "1" ), new( "Duty", 1, "0.5" )],
		"return frac( Phase * Frequency ) < saturate( Duty ) ? 1.0 : 0.0;" );

	/// <summary>Generate a repeating ramp from zero to one. Frequency is cycles per unit of Phase.</summary>
	[ShaderNode( IsPure = true ), Category( "Math" ), Alias( "Saw Wave" )]
	public static ShaderFunction Sawtooth() => new( 1, [new( "Phase", 1 ), new( "Frequency", 1, "1" )],
		"return frac( Phase * Frequency );" );

	/// <summary>Oscillate between 0 and 1, or between -1 and 1 with Signed enabled. Frequency is cycles per unit of Phase.</summary>
	[ShaderNode( IsPure = true ), Category( "Math" ), Alias( "Oscillator" )]
	public static ShaderFunction SineWave() => new( 1, [new( "Phase", 1 ), new( "Frequency", 1, "1" )],
		"""
		float wave = sin( 6.2831853 * Phase * Frequency );
		return Signed ? wave : 0.5 + 0.5 * wave;
		""" )
	{ Toggle = new( "Signed", false ) { Description = "Output -1 to 1 instead of 0 to 1." } };
}
