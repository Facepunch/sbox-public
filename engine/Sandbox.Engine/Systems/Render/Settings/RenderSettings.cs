using System;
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
		MigrateStretchUpscaling();
		MigratePostProcessSettings();
		RenderScale = RenderScale;
		ApplyDlssSettings();

		Config.ApplyAll( this );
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
		get => ConVarSystem.GetNativeInt( "fps_max_menu", 0 );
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
		get => VideoSettings.Get<float>( "upscaler.fsr1_sharpness", 0.25f );
		set
		{
			float v = Math.Clamp( value, 0.0f, 1.0f );
			VideoSettings.Set<float>( "upscaler.fsr1_sharpness", v );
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
		get => VideoSettings.Get<Fsr3UpscalerQuality>( "upscaler.quality", Fsr3UpscalerQuality.Performance );
		set
		{
			VideoSettings.Set<Fsr3UpscalerQuality>( "upscaler.quality", value );
			if ( value != Fsr3UpscalerQuality.Off )
				ConVarSystem.SetInt( "r_fsr3_quality", (int)value, true );
		}
	}

	/// <summary>FSR3 RCAS sharpness in [0..1]. Only used when <see cref="UpscalerMode"/> is FSR3.</summary>
	public float Fsr3Sharpness
	{
		get => VideoSettings.Get<float>( "upscaler.fsr3_sharpness", 0.5f );
		set
		{
			float v = Math.Clamp( value, 0.0f, 1.0f );
			VideoSettings.Set<float>( "upscaler.fsr3_sharpness", v );
			ConVarSystem.SetFloat( "r_fsr3_sharpness", v, true );
		}
	}

	/// <summary>
	/// DLSS quality preset (Ultra Performance / Performance / Balanced / Quality / DLAA), maps
	/// to a render resolution: NVIDIA's for the mode where the upscaler library answers, a discrete
	/// multiplier otherwise. <see cref="DlssQuality.Custom"/> renders at <see cref="DlssRenderScale"/>.
	/// Only used when <see cref="UpscalerMode"/> is <see cref="UpscalerMode.DLSS"/>.
	/// </summary>
	public DlssQuality DlssQuality
	{
		get => VideoSettings.Get<DlssQuality>( "upscaler.dlss_quality", DlssQuality.Performance );
		set
		{
			VideoSettings.Set<DlssQuality>( "upscaler.dlss_quality", value );
			if ( value is not (DlssQuality.Off or DlssQuality.Custom) )
				ConVarSystem.SetInt( "r_dlss_quality", (int)value, true );

			ConVarSystem.SetFloat( "r_dlss_scale", value == DlssQuality.Custom ? DlssRenderScale * 100.0f : 0.0f, true );
		}
	}

	/// <summary>
	/// The render scale DLSS runs at with <see cref="DlssQuality.Custom"/>, from a third (NVIDIA's Ultra Performance) to 1
	/// (native, as DLAA).
	/// </summary>
	public float DlssRenderScale
	{
		get => Math.Clamp( VideoSettings.Get<float>( "upscaler.dlss_scale", 0.75f ), DlssSettings.MinScale, 1.0f );
		set
		{
			float v = Math.Clamp( value, DlssSettings.MinScale, 1.0f );
			VideoSettings.Set<float>( "upscaler.dlss_scale", v );
			if ( DlssQuality == DlssQuality.Custom )
				ConVarSystem.SetFloat( "r_dlss_scale", v * 100.0f, true );
		}
	}

	/// <summary>
	/// Sharpening after DLSS in [0..1], with NVIDIA Image Scaling's NVSharpen: 0 is off. Only where the
	/// upscaler library has it (<see cref="IsDlssSharpeningSupported"/>).
	/// </summary>
	public float DlssSharpness
	{
		get => Math.Clamp( VideoSettings.Get<float>( "upscaler.dlss_sharpness", 0.0f ), 0.0f, 1.0f );
		set
		{
			float v = Math.Clamp( value, 0.0f, 1.0f );
			VideoSettings.Set<float>( "upscaler.dlss_sharpness", v );
			ConVarSystem.SetFloat( "r_dlss_sharpness", v, true );
		}
	}

	/// <summary>
	/// The DLSS render preset, which of NVIDIA's models runs. Only where the upscaler library takes
	/// it (<see cref="IsDlssPresetSupported"/>).
	/// </summary>
	public DlssPreset DlssPreset
	{
		get => VideoSettings.Get<DlssPreset>( "upscaler.dlss_preset", DlssPreset.Default );
		set
		{
			VideoSettings.Set<DlssPreset>( "upscaler.dlss_preset", value );
			ConVarSystem.SetInt( "r_dlss_preset", (int)value, true );
		}
	}

	// The stored DLSS settings into their convars, which nothing saves
	void ApplyDlssSettings()
	{
		var quality = DlssQuality;
		ConVarSystem.SetFloat( "r_dlss_scale", quality == DlssQuality.Custom ? DlssRenderScale * 100.0f : 0.0f, true );
		ConVarSystem.SetFloat( "r_dlss_sharpness", DlssSharpness, true );
		ConVarSystem.SetInt( "r_dlss_preset", (int)DlssPreset, true );
	}

	/// <summary>Whether DLSS takes a preset and NVIDIA's render sizes on this device (Borealis.Dlss).</summary>
	public static bool IsDlssPresetSupported => RenderBackend.Default is BorealisVulkanRenderBackend borealis && Borealis.Backend.Upscalers.TemporalUpscaler.SupportsDlssOptions( borealis.Device );

	/// <summary>Whether DLSS sharpens with NVIDIA Image Scaling on this device (Borealis.Dlss).</summary>
	public static bool IsDlssSharpeningSupported => RenderBackend.Default is BorealisVulkanRenderBackend borealis && Borealis.Backend.Upscalers.TemporalUpscaler.SupportsDlssSharpening( borealis.Device );

	/// <summary>
	/// Returns whether the given <see cref="UpscalerMode"/> is usable on the current graphics
	/// device. Off / FSR1 / FSR3 are always available; Stretch is legacy and not selectable.
	/// DLSS requires an NVIDIA GPU, as Borealis.Vulkan's device and its upscaler library answer.
	/// </summary>
	public static bool IsUpscalerModeSupported( UpscalerMode mode )
	{
		return mode switch
		{
			UpscalerMode.DLSS => RenderBackend.Default is BorealisVulkanRenderBackend borealis && Borealis.Backend.Upscalers.TemporalUpscaler.Supports( borealis.Device, Borealis.Backend.Upscalers.TemporalUpscalerKind.Dlss ),
			UpscalerMode.Stretch => false,
			_ => true,
		};
	}

	public void ResetVideoConfig()
	{
		ResetDisplayConfig();
		ResetGraphicsConfig();
	}

	/// <summary>Window, resolution, vsync, frame rate caps and field of view.</summary>
	public void ResetDisplayConfig()
	{
		var size = SdlDisplay.GetDesktopSize( SdlDisplay.Current );
		ResolutionWidth = (int)size.x;
		ResolutionHeight = (int)size.y;

		Fullscreen = false;
		Borderless = true;
		VSync = true;
		MaxFrameRate = 0;
		MaxFrameRateInactive = 90;
		MaxFrameRateMenu = 0;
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
		DlssRenderScale = 0.75f;
		DlssSharpness = 0.0f;
		DlssPreset = DlssPreset.Default;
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
