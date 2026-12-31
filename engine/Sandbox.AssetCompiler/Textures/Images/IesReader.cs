using System.Globalization;
using System.Text;

namespace Sandbox.AssetCompiler.Textures;

/// <summary>
/// Makes a light cookie from a photometric profile, which lists how bright a lamp is at angles around it. The middle of the
/// cookie is straight ahead and its rim is to the side.
/// </summary>
static class IesReader
{
	const int Size = 512;

	public static FloatImage Read( byte[] data )
	{
		var text = Encoding.ASCII.GetString( data );
		if ( !text.StartsWith( "IESNA", StringComparison.Ordinal ) ) throw new InvalidDataException( "it isn't a photometric profile" );
		var tilt = text.IndexOf( "TILT=", StringComparison.Ordinal );
		if ( tilt < 0 ) throw new InvalidDataException( "it has no TILT line" );
		var line = text.IndexOf( '\n', tilt );
		if ( line < 0 || text[(tilt + 5)..line].Trim() != "NONE" ) throw new InvalidDataException( "profiles of tilted lamps can't be read" );

		var numbers = new List<float>();
		foreach ( var word in text[line..].Split( [' ', '\t', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries ) )
		{
			if ( !float.TryParse( word, CultureInfo.InvariantCulture, out var number ) ) break;
			numbers.Add( number );
		}
		if ( numbers.Count < 13 ) throw new InvalidDataException( "it's cut short" );

		var down = (int)numbers[3];
		var around = (int)numbers[4];
		if ( down < 1 || around < 1 || 13L + down + around + (long)down * around > numbers.Count ) throw new InvalidDataException( "it's cut short" );
		var values = numbers.ToArray();
		var vertical = values.AsSpan( 13, down );
		var horizontal = values.AsSpan( 13 + down, around );
		var candelas = values.AsSpan( 13 + down + around, down * around );

		var brightest = 0f;
		foreach ( var candela in candelas ) brightest = Math.Max( brightest, candela );
		if ( brightest <= 0 ) throw new InvalidDataException( "it gives no light" );

		var image = new FloatImage( Size, Size );
		for ( var y = 0; y < Size; y++ )
		{
			for ( var x = 0; x < Size; x++ )
			{
				var px = x * 2f / Size - 1;
				var py = y * 2f / Size - 1;
				var radius = MathF.Sqrt( px * px + py * py );
				var value = 0f;
				if ( radius <= 1 )
				{
					// Profiles describe half a turn at most, and the other half is its mirror
					var angle = MathF.Abs( MathF.Atan2( py, px ) ) * (180 / MathF.PI);
					var (h, hNext, hBlend) = Find( horizontal, angle );
					var (v, vNext, vBlend) = Find( vertical, radius * 90 );
					var first = float.Lerp( candelas[h * down + v], candelas[h * down + vNext], vBlend );
					var second = float.Lerp( candelas[hNext * down + v], candelas[hNext * down + vNext], vBlend );
					value = MathF.Pow( Math.Max( 0, float.Lerp( first, second, hBlend ) * numbers[2] / brightest ), 2.2f );
				}
				var at = image.Index( x, y );
				image[0][at] = image[1][at] = image[2][at] = value;
				image[3][at] = 1;
			}
		}
		return image;
	}

	static (int, int, float) Find( ReadOnlySpan<float> angles, float angle )
	{
		for ( var i = 0; i + 1 < angles.Length; i++ )
		{
			if ( angle >= angles[i] && angle <= angles[i + 1] ) return (i, i + 1, angles[i + 1] > angles[i] ? (angle - angles[i]) / (angles[i + 1] - angles[i]) : 0);
		}
		return (0, 0, 0);
	}
}
