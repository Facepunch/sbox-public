namespace Editor.ShaderGraph;

public static class ColorMath
{
	/// <summary>Limit the input to the range between Min and Max.</summary>
	[ShaderNode( "SGEClampNode", IsPure = true ), Category( "Math" )]
	public static ShaderFunction Clamp() => new( 1,
		[new( "Input", 1 ), new( "Min", 1 ), new( "Max", 1, "1" )],
		"return clamp( Input, Min, Max );" );

	/// <summary>Convert color to grayscale using 29.9% red, 58.7% green and 11.4% blue.</summary>
	[ShaderNode( "SGEGrayscaleNode", IsPure = true ), Category( "Color" ), Alias( "RGB to BW", "Desaturate" )]
	public static ShaderFunction Grayscale() => new( 1,
		[ShaderInput.Rgb( "Input", "1" )],
		"return dot( Input, float3( 0.299, 0.587, 0.114 ) );" );

	/// <summary>Rotate hue in turns around the neutral value of 0.5, then scale saturation and brightness.</summary>
	[ShaderNode( IsPure = true ), Title( "Hue/Saturation/Value" ), Category( "Color" ), Alias( "Adjust HSV" )]
	public static ShaderFunction HueSaturationValue() => new( 3,
		[ShaderInput.Rgb( "Color", "1" ), new( "Hue", 1, "0.5" ), new( "Saturation", 1, "1" ), new( "Value", 1, "1" ), new( "Factor", 1, "1" )],
		"""
		float3 hsv = RgbToHsv( Color );
		hsv.x = frac( hsv.x + Hue - 0.5 );
		hsv.y = saturate( hsv.y * Saturation );
		hsv.z *= max( Value, 0.0 );
		return lerp( Color, HsvToRgb( hsv ), saturate( Factor ) );
		""", "sbox/math.slangh" );

	private static ShaderIntrinsic ConvertColor( string method, ShaderInput input ) => new( method,
		[input], OperandWidth: 3, Module: "sbox/math.slangh" ) { Output = "Out" };

	/// <summary>Convert red, green and blue to hue, saturation and value for color adjustments.</summary>
	[ShaderNode( "RGBtoHSV", IsPure = true ), Title( "RGB to HSV" ), Category( "Color" )]
	public static ShaderIntrinsic RgbToHsv() => ConvertColor( nameof( RgbToHsv ), ShaderInput.Rgb( "In", "1" ) );

	/// <summary>Convert hue, saturation and value to red, green and blue.</summary>
	[ShaderNode( "HSVtoRGB", IsPure = true ), Title( "HSV to RGB" ), Category( "Color" )]
	public static ShaderFunction HsvToRgb() => new( 3, [new( "In", 3, "1" )],
		"return HsvToRgb( float3( frac( In.x ), In.yz ) );", "sbox/math.slangh" ) { Output = "Out" };

	/// <summary>Decode sRGB colors to linear values before lighting or blending.</summary>
	[ShaderNode( IsPure = true ), Title( "sRGB to Linear" ), Category( "Color" )]
	public static ShaderIntrinsic SrgbGammaToLinear() => ConvertColor( nameof( SrgbGammaToLinear ), ShaderInput.Rgb( "In", "1" ) );

	/// <summary>Encode a linear color for a destination that expects sRGB.</summary>
	[ShaderNode( IsPure = true ), Title( "Linear to sRGB" ), Category( "Color" )]
	public static ShaderIntrinsic SrgbLinearToGamma() => ConvertColor( nameof( SrgbLinearToGamma ), ShaderInput.Rgb( "In", "1" ) );
}
