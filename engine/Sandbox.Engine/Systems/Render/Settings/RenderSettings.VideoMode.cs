using System;
using NativeEngine;

namespace Sandbox.Engine.Settings;

public partial class RenderSettings
{
	public int ResolutionWidth
	{
		get => VideoSettings.Get<int>( "defaultreswidth", 1920 );
		set => VideoSettings.Set<int>( "defaultreswidth", value );
	}

	public int ResolutionHeight
	{
		get => VideoSettings.Get<int>( "defaultresheight", 1080 );
		set => VideoSettings.Set<int>( "defaultresheight", value );
	}

	public bool Fullscreen
	{
		get => VideoSettings.Get<bool>( "fullscreen", false );
		set => VideoSettings.Set<bool>( "fullscreen", value );
	}

	public bool Borderless
	{
		get => VideoSettings.Get<bool>( "borderless", true );
		set => VideoSettings.Set<bool>( "borderless", value );
	}

	public bool VSync
	{
		get => VideoSettings.Get<bool>( "vsync", false );
		set => VideoSettings.Set<bool>( "vsync", value );
	}

	/// <summary>
	/// Present the game window in HDR while the display it's on is in HDR (<see cref="IsHdrAvailable"/>).
	/// </summary>
	public bool Hdr
	{
		get => VideoSettings.Get<bool>( "hdr", false );
		set => VideoSettings.Set<bool>( "hdr", value );
	}

	/// <summary>
	/// How bright standard white, such as white UI, is in HDR, in nits. 0 uses the brightness the desktop shows it at.
	/// </summary>
	public float HdrPaperWhite
	{
		get => VideoSettings.Get<float>( "hdr.paperwhite", 0 );
		set => VideoSettings.Set<float>( "hdr.paperwhite", Math.Clamp( value, 0, 1000 ) );
	}

	/// <summary>
	/// The brightest a highlight gets in HDR, in nits. 0 uses what the display says it can show.
	/// </summary>
	public float HdrPeakBrightness
	{
		get => VideoSettings.Get<float>( "hdr.peak", 0 );
		set => VideoSettings.Set<float>( "hdr.peak", Math.Clamp( value, 0, 10000 ) );
	}

	/// <summary>
	/// Whether the display the game window is on is in HDR now, so <see cref="Hdr"/> takes effect. False in the editor.
	/// </summary>
	public static bool IsHdrAvailable => GameWindow.Current?.OnHdrDisplay ?? false;

	/// <summary>
	/// Hardware MSAA sample count. Applies on its own and underneath <see cref="AntiAliasMode.Cmaa2"/>.
	/// </summary>
	public MultisampleAmount AntiAliasQuality
	{
		get
		{
			var defaultValue = RenderMultisampleType.RENDER_MULTISAMPLE_NONE;
			var value = VideoSettings.Get( "aaquality", defaultValue );

			if ( !Enum.IsDefined( value ) )
				value = defaultValue;

			return value.FromEngine();
		}

		set
		{
			var supported = GetSupportedAntiAliasQuality( value );
			VideoSettings.Set( "aaquality", supported.ToEngine() );
		}
	}

	/// <summary>
	/// Anti-aliasing method. CMAA2 filters the finished image and combines with <see cref="AntiAliasQuality"/>.
	/// </summary>
	public AntiAliasMode AntiAliasMode
	{
		get
		{
			// Settings saved before CMAA2 existed chose MSAA alone, so CMAA2 is only the default without MSAA
			var defaultMode = UpscalerMode == UpscalerMode.Off && AntiAliasQuality == MultisampleAmount.MultisampleNone ? AntiAliasMode.Cmaa2 : AntiAliasMode.None;
			var value = VideoSettings.Get<int>( "aa.mode", (int)defaultMode );
			return Enum.IsDefined( (AntiAliasMode)value ) ? (AntiAliasMode)value : defaultMode;
		}

		set
		{
			if ( !Enum.IsDefined( typeof( AntiAliasMode ), value ) )
				throw new ArgumentOutOfRangeException( nameof( value ), value, "Undefined anti-aliasing mode." );

			VideoSettings.Set( "aa.mode", (int)value );
		}
	}

	/// <summary>Returns the requested MSAA amount when supported, or the best available amount.</summary>
	public static MultisampleAmount GetSupportedAntiAliasQuality( MultisampleAmount amount ) =>
		Graphics.BestMultisampleType( amount.ToEngine() ).FromEngine();

	internal struct VideoModeSnapshot
	{
		public int Width, Height;
		public bool Fullscreen, Borderless, VSync, Hdr;
		public float HdrPaperWhite, HdrPeakBrightness;
		public MultisampleAmount AntiAlias;
		public AntiAliasMode AntiAliasMode;
		public int MaxFps, MaxFpsInactive;
		public float Fov;
	}

	internal VideoModeSnapshot CaptureSnapshot() => new VideoModeSnapshot
	{
		Width = ResolutionWidth,
		Height = ResolutionHeight,
		Fullscreen = Fullscreen,
		Borderless = Borderless,
		VSync = VSync,
		Hdr = Hdr,
		HdrPaperWhite = HdrPaperWhite,
		HdrPeakBrightness = HdrPeakBrightness,
		AntiAlias = AntiAliasQuality,
		AntiAliasMode = AntiAliasMode,
		MaxFps = MaxFrameRate,
		MaxFpsInactive = MaxFrameRateInactive,
		Fov = DefaultFOV,
	};

	internal void RestoreSnapshot( VideoModeSnapshot snap )
	{
		ResolutionWidth = snap.Width;
		ResolutionHeight = snap.Height;
		Fullscreen = snap.Fullscreen;
		Borderless = snap.Borderless;
		VSync = snap.VSync;
		Hdr = snap.Hdr;
		HdrPaperWhite = snap.HdrPaperWhite;
		HdrPeakBrightness = snap.HdrPeakBrightness;

		AntiAliasQuality = snap.AntiAlias;
		AntiAliasMode = snap.AntiAliasMode;
		MaxFrameRate = snap.MaxFps;
		MaxFrameRateInactive = snap.MaxFpsInactive;
		DefaultFOV = snap.Fov;

		ApplyVideoMode();
		VideoSettings.Save();
	}

	/// <param name="honourCommandLine">Keep this session's command-line window switches (-sw, -w/-h, etc.) on top of the saved settings.</param>
	private void ApplyVideoMode( bool honourCommandLine = false )
	{
		if ( GameWindow.Current is not { } window ) return;

		// Resolve before the desktop size is written back, so this matches the mode the window was created with
		GameWindow.VideoMode? commandLineMode = honourCommandLine ? GameWindow.VideoMode.FromCommandLine( this ) : null;

		if ( Borderless && !Fullscreen )
		{
			var size = SdlDisplay.GetDesktopSize( SdlDisplay.Current );
			ResolutionWidth = (int)size.x;
			ResolutionHeight = (int)size.y;
		}

		window.QueueVideoMode( commandLineMode ?? GameWindow.VideoMode.FromSettings( this ) );
	}

	/// <summary>
	/// Lists SDL fullscreen modes for the current display. Both windowed and fullscreen settings use
	/// this list; <paramref name="windowed"/> is retained for compatibility and does not filter it.
	/// All returned formats are RGBA8888, matching the game swapchain.
	/// </summary>
	public VideoDisplayMode[] DisplayModes( bool windowed ) => SdlDisplay.GetModes( SdlDisplay.Current );

	public struct VideoDisplayMode
	{
		public int Width { get; set; }
		public int Height { get; set; }
		public float RefreshRate { get; set; }
		/// <summary>The game swapchain format (RGBA8888), rather than the display's native pixel format.</summary>
		public ImageFormat Format { get; set; }
	}
}
