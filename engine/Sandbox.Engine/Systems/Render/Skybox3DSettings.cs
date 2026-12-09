namespace Sandbox.Rendering;

/// <summary>
/// How the 3D skybox draws, as convars the quality profiles set (<c>cfg/quality_profiles.json</c>).
/// </summary>
internal static class Skybox3DSettings
{
	/// <summary>
	/// Whether the 3D skybox draws its own depth prepass before its forward pass. The low preset turns it off: a distant
	/// skybox has little overdraw for a prepass to save, and the prepass's draws cost the render thread every frame.
	/// </summary>
	[ConVar( "r.skybox3d.depthprepass", Help = "Draw a depth prepass for the 3D skybox before its forward pass." )]
	public static bool DepthPrepass { get; set; } = true;
}
