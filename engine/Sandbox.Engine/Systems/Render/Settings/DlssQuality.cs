namespace Sandbox.Engine.Settings;

/// <summary>
/// Controls the DLSS quality preset which determines the internal render resolution.
/// Higher quality = higher resolution = better image but lower performance.
/// Mirrors the <c>r_dlss_quality</c> ConVar; <see cref="Custom"/> renders at <see cref="RenderSettings.DlssRenderScale"/>
/// (<c>r_dlss_scale</c>) instead. DLSS's own sharpening is gone; where the upscaler library has it (Borealis.Dlss on Linux),
/// NVIDIA Image Scaling sharpens after it (<see cref="RenderSettings.DlssSharpness"/>).
/// </summary>
public enum DlssQuality
{
	/// <summary>
	/// No upscaling, render at native resolution. Sentinel value — never written to the ConVar.
	/// </summary>
	Off = -1,

	/// <summary>
	/// Renders at 1/3 of the display resolution (highest performance)
	/// </summary>
	UltraPerformance = 0,

	/// <summary>
	/// Renders at 1/2 of the display resolution
	/// </summary>
	Performance = 1,

	/// <summary>
	/// Renders at 1/1.7 of the display resolution
	/// </summary>
	Balanced = 2,

	/// <summary>
	/// Renders at 1/1.5 of the display resolution (best image quality)
	/// </summary>
	Quality = 3,

	/// <summary>
	/// Deep Learning Anti-Aliasing. Renders at native resolution; DLSS still runs to provide
	/// temporal anti-aliasing.
	/// </summary>
	DLAA = 4,

	/// <summary>
	/// Renders at a scale of the player's own, <see cref="RenderSettings.DlssRenderScale"/> (33-100%). Never written to
	/// <c>r_dlss_quality</c>: it sets <c>r_dlss_scale</c>.
	/// </summary>
	Custom = 5
}

/// <summary>
/// The DLSS render preset: which of NVIDIA's models DLSS runs. Mirrors the <c>r_dlss_preset</c> ConVar, whose values are
/// NGX's (<c>NVSDK_NGX_DLSS_Hint_Render_Preset</c>). Taken where the upscaler library has it (Borealis.Dlss on Linux).
/// </summary>
public enum DlssPreset
{
	/// <summary>DLSS's own choice for the quality mode (K for DLAA, Quality and Balanced, M for Performance, L for Ultra Performance).</summary>
	Default = 0,

	/// <summary>Transformer model; a little less ghosting than K, at the cost of more flickering.</summary>
	J = 10,

	/// <summary>Transformer model; the best image quality, at a higher cost.</summary>
	K = 11,

	/// <summary>Second-generation transformer model, made for Ultra Performance.</summary>
	L = 12,

	/// <summary>Second-generation transformer model, made for Performance.</summary>
	M = 13
}
