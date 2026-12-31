namespace Sandbox.AssetCompiler.Textures;

/// <summary>
/// A picture as its file stores it: four interleaved channels of 8 or 16 bits, or float ones, which are already linear light.
/// </summary>
public sealed class ImageFile
{
	/// <summary>The longest side a picture can have.</summary>
	public const int MaxSize = 16384;

	/// <summary>The extensions <see cref="Read"/> takes.</summary>
	public static readonly IReadOnlyList<string> Extensions = ["tga", "png", "jpg", "jpeg", "webp", "bmp", "psd", "svg", "exr", "hdr", "pfm", "ies"];

	readonly byte[] bytes;
	readonly ushort[] shorts;
	readonly FloatImage floats;

	ImageFile( int width, int height )
	{
		Width = width;
		Height = height;
	}

	/// <param name="rgba">Red, green, blue and alpha of each texel, top row first.</param>
	internal ImageFile( int width, int height, byte[] rgba ) : this( width, height ) => bytes = rgba;

	internal ImageFile( int width, int height, ushort[] rgba ) : this( width, height ) => shorts = rgba;

	internal ImageFile( FloatImage image ) : this( image.Width, image.Height ) => floats = image;

	public int Width { get; }
	public int Height { get; }

	/// <summary>Bits of each channel.</summary>
	public int Bits => bytes is not null ? 8 : shorts is not null ? 16 : 32;

	/// <summary>
	/// The real sRGB curve is used for it, so its colors come out up to half an 8-bit step brighter, and a few dark ones a
	/// whole one. Textures from .tga files have always been compiled so.
	/// </summary>
	internal bool HasExactCurve { get; init; }

	/// <summary>What isn't as its file has it, or null.</summary>
	internal string Warning { get; init; }

	/// <summary>Reads a picture. Which format it is comes from <paramref name="name"/>'s extension.</summary>
	/// <exception cref="CompileException">It can't be read.</exception>
	public static ImageFile Read( string name, byte[] data )
	{
		var extension = Path.GetExtension( name ).TrimStart( '.' ).ToLowerInvariant();
		try
		{
			return extension switch
			{
				"tga" => TgaReader.Read( data ),
				"png" => PngReader.Read( data ),
				"jpg" or "jpeg" or "webp" or "bmp" => SkiaReader.Read( data ),
				"svg" => SkiaReader.ReadSvg( data ),
				"psd" => PsdReader.Read( data ),
				"exr" => new ImageFile( ExrReader.Read( data ) ),
				"hdr" => new ImageFile( HdrReader.Read( data ) ),
				"pfm" => new ImageFile( PfmReader.Read( data ) ),
				"ies" => new ImageFile( IesReader.Read( data ) ),
				_ => throw new InvalidDataException( $"pictures can't be .{extension} files" ),
			};
		}
		catch ( Exception e ) when ( e is InvalidDataException or EndOfStreamException or ArgumentException or IndexOutOfRangeException or OverflowException or CompileException )
		{
			throw new CompileException( $"Can't read {name}: {e.Message}" );
		}
	}

	/// <summary>The size of a picture a reader is about to make, checked before anything that big is allocated.</summary>
	internal static int CheckSize( long width, long height )
	{
		if ( width <= 0 || height <= 0 ) throw new InvalidDataException( "it's empty" );
		if ( width > MaxSize || height > MaxSize ) throw new InvalidDataException( $"it's {width}x{height}, and a side can be {MaxSize} at most" );
		return (int)(width * height);
	}

	/// <summary>The picture in linear light. Float pictures are already, whatever <paramref name="space"/> is.</summary>
	public FloatImage ToLinear( ColorSpace space )
	{
		if ( floats is not null ) return floats;
		return bytes is not null
			? ToFloat( bytes, ColorSpaces.LinearTable( 256, space, HasExactCurve ), ColorSpaces.LinearTable( 256, ColorSpace.Linear ) )
			: ToFloat( shorts, ColorSpaces.LinearTable( 65536, space ), ColorSpaces.LinearTable( 65536, ColorSpace.Linear ) );
	}

	FloatImage ToFloat<T>( T[] samples, float[] color, float[] alpha ) where T : unmanaged, IConvertible
	{
		var image = new FloatImage( Width, Height );
		FloatImage.Rows( Height, Width, y =>
		{
			var from = samples.AsSpan( y * Width * 4, Width * 4 );
			var r = image.Row( 0, y );
			var g = image.Row( 1, y );
			var b = image.Row( 2, y );
			var a = image.Row( 3, y );
			for ( var x = 0; x < r.Length; x++ )
			{
				r[x] = color[Index( from[x * 4] )];
				g[x] = color[Index( from[x * 4 + 1] )];
				b[x] = color[Index( from[x * 4 + 2] )];
				a[x] = alpha[Index( from[x * 4 + 3] )];
			}
		} );
		return image;
	}

	static int Index<T>( T value ) => typeof( T ) == typeof( byte ) ? (byte)(object)value : (ushort)(object)value;
}
