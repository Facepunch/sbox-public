namespace Sandbox;

/// <summary>
/// What DLSS takes beyond its quality mode (<c>r_dlss_quality</c>), as convars the video settings set: a render scale of the
/// player's own, the render preset and NVIDIA Image Scaling's sharpening after it. Borealis.Dlss (Linux) takes all three;
/// the engine's own upscaler library only the scale.
/// </summary>
internal static class DlssSettings
{
	/// <summary>The lowest render scale DLSS is asked for: NVIDIA's Ultra Performance, a third of the display.</summary>
	public const float MinScale = 1.0f / 3.0f;

	/// <summary>The render resolution in percent of the display, or 0 to take it from the quality mode.</summary>
	[ConVar( "r_dlss_scale", Min = 0.0f, Max = 100.0f, Help = "DLSS render resolution in percent of the display (33-100). 0 uses the quality mode (r_dlss_quality)." )]
	public static float ScalePercent { get; set; }

	/// <summary>How much NVIDIA Image Scaling's NVSharpen sharpens DLSS's output, 0 (off) to 1.</summary>
	[ConVar( "r_dlss_sharpness", Min = 0.0f, Max = 1.0f, Help = "Sharpening after DLSS with NVIDIA Image Scaling (NVSharpen), 0 to 1. 0 is off." )]
	public static float Sharpness { get; set; }

	/// <summary>The DLSS render preset (<c>NVSDK_NGX_DLSS_Hint_Render_Preset</c>): 0 is DLSS's default for the quality mode.</summary>
	[ConVar( "r_dlss_preset", Min = 0, Max = 15, Help = "DLSS render preset: 0 DLSS's default for the quality mode, 10 J, 11 K, 12 L, 13 M." )]
	public static int Preset { get; set; }
}
