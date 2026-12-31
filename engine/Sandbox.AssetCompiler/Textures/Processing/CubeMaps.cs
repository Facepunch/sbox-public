using System.Numerics;

namespace Sandbox.AssetCompiler.Textures;

using Vector3 = System.Numerics.Vector3;

/// <summary>Cuts pictures into the six faces of a cube, and filters cubes over the directions around them.</summary>
static class CubeMaps
{
	/// <summary>The direction from a cube's middle to a place on a face, both from -1 to 1. Not normalised.</summary>
	static Vector3 Direction( int face, float x, float y ) => face switch
	{
		0 => new( 1, -y, -x ),
		1 => new( -1, -y, x ),
		2 => new( x, 1, y ),
		3 => new( x, -1, -y ),
		4 => new( x, -y, 1 ),
		_ => new( -x, -y, -1 ),
	};

	/// <summary>
	/// The faces in a picture that has them as a cross on its side or upright, six in a row, or as a whole panorama.
	/// Null if it's none of these.
	/// </summary>
	public static FloatImage[] Cut( FloatImage picture )
	{
		var (width, height) = (picture.Width, picture.Height);
		if ( width >= 4 && width / 4 * 3 == height && width % 4 == 0 )
		{
			var size = width / 4;
			FloatImage Cell( int x, int y ) => picture.Crop( x * size, y * size, size, size );
			return Turn( Cell( 2, 1 ), Cell( 0, 1 ), Cell( 1, 1 ), Cell( 3, 1 ).MirrorHorizontal(), Cell( 1, 0 ), Cell( 1, 2 ) );
		}
		if ( height >= 4 && height / 4 * 3 == width && height % 4 == 0 )
		{
			var size = height / 4;
			FloatImage Cell( int x, int y ) => picture.Crop( x * size, y * size, size, size );
			return Turn( Cell( 2, 1 ), Cell( 0, 1 ), Cell( 1, 1 ), Cell( 1, 3 ).MirrorVertical(), Cell( 1, 0 ), Cell( 1, 2 ) );
		}
		if ( width == height * 6 )
		{
			return [.. Enumerable.Range( 0, 6 ).Select( x => picture.Crop( x * height, 0, height, height ) )];
		}
		return Math.Abs( width - height * 2 ) <= 1 ? Panorama( picture ) : null;
	}

	/// <summary>Turns faces seen from inside a cross to how a cube texture has them.</summary>
	static FloatImage[] Turn( FloatImage east, FloatImage west, FloatImage north, FloatImage south, FloatImage up, FloatImage down ) =>
	[
		east.MirrorHorizontal().RotateCounterClockwise(),
		west.MirrorHorizontal().RotateClockwise(),
		north.MirrorHorizontal().Rotate180(),
		south,
		up.MirrorHorizontal().Rotate180(),
		down.MirrorHorizontal(),
	];

	static FloatImage[] Panorama( FloatImage picture )
	{
		var size = Math.Max( 2, 1 << BitOperations.Log2( (uint)Math.Max( 1, picture.Width / 4 ) ) );
		var faces = new FloatImage[6];
		for ( var f = 0; f < 6; f++ )
		{
			var face = f;
			var image = faces[f] = new FloatImage( size, size, 1, Channels.Color );
			FloatImage.Rows( size, size * 16, y =>
			{
				for ( var x = 0; x < size; x++ )
				{
					var u = x * 2f / (size - 1) - 1;
					var v = y * 2f / (size - 1) - 1;
					var direction = Vector3.Normalize( face switch
					{
						0 => new( 1, -v, -u ),
						1 => new( -1, -v, u ),
						2 => new( u, -v, 1 ),
						3 => new( -u, -v, -1 ),
						4 => new( u, 1, v ),
						_ => new Vector3( u, -1, -v ),
					} );
					var around = MathF.Atan2( direction.Z, direction.X ) / (2 * MathF.PI);
					if ( around < 0 ) around++;
					var down = MathF.Acos( Math.Clamp( direction.Y, -1, 1 ) ) / MathF.PI;
					for ( var c = 0; c < 3; c++ )
						image.Row( c, y )[x] = ImageFilters.SampleWrapped( picture, c, (1 - around) * (picture.Width - 1) + 0.5f, down * (picture.Height - 1) + 0.5f );
				}
			} );
		}
		return Turn( faces[0], faces[1], faces[2], faces[3].MirrorHorizontal(), faces[4], faces[5] );
	}

	const int Samples = 2048;

	/// <summary>What a rough surface reflects: each mip after the first is blurred as a roughness of its share of the mips does.</summary>
	public static void BlurGgx( List<FloatImage>[] faces )
	{
		var mips = faces[0].Count;
		for ( var mip = mips - 1; mip >= 1; mip-- ) BlurGgx( faces, mip, (float)mip / mips );
	}

	static void BlurGgx( List<FloatImage>[] faces, int mip, float roughness )
	{
		// Reflections come from around the normal, so what's sampled is the same for every direction once turned to it
		var halfs = new Vector3[Samples];
		var weights = new float[Samples];
		var total = 0f;
		for ( var i = 0; i < Samples; i++ )
		{
			halfs[i] = HalfVector( i, roughness );
			var light = Math.Clamp( 2 * halfs[i].Z * halfs[i].Z - 1, 0, 1 );
			weights[i] = Distribution( halfs[i].Z, roughness ) * Visibility( light, halfs[i].Z, roughness );
			total += weights[i];
		}

		var size = faces[0][mip].Width;
		var roots = new Vector3[6 * size * size];
		for ( var f = 0; f < 6; f++ )
		{
			var image = faces[f][mip];
			for ( var i = 0; i < size * size; i++ )
			{
				var texel = image.Texel( i );
				roots[f * size * size + i] = Vector3.SquareRoot( Vector3.Max( new( texel.X, texel.Y, texel.Z ), Vector3.Zero ) );
			}
		}

		for ( var f = 0; f < 6; f++ )
		{
			var face = f;
			var result = new FloatImage( size, size );
			FloatImage.Rows( size, size * Samples, y =>
			{
				for ( var x = 0; x < size; x++ )
				{
					var normal = Vector3.Normalize( Direction( face, 2f * x / size - 1, 2f * y / size - 1 ) );
					var up = MathF.Abs( normal.Z ) < 0.9999f ? Vector3.UnitZ : Vector3.UnitX;
					var tangent = Vector3.Normalize( Vector3.Cross( up, normal ) );
					var bitangent = Vector3.Cross( normal, tangent );
					var sum = Vector3.Zero;
					for ( var i = 0; i < Samples; i++ )
					{
						var direction = tangent * halfs[i].X + bitangent * halfs[i].Y + normal * halfs[i].Z;
						sum += roots[Texel( direction, size )] * weights[i];
					}
					sum /= total;
					sum *= sum;
					var at = y * size + x;
					(result[0][at], result[1][at], result[2][at], result[3][at]) = (sum.X, sum.Y, sum.Z, 1);
				}
			} );
			faces[f][mip] = result;
		}
	}

	/// <summary>An evenly spread sequence of directions, closer to straight up the smoother the surface.</summary>
	static Vector3 HalfVector( int index, float roughness )
	{
		var bits = (uint)index;
		bits = (bits << 16) | (bits >> 16);
		bits = ((bits & 0x55555555) << 1) | ((bits & 0xAAAAAAAA) >> 1);
		bits = ((bits & 0x33333333) << 2) | ((bits & 0xCCCCCCCC) >> 2);
		bits = ((bits & 0x0F0F0F0F) << 4) | ((bits & 0xF0F0F0F0) >> 4);
		bits = ((bits & 0x00FF00FF) << 8) | ((bits & 0xFF00FF00) >> 8);
		var (u, v) = ((float)index / Samples, bits * 2.3283064365386963e-10f);

		var alpha = roughness * roughness;
		var angle = 2 * MathF.PI * u;
		var up = MathF.Sqrt( (1 - v) / (1 + (alpha * alpha - 1) * v) );
		var side = MathF.Sqrt( Math.Max( 0, 1 - up * up ) );
		return new( side * MathF.Cos( angle ), side * MathF.Sin( angle ), up );
	}

	static float Distribution( float normalHalf, float roughness )
	{
		var scaled = normalHalf * roughness;
		var k = roughness / (1 - normalHalf * normalHalf + scaled * scaled);
		return k * k / MathF.PI;
	}

	static float Visibility( float normalLight, float normalView, float roughness )
	{
		var squared = roughness * roughness;
		var light = normalView * MathF.Sqrt( normalLight * normalLight * (1 - squared) + squared );
		var view = normalLight * MathF.Sqrt( normalView * normalView * (1 - squared) + squared );
		return 0.5f / Math.Max( light + view, 1e-20f );
	}

	/// <summary>The texel nearest where a direction meets the cube.</summary>
	static int Texel( Vector3 direction, int size )
	{
		var absolute = Vector3.Abs( direction );
		int face;
		float x, y, longest;
		if ( absolute.X >= absolute.Y && absolute.X >= absolute.Z )
		{
			longest = absolute.X;
			face = direction.X >= 0 ? 0 : 1;
			(x, y) = (direction.X >= 0 ? -direction.Z : direction.Z, -direction.Y);
		}
		else if ( absolute.Y >= absolute.Z )
		{
			longest = absolute.Y;
			face = direction.Y >= 0 ? 2 : 3;
			(x, y) = (direction.X, direction.Y >= 0 ? direction.Z : -direction.Z);
		}
		else
		{
			longest = absolute.Z;
			face = direction.Z >= 0 ? 4 : 5;
			(x, y) = (direction.Z >= 0 ? direction.X : -direction.X, -direction.Y);
		}
		var column = Math.Clamp( (int)((x / longest * 0.5f + 0.5f) * (size - 1)), 0, size - 1 );
		var row = Math.Clamp( (int)((y / longest * 0.5f + 0.5f) * (size - 1)), 0, size - 1 );
		return (face * size + row) * size + column;
	}

	/// <summary>Each direction's light from everything on its side, in faces of <paramref name="size"/>.</summary>
	public static FloatImage[] Irradiance( IReadOnlyList<FloatImage> faces, int size )
	{
		var from = faces[0].Width;
		static Vector3 At( int face, int x, int y, int size ) => Vector3.Normalize( Direction( face, 2f * x / Math.Max( 1, size - 1 ) - 1, 2f * y / Math.Max( 1, size - 1 ) - 1 ) );

		var result = new FloatImage[6];
		Parallel.For( 0, 6, face =>
		{
			var image = result[face] = new FloatImage( size, size );
			for ( var i = 0; i < size * size; i++ )
			{
				var direction = At( face, i % size, i / size, size );
				var sum = Vector3.Zero;
				var weights = 0f;
				for ( var other = 0; other < 6; other++ )
				{
					if ( other != face && other / 2 == face / 2 ) continue;
					for ( var t = 0; t < from * from; t++ )
					{
						var weight = Vector3.Dot( direction, At( other, t % from, t / from, from ) );
						if ( weight <= 0 ) continue;
						var texel = faces[other].Texel( t );
						sum += new Vector3( texel.X, texel.Y, texel.Z ) * weight;
						weights += weight;
					}
				}
				sum /= Math.Max( weights, 1e-20f );
				(image[0][i], image[1][i], image[2][i], image[3][i]) = (sum.X, sum.Y, sum.Z, 1);
			}
		} );
		return result;
	}

	/// <summary>
	/// How light arrives from everywhere, as nine numbers for each color: the spherical harmonics up to the second band. The
	/// engine lights rough surfaces with them.
	/// </summary>
	public static float[] Radiance( IReadOnlyList<FloatImage> faces )
	{
		var sums = new double[27];
		var total = 0.0;
		Span<float> basis = stackalloc float[9];
		for ( var f = 0; f < 6; f++ )
		{
			var image = faces[f];
			var size = image.Width;
			var area = 4f / (size * size);
			for ( var i = 0; i < size * size; i++ )
			{
				var direction = Vector3.Normalize( Direction( f, 2f * (i % size + 0.5f) / size - 1, 2f * (i / size + 0.5f) / size - 1 ) );
				var absolute = Vector3.Abs( direction );
				var longest = Math.Max( absolute.X, Math.Max( absolute.Y, absolute.Z ) );

				// How much of the sphere around the cube the texel covers
				var solid = area * longest * longest * longest;
				Harmonics( direction, basis );
				var texel = image.Texel( i );
				for ( var c = 0; c < 3; c++ )
				{
					for ( var n = 0; n < 9; n++ ) sums[c * 9 + n] += (double)basis[n] * solid * texel[c];
				}
				total += solid;
			}
		}
		return Array.ConvertAll( sums, x => (float)(x * 4 * Math.PI / total) );
	}

	static void Harmonics( Vector3 d, Span<float> to )
	{
		to[0] = 0.28209479f;
		to[1] = -0.48860251f * d.Y;
		to[2] = 0.48860251f * d.Z;
		to[3] = -0.48860251f * d.X;
		to[4] = 1.09254843f * d.X * d.Y;
		to[5] = -1.09254843f * d.Y * d.Z;
		to[6] = 0.31539157f * (3 * d.Z * d.Z - 1);
		to[7] = -1.09254843f * d.X * d.Z;
		to[8] = 0.54627421f * (d.X * d.X - d.Y * d.Y);
	}
}
