using System;
using Borealis.Backend.Upscalers;
using NativeEngine;

namespace Sandbox.Engine.Settings;

/// <summary>
/// User graphics settings
/// </summary>
public partial class RenderSettings
{
	internal static RenderSettings Instance = new RenderSettings();

	internal CookieContainer VideoSettings { get; } = new( "video", true );

	public event Action OnVideoSettingsChanged;
	internal RenderQualityProfiles Config { get; } = new();

	/// <summary>
	/// Push the stored quality levels into their convars. Separate from the constructor because
	/// the instance gets built the first time anything reads a setting, which is well before the
	/// managed convars are registered.
	/// </summary>
	internal void ApplyQualityProfiles()
	{
		MigratePostProcessSettings();
		MigrateMenuFrameRate();
		Config.ApplyAll( this );
	}

	/// <summary>Apply saved video settings over archived convars, before the player's autoexec overrides them.</summary>
	internal void ApplyUpscaling()
	{
		MigrateStretchUpscaling();
		if ( VideoSettings.TryGet( UpscalerModeKey, out UpscalerMode mode ) ) UpscalerMode = mode;
		if ( VideoSettings.TryGet( RenderScaleKey, out float scale ) ) RenderScale = scale;
		if ( VideoSettings.TryGet( Fsr1SharpnessKey, out float fsr1 ) ) Fsr1Sharpness = fsr1;
		if ( VideoSettings.TryGet( Fsr3QualityKey, out Fsr3UpscalerQuality quality ) ) Fsr3UpscalerQuality = quality;
		if ( VideoSettings.TryGet( Fsr3SharpnessKey, out float fsr3 ) ) Fsr3Sharpness = fsr3;
		if ( VideoSettings.TryGet( DlssQualityKey, out DlssQuality dlss ) ) DlssQuality = dlss;
	}

	public int MaxFrameRate
	{
		get => ConVarSystem.GetNativeInt( "fps_max", 0 );
		set => ConVarSystem.SetInt( "fps_max", value, true );
	}

	public int MaxFrameRateInactive
	{
		get => ConVarSystem.GetNativeInt( "fps_max_inactive", 100 );
		set => ConVarSystem.SetInt( "fps_max_inactive", value, true );
	}

	public int MaxFrameRateMenu
	{
		get => ConVarSystem.GetNativeInt( "fps_max_menu", 400 );
		set => ConVarSystem.SetInt( "fps_max_menu", value, true );
	}

	public float DefaultFOV
	{
		get => ConVarSystem.GetFloat( "default_fov", 80, true );
		set => ConVarSystem.SetFloat( "default_fov", value, true );
	}

	public TextureQuality TextureQuality
	{
		get => VideoSettings.Get<TextureQuality>( "texture.quality", TextureQuality.High );
		set
		{
			VideoSettings.Set<TextureQuality>( "texture.quality", value );
			Config.SetGroupConVars( "TextureQuality", value.ToString() );
		}
	}

	public VolumetricFogQuality VolumetricFogQuality
	{
		get => (VolumetricFogQuality)Math.Min( (int)VideoSettings.Get<VolumetricFogQuality>( "volumetricfog.quality", VolumetricFogQuality.High ), (int)VolumetricFogQuality.High );
		set
		{
			value = (VolumetricFogQuality)Math.Min( (int)value, (int)VolumetricFogQuality.High );
			VideoSettings.Set<VolumetricFogQuality>( "volumetricfog.quality", value );
			Config.SetGroupConVars( "VolumetricFogQuality", value.ToString() );
		}
	}

	public ShadowQuality ShadowQuality
	{
		get => VideoSettings.Get<ShadowQuality>( "shadow.quality", ShadowQuality.High );
		set
		{
			VideoSettings.Set<ShadowQuality>( "shadow.quality", value );
			Config.SetGroupConVars( "ShadowQuality", value.ToString() );
		}
	}

	public WaterQuality WaterQuality
	{
		get => VideoSettings.Get<WaterQuality>( "water.quality", WaterQuality.High );
		set
		{
			VideoSettings.Set<WaterQuality>( "water.quality", value );
			Config.SetGroupConVars( "WaterQuality", value.ToString() );
		}
	}

	public float MotionBlurScale
	{
		get => VideoSettings.Get<float>( "motionblur.scale", 1.0f );
		set
		{
			VideoSettings.Set<float>( "motionblur.scale", value );
			ApplyMotionBlur();
		}
	}

	/// <summary>
	/// Present the game window in HDR while its display is in HDR mode (Windows' "Use HDR"). Applies on the next frame.
	/// </summary>
	public bool Hdr
	{
		get => BorealisVulkanWindow.Hdr;
		set => ConVarSystem.SetValue( "r_hdr", value ? "1" : "0", true );
	}

	/// <summary>
	/// Whether the game window's display is in HDR mode now, so <see cref="Hdr"/> has an effect. False without a game window.
	/// </summary>
	public static bool HdrAvailable => GameWindow.Current?.Borealis?.DisplayHdr == true;

	/// <summary>
	/// In HDR, how bright SDR white (the UI, a tonemapped 1.0) is, in nits. 0 follows the system's SDR content brightness.
	/// </summary>
	public float HdrPaperWhite
	{
		get => BorealisVulkanWindow.HdrPaperWhite;
		set => ConVarSystem.SetValue( "r_hdr_paperwhite", Nits( value ), true );
	}

	/// <summary>
	/// In HDR, how bright the tonemapped highlights go, in nits. 0 is the display's peak as the system reports it.
	/// </summary>
	public float HdrPeakBrightness
	{
		get => BorealisVulkanWindow.HdrPeak;
		set => ConVarSystem.SetValue( "r_hdr_peak", Nits( value ), true );
	}

	/// <summary>The paper white HDR uses now, in nits: <see cref="HdrPaperWhite"/>, or the system's when that's 0.</summary>
	public static float HdrPaperWhiteInUse => GameWindow.Current?.Borealis?.PaperWhite ?? 200f;

	/// <summary>The peak brightness HDR uses now, in nits: <see cref="HdrPeakBrightness"/>, or the display's when that's 0.</summary>
	public static float HdrPeakBrightnessInUse => GameWindow.Current?.Borealis?.PeakBrightness ?? 1000f;

	// 0 (automatic), or whole nits in range, written without the culture's decimal separator
	static string Nits( float value ) => value <= 0 ? "0" : ((int)Math.Clamp( value, BorealisVulkanWindow.MinNits, BorealisVulkanWindow.MaxNits )).ToString( System.Globalization.CultureInfo.InvariantCulture );

	const string Fsr1SharpnessKey = "upscaler.fsr1_sharpness";
	const string Fsr3QualityKey = "upscaler.quality";
	const string Fsr3SharpnessKey = "upscaler.fsr3_sharpness";
	const string DlssQualityKey = "upscaler.dlss_quality";
	const string UpscalerModeKey = "upscaler.mode";

	public UpscalerMode UpscalerMode
	{
		get
		{
			var mode = VideoSettings.Get<UpscalerMode>( UpscalerModeKey, UpscalerMode.Off );
			return mode == UpscalerMode.Stretch ? UpscalerMode.Off : mode;
		}
		set
		{
			var mode = value == UpscalerMode.Stretch ? UpscalerMode.Off : value;
			VideoSettings.Set<UpscalerMode>( UpscalerModeKey, mode );
			ConVarSystem.SetInt( "r_upscaling", (int)mode, true );
		}
	}

	void MigrateStretchUpscaling()
	{
		if ( VideoSettings.Get<UpscalerMode>( UpscalerModeKey, UpscalerMode.Off ) != UpscalerMode.Stretch )
			return;

		UpscalerMode = UpscalerMode.Off;
		VideoSettings.Save();
	}

	// fps_max_menu used to default to 0 (uncapped) and every install saved it, so move them to the new default once
	void MigrateMenuFrameRate()
	{
		if ( VideoSettings.Get<bool>( "fps.menu.capped", false ) )
			return;

		VideoSettings.Set<bool>( "fps.menu.capped", true );
		if ( MaxFrameRateMenu <= 0 ) MaxFrameRateMenu = 400;
		VideoSettings.Save();
		ConsoleConfig.Save();
	}

	const string RenderScaleKey = "render.scale";

	/// <summary>
	/// Render-resolution scale used by Off (including MSAA and CMAA2) and FSR1 (40-100%).
	/// </summary>
	public float RenderScale
	{
		get => VideoSettings.Get<float>( RenderScaleKey, 1.0f );
		set
		{
			float v = Math.Clamp( value, 0.4f, 1.0f );
			VideoSettings.Set<float>( RenderScaleKey, v );
			ConVarSystem.SetFloat( "r_render_scale", v, true );
		}
	}

	/// <summary>Render scale used by Off and FSR1 modes.</summary>
	[Obsolete( "Use RenderScale" )]
	public float UpscalerRenderScale
	{
		get => RenderScale;
		set => RenderScale = value;
	}

	/// <summary>FSR1 RCAS sharpness in [0..1]. Only used when <see cref="UpscalerMode"/> is FSR1.</summary>
	public float Fsr1Sharpness
	{
		get => VideoSettings.Get<float>( Fsr1SharpnessKey, 0.25f );
		set
		{
			float v = Math.Clamp( value, 0.0f, 1.0f );
			VideoSettings.Set<float>( Fsr1SharpnessKey, v );
			ConVarSystem.SetFloat( "r_fsr_rcas_sharpness", v, true );
		}
	}

	/// <summary>
	/// FSR3 quality preset (Ultra Performance / Performance / Balanced / Quality), maps
	/// to a discrete render-resolution multiplier. Only used when <see cref="UpscalerMode"/>
	/// is <see cref="UpscalerMode.FSR3"/>.
	/// </summary>
	public Fsr3UpscalerQuality Fsr3UpscalerQuality
	{
		get => VideoSettings.Get<Fsr3UpscalerQuality>( Fsr3QualityKey, Fsr3UpscalerQuality.Performance );
		set
		{
			VideoSettings.Set<Fsr3UpscalerQuality>( Fsr3QualityKey, value );
			if ( value != Fsr3UpscalerQuality.Off )
				ConVarSystem.SetInt( "r_fsr3_quality", (int)value, true );
		}
	}

	/// <summary>FSR3 RCAS sharpness in [0..1]. Only used when <see cref="UpscalerMode"/> is FSR3.</summary>
	public float Fsr3Sharpness
	{
		get => VideoSettings.Get<float>( Fsr3SharpnessKey, 0.5f );
		set
		{
			float v = Math.Clamp( value, 0.0f, 1.0f );
			VideoSettings.Set<float>( Fsr3SharpnessKey, v );
			ConVarSystem.SetFloat( "r_fsr3_sharpness", v, true );
		}
	}

	/// <summary>
	/// DLSS quality preset (Ultra Performance / Performance / Balanced / Quality / DLAA), maps
	/// to a discrete render-resolution multiplier. Only used when <see cref="UpscalerMode"/>
	/// is <see cref="UpscalerMode.DLSS"/>. DLSS has no sharpness control.
	/// </summary>
	public DlssQuality DlssQuality
	{
		get => VideoSettings.Get<DlssQuality>( DlssQualityKey, DlssQuality.Performance );
		set
		{
			VideoSettings.Set<DlssQuality>( DlssQualityKey, value );
			if ( value != DlssQuality.Off )
				ConVarSystem.SetInt( "r_dlss_quality", (int)value, true );
		}
	}

	/// <summary>
	/// Returns whether the given <see cref="UpscalerMode"/> is usable on the current graphics
	/// device. Temporal modes require the native library and a compatible adapter.
	/// </summary>
	public static bool IsUpscalerModeSupported( UpscalerMode mode )
	{
		return mode switch
		{
			UpscalerMode.FSR3 or UpscalerMode.DLSS => RenderBackend.Default is BorealisVulkanRenderBackend borealis &&
				TemporalUpscaler.Supports( borealis.Device, mode == UpscalerMode.DLSS ? TemporalUpscalerKind.Dlss : TemporalUpscalerKind.Fsr3 ),
			UpscalerMode.Stretch => false,
			_ => true,
		};
	}

	public void ResetVideoConfig()
	{
		ResetDisplayConfig();
		ResetGraphicsConfig();
	}

	/// <summary>Window, resolution, vsync, HDR, frame rate caps and field of view.</summary>
	public void ResetDisplayConfig()
	{
		var size = SdlDisplay.GetDesktopSize( SdlDisplay.Current );
		ResolutionWidth = (int)size.x;
		ResolutionHeight = (int)size.y;

		Fullscreen = false;
		Borderless = true;
		VSync = false;
		Hdr = false;
		HdrPaperWhite = 0;
		HdrPeakBrightness = 0;
		MaxFrameRate = 0;
		MaxFrameRateInactive = 90;
		MaxFrameRateMenu = 400;
		DefaultFOV = 90;

		VideoSettings.Save();
	}

	/// <summary>Quality and upscaling, back to whatever this machine detects.</summary>
	public void ResetGraphicsConfig()
	{
		UpscalerMode = UpscalerMode.Off;
		RenderScale = 1.0f;
		Fsr1Sharpness = 0.25f;
		Fsr3UpscalerQuality = Fsr3UpscalerQuality.Performance;
		Fsr3Sharpness = 0.5f;
		DlssQuality = DlssQuality.Performance;
		MotionBlurScale = 1.0f;

		ApplyPreset( DetectPreset() );

		VideoSettings.Save();
	}

	public void Apply()
	{
		ApplyVideoMode();

		OnVideoSettingsChanged?.Invoke();

		VideoSettings.Save();
	}

	/// <summary>
	/// We want benchmarks to have all similar settings. Set them here.
	/// The only fluctuations we should see are resolution and hardware.
	/// </summary>
	internal void ApplySettingsForBenchmarks()
	{
		ResetVideoConfig();

		// Fixed rung, so runs are comparable across machines.
		ApplyPreset( GraphicsPreset.High );

		Fullscreen = false;
		Borderless = false;
		VSync = false;
		AntiAliasQuality = MultisampleAmount.Multisample8x;
		MaxFrameRate = 10000;
		MaxFrameRateInactive = 10000;
		DefaultFOV = 75;
		ResolutionWidth = 1920;
		ResolutionHeight = 1080;

		ApplyVideoMode();
	}

}
