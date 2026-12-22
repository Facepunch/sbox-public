namespace Sandbox.Engine;

/// <summary>
/// Where the startup splash puts things, in pixels, shared with <see cref="StandaloneLoadingScreen"/>, which carries it on
/// in an exported game.
/// </summary>
internal static class StartupSplashLayout
{
	/// <summary>
	/// The splash's image. An exported game's is its own startup image, and it has none without one.
	/// </summary>
	internal const string LogoPath = "/core/materials/startup_background_color.png";

	/// <summary>The platform splash's backdrop, behind its image. An exported game's splash is on black.</summary>
	internal const string BackdropPath = "/core/materials/startup_backdrop_color.png";

	internal static readonly Color BarColor = new( 0.88f, 0.009f, 0.015f, 1 );
	internal static readonly Color BarSheenColor = new( 1f, 0.8f, 0.8f, 1 );
	internal static readonly Color TrackColor = new( 0.05f, 0.065f, 0.09f, 1 );

	/// <summary>How long the sheen takes to sweep along the bar.</summary>
	internal const float SheenSeconds = 1.6f;

	/// <summary>
	/// Where the logo goes: centred, at its size on a 1080p screen, and never bigger than the screen.
	/// </summary>
	internal static (int X, int Y, int Width, int Height) LogoRect( int width, int height, int logoWidth, int logoHeight )
	{
		var scale = Math.Min( width / 1920.0f, height / 1080.0f );
		scale = Math.Min( scale, Math.Min( width / (float)logoWidth, height / (float)logoHeight ) );
		var scaledWidth = Math.Max( 1, (int)(logoWidth * scale + 0.5f) );
		var scaledHeight = Math.Max( 1, (int)(logoHeight * scale + 0.5f) );
		return ((width - scaledWidth) / 2, (height - scaledHeight) / 2, scaledWidth, scaledHeight);
	}

	/// <summary>
	/// The part of a <paramref name="sourceWidth"/> by <paramref name="sourceHeight"/> image that covers a
	/// <paramref name="width"/> by <paramref name="height"/> screen, centred, keeping its aspect: what's scaled to fill it.
	/// </summary>
	internal static (int X, int Y, int Width, int Height) CoverCrop( int sourceWidth, int sourceHeight, int width, int height )
	{
		if ( sourceWidth <= 0 || sourceHeight <= 0 || width <= 0 || height <= 0 ) return default;

		var sourceAspect = sourceWidth / (double)sourceHeight;
		var targetAspect = width / (double)height;
		if ( sourceAspect > targetAspect )
		{
			var cropWidth = Math.Clamp( (int)Math.Round( sourceHeight * targetAspect ), 1, sourceWidth );
			return ((sourceWidth - cropWidth) / 2, 0, cropWidth, sourceHeight);
		}

		var cropHeight = Math.Clamp( (int)Math.Round( sourceWidth / targetAspect ), 1, sourceHeight );
		return (0, (sourceHeight - cropHeight) / 2, sourceWidth, cropHeight);
	}

	/// <summary>Scales the progress UI with resolution. Below 1080p it stays at a fixed size that's legible on small high-density screens like the Steam Deck.</summary>
	internal static float UiScale( int height ) => height < 1080 ? 1.25f : height / 1080.0f;

	internal static (int X, int Y, int Width, int Height) BarRect( int width, int height )
	{
		var scale = UiScale( height );
		var barWidth = Math.Clamp( (int)(320 * scale), 1, Math.Max( width, 1 ) );
		var barHeight = Math.Clamp( (int)(4 * scale), 1, Math.Max( height, 1 ) );
		return ((width - barWidth) / 2, Math.Max( 0, height - (int)(48 * scale) - barHeight ), barWidth, barHeight);
	}

	/// <summary>The widest the status can be: the screen less a margin.</summary>
	internal static int StatusMaxWidth( int width, int height ) => Math.Max( 1, width - (int)(32 * UiScale( height )) );

	/// <summary>Where a status <paramref name="statusWidth"/> by <paramref name="statusHeight"/> goes: centred above the bar.</summary>
	internal static (int X, int Y, int Width, int Height) StatusRect( int width, int height, int statusWidth, int statusHeight )
	{
		var scale = UiScale( height );
		var (_, barY, _, _) = BarRect( width, height );
		var y = Math.Max( 0, barY - statusHeight - Math.Max( 4, (int)(10 * scale) ) );
		return ((width - statusWidth) / 2, y, statusWidth, statusHeight);
	}

	/// <summary>How much of a bar <paramref name="barWidth"/> wide is filled at <paramref name="progress"/>.</summary>
	internal static int FilledWidth( int barWidth, float progress ) => Math.Clamp( (int)(barWidth * progress), 0, barWidth );

	/// <summary>
	/// The sheen sweeping along the filled part of the bar, <paramref name="sweep"/> of the way through its sweep (0 to 1): the
	/// columns of the bar it covers, from its left, and which part of a <paramref name="gradientWidth"/> wide gradient (the whole
	/// sheen, peaking in its middle) shows there. Nothing when it's off the filled part.
	/// </summary>
	internal static (int Start, int End, float GradientStart, float GradientEnd) SheenSpan( int filledWidth, int barWidth, float sweep, int gradientWidth )
	{
		if ( filledWidth <= 0 || gradientWidth <= 0 ) return default;

		var sheenWidth = Math.Clamp( filledWidth * 0.35f, 2, Math.Max( 2, barWidth * 0.2f ) );
		var centre = -sheenWidth + Math.Clamp( sweep, 0, 1 ) * (filledWidth + sheenWidth * 2);
		var left = centre - sheenWidth;
		var right = centre + sheenWidth;

		var start = Math.Clamp( (int)MathF.Floor( left ), 0, filledWidth );
		var end = Math.Clamp( (int)MathF.Ceiling( right ), 0, filledWidth );
		if ( end <= start ) return default;

		var perPixel = gradientWidth / (right - left);
		return (start, end, Math.Clamp( (start - left) * perPixel, 0, gradientWidth ), Math.Clamp( (end - left) * perPixel, 0, gradientWidth ));
	}

	/// <summary>
	/// Ease shown progress towards <paramref name="target"/> rather than jump, over <paramref name="delta"/> seconds. Steps are
	/// capped, so after a stall it eases on from where it was instead of snapping. Never goes back.
	/// </summary>
	internal static float Ease( float shown, float target, float delta )
	{
		if ( target <= shown ) return shown;
		var step = 1 - MathF.Exp( -Math.Clamp( delta, 0, 0.1f ) * 8 );
		return shown + (target - shown) * step;
	}
}
