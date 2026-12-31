using SkiaSharp;
using Svg.Skia;

namespace Sandbox.AssetCompiler.Textures;

/// <summary>Reads the pictures that never have more than 8 bits, whose formats are a lot of work to read: JPEG, WebP, BMP and SVG.</summary>
static class SkiaReader
{
	public static ImageFile Read( byte[] data )
	{
		using var stream = new SKMemoryStream( data );
		using var codec = SKCodec.Create( stream ) ?? throw new InvalidDataException( "it isn't a picture" );
		ImageFile.CheckSize( codec.Info.Width, codec.Info.Height );

		// Without a color space of its own, numbers come out as they're stored
		var info = new SKImageInfo( codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul );
		using var bitmap = new SKBitmap( info );
		if ( codec.GetPixels( info, bitmap.GetPixels() ) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput) ) throw new InvalidDataException( "it's damaged" );
		return new ImageFile( info.Width, info.Height, bitmap.GetPixelSpan().ToArray() );
	}

	/// <summary>Draws an SVG at the size it says it is.</summary>
	public static ImageFile ReadSvg( byte[] data )
	{
		using var svg = new SKSvg();
		var picture = svg.FromSvgDocument( SvgSource.Read( data, out var linked ) );
		if ( picture is null ) throw new InvalidDataException( "it isn't an SVG picture" );

		// The drawing itself has no size when there's nothing in it
		var bounds = svg.Model.CullRect;
		var width = (int)MathF.Ceiling( Math.Min( bounds.Width, ImageFile.MaxSize + 1 ) );
		var height = (int)MathF.Ceiling( Math.Min( bounds.Height, ImageFile.MaxSize + 1 ) );
		ImageFile.CheckSize( width, height );

		using var bitmap = new SKBitmap( new SKImageInfo( width, height, SKColorType.Rgba8888, SKAlphaType.Premul ) );
		using ( var canvas = new SKCanvas( bitmap ) )
		{
			canvas.Clear( SKColors.Transparent );
			canvas.Translate( -bounds.Left, -bounds.Top );
			canvas.DrawPicture( picture );
		}
		using var straight = new SKBitmap( new SKImageInfo( width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul ) );
		using var pixels = bitmap.PeekPixels();
		if ( !pixels.ReadPixels( straight.Info, straight.GetPixels(), straight.RowBytes ) ) throw new InvalidDataException( "it can't be drawn" );
		return new ImageFile( width, height, straight.GetPixelSpan().ToArray() )
		{
			Warning = linked ? "shows pictures from other files, which are left out. Embed them to have them drawn" : null,
		};
	}
}
