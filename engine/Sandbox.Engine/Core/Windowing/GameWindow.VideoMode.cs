using Sdl = Borealis.Sdl.SdlApi;
using NativeEngine;
using Sandbox.Engine.Settings;
using Sandbox.Utility;

namespace Sandbox.Engine;

internal sealed partial class GameWindow
{
	/// <summary>
	/// Whether borderless and exclusive both use desktop fullscreen, which covers desktop panels (the Linux shell's, the
	/// macOS menu bar and Dock) without switching display modes.
	/// </summary>
	internal static bool UsesDesktopFullscreen => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

	/// <summary>
	/// macOS windows are half resolution on a Retina display unless they ask for its pixels.
	/// </summary>
	internal static Sdl.WindowFlags PixelDensityFlag => OperatingSystem.IsMacOS() ? Sdl.WindowFlags.HighPixelDensity : 0;

	/// <summary>
	/// Pixels per SDL window coordinate, which mouse and caret positions are in, for the game's window. The UI works in pixels.
	/// </summary>
	internal static float PixelsPerCoordinate( IntPtr window ) =>
		OperatingSystem.IsMacOS() && window != IntPtr.Zero && Current?.Handle == window ? SdlDisplay.GetPixelDensity( window ) : 1;

	/// <summary>
	/// Requested window geometry. Nonpositive dimensions select the desktop size; fullscreen dimensions request a display mode.
	/// </summary>
	internal readonly record struct WindowMode( bool Fullscreen, bool Borderless, int Width, int Height )
	{
		internal Vector2 GetSize( Vector2 displaySize )
		{
			if ( (Borderless && !Fullscreen) || Width <= 0 || Height <= 0 ) return displaySize;
			return Fullscreen ? new Vector2( Width, Height ) : new Vector2( Math.Min( Width, displaySize.x ), Math.Min( Height, displaySize.y ) );
		}
	}

	/// <summary>
	/// The player's HDR settings, in nits. Zero follows the display.
	/// </summary>
	internal readonly record struct HdrMode( bool Enabled, float PaperWhite, float PeakBrightness )
	{
		/// <summary>What the window presents on <paramref name="display"/>: null in SDR, or on a display that isn't in HDR.</summary>
		internal HdrOutput? For( HdrDisplay? display )
		{
			if ( !Enabled || display is not { } shown ) return null;

			var white = Math.Clamp( PaperWhite > 0 ? PaperWhite : shown.PaperWhite, 80, 1000 );
			var peak = PeakBrightness > 0 ? PeakBrightness : shown.PaperWhite * shown.Headroom;
			return new HdrOutput( white, Math.Max( peak / white, 1 ) );
		}
	}

	/// <summary>
	/// A window mode and its swapchain presentation and multisampling settings.
	/// </summary>
	internal readonly record struct VideoMode( WindowMode Window, bool VSync, RenderMultisampleType Multisample, HdrMode Hdr )
	{
		internal static VideoMode FromSettings( RenderSettings settings ) => new(
			new( settings.Fullscreen, settings.Borderless, settings.ResolutionWidth, settings.ResolutionHeight ),
			settings.VSync, settings.AntiAliasQuality.ToEngine(), new( settings.Hdr, settings.HdrPaperWhite, settings.HdrPeakBrightness ) );

		internal static VideoMode FromCommandLine( RenderSettings settings )
		{
			if ( CommandLine.HasSwitch( "-nowindow" ) )
				return new( new( false, false, 4, 4 ), false, RenderMultisampleType.RENDER_MULTISAMPLE_NONE, default );

			var mode = FromSettings( settings );
			var window = mode.Window with
			{
				Width = CommandLine.GetSwitchInt( "-width", CommandLine.GetSwitchInt( "-w", mode.Window.Width ) ),
				Height = CommandLine.GetSwitchInt( "-height", CommandLine.GetSwitchInt( "-h", mode.Window.Height ) ),
				Fullscreen = mode.Window.Fullscreen || CommandLine.HasSwitch( "-fullscreen" ) || CommandLine.HasSwitch( "-fs" ),
				Borderless = mode.Window.Borderless || CommandLine.HasSwitch( "-noborder" )
			};
			// Explicit dimensions must not be replaced by the default borderless desktop size.
			if ( CommandLine.HasSwitch( "-w" ) || CommandLine.HasSwitch( "-width" ) ||
				CommandLine.HasSwitch( "-h" ) || CommandLine.HasSwitch( "-height" ) )
				window = window with { Borderless = false };
			if ( CommandLine.HasSwitch( "-border" ) ) window = window with { Borderless = false };
			if ( CommandLine.HasSwitch( "-sw" ) ) window = window with { Fullscreen = false, Borderless = false };

			return new( window,
				(mode.VSync || CommandLine.HasSwitch( "-vsync" )) && !CommandLine.HasSwitch( "-novsync" ) && !CommandLine.HasSwitch( "-forcenovsync" ),
				CommandLine.HasSwitch( "-msaa" ) ? CommandLine.GetSwitchInt( "-msaa", 0 ).ToEngineMultisampleType() : mode.Multisample,
				mode.Hdr with { Enabled = (mode.Hdr.Enabled || CommandLine.HasSwitch( "-hdr" )) && !CommandLine.HasSwitch( "-nohdr" ) } );
		}
	}
}
