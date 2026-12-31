using System.Globalization;
using System.Numerics;

namespace Sandbox.AssetCompiler.Textures;

/// <summary>Loads pictures for a compile, which is then done again when they change.</summary>
public static class Image
{
	/// <summary>
	/// A picture in linear light, with what its <c>.meta</c> file asks for that changes texels (brightness) done to it.
	/// The compile depends on both files.
	/// </summary>
	/// <param name="path">Its path in the mounts, or from the source's folder when it starts with a dot.</param>
	/// <param name="space">How its colors are stored. Float pictures are always linear.</param>
	/// <exception cref="CompileException">It's missing or can't be read.</exception>
	public static FloatImage Load( CompileContext context, string path, ColorSpace space = ColorSpace.Srgb )
	{
		var options = TextureOptions.Read( context, path );
		var image = LoadFile( context, path, space );
		if ( options.Brightness != 1 || options.BrightnessOffset != 0 ) ImageProcessors.Brighten( image, options.Brightness, options.BrightnessOffset, static _ => { } );
		return image;
	}

	/// <summary>
	/// Compiles texels as a flat texture without mips, whose channels aren't colors, that's part of this compile. Returns its
	/// name, or null if it failed, which fails this compile too.
	/// </summary>
	/// <param name="path">The texture's path in the mounts, ending in <c>.vtex</c>.</param>
	/// <param name="format">How it's stored: "RGBA8888", "RGBA32323232F", "BC7" and so on.</param>
	public static string CompileChild( CompileContext context, string path, FloatImage texels, string format )
	{
		const string Given = "$key:FloatBitmap_t";
		var settings = new TextureSettings { Format = format };
		settings.Inputs.Add( new() { Name = "0", File = Given, ColorSpace = "linear" } );
		settings.Channels.Add( new() { From = "rgba", To = "rgba", ColorSpace = "linear", Mips = new( "none" ), Inputs = { "0" } } );
		return CompileChild( context, path, settings, (Given, texels) );
	}

	/// <summary>Compiles a texture that's part of this compile, whose settings can name texels given with them as an input's file.</summary>
	public static string CompileChild( CompileContext context, string path, TextureSettings settings, params ReadOnlySpan<(string File, FloatImage Texels)> given )
	{
		var arguments = new (string, object, uint)[given.Length];
		for ( var i = 0; i < given.Length; i++ ) arguments[i] = (given[i].File, given[i].Texels, given[i].Texels.Checksum());
		return context.CompileChild( path, settings.Write(), arguments );
	}

	internal static ImageFile ReadFile( CompileContext context, string name, byte[] data )
	{
		var file = ImageFile.Read( name, data );
		if ( file.Warning is { } warning ) context.Warning( $"{name} {warning}" );
		return file;
	}

	/// <summary>A picture, or the volume that it's the first slice of when it's called something like "smoke_z000.tga".</summary>
	internal static FloatImage LoadFile( CompileContext context, string path, ColorSpace space )
	{
		var first = ReadFile( context, path, context.ReadInput( path ) ).ToLinear( space );
		var at = path.IndexOf( "_z0", StringComparison.Ordinal );
		if ( at < 0 ) return first;

		var digits = 0;
		while ( at + 2 + digits < path.Length && path[at + 2 + digits] == '0' ) digits++;
		var rest = path[(at + 2 + digits)..];
		if ( digits > 6 || rest.Length == 0 || rest[0] is not ('.' or '_') ) return first;

		var slices = new List<FloatImage> { first };
		while ( slices.Count < (int)Math.Pow( 10, digits ) )
		{
			var name = path[..(at + 2)] + slices.Count.ToString( $"D{digits}", CultureInfo.InvariantCulture ) + rest;
			if ( context.Resolve( name ) is null ) break;
			var slice = ReadFile( context, name, context.ReadInput( name ) ).ToLinear( space );
			if ( !slice.SameSize( first ) ) throw new CompileException( $"{name} is {slice.Width}x{slice.Height}, and the slice before it {first.Width}x{first.Height}" );
			slices.Add( slice );
		}
		return slices.Count > 1 ? FloatImage.Stack( slices ) : first;
	}

	/// <summary>
	/// A single texel from a color in square brackets, whose numbers are from 0 to 1 if any has a point and to 255 if none do.
	/// </summary>
	internal static FloatImage FromColor( string text, ColorSpace space )
	{
		var words = text.Trim( '[', ']', ' ' ).Split( [' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries );
		var image = new FloatImage( 1, 1 );
		var scale = text.Contains( '.' ) ? 1 : 1 / 255f;
		if ( words.Length == 0 ) throw new CompileException( $"Can't read the color {text}" );
		for ( var c = 0; c < Math.Min( 4, words.Length ); c++ )
		{
			if ( !float.TryParse( words[c], CultureInfo.InvariantCulture, out var value ) ) throw new CompileException( $"Can't read the color {text}" );
			image[c][0] = Math.Clamp( value * scale, 0, 1 );
		}
		ColorSpaces.ToLinear( image, space );
		return image;
	}

	/// <summary>Cuts a flat picture into the slices of a volume, which are in rows from the top left.</summary>
	internal static FloatImage CutSlices( FloatImage image, int count, int width, int height )
	{
		var columns = image.Width / width;
		var rows = image.Height / height;
		if ( columns == 0 || (count + columns - 1) / columns > rows )
			throw new CompileException( $"A picture of {image.Width}x{image.Height} can't have {count} slices of {width}x{height}" );
		return FloatImage.Stack( [.. Enumerable.Range( 0, count ).Select( i => image.Crop( i % columns * width, i / columns * height, width, height ) )] );
	}
}
