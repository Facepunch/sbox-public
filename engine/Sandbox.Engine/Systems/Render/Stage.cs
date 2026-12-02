namespace Sandbox.Rendering;

/// <summary>
/// Camera rendering stages at which command lists can execute.
/// </summary>
[Expose]
public enum Stage
{
	AfterDepthPrepass = 1000,
	AfterOpaque = 2000,
	AfterSkybox = 3000,
	AfterTransparent = 4000,
	AfterViewmodel = 5000,

	/// <summary>
	/// The screen-space UI layer drawn under the post processing that runs over the output. Despite its number, it draws over
	/// the finished frame: after bloom, exposure and the tonemap (which never see it) and after the frame is copied into the
	/// output, then <see cref="AfterPostProcess"/>'s effects draw over it, then <see cref="UI"/>. It runs only when the camera
	/// has something here. Blends in gamma space: write sRGB-encoded color (the UI shaders do; custom shaders call
	/// UIEncodeOutput from sbox/ui/gamma.slangh).
	/// </summary>
	EarlyUI = 5500,

	BeforePostProcess = 6000,
	Tonemapping = 6500,
	AfterPostProcess = 7000,

	/// <summary>
	/// The screen-space UI layer. Blends in gamma space like a browser: write sRGB-encoded color
	/// (the UI shaders do; custom shaders call UIEncodeOutput from sbox/ui/gamma.slangh).
	/// </summary>
	UI = 7500,

	AfterUI = 8000,
}
