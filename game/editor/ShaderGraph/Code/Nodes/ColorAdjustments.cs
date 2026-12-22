namespace Editor.ShaderGraph;

public static class ColorAdjustments
{
	/// <summary>Offset brightness and adjust contrast around a pivot. Both adjustments are neutral at zero.</summary>
	[ShaderNode( IsPure = true ), Category( "Color" ), Title( "Brightness / Contrast" )]
	public static ShaderFunction BrightnessContrast() => new( 3,
		[ShaderInput.Rgb( "Color", "0.5" ), new( "Brightness", 1 ), new( "Contrast", 1 ), new( "Pivot", 1, "0.5" )],
		"return (Color - Pivot) * max( 0.0, 1.0 + Contrast ) + Pivot + Brightness;" );

	/// <summary>Raise each positive channel to a power. Values above 1 darken midtones. Negative values pass through.</summary>
	[ShaderNode( IsPure = true ), Category( "Color" )]
	public static ShaderFunction Gamma() => new( 3, [ShaderInput.Rgb( "Color", "0.5" ), new( "Exponent", 1, "1" )],
		"return min( Color, 0.0 ) + pow( max( Color, 0.0 ), max( Exponent, 0.0001 ) );" );

	/// <summary>Scale linear light in photographic stops. Each positive stop doubles brightness.</summary>
	[ShaderNode( IsPure = true ), Category( "Color" ), Alias( "EV" )]
	public static ShaderFunction Exposure() => new( 3, [ShaderInput.Rgb( "Color", "0.5" ), new( "Stops", 1 )],
		"return Color * exp2( Stops );" );

	/// <summary>Blend toward the photographic negative. Factor 1 inverts every color channel.</summary>
	[ShaderNode( IsPure = true ), Category( "Color" ), Alias( "Invert Color", "Negative" )]
	public static ShaderFunction Invert() => new( 3, [ShaderInput.Rgb( "Color", "1" ), new( "Factor", 1, "1" )],
		"return lerp( Color, 1.0 - Color, saturate( Factor ) );" );

	/// <summary>Measure relative luminance in linear RGB using Rec. 709 weights.</summary>
	[ShaderNode( IsPure = true ), Category( "Color" ), Alias( "Luma", "Rec 709" )]
	public static ShaderFunction Luminance() => new( 1, [ShaderInput.Rgb( "Color", "1" )],
		"return dot( Color, float3( 0.2126, 0.7152, 0.0722 ) );" );

	/// <summary>Boost muted colors more than vivid ones. Negative values reduce saturation.</summary>
	[ShaderNode( IsPure = true ), Category( "Color" )]
	public static ShaderFunction Vibrance() => new( 3, [ShaderInput.Rgb( "Color", "0.5" ), new( "Amount", 1 )],
		"""
		float gray = dot( Color, float3( 0.2126, 0.7152, 0.0722 ) );
		float high = max( Color.r, max( Color.g, Color.b ) );
		float low = min( Color.r, min( Color.g, Color.b ) );
		float muted = saturate( low / max( high, 0.00001 ) );
		return Color + (Color - gray) * muted * Amount;
		""" );

	/// <summary>Quantize each color channel into evenly spaced levels from black to white.</summary>
	[ShaderNode( IsPure = true ), Category( "Color" ), Alias( "Quantize", "Toon" )]
	public static ShaderFunction Posterize() => new( 3,
		[ShaderInput.Rgb( "Color", "0.5" ), new( "Levels", 1, "4" ) { DragStep = 1 }],
		"""
		float steps = max( round( Levels ) - 1.0, 1.0 );
		return round( saturate( Color ) * steps ) / steps;
		""" );

	/// <summary>Select pixels by their distance from a key color. Softness feathers the edge outside the tolerance.</summary>
	[ShaderNode( IsPure = true ), Category( "Color" ), Alias( "Chroma Key", "Color Key" )]
	public static ShaderFunction ColorMask() => new( 1,
		[ShaderInput.Rgb( "Color" ), ShaderInput.Rgb( "Key" ), new( "Tolerance", 1, "0.1" ), new( "Softness", 1, "0.05" )],
		"""
		float d = distance( Color, Key ) - max( Tolerance, 0.0 );
		return Softness > 0.0 ? 1.0 - smoothstep( 0.0, Softness, d ) : step( d, 0.0 );
		""" );

	/// <summary>Remap the input black and white points and adjust midtones. Invert by swapping Black and White.</summary>
	[ShaderNode( IsPure = true ), Category( "Color" )]
	public static ShaderFunction Levels() => new( 3,
		[ShaderInput.Rgb( "Color", "0.5" ), new( "Black", 1 ), new( "White", 1, "1" ), new( "Midtones", 1, "1" )],
		"""
		float3 t = Black == White ? step( Black, Color ) : saturate( (Color - Black) / (White - Black) );
		return pow( t, 1.0 / max( Midtones, 0.0001 ) );
		""" );

	/// <summary>Combine individual red, green, blue and alpha channels into one color.</summary>
	[ShaderNode( IsPure = true ), Category( "Channel" ), Title( "Combine RGBA" ), Alias( "Pack Channels" )]
	public static ShaderFunction CombineRgba() => new( 4,
		[new( "R", 1 ), new( "G", 1 ), new( "B", 1 ), new( "A", 1, "1" )],
		"return float4( R, G, B, A );" )
	{ Output = "Color" };

	/// <summary>Read red, green, blue and alpha separately. A three-component input has a zero fourth component.</summary>
	[ShaderNode( IsPure = true ), Category( "Channel" ), Title( "Separate RGBA" ), Alias( "Split Color", "Unpack Channels" )]
	public static ShaderFunction SeparateRgba() => new( 4, [new( "Color", 4, "1" )],
		"return Color;" )
	{ Channels = "RGBA" };

	/// <summary>Multiply RGB by alpha before filtering or compositing. Alpha passes through unchanged.</summary>
	[ShaderNode( IsPure = true ), Category( "Color" )]
	public static ShaderFunction PremultiplyAlpha() => new( 4, [new( "Color", 4, "1" )],
		"return float4( Color.rgb * Color.a, Color.a );" )
	{ Channels = "RGBA" };

	/// <summary>Recover straight RGB from a premultiplied color. Transparent pixels return black.</summary>
	[ShaderNode( IsPure = true ), Category( "Color" ), Alias( "Straight Alpha" )]
	public static ShaderFunction UnpremultiplyAlpha() => new( 4, [new( "Color", 4, "1" )],
		"return float4( Color.a > 0.0 ? Color.rgb / Color.a : float3( 0 ), Color.a );" )
	{ Channels = "RGBA" };

	/// <summary>Approximate the tint of a glowing object up to 40000 kelvin. White is balanced at 6500 K. Below 1000 K the glow fades to black.</summary>
	[ShaderNode( IsPure = true ), Category( "Color" ), Alias( "Color Temperature", "Kelvin" )]
	public static ShaderFunction Blackbody() => new( 3, [new( "Kelvin", 1, "6500" ) { DragStep = 1 }],
		"""
		// Evaluate Planck ratios with negative exponents so cold inputs cannot overflow.
		float3 c = 14387769.0 / float3( 610.0, 550.0, 460.0 );
		float3 falloff = exp( -c / clamp( Kelvin, 1.0, 40000.0 ) );
		float3 rgb = (exp( c / 6500.0 ) - 1.0) * falloff / (1.0 - falloff);
		// Stop normalizing below the red channel's radiance at 1000 K.
		float floorRed = (exp( c.r / 6500.0 ) - 1.0) / (exp( c.r / 1000.0 ) - 1.0);
		return rgb / max( floorRed, max( rgb.r, max( rgb.g, rgb.b ) ) );
		""" );

	/// <summary>Convert a wavelength in nanometers to an approximate linear RGB spectral color. Visible wavelengths are roughly 380 to 780 nm.</summary>
	[ShaderNode( IsPure = true ), Category( "Color" ), Alias( "Spectrum" )]
	public static ShaderFunction Wavelength() => new( 3, [new( "Nanometers", 1, "550" )],
		"""
		// CIE 1931 fit by Wyman, Sloan and Shirley, JCGT 2013, table 1.
		float3 a = Nanometers - float3( 442.0, 568.8, 437.0 );
		float3 b = Nanometers - float3( 599.8, 530.9, 459.0 );
		a *= lerp( float3( 0.0624, 0.0213, 0.0845 ), float3( 0.0374, 0.0247, 0.0278 ), step( 0.0, a ) );
		b *= lerp( float3( 0.0264, 0.0613, 0.0385 ), float3( 0.0323, 0.0322, 0.0725 ), step( 0.0, b ) );
		float c = (Nanometers - 501.1) * (Nanometers < 501.1 ? 0.049 : 0.0382);
		float3 xyz = float3( 0.362, 0.821, 1.217 ) * exp( -0.5 * a * a )
		           + float3( 1.056, 0.286, 0.681 ) * exp( -0.5 * b * b );
		xyz.x -= 0.065 * exp( -0.5 * c * c );
		return max( 0.0, mul( float3x3( 3.2406, -1.5372, -0.4986, -0.9689, 1.8758, 0.0415, 0.0557, -0.2040, 1.0570 ), xyz ) );
		""" );
}
