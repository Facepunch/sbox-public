using System.Numerics;
using System.Runtime.InteropServices;

namespace Sandbox.AssetCompiler.Textures;

/// <summary>How a picture's numbers relate to light.</summary>
public enum ColorSpace
{
	Unknown,
	Linear,
	Srgb,
	Gamma18,
	Gamma20,
	Gamma22,
	Gamma25,
}

/// <summary>Converts channels between color spaces. Alpha is never converted.</summary>
static class ColorSpaces
{
	static readonly float[] srgbBytes = Table( 256, StoredSrgbToLinear ), exactSrgbBytes = Table( 256, SrgbToLinear );

	public static ColorSpace Parse( string name ) => name?.ToLowerInvariant() switch
	{
		"linear" => ColorSpace.Linear,
		"srgb" => ColorSpace.Srgb,
		"1.8" => ColorSpace.Gamma18,
		"2.0" => ColorSpace.Gamma20,
		"2.2" => ColorSpace.Gamma22,
		"2.5" => ColorSpace.Gamma25,
		_ => ColorSpace.Unknown,
	};

	public static bool IsKnown( string name ) => Parse( name ) != ColorSpace.Unknown || string.Equals( name, "Unknown", StringComparison.OrdinalIgnoreCase );

	public static float SrgbToLinear( float value )
	{
		value = Math.Clamp( value, 0, 1 );
		return value <= 0.04045f ? value / 12.92f : MathF.Pow( (value + 0.055f) / 1.055f, 2.4f );
	}

	/// <summary>
	/// Undoes <see cref="LinearToSrgb(float)"/>, which isn't quite the real curve, so that a picture's colors come out as they
	/// went in.
	/// </summary>
	static float StoredSrgbToLinear( float value ) => value <= 0.04045f ? value / 12.92f : MathF.Pow( (value + 0.055f) / 1.055f, 1 / 0.4140625f );

	static float Power( ColorSpace space ) => space switch
	{
		ColorSpace.Gamma18 => 1.8f,
		ColorSpace.Gamma20 => 2.0f,
		ColorSpace.Gamma22 => 2.2f,
		ColorSpace.Gamma25 => 2.5f,
		_ => 1,
	};

	/// <summary>Every value an integer sample of <paramref name="count"/> steps can have, as linear light.</summary>
	/// <param name="exact">Uses the real sRGB curve, instead of the one that <see cref="FromLinear"/> undoes.</param>
	public static float[] LinearTable( int count, ColorSpace space, bool exact = false )
	{
		if ( space == ColorSpace.Srgb ) return count != 256 ? Table( count, StoredSrgbToLinear ) : exact ? exactSrgbBytes : srgbBytes;
		var power = Power( space );
		return Table( count, x => power == 1 ? x : MathF.Pow( x, power ) );
	}

	static float[] Table( int count, Func<float, float> convert )
	{
		var table = new float[count];
		for ( var i = 0; i < count; i++ ) table[i] = convert( i * (1f / (count - 1)) );
		return table;
	}

	public static void ToLinear( FloatImage image, ColorSpace space )
	{
		if ( space == ColorSpace.Srgb )
		{
			image.ForEachColor( static row =>
			{
				foreach ( ref var value in row ) value = SrgbToLinear( value );
			} );
		}
		else if ( Power( space ) is var power && power != 1 )
		{
			image.ForEachColor( row =>
			{
				foreach ( ref var value in row ) value = MathF.Pow( value, power );
			} );
		}
	}

	public static void FromLinear( FloatImage image, ColorSpace space )
	{
		if ( space == ColorSpace.Srgb )
		{
			image.ForEachColor( LinearToSrgb );
		}
		else if ( Power( space ) is var power && power != 1 )
		{
			image.ForEachColor( row =>
			{
				foreach ( ref var value in row ) value = MathF.Pow( value, 1 / power );
			} );
		}
	}

	/// <summary>
	/// The curve's power is put together from square roots, which is several times faster and at most half an 8-bit step
	/// brighter. Textures have always been compiled with it, so ones that are compiled again keep their exact colors.
	/// </summary>
	static void LinearToSrgb( Span<float> row )
	{
		var vectors = MemoryMarshal.Cast<float, Vector<float>>( row );
		foreach ( ref var vector in vectors ) vector = LinearToSrgb( vector );

		var rest = row[(vectors.Length * Vector<float>.Count)..];
		foreach ( ref var value in rest ) value = LinearToSrgb( new Vector<float>( value ) )[0];
	}

	static Vector<float> LinearToSrgb( Vector<float> x )
	{
		x = Vector.Min( Vector.Max( x, Vector<float>.Zero ), Vector<float>.One );
		var x4 = Vector.SquareRoot( Vector.SquareRoot( x ) );
		var x8 = Vector.SquareRoot( x4 );
		var x16 = Vector.SquareRoot( x8 );
		var x32 = Vector.SquareRoot( x16 );
		var x64 = Vector.SquareRoot( x32 );
		var x128 = Vector.SquareRoot( x64 );
		var power = x4 * x8 * x16 * x64 / Vector.Max( x32 * x128, new Vector<float>( float.Epsilon * 1e20f ) );
		var curve = new Vector<float>( 1.055f ) * power - new Vector<float>( 0.055f );
		return Vector.ConditionalSelect( Vector.LessThanOrEqual( x, new Vector<float>( 0.0031308f ) ), x * 12.92f, curve );
	}

	public static float LinearToSrgb( float value ) => LinearToSrgb( new Vector<float>( value ) )[0];
}
