namespace Editor.ShaderGraph;

public static class CurveNodes
{
	/// <summary>Remap a value from zero to one with a cubic Bezier curve. Raise Low or High to brighten the corresponding part of the range.</summary>
	[ShaderNode( IsPure = true ), Category( "Math" ), Alias( "Bezier", "Remap Curve" )]
	public static ShaderFunction FloatCurve() => Curve( 1 );

	/// <summary>Remap each linear RGB channel independently with a cubic Bezier curve. Start and End set the black and white points.</summary>
	[ShaderNode( IsPure = true ), Category( "Color" ), Title( "RGB Curves" ), Alias( "Color Curves" )]
	public static ShaderFunction RgbCurves() => Curve( 3, true );

	/// <summary>Apply a separate cubic Bezier curve to each component. Input components are clamped between zero and one.</summary>
	[ShaderNode( IsPure = true ), Category( "Vector" ), Alias( "Vector Curves" )]
	public static ShaderFunction VectorCurve() => Curve( 3 );

	private static ShaderFunction Curve( int width, bool color = false )
	{
		ShaderInput Point( string name, string value ) => new( name, width, value ) { IsRgb = color };
		var type = SurfaceCompiler.FloatType( width );
		return new( width,
			[Point( "Input", "0" ), Point( "Start", "0" ), Point( "Low", "0.33333334" ), Point( "High", "0.6666667" ), Point( "End", "1" )],
			$$"""
			{{type}} t = saturate( Input );
			{{type}} s = 1.0 - t;
			return s * s * (s * Start + 3.0 * t * Low) + t * t * (3.0 * s * High + t * End);
			""" );
	}
}
