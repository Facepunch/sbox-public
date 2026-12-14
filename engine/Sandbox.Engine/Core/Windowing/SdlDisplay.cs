using Sdl = Borealis.Sdl.SdlApi;
using NativeEngine;
using Sandbox.Engine.Settings;

namespace Sandbox.Engine;

/// <summary>
/// SDL display queries shared by the game window, video settings and system information.
/// </summary>
internal static class SdlDisplay
{
	internal static uint Current => GameSurface.Current?.Display ?? Primary;

	internal static uint Primary => Application.IsHeadless ? 0 : Sdl.GetPrimaryDisplay();

	internal static int Count
	{
		get
		{
			if ( Application.IsHeadless ) return 0;

			var displays = Sdl.GetDisplays( out var count );
			if ( displays == IntPtr.Zero ) return 0;

			Sdl.Free( displays );
			return count;
		}
	}

	internal static float GetScaleAt( Vector2? position ) => DesktopDisplay.GetScaleAt( position );
	internal static uint ForWindow( IntPtr window ) => DesktopDisplay.ForWindow( window );
	internal static float GetWindowScale( IntPtr window ) => DesktopDisplay.GetWindowScale( window );
	internal static float GetPixelDensity( IntPtr window ) => DesktopDisplay.GetPixelDensity( window );
	internal static Rect GetBounds( uint display, bool usable = false ) => DesktopDisplay.GetBounds( display, usable );
	internal static Vector2 GetDesktopSize( uint display ) => DesktopDisplay.GetDesktopSize( display );
	internal static Sdl.DisplayMode GetDesktopMode( uint display ) => DesktopDisplay.GetDesktopMode( display );
	internal static Sdl.DisplayMode GetCurrentMode( uint display ) => DesktopDisplay.GetCurrentMode( display );

	internal static unsafe RenderSettings.VideoDisplayMode[] GetModes( uint display )
	{
		if ( display == 0 ) return [];

		var modes = (Sdl.DisplayMode**)Sdl.GetFullscreenDisplayModes( display, out var count );
		if ( modes == null ) return [];

		try
		{
			var result = new RenderSettings.VideoDisplayMode[count];
			for ( var i = 0; i < count; ++i )
			{
				result[i] = new()
				{
					Width = modes[i]->Width,
					Height = modes[i]->Height,
					RefreshRate = modes[i]->RefreshRate,
					Format = ImageFormat.RGBA8888
				};
			}
			return result;
		}
		finally
		{
			Sdl.Free( (IntPtr)modes );
		}
	}
}
