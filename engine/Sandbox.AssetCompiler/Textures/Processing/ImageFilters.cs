using System.Numerics;
using System.Runtime.InteropServices;

namespace Sandbox.AssetCompiler.Textures;

/// <summary>Makes pictures smaller, larger and blurrier.</summary>
static class ImageFilters
{
	/// <summary>How many mips a picture has down to one texel.</summary>
	public static int MipCount( int width, int height, int depth ) => BitOperations.Log2( (uint)Math.Max( width, Math.Max( height, depth ) ) ) + 1;

	/// <summary>Where a texel of a halved row comes from: two texels, or three of an odd row, which don't divide evenly.</summary>
	readonly record struct Tap( int First, int Count, float Weight0, float Weight1, float Weight2 )
	{
		public static Tap[] For( int source )
		{
			var taps = new Tap[Math.Max( 1, source / 2 )];
			for ( var i = 0; i < taps.Length; i++ )
			{
				taps[i] = source == 1 ? new( 0, 1, 1, 0, 0 )
					: (source & 1) == 0 ? new( i * 2, 2, 0.5f, 0.5f, 0 )
					: new( i * 2, 3, (float)(taps.Length - i) / source, (float)taps.Length / source, (i + 1f) / source );
			}
			return taps;
		}

		public float this[int index] => index switch { 0 => Weight0, 1 => Weight1, _ => Weight2 };
	}

	/// <summary>The next mip: each side halved, every texel the average of what it covers.</summary>
	public static FloatImage Halve( FloatImage source )
	{
		var columns = Tap.For( source.Width );
		var rows = Tap.For( source.Height );
		var slices = Tap.For( source.Depth );
		var result = source.Like( columns.Length, rows.Length, slices.Length );
		var even = (source.Width & 1) == 0;

		FloatImage.Rows( rows.Length * slices.Length, source.Width * 4, i =>
		{
			var (z, y) = Math.DivRem( i, rows.Length );
			var row = new float[source.Width];
			for ( var c = 0; c < 4; c++ )
			{
				if ( !source.Has( c ) ) continue;
				var first = true;
				for ( var sz = 0; sz < slices[z].Count; sz++ )
				{
					for ( var sy = 0; sy < rows[y].Count; sy++ )
					{
						AddScaled( row, source.Row( c, rows[y].First + sy, slices[z].First + sz ), slices[z][sz] * rows[y][sy], first );
						first = false;
					}
				}

				var to = result.Row( c, y, z );
				if ( even )
				{
					for ( var x = 0; x < to.Length; x++ ) to[x] = (row[x * 2] + row[x * 2 + 1]) * 0.5f;
				}
				else
				{
					for ( var x = 0; x < to.Length; x++ )
					{
						var tap = columns[x];
						var sum = 0f;
						for ( var s = 0; s < tap.Count; s++ ) sum += row[tap.First + s] * tap[s];
						to[x] = sum;
					}
				}
			}
		} );
		return result;
	}

	static void AddScaled( Span<float> to, ReadOnlySpan<float> from, float weight, bool replace )
	{
		var target = MemoryMarshal.Cast<float, Vector<float>>( to );
		var source = MemoryMarshal.Cast<float, Vector<float>>( from );
		for ( var i = 0; i < target.Length; i++ ) target[i] = replace ? source[i] * weight : target[i] + source[i] * weight;
		for ( var i = target.Length * Vector<float>.Count; i < to.Length; i++ ) to[i] = replace ? from[i] * weight : to[i] + from[i] * weight;
	}

	/// <summary>A picture and all its mips, or the first <paramref name="limit"/>.</summary>
	public static List<FloatImage> Chain( FloatImage top, int limit = int.MaxValue )
	{
		var mips = new List<FloatImage> { top };
		while ( mips.Count < limit && mips[^1].Largest > 1 ) mips.Add( Halve( mips[^1] ) );
		return mips;
	}

	/// <summary>A picture at another size, each texel blended from the four nearest its middle. Past an edge is that edge, or the opposite one.</summary>
	public static FloatImage Resize( FloatImage source, int width, int height, bool clamp )
	{
		var result = source.Like( width, height, source.Depth );
		var columns = Places( source.Width, width, clamp );
		var rows = Places( source.Height, height, clamp );
		for ( var c = 0; c < 4; c++ )
		{
			if ( source[c] is not { } from ) continue;
			var channel = c;
			FloatImage.Rows( height * source.Depth, width * 2, i =>
			{
				var (z, y) = Math.DivRem( i, height );
				var above = source.Row( channel, rows[y].First, z );
				var below = source.Row( channel, rows[y].Second, z );
				var blend = rows[y].Blend;
				var to = result.Row( channel, y, z );
				for ( var x = 0; x < to.Length; x++ )
				{
					var (left, right, across) = columns[x];
					var top = above[left] + (above[right] - above[left]) * across;
					var bottom = below[left] + (below[right] - below[left]) * across;
					to[x] = top + (bottom - top) * blend;
				}
			} );
		}
		return result;
	}

	static (int First, int Second, float Blend)[] Places( int source, int target, bool clamp )
	{
		var places = new (int, int, float)[target];
		var ratio = (float)source / target;
		for ( var i = 0; i < target; i++ ) places[i] = Place( (i + 0.5f) * ratio, source, clamp );
		return places;
	}

	static (int First, int Second, float Blend) Place( float at, int size, bool clamp )
	{
		at -= 0.5f;
		if ( clamp )
		{
			at = Math.Max( 0, at );
			var first = Math.Min( (int)at, size - 1 );
			return (first, Math.Min( size - 1, first + 1 ), at - (int)at);
		}
		if ( at < 0 ) at += size;
		var left = Math.Min( (int)at, size - 1 );
		return (left, left + 1 < size ? left + 1 : 0, at - (int)at);
	}

	/// <summary>One texel of the first slice, blended from the four nearest. The picture repeats.</summary>
	public static float SampleWrapped( FloatImage image, int channel, float x, float y )
	{
		if ( !image.Has( channel ) ) return image.Constant( channel );
		var (left, right, across) = Place( x, image.Width, false );
		var (top, bottom, down) = Place( y, image.Height, false );
		var above = image.Row( channel, top );
		var below = image.Row( channel, bottom );
		return float.Lerp( float.Lerp( above[left], above[right], across ), float.Lerp( below[left], below[right], across ), down );
	}

	/// <summary>A sharper reduction than halving: Lanczos over six texels of the result. Any ratio, for flat pictures.</summary>
	public static FloatImage Sharp( FloatImage source, int width, int height, bool clampX, bool clampY )
	{
		const int Diameter = 6;
		const float Radius = Diameter / 2f;

		static (int First, float[] Weights) Kernel( int source, int target )
		{
			var ratio = Math.Max( 1, source / target );
			if ( ratio == 1 ) return (0, [1]);
			var weights = new float[Diameter * ratio];
			var start = ratio / 2 - weights.Length / 2;
			var sum = 0f;
			for ( var i = 0; i < weights.Length; i++ )
			{
				// How far the source's texel is from the middle of the result's, in texels of the result
				var distance = Math.Abs( (start + i + 0.5f) / ratio - 0.5f );
				weights[i] = distance >= Radius ? 0 : Sinc( MathF.PI * distance ) * Sinc( MathF.PI * distance / Radius );
				sum += weights[i];
			}
			for ( var i = 0; i < weights.Length; i++ ) weights[i] /= sum;
			return (start, weights);
		}

		static float Sinc( float x ) => MathF.Abs( x ) < 1e-6f ? 1 : MathF.Sin( x ) / x;

		var (firstX, weightsX) = Kernel( source.Width, width );
		var (firstY, weightsY) = Kernel( source.Height, height );
		var stepX = Math.Max( 1, source.Width / width );
		var stepY = Math.Max( 1, source.Height / height );
		var result = new FloatImage( width, height, source.Depth );

		FloatImage.Rows( height * source.Depth, source.Width * weightsY.Length, i =>
		{
			var (z, y) = Math.DivRem( i, height );
			var row = new float[source.Width];
			for ( var c = 0; c < 4; c++ )
			{
				var to = result.Row( c, y, z );
				if ( !source.Has( c ) )
				{
					to.Fill( source.Constant( c ) );
					continue;
				}
				for ( var k = 0; k < weightsY.Length; k++ )
					AddScaled( row, source.Row( c, Wrap( y * stepY + firstY + k, source.Height, clampY ), z ), weightsY[k], k == 0 );
				for ( var x = 0; x < width; x++ )
				{
					var sum = 0f;
					for ( var k = 0; k < weightsX.Length; k++ ) sum += row[Wrap( x * stepX + firstX + k, row.Length, clampX )] * weightsX[k];
					to[x] = Math.Clamp( sum, 0, 1 );
				}
			}
		} );
		return result;
	}

	public static int Wrap( int at, int size, bool clamp )
	{
		if ( (uint)at < (uint)size ) return at;
		if ( clamp ) return at < 0 ? 0 : size - 1;
		at %= size;
		return at < 0 ? at + size : at;
	}

	/// <summary>Blurs a picture that repeats, with weights along each axis.</summary>
	public static FloatImage BlurWrapped( FloatImage source, float[] weights )
	{
		var radius = weights.Length / 2;
		var result = new FloatImage( source.Width, source.Height, source.Depth );
		FloatImage.Rows( source.Height * source.Depth, source.Width * weights.Length, i =>
		{
			var (z, y) = Math.DivRem( i, source.Height );
			var row = new float[source.Width];
			for ( var c = 0; c < 4; c++ )
			{
				var to = result.Row( c, y, z );
				if ( !source.Has( c ) )
				{
					to.Fill( source.Constant( c ) );
					continue;
				}
				for ( var k = 0; k < weights.Length; k++ ) AddScaled( row, source.Row( c, Wrap( y + k - radius, source.Height, false ), z ), weights[k], k == 0 );
				for ( var x = 0; x < row.Length; x++ )
				{
					var sum = 0f;
					for ( var k = 0; k < weights.Length; k++ ) sum += row[Wrap( x + k - radius, row.Length, false )] * weights[k];
					to[x] = sum;
				}
			}
		} );
		return result;
	}
}
