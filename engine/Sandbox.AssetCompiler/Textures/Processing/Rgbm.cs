namespace Sandbox.AssetCompiler.Textures;

/// <summary>Bright light in 8-bit channels: a color up to 6 times white, whose square was taken off, and how bright it is in alpha.</summary>
static class Rgbm
{
	const float Range = 6;

	public static void Encode( FloatImage image )
	{
		for ( var c = 0; c < 4; c++ ) image.Require( c );
		FloatImage.Rows( image.Height * image.Depth, image.Width, i =>
		{
			var (z, y) = Math.DivRem( i, image.Height );
			var r = image.Row( 0, y, z );
			var g = image.Row( 1, y, z );
			var b = image.Row( 2, y, z );
			var a = image.Row( 3, y, z );
			for ( var x = 0; x < r.Length; x++ )
			{
				var red = Scale( r[x] );
				var green = Scale( g[x] );
				var blue = Scale( b[x] );
				var multiplier = MathF.Ceiling( Math.Max( Math.Max( red, green ), Math.Max( blue, 1 / 6f ) ) * 255 ) / 255;
				(r[x], g[x], b[x], a[x]) = (red / multiplier, green / multiplier, blue / multiplier, multiplier);
			}
		} );
	}

	static float Scale( float value ) => Math.Clamp( MathF.Sqrt( Math.Clamp( value, 0, Range * Range ) ) / Range, 0, 1 );
}
