using Borealis.Vulkan;
using SkiaSharp;
using System.Diagnostics;
using static Sandbox.Engine.StartupSplashLayout;

namespace Sandbox.Engine;

/// <summary>
/// Draws the startup splash straight into a swap-chain image with transfers alone: blits and a clear, so its first frame
/// waits for no shader or pipeline. The images are decoded once on the CPU and uploaded once. What has transparency (the
/// logo, the status pill) is composed once over the backdrop beneath it into a plate the size it's shown at, again only
/// when the window's size or the status changes; the bar and its sheen are stretched from a few texels each frame.
/// Used by one thread at a time: the splash's own, then the main thread while it covers the menu being built.
/// </summary>
internal sealed class StartupSplashPainter : IDisposable
{
	const int GradientWidth = 64;
	const int TrackTexel = 0, BarTexel = 1;

	readonly bool standalone;
	readonly Stopwatch clock = Stopwatch.StartNew();
	SKBitmap logo, backdrop;
	Device gpu;

	TextureHandle backdropTexture, palette, gradient, logoPlate, statusPlate;
	(int Width, int Height) logoPlateFor, statusPlateFor;
	(int X, int Y, int Width, int Height) logoRect, statusRect;
	string statusPlateText;
	readonly List<TextureHandle> sources = new( 5 );

	float shown;
	double advancedAt;

	internal StartupSplashPainter( bool standalone ) => this.standalone = standalone;

	/// <summary>Where the bar has got to on screen, as it eases towards the real progress.</summary>
	internal float ShownProgress => shown;

	/// <summary>Whether it has a device to draw with (<see cref="Attach"/>).</summary>
	internal bool IsAttached => gpu is not null;

	/// <summary>Decode the images. Once, on any thread.</summary>
	internal void LoadImages()
	{
		using var timing = ProfileScope.Open( "StartupSplash.LoadImages" );
		logo = Decode( LogoPath, "startup logo", warnIfMissing: !standalone );
		if ( !standalone ) backdrop = Decode( BackdropPath, "startup backdrop" );
	}

	static SKBitmap Decode( string path, string label, bool warnIfMissing = true )
	{
		try
		{
			if ( EngineFileSystem.Root is null || !EngineFileSystem.Root.FileExists( path ) )
			{
				if ( warnIfMissing ) Log.Warning( $"Startup {label} not found: {path}" );
				return null;
			}

			var decoded = SKBitmap.Decode( EngineFileSystem.Root.ReadAllBytes( path ).ToArray() );
			if ( decoded is null ) Log.Warning( $"Couldn't load startup {label}: {path}" );
			return decoded;
		}
		catch ( Exception exception )
		{
			Log.Warning( exception, $"Couldn't load startup {label}: {path}" );
			return null;
		}
	}

	/// <summary>Upload what doesn't change with the window: the backdrop, and the bar's colours and sheen.</summary>
	internal void Attach( Device device )
	{
		if ( gpu is not null ) return;
		gpu = device;

		using var timing = ProfileScope.Open( "StartupSplash.Upload" );
		if ( backdrop is not null )
		{
			using var rgba = ToRgba( backdrop );
			backdropTexture = Upload( rgba, "Startup backdrop" );
		}

		var (track, bar) = standalone ? (StandaloneLoadingScreen.TrackColor, StandaloneLoadingScreen.BarColor) : (TrackColor, BarColor);
		Span<byte> colours = stackalloc byte[8];
		Put( colours, TrackTexel, track );
		Put( colours, BarTexel, bar );
		palette = Upload( 2, 1, colours, "Startup bar colours" );

		Span<byte> sheen = stackalloc byte[GradientWidth * 4];
		for ( var i = 0; i < GradientWidth; i++ )
		{
			var t = (i + 0.5f) / GradientWidth;
			Put( sheen, i, Color.Lerp( BarColor, BarSheenColor, Math.Max( 0, 1 - Math.Abs( t * 2 - 1 ) ) ) );
		}
		gradient = Upload( GradientWidth, 1, sheen, "Startup bar sheen" );
	}

	static void Put( Span<byte> pixels, int index, Color color )
	{
		var c = color.ToColor32();
		pixels[index * 4] = c.r;
		pixels[index * 4 + 1] = c.g;
		pixels[index * 4 + 2] = c.b;
		pixels[index * 4 + 3] = c.a;
	}

	/// <summary>Move the shown progress on towards <paramref name="target"/>, by the time since it last did.</summary>
	internal void Advance( float target )
	{
		var now = clock.Elapsed.TotalSeconds;
		var delta = (float)(now - advancedAt);
		advancedAt = now;
		shown = Ease( shown, Math.Clamp( target, 0, 1 ), delta );
	}

	/// <summary>Show this much at once, without easing up to it (taking over a bar already part filled).</summary>
	internal void Jump( float progress ) => shown = Math.Max( shown, Math.Clamp( progress, 0, 1 ) );

	/// <summary>
	/// Make the plates a <paramref name="width"/> by <paramref name="height"/> window needs showing <paramref name="status"/>,
	/// if they aren't made already. Before recording a frame: each upload is a submission of its own.
	/// </summary>
	internal void Prepare( int width, int height, string status )
	{
		if ( gpu is null || width < 1 || height < 1 ) return;

		if ( logo is not null && logoPlateFor != (width, height) )
		{
			using var timing = ProfileScope.Open( "StartupSplash.ComposeLogo" );
			var placed = LogoRect( width, height, logo.Width, logo.Height );
			var rect = Clip( placed, width, height );
			using var plate = rect.Width > 0 && rect.Height > 0 ? Compose( width, height, rect, canvas => DrawLogo( canvas, placed ) ) : null;
			Replace( ref logoPlate, plate, "Startup logo" );
			logoRect = rect;
			logoPlateFor = (width, height);
		}

		if ( standalone ) return;

		if ( statusPlateFor != (width, height) || statusPlateText != status )
		{
			statusPlateFor = (width, height);
			statusPlateText = status;
			var scale = UiScale( height );
			var pill = MeasureStatus( status, StatusMaxWidth( width, height ), scale );
			if ( pill.Width <= 0 )
			{
				Replace( ref statusPlate, null, null );
				return;
			}

			statusRect = Clip( StatusRect( width, height, pill.Width, pill.Height ), width, height );
			if ( statusRect.Width <= 0 || statusRect.Height <= 0 )
			{
				Replace( ref statusPlate, null, null );
				return;
			}

			var at = statusRect;
			using var plate = Compose( width, height, at, canvas => DrawStatus( canvas, status, at.X, at.Y, pill ) );
			Replace( ref statusPlate, plate, "Startup status" );
		}
	}

	static (int X, int Y, int Width, int Height) Clip( (int X, int Y, int Width, int Height) rect, int width, int height )
	{
		var left = Math.Clamp( rect.X, 0, width );
		var top = Math.Clamp( rect.Y, 0, height );
		var right = Math.Clamp( rect.X + rect.Width, 0, width );
		var bottom = Math.Clamp( rect.Y + rect.Height, 0, height );
		return (left, top, Math.Max( 0, right - left ), Math.Max( 0, bottom - top ));
	}

	void Replace( ref TextureHandle texture, SKBitmap plate, string name )
	{
		// Destroyed once the GPU is done with the frames still reading it
		if ( texture.IsValid ) gpu.Destroy( texture );
		texture = default;
		if ( plate is null ) return;

		texture = Upload( plate, name );
	}

	/// <summary>
	/// What's on screen at <paramref name="rect"/>: the backdrop as the frame blits it, with <paramref name="draw"/> over it.
	/// Opaque, so its bytes are the same premultiplied or not.
	/// </summary>
	SKBitmap Compose( int width, int height, (int X, int Y, int Width, int Height) rect, Action<SKCanvas> draw )
	{
		var plate = new SKBitmap( new SKImageInfo( rect.Width, rect.Height, SKColorType.Rgba8888, SKAlphaType.Premul ) );
		using var canvas = new SKCanvas( plate );
		canvas.Clear( SKColors.Black );
		canvas.Translate( -rect.X, -rect.Y );

		if ( backdrop is not null )
		{
			// The crop the frame blits across the window, scaled the same way
			var (cropX, cropY, cropWidth, cropHeight) = CoverCrop( backdrop.Width, backdrop.Height, width, height );
			var scaleX = width / (float)cropWidth;
			var scaleY = height / (float)cropHeight;
			canvas.DrawBitmap( backdrop, SKRect.Create( -cropX * scaleX, -cropY * scaleY, backdrop.Width * scaleX, backdrop.Height * scaleY ), new SKSamplingOptions( SKFilterMode.Linear, SKMipmapMode.None ) );
		}

		draw( canvas );
		canvas.Flush();
		return plate;
	}

	void DrawLogo( SKCanvas canvas, (int X, int Y, int Width, int Height) placed )
	{
		var (x, y, width, height) = placed;
		canvas.DrawBitmap( logo, SKRect.Create( x, y, width, height ), new SKSamplingOptions( SKFilterMode.Linear, SKMipmapMode.Linear ) );
	}

	/// <summary>The status pill's size and its text's: a font shrunk to fit, padded.</summary>
	internal static (int Width, int Height, float FontSize) MeasureStatus( string text, int maxWidth, float scale )
	{
		if ( string.IsNullOrWhiteSpace( text ) || maxWidth <= 0 ) return default;

		var paddingX = (int)(10 * scale);
		var paddingY = (int)(4 * scale);
		using var font = new SKFont( SKTypeface.Default, 14 * scale );
		var availableWidth = Math.Max( 1, maxWidth - paddingX * 2 );
		var textWidth = font.MeasureText( text );
		if ( textWidth > availableWidth )
		{
			font.Size = Math.Max( 7, font.Size * availableWidth / textWidth );
			textWidth = font.MeasureText( text );
		}

		var metrics = font.Metrics;
		var width = Math.Clamp( (int)Math.Ceiling( textWidth + paddingX * 2 ), 1, maxWidth );
		var height = Math.Max( 1, (int)Math.Ceiling( metrics.Descent - metrics.Ascent + paddingY * 2 ) );
		return (width, height, font.Size);
	}

	static void DrawStatus( SKCanvas canvas, string text, int x, int y, (int Width, int Height, float FontSize) pill )
	{
		using var font = new SKFont( SKTypeface.Default, pill.FontSize );
		using var background = new SKPaint { Color = new SKColor( 13, 18, 26 ), IsAntialias = true };
		using var paint = new SKPaint { Color = new SKColor( 244, 247, 252 ), IsAntialias = true };
		var metrics = font.Metrics;
		var textHeight = metrics.Descent - metrics.Ascent;
		canvas.DrawRoundRect( SKRect.Create( x, y, pill.Width, pill.Height ), pill.Height / 2f, pill.Height / 2f, background );
		canvas.DrawText( text, x + pill.Width / 2f, y + (pill.Height - textHeight) / 2f - metrics.Ascent, SKTextAlign.Center, font, paint );
	}

	static SKBitmap ToRgba( SKBitmap image )
	{
		var rgba = new SKBitmap( new SKImageInfo( image.Width, image.Height, SKColorType.Rgba8888, SKAlphaType.Premul ) );
		using var canvas = new SKCanvas( rgba );
		canvas.Clear( SKColors.Black );
		canvas.DrawBitmap( image, 0, 0, new SKSamplingOptions( SKFilterMode.Nearest ) );
		canvas.Flush();
		return rgba;
	}

	TextureHandle Upload( SKBitmap image, string name )
	{
		var rowBytes = image.Width * 4;
		ReadOnlySpan<byte> pixels = image.GetPixelSpan();
		if ( image.RowBytes == rowBytes ) return Upload( image.Width, image.Height, pixels, name );

		var packed = new byte[rowBytes * image.Height];
		for ( var y = 0; y < image.Height; y++ ) pixels.Slice( y * image.RowBytes, rowBytes ).CopyTo( packed.AsSpan( y * rowBytes ) );
		return Upload( image.Width, image.Height, packed, name );
	}

	TextureHandle Upload( int width, int height, ReadOnlySpan<byte> rgba, string name )
	{
		var texture = gpu.CreateTexture( new TextureInfo
		{
			Width = width,
			Height = height,
			Depth = 1,
			Layers = 1,
			Mips = 1,
			Samples = 1,
			Dimension = TextureDimension.Texture2D,
			// Encoded as they're shown: the window's swap chain is linear, and these are copied into it as they are
			Format = Format.RGBA8Unorm,
			Usage = TextureUsage.Sampled | TextureUsage.CopySource | TextureUsage.CopyDestination,
			Name = name,
		} );

		try
		{
			// Submitted and waited for on its own; it leaves the texture readable
			gpu.WriteTexture( texture, rgba );
			return texture;
		}
		catch
		{
			gpu.Destroy( texture );
			throw;
		}
	}

	/// <summary>
	/// Record the splash into <paramref name="image"/>, a swap-chain image in <see cref="ImageLayout.CopyDestination"/>,
	/// <paramref name="width"/> by <paramref name="height"/>. Transfers only, each layer ordered after the one beneath it.
	/// </summary>
	internal void Record( CommandList list, TextureHandle image, int width, int height )
	{
		sources.Clear();
		if ( backdropTexture.IsValid ) sources.Add( backdropTexture );
		if ( palette.IsValid ) sources.Add( palette );
		if ( gradient.IsValid ) sources.Add( gradient );
		var logoShown = logoPlate.IsValid && logoPlateFor == (width, height);
		var statusShown = statusPlate.IsValid && statusPlateFor == (width, height);
		if ( logoShown ) sources.Add( logoPlate );
		if ( statusShown ) sources.Add( statusPlate );

		foreach ( var source in sources )
			list.Barrier( new TextureBarrier { Texture = source, OldLayout = ImageLayout.ShaderRead, NewLayout = ImageLayout.CopySource, SourceStage = PipelineStage.AllCommands, SourceAccess = MemoryAccess.None, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferRead, MipCount = 1, LayerCount = 1 } );

		if ( backdropTexture.IsValid )
		{
			var info = gpu.InfoOf( backdropTexture );
			list.Blit( backdropTexture, CoverCrop( info.Width, info.Height, width, height ), image, (0, 0, width, height), Filter.Linear );
		}
		else list.ClearTexture( image, new System.Numerics.Vector4( 0, 0, 0, 1 ) );

		if ( logoShown ) Layer( list, logoPlate, (0, 0, logoRect.Width, logoRect.Height), image, logoRect, Filter.Nearest );
		if ( statusShown ) Layer( list, statusPlate, (0, 0, statusRect.Width, statusRect.Height), image, statusRect, Filter.Nearest );

		if ( palette.IsValid )
		{
			var (barX, barY, barWidth, barHeight) = BarRect( width, height );
			if ( barY + barHeight <= height && barX >= 0 )
			{
				Layer( list, palette, (TrackTexel, 0, 1, 1), image, (barX, barY, barWidth, barHeight), Filter.Nearest );

				var filled = FilledWidth( barWidth, shown );
				if ( filled > 0 )
				{
					Layer( list, palette, (BarTexel, 0, 1, 1), image, (barX, barY, filled, barHeight), Filter.Nearest );

					// A sheen sweeps along the bar, so it's clear things are still going even while it's waiting on something
					if ( !standalone && gradient.IsValid )
					{
						var sweep = (float)(clock.Elapsed.TotalSeconds % SheenSeconds) / SheenSeconds;
						var (start, end, from, to) = SheenSpan( filled, barWidth, sweep, GradientWidth );
						if ( end > start )
						{
							var sourceStart = Math.Clamp( (int)MathF.Floor( from ), 0, GradientWidth - 1 );
							var sourceEnd = Math.Clamp( (int)MathF.Ceiling( to ), sourceStart + 1, GradientWidth );
							Layer( list, gradient, (sourceStart, 0, sourceEnd - sourceStart, 1), image, (barX + start, barY, end - start, barHeight), Filter.Linear );
						}
					}
				}
			}
		}

		foreach ( var source in sources )
			list.Barrier( new TextureBarrier { Texture = source, OldLayout = ImageLayout.CopySource, NewLayout = ImageLayout.ShaderRead, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.None, DestinationStage = PipelineStage.AllCommands, DestinationAccess = MemoryAccess.None, MipCount = 1, LayerCount = 1 } );
	}

	/// <summary>Blit over what's been drawn so far, after it: writes to overlapping parts of an image have to be ordered.</summary>
	static void Layer( CommandList list, TextureHandle source, (int X, int Y, int Width, int Height) from, TextureHandle image, (int X, int Y, int Width, int Height) to, Filter filter )
	{
		if ( to.Width <= 0 || to.Height <= 0 || from.Width <= 0 || from.Height <= 0 ) return;
		list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.Transfer, MemoryAccess.TransferRead | MemoryAccess.TransferWrite );
		list.Blit( source, from, image, to, filter );
	}

	/// <summary>Let go of its textures (once the GPU is done with them) and images.</summary>
	public void Dispose()
	{
		if ( gpu is not null )
		{
			foreach ( var texture in (TextureHandle[])[backdropTexture, palette, gradient, logoPlate, statusPlate] )
				if ( texture.IsValid ) gpu.Destroy( texture );
		}

		backdropTexture = palette = gradient = logoPlate = statusPlate = default;
		gpu = null;
		logo?.Dispose();
		logo = null;
		backdrop?.Dispose();
		backdrop = null;
	}
}
