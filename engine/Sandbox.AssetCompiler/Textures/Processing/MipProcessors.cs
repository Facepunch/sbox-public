using System.Globalization;
using System.Numerics;

namespace Sandbox.AssetCompiler.Textures;

using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

/// <summary>
/// Makes a texture's mips from one or two pictures, in the way an output channel asks for. Every way has a version, which goes
/// up when what it makes changes, so textures that use it compile again.
/// </summary>
sealed class MipProcessors( TextureProcessor processor, IReadOnlyList<IReadOnlyList<FloatImage>> inputs, TextureOptions options, Action<string> use )
{
	/// <summary>The roughness of a perfect mirror, which lighting can't handle being 0.</summary>
	const float MinRoughness = 0.01f;

	/// <summary>How many times rougher a surface can be one way than across it.</summary>
	const float MaxAnisotropy = 8;

	public static readonly (string Name, uint Version)[] Versions =
	[
		("Mip None", 1), ("Mip Box", 1), ("Mip Box Inverse", 1), ("Mip Multiply", 1), ("Mip Normals", 1), ("Mip HemiOctNormal", 1),
		("Mip HemiOctIsoRoughness_RG_B", 1), ("Mip HemiOctAnisoRoughness_RG_BA", 1), ("Mip AnisoRoughness_RG", 1),
		("Mip HemiOctAnisoRoughness", 3), ("Mip AnisoNormals", 5), ("Mip Auto Levels", 1), ("Mip Gradient2D", 1), ("Mip MipSize", 1),
		("Mip AlphaWeighted", 1), ("Mip PreserveCoverage", 5), ("Mip GGXCubeMapBlur", 3), ("Mip RGBM", 3), ("Mip Nice", 1), ("Mip Height Combine", 1),
	];

	/// <summary>
	/// The mips of each face. <paramref name="inputs"/> are the faces of each picture, and <paramref name="use"/> is told the
	/// name of every version that matters.
	/// </summary>
	public static List<FloatImage>[] Run( TextureProcessor processor, IReadOnlyList<IReadOnlyList<FloatImage>> inputs, TextureOptions options, Action<string> use ) =>
		new MipProcessors( processor, inputs, options, use ).Run();

	int Faces => inputs[0].Count;

	List<FloatImage>[] Run()
	{
		var name = processor.Algorithm;
		return name switch
		{
			_ when name.Length == 0 || name.Equals( "None", StringComparison.OrdinalIgnoreCase ) => Each( "Mip None", 0, false, x => [x] ),
			"Box" => Each( "Mip Box", 1, false, x => ImageFilters.Chain( x.Clone() ) ),
			"BoxInverse" => Each( "Mip Box Inverse", 1, true, BoxInverse ),
			"MultiplyBox" => Pairs( "Mip Multiply", true, ( a, b ) => ImageFilters.Chain( Multiply( a, b ) ) ),
			"MultiplyNoMip" => Pairs( "Mip Multiply", true, ( a, b ) => [Multiply( a, b )] ),
			"MipNormal" => Each( "Mip Normals", 1, false, x => ImageFilters.Chain( x.Clone() ), "Mip Box" ),
			"HemiOctNormal" => Each( "Mip HemiOctNormal", 1, true, HemiOctNormal ),
			"HemiOctIsoRoughness_RG_B" => Rearrange( "Mip HemiOctIsoRoughness_RG_B", ( r, g, b, a ) => (a, g, (r + b) * 0.5f, 1) ),
			"HemiOctAnisoRoughness_RG_BA" => Rearrange( "Mip HemiOctAnisoRoughness_RG_BA", ( r, g, b, a ) => (a, g, r, b) ),
			"AnisoRoughness_RG" => Rearrange( "Mip AnisoRoughness_RG", ( r, g, b, a ) => (r, b, 1, 1) ),
			"HemiOctAnisoRoughness" => HemiOctAnisoRoughness(),
			"AnisoNormal" => Pairs( "Mip AnisoNormals", true, ( a, b ) => AnisoNormal( a, b, true ) ),
			"AnisoNormalRoughness" => Pairs( "Mip AnisoNormals", true, ( a, b ) => AnisoNormal( a, b, false ) ),
			"Mip2DGradient" => Each( "Mip Gradient2D", 1, true, x => ImageFilters.Chain( x ).ConvertAll( Gradient ) ),
			"MipWidth" => Each( "Mip MipSize", 1, true, x => Sizes( x, i => i.Width ) ),
			"MipHeight" => Each( "Mip MipSize", 1, true, x => Sizes( x, i => i.Height ) ),
			"MipDepth" => Each( "Mip MipSize", 1, true, x => Sizes( x, i => i.Depth ) ),
			"AlphaWeighted" => Pairs( "Mip AlphaWeighted", true, AlphaWeighted ),
			"PreserveCoverage" => Each( "Mip PreserveCoverage", 1, true, PreserveCoverage ),
			"GGXCubeMapBlur" => BlurCube( false ),
			"GGXCubeMapBlur_RGBM" => BlurCube( true ),
			"RGBM" => EncodeRgbm(),
			"Nice" => Each( "Mip Nice", 1, false, Nice ),
			"WrapGaussian" => Each( "Mip Box", 1, true, Gaussian ),
			_ when name.StartsWith( "Box", StringComparison.Ordinal ) && Number( name[3..] ) is { } count => Each( "Mip Box", 1, false, x => ImageFilters.Chain( x.Clone(), Math.Max( 1, count ) ) ),
			_ when name.StartsWith( "AutoLevels", StringComparison.OrdinalIgnoreCase ) => Each( "Mip Auto Levels", 1, false, x => AutoLevels( x, name[10..] ), "Mip Box" ),
			_ when name.StartsWith( "HeightCombine", StringComparison.OrdinalIgnoreCase ) => Pairs( "Mip Height Combine", false, ( a, b ) => HeightCombine( a, b, name[13..] ) ),
			_ => throw new CompileException( $"Unknown mip algorithm \"{name}\"" ),
		};
	}

	/// <summary>The number some text starts with, or null.</summary>
	static int? Number( string text )
	{
		var length = 0;
		while ( length < text.Length && char.IsAsciiDigit( text[length] ) ) length++;
		return int.TryParse( text.AsSpan( 0, length ), CultureInfo.InvariantCulture, out var number ) ? number : null;
	}

	/// <param name="count">How many pictures it takes, or 0 if any after the first are ignored.</param>
	List<FloatImage>[] Each( string version, int count, bool powerOfTwo, Func<FloatImage, List<FloatImage>> make, string alsoVersion = null )
	{
		use( version );
		if ( alsoVersion is not null ) use( alsoVersion );
		if ( count > 0 ) Expect( count, count );
		var faces = new List<FloatImage>[Faces];
		for ( var f = 0; f < faces.Length; f++ )
		{
			if ( powerOfTwo ) CheckPowerOfTwo( inputs[0][f] );
			faces[f] = make( inputs[0][f] );
		}
		return faces;
	}

	List<FloatImage>[] Pairs( string version, bool powerOfTwo, Func<FloatImage, FloatImage, List<FloatImage>> make )
	{
		use( version );
		Expect( 2, 2 );
		var faces = new List<FloatImage>[Faces];
		for ( var f = 0; f < faces.Length; f++ )
		{
			var (a, b) = (inputs[0][f], inputs[1][f]);
			if ( powerOfTwo )
			{
				CheckFlat( a );
				CheckFlat( b );
				CheckPowerOfTwo( a );
				CheckPowerOfTwo( b );
			}
			faces[f] = make( a, b );
		}
		return faces;
	}

	void Expect( int least, int most )
	{
		if ( inputs.Count < least || inputs.Count > most )
			throw new CompileException( $"Mip algorithm {processor.Algorithm} needs {(least == most ? $"{least}" : $"{least} or {most}")} input textures, not {inputs.Count}" );
		if ( inputs.Any( x => x.Count != Faces ) ) throw new CompileException( $"Mip algorithm {processor.Algorithm} needs input textures with as many faces as each other" );
	}

	void CheckPowerOfTwo( FloatImage image )
	{
		if ( !image.IsPowerOfTwo )
			throw new CompileException( $"Mip algorithm {processor.Algorithm} needs sizes that are powers of two, not {image.Width}x{image.Height}{(image.Depth > 1 ? $"x{image.Depth}" : "")}" );
	}

	void CheckFlat( FloatImage image )
	{
		if ( image.Depth > 1 ) throw new CompileException( $"Mip algorithm {processor.Algorithm} can't make volumes" );
	}

	static List<FloatImage> BoxInverse( FloatImage image )
	{
		image = image.Clone();
		image.ForEachRow( Channels.All, row =>
		{
			foreach ( ref var value in row ) value = 1 - value;
		} );
		return ImageFilters.Chain( image );
	}

	static FloatImage Multiply( FloatImage a, FloatImage b )
	{
		var width = Math.Max( a.Width, b.Width );
		var height = Math.Max( a.Height, b.Height );
		a = Sized( a, width, height );
		b = Sized( b, width, height );
		var result = a.Clone();
		for ( var c = 0; c < 4; c++ )
		{
			if ( result[c] is not { } values ) continue;
			for ( var i = 0; i < values.Length; i++ ) values[i] *= b[c, i];
		}
		return result;
	}

	static FloatImage Sized( FloatImage image, int width, int height ) => image.Width == width && image.Height == height ? image : ImageFilters.Resize( image, width, height, false );

	static List<FloatImage> HeightCombine( FloatImage a, FloatImage b, string method )
	{
		b = Sized( b, a.Width, a.Height );
		if ( b.Depth != a.Depth ) throw new CompileException( "Mip algorithm HeightCombine needs input textures as deep as each other" );
		var result = b.Clone();
		var red = result.Require( 0 );
		var average = method.Contains( "method2", StringComparison.OrdinalIgnoreCase );
		for ( var i = 0; i < red.Length; i++ ) red[i] = average ? (1 - a[0, i] + red[i]) * 0.5f : Math.Max( a[0, i], red[i] );
		return ImageFilters.Chain( result );
	}

	static List<FloatImage> AutoLevels( FloatImage image, string method )
	{
		var mips = ImageFilters.Chain( image.Clone() );
		var fromGamma = method.Contains( "gammatolinear", StringComparison.OrdinalIgnoreCase );
		var perChannel = method.Contains( "perchannel", StringComparison.OrdinalIgnoreCase );
		var weights = method.Contains( "luminance", StringComparison.OrdinalIgnoreCase )
			? fromGamma ? new Vector3( 0.3086f, 0.6094f, 0.0820f ) : new( 0.2125f, 0.7154f, 0.0721f )
			: new( 0.3333f );
		if ( fromGamma ) mips.ForEach( x => ColorSpaces.ToLinear( x, ColorSpace.Srgb ) );

		var ranges = new (float Low, float High)[5];
		Array.Fill( ranges, (float.MaxValue, float.MinValue) );
		void Grow( int range, float value ) => ranges[range] = (Math.Min( ranges[range].Low, value ), Math.Max( ranges[range].High, value ));
		float Gray( Vector4 texel ) => Vector3.Dot( new( texel.X, texel.Y, texel.Z ), weights );
		for ( var i = 0; i < mips[0].Texels; i++ )
		{
			var texel = mips[0].Texel( i );
			for ( var c = 0; c < 4; c++ ) Grow( c, texel[c] );
			Grow( 4, Gray( texel ) );
		}

		float Remap( int range, float value )
		{
			var (low, high) = ranges[range];
			return high > low ? Math.Clamp( (value - low) / (high - low), 0, 1 ) : Math.Clamp( value, 0, 1 );
		}
		foreach ( var mip in mips )
		{
			for ( var c = 0; c < 4; c++ ) mip.Require( c );
			for ( var i = 0; i < mip.Texels; i++ )
			{
				var texel = mip.Texel( i );
				var gray = perChannel ? 0 : Remap( 4, Gray( texel ) );
				for ( var c = 0; c < 3; c++ ) mip[c][i] = perChannel ? Remap( c, texel[c] ) : gray;
				mip[3][i] = Remap( 3, texel.W );
			}
		}
		return mips;
	}

	// Normals and roughness

	/// <summary>
	/// A normal as a place on a square: the half octahedron it points at, turned and flattened. Two channels, spread evenly over
	/// directions.
	/// </summary>
	static (float X, float Y) HemiOct( float x, float y )
	{
		x = x * 2 - 1;
		y = y * 2 - 1;
		var z = MathF.Sqrt( Math.Clamp( 1 - x * x - y * y, 0, 1 ) );
		var scale = 1 / Math.Max( MathF.Abs( x ) + MathF.Abs( y ) + z, 1e-20f );
		x *= scale;
		y *= scale;
		return ((x + y) * 0.5f + 0.5f, (x - y) * 0.5f + 0.5f);
	}

	static List<FloatImage> HemiOctNormal( FloatImage image )
	{
		var mips = ImageFilters.Chain( image.Clone() );
		return mips.ConvertAll( mip =>
		{
			var result = new FloatImage( mip.Width, mip.Height, mip.Depth, Channels.Green | Channels.Alpha );
			result.SetConstant( 0, MinRoughness );
			result.SetConstant( 2, MinRoughness );
			FloatImage.Rows( mip.Height * mip.Depth, mip.Width, y =>
			{
				for ( var i = y * mip.Width; i < (y + 1) * mip.Width; i++ ) (result[3][i], result[1][i]) = HemiOct( mip[0, i], mip[1, i] );
			} );
			result.Require( 0 );
			result.Require( 2 );
			return result;
		} );
	}

	List<FloatImage>[] Rearrange( string version, Func<float, float, float, float, (float, float, float, float)> convert )
	{
		use( version );
		var faces = HemiOctAnisoRoughness();
		foreach ( var mip in faces.SelectMany( x => x ) )
		{
			FloatImage.Rows( mip.Height, mip.Width, y =>
			{
				for ( var i = y * mip.Width; i < (y + 1) * mip.Width; i++ )
					(mip[0][i], mip[1][i], mip[2][i], mip[3][i]) = convert( mip[0][i], mip[1][i], mip[2][i], mip[3][i] );
			} );
		}
		return faces;
	}

	/// <summary>
	/// Normals with how rough the surface is each way. A smaller mip's texel covers normals that point different ways, which
	/// from further off looks like a rougher surface, so how much they vary is added.
	/// </summary>
	List<FloatImage>[] HemiOctAnisoRoughness()
	{
		use( "Mip HemiOctAnisoRoughness" );
		Expect( 1, 2 );
		var faces = new List<FloatImage>[Faces];
		for ( var f = 0; f < faces.Length; f++ )
		{
			var normal = inputs[0][f];
			var gloss = inputs.Count > 1 ? inputs[1][f] : null;
			var width = Math.Max( normal.Width, gloss?.Width ?? 1 );
			var height = Math.Max( normal.Height, gloss?.Height ?? 1 );
			CheckFlat( normal );
			if ( gloss is not null ) CheckFlat( gloss );
			normal = Sized( normal, width, height );
			gloss = gloss is null ? null : Sized( gloss, width, height );
			CheckPowerOfTwo( normal );

			// Red and green are the normal and its squares, blue and alpha roughness each way
			var values = new FloatImage( width, height );
			var squares = new FloatImage( width, height, 1, Channels.Red | Channels.Green );
			FloatImage.Rows( height, width, y =>
			{
				for ( var i = y * width; i < (y + 1) * width; i++ )
				{
					var x = values[0][i] = normal[0, i];
					var up = values[1][i] = normal[1, i];
					squares[0][i] = x * x;
					squares[1][i] = up * up;
					values[2][i] = gloss is null ? 0 : 1 - gloss[0, i];
					values[3][i] = gloss is null ? 0 : 1 - gloss[1, i];
				}
			} );

			var means = ImageFilters.Chain( values );
			var spreads = ImageFilters.Chain( squares );
			faces[f] = [.. means.Select( ( mean, mip ) => PackRoughness( mean, spreads[mip], mip > 0 ) )];
		}
		return faces;
	}

	static FloatImage PackRoughness( FloatImage mean, FloatImage squares, bool spread )
	{
		var result = new FloatImage( mean.Width, mean.Height );
		FloatImage.Rows( mean.Height, mean.Width * 4, y =>
		{
			for ( var i = y * mean.Width; i < (y + 1) * mean.Width; i++ )
			{
				var roughX = mean[2][i];
				var roughY = mean[3][i];
				if ( spread )
				{
					roughX += Deviation( mean[0][i], squares[0][i], 1.5f );
					roughY += Deviation( mean[1][i], squares[1][i], 1.5f );
				}
				roughX = Math.Max( roughX, MinRoughness );
				roughY = Math.Max( roughY, MinRoughness );

				var least = Math.Max( roughX, roughY ) / Math.Min( Math.Max( roughX, roughY ) / Math.Min( roughX, roughY ), MaxAnisotropy );
				result[0][i] = Math.Max( roughX, least );
				result[2][i] = Math.Max( roughY, least );
				(result[3][i], result[1][i]) = HemiOct( mean[0][i], mean[1][i] );
			}
		} );
		return result;
	}

	/// <summary>How much values from 0 to 1 vary, on a scale from -1 to 1.</summary>
	static float Deviation( float mean, float meanOfSquares, float power )
	{
		var deviation = 2 * MathF.Sqrt( Math.Max( 0, meanOfSquares - mean * mean ) );
		return power == 1 ? deviation : MathF.Pow( deviation, power );
	}

	List<FloatImage> AnisoNormal( FloatImage normal, FloatImage gloss, bool invert )
	{
		var width = Math.Max( normal.Width, gloss.Width );
		var height = Math.Max( normal.Height, gloss.Height );
		normal = Sized( normal, width, height );
		gloss = Sized( gloss, width, height );

		var values = new FloatImage( width, height );
		var squares = new FloatImage( width, height, 1, Channels.Red | Channels.Green );
		for ( var i = 0; i < values.Texels; i++ )
		{
			values[0][i] = normal[0, i];
			values[1][i] = normal[1, i];
			squares[0][i] = normal[0, i] * normal[0, i];
			squares[1][i] = normal[1, i] * normal[1, i];
			values[2][i] = invert ? 1 - gloss[0, i] : gloss[0, i];
			values[3][i] = invert ? 1 - gloss[1, i] : gloss[1, i];
		}

		var means = ImageFilters.Chain( values );
		var spreads = ImageFilters.Chain( squares );
		for ( var mip = 0; mip < means.Count; mip++ )
		{
			for ( var c = 0; c < 2; c++ )
			{
				var channel = means[mip][c];
				for ( var i = 0; i < channel.Length; i++ ) channel[i] = mip == 0 ? 0 : Deviation( channel[i], spreads[mip][c][i], 1 );
			}
		}
		return means;
	}

	/// <summary>Which way a height map slopes, in red and green.</summary>
	static FloatImage Gradient( FloatImage image )
	{
		var result = new FloatImage( image.Width, image.Height, image.Depth, Channels.Red | Channels.Green );
		for ( var i = 0; i < image.Texels; i++ )
		{
			var slope = Slope( image, i );
			var length = slope.Length();
			slope = length > 1e-6f ? slope / length * 0.5f + new Vector2( 0.5f ) : new( 0.5f );
			result[0][i] = slope.X;
			result[1][i] = slope.Y;
		}
		return result;
	}

	/// <summary>A Sobel filter of red. The picture repeats.</summary>
	internal static Vector2 Slope( FloatImage image, int index )
	{
		var (rest, x) = Math.DivRem( index, image.Width );
		var (z, y) = Math.DivRem( rest, image.Height );
		var left = x > 0 ? x - 1 : image.Width - 1;
		var right = x + 1 < image.Width ? x + 1 : 0;
		var above = y > 0 ? y - 1 : image.Height - 1;
		var below = y + 1 < image.Height ? y + 1 : 0;
		float At( int column, int row ) => image[0, image.Index( column, row, z )];

		return new(
			At( right, above ) + 2 * At( right, y ) + At( right, below ) - At( left, above ) - 2 * At( left, y ) - At( left, below ),
			At( left, below ) + 2 * At( x, below ) + At( right, below ) - At( left, above ) - 2 * At( x, above ) - At( right, above ) );
	}

	/// <summary>Mips that say how large they are, for shaders to find out which mip they sample.</summary>
	static List<FloatImage> Sizes( FloatImage image, Func<FloatImage, int> side )
	{
		var mips = new List<FloatImage>();
		var (width, height, depth) = (image.Width, image.Height, image.Depth);
		while ( true )
		{
			var mip = new FloatImage( width, height, depth, Channels.Red );
			Array.Fill( mip[0], MathF.Log2( side( mip ) ) / 16 );
			mips.Add( mip );
			if ( width == 1 && height == 1 && depth == 1 ) return mips;
			(width, height, depth) = (Math.Max( 1, width / 2 ), Math.Max( 1, height / 2 ), Math.Max( 1, depth / 2 ));
		}
	}

	// Transparency

	/// <summary>Color from the first picture and alpha from the second's red. Texels count towards a mip's color as much as they show.</summary>
	static List<FloatImage> AlphaWeighted( FloatImage color, FloatImage mask )
	{
		var width = Math.Max( color.Width, mask.Width );
		var height = Math.Max( color.Height, mask.Height );
		color = Sized( color, width, height );
		mask = Sized( mask, width, height );

		var top = new FloatImage( width, height );
		for ( var i = 0; i < top.Texels; i++ )
		{
			for ( var c = 0; c < 3; c++ ) top[c][i] = color[c, i];
			top[3][i] = mask[0, i];
		}

		var mips = new List<FloatImage> { top };
		while ( mips[^1].Largest > 1 )
		{
			var from = mips[^1];
			var weighted = from.Clone();
			for ( var c = 0; c < 3; c++ )
			{
				for ( var i = 0; i < weighted.Texels; i++ ) weighted[c][i] *= weighted[3][i];
			}
			var mip = ImageFilters.Halve( weighted );
			for ( var i = 0; i < mip.Texels; i++ )
			{
				var alpha = mip[3][i];
				for ( var c = 0; c < 3; c++ ) mip[c][i] = alpha > 0 ? mip[c][i] / alpha : 0;
			}
			mips.Add( mip );
		}
		foreach ( var mip in mips ) Dilate( mip, 2 );
		return mips;
	}

	/// <summary>Gives texels that don't show the color of ones near them that do, as sampling blends them.</summary>
	static void Dilate( FloatImage image, int radius )
	{
		var source = image.Clone();
		var alpha = source[3];
		FloatImage.Rows( image.Height, image.Width * 4, y =>
		{
			for ( var x = 0; x < image.Width; x++ )
			{
				var at = image.Index( x, y );
				if ( alpha[at] > 0 ) continue;
				var sum = Vector4.Zero;
				for ( var ny = Math.Max( 0, y - radius ); ny <= Math.Min( image.Height - 1, y + radius ); ny++ )
				{
					for ( var nx = Math.Max( 0, x - radius ); nx <= Math.Min( image.Width - 1, x + radius ); nx++ )
					{
						var texel = source.Texel( source.Index( nx, ny ) );
						if ( texel.W > 0 ) sum += new Vector4( texel.X, texel.Y, texel.Z, 1 ) * texel.W;
					}
				}
				if ( sum.W <= 0 ) continue;
				for ( var c = 0; c < 3; c++ ) image[c][at] = sum[c] / sum.W;
			}
		} );
	}

	/// <summary>Where samples between four texels are, as how much each texel counts.</summary>
	static readonly Vector4[] coverageSamples =
	[
		new( 0.0625f, 0.1875f, 0.1875f, 0.5625f ), new( 0.5625f, 0.1875f, 0.1875f, 0.0625f ), new( 0.015625f, 0.109375f, 0.109375f, 0.765625f ),
		new( 0.390625f, 0.234375f, 0.234375f, 0.140625f ), new( 0.140625f, 0.234375f, 0.234375f, 0.390625f ), new( 0.765625f, 0.109375f, 0.109375f, 0.015625f ),
		new( 0.00390625f, 0.0585938f, 0.0585938f, 0.878906f ), new( 0.316406f, 0.246094f, 0.246094f, 0.191406f ), new( 0.0976563f, 0.214844f, 0.214844f, 0.472656f ),
		new( 0.660156f, 0.152344f, 0.152344f, 0.0351563f ), new( 0.0351563f, 0.152344f, 0.152344f, 0.660156f ), new( 0.472656f, 0.214844f, 0.214844f, 0.0976563f ),
		new( 0.191406f, 0.246094f, 0.246094f, 0.316406f ), new( 0.878906f, 0.0585938f, 0.0585938f, 0.00390625f ), new( 0.000976563f, 0.0302734f, 0.0302734f, 0.938477f ),
		new( 0.282227f, 0.249023f, 0.249023f, 0.219727f ),
	];

	const float CoverageThreshold = 0.5f;

	/// <summary>The share of a mask that's over the threshold, once it's scaled.</summary>
	static float Coverage( FloatImage image, float scale )
	{
		if ( image.Width < 2 || image.Height < 2 ) return 0;
		var covered = 0L;
		var red = image[0];
		FloatImage.Rows( image.Height - 1, image.Width * coverageSamples.Length, y =>
		{
			var count = 0;
			var above = y * image.Width;
			var below = above + image.Width;
			for ( var x = 1; x < image.Width; x++ )
			{
				var corners = Vector4.Min( Vector4.Max( new Vector4( red[above + x], red[below + x], red[above + x - 1], red[below + x - 1] ) * scale, Vector4.Zero ), Vector4.One );
				if ( Math.Max( Math.Max( corners.X, corners.Y ), Math.Max( corners.Z, corners.W ) ) < CoverageThreshold ) continue;
				foreach ( var sample in coverageSamples )
				{
					if ( Vector4.Dot( sample, corners ) >= CoverageThreshold ) count++;
				}
			}
			Interlocked.Add( ref covered, count );
		} );
		return (float)((double)covered / ((image.Width - 1L) * (image.Height - 1) * coverageSamples.Length));
	}

	/// <summary>Keeps as much of a cutout showing in every mip, where plain averages would make thin parts vanish.</summary>
	static List<FloatImage> PreserveCoverage( FloatImage image )
	{
		image = image.Clone();
		image.Require( 0 );
		var target = Coverage( image, 1 );
		var mips = new List<FloatImage> { image };
		while ( mips[^1].Largest > 1 )
		{
			var plain = ImageFilters.Halve( mips[^1] );
			if ( target <= 0 || plain.Width == 1 || plain.Height == 1 )
			{
				// Coverage is measured between texels, which a single row of them has nothing of
				mips.Add( plain );
				continue;
			}

			float low = 0, high = 8;
			while ( high - low > 0.01f )
			{
				var middle = 0.5f * (low + high);
				if ( Coverage( plain, middle ) < target ) low = middle;
				else high = middle;
			}

			var scale = 0.5f * (low + high);
			var scaled = plain.Clone();
			scaled.ForEachColor( row =>
			{
				foreach ( ref var value in row ) value = Math.Clamp( value * scale, 0, 1 );
			} );
			KeepAwayFromEdges( scaled, plain );
			mips.Add( scaled );
		}
		return mips;
	}

	/// <summary>Only a cutout's edges need scaling. Texels with no edge near them stay as they were, so what's solid doesn't thin.</summary>
	static void KeepAwayFromEdges( FloatImage scaled, FloatImage plain )
	{
		// In place, so that texels before this one have been put back already
		var red = scaled[0];
		for ( var y = 0; y < scaled.Height; y++ )
		{
			for ( var x = 0; x < scaled.Width; x++ )
			{
				bool anyLow = false, anyHigh = false;
				for ( var ny = Math.Max( 0, y - 1 ); ny <= Math.Min( scaled.Height - 1, y + 1 ); ny++ )
				{
					for ( var nx = Math.Max( 0, x - 1 ); nx <= Math.Min( scaled.Width - 1, x + 1 ); nx++ )
					{
						if ( red[scaled.Index( nx, ny )] >= CoverageThreshold ) anyHigh = true;
						else anyLow = true;
					}
				}
				if ( anyLow && anyHigh ) continue;
				var at = scaled.Index( x, y );
				for ( var c = 0; c < 3; c++ )
				{
					if ( scaled[c] is { } channel ) channel[at] = plain[c][at];
				}
			}
		}
	}

	// Cubes and blurs

	List<FloatImage>[] BlurCube( bool rgbm )
	{
		use( "Mip GGXCubeMapBlur" );
		Expect( 1, 1 );
		var first = inputs[0][0];
		if ( Faces != 6 || first.Width != first.Height || first.Depth != 1 ) throw new CompileException( $"Mip algorithm {processor.Algorithm} needs a cube with square faces" );
		CheckPowerOfTwo( first );

		// Smaller mips would only be blurrier than the roughest surface
		const int MostMips = 7;
		var faces = inputs[0].Select( x => ImageFilters.Chain( x.Clone(), MostMips ) ).ToArray();
		CubeMaps.BlurGgx( faces );
		if ( rgbm ) foreach ( var mip in faces.SelectMany( x => x ) ) Rgbm.Encode( mip );
		return faces;
	}

	List<FloatImage>[] EncodeRgbm()
	{
		use( "Mip RGBM" );
		Expect( 1, 1 );
		foreach ( var face in inputs[0] ) CheckPowerOfTwo( face );
		var faces = inputs[0].Select( x =>
		{
			var opaque = x.Clone();
			opaque.SetConstant( 3, 1 );
			for ( var c = 0; c < 4; c++ ) opaque.Require( c );
			return ImageFilters.Chain( opaque );
		} ).ToArray();

		// The last mips light rough surfaces, so they hold all the light from each side. From 4x4, the least a block can store
		var start = faces[0].Count - 3;
		if ( faces.Length == 6 && start >= 1 && inputs[0][0].Width == inputs[0][0].Height && inputs[0][0].Depth == 1 )
		{
			var light = CubeMaps.Irradiance( [.. faces.Select( x => x[start - 1] )], faces[0][start].Width );
			for ( var f = 0; f < 6; f++ )
			{
				faces[f][start + 1] = ImageFilters.Halve( light[f] );
				faces[f][start + 2] = ImageFilters.Halve( faces[f][start + 1] );
			}
		}
		foreach ( var mip in faces.SelectMany( x => x ) ) Rgbm.Encode( mip );
		return faces;
	}

	List<FloatImage> Nice( FloatImage image )
	{
		var mips = new List<FloatImage> { image.Clone() };
		var (width, height, depth) = (image.Width, image.Height, image.Depth);
		if ( depth > 1 ) throw new CompileException( "Mip algorithm Nice can't make volumes" );
		while ( width > 1 || height > 1 )
		{
			(width, height) = (Math.Max( 1, width / 2 ), Math.Max( 1, height / 2 ));

			// From four mips up, so that filtering filtered mips doesn't add up
			var from = mips[Math.Max( 0, mips.Count - 4 )];
			mips.Add( ImageFilters.Sharp( from, width, height, options.ClampU, options.ClampV ) );
		}
		return mips;
	}

	List<FloatImage> Gaussian( FloatImage image )
	{
		var radius = processor.Values.X > 0 ? Math.Min( (int)processor.Values.X, 64 ) : 3;
		if ( radius < 1 ) radius = 1;

		// A row of Pascal's triangle is close to a bell curve
		var weights = new double[radius * 2 + 1];
		weights[0] = 1;
		for ( var i = 1; i < weights.Length; i++ ) weights[i] = weights[i - 1] * (weights.Length - i) / i;
		var sum = weights.Sum();
		var kernel = Array.ConvertAll( weights, x => (float)(x / sum) );

		var mips = new List<FloatImage> { image.Clone() };
		while ( mips[^1].Largest > 1 ) mips.Add( ImageFilters.BlurWrapped( ImageFilters.Halve( mips[^1] ), kernel ) );
		return mips;
	}
}
