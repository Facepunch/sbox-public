namespace Sandbox.UI;

/// <summary>Optional engine integration. Window-only hosts leave it unset.</summary>
internal static class PanelHost
{
	internal static IPanelSceneServices SceneServices { get; set; }
}

/// <summary>The scene-facing operations a panel delegates to its host.</summary>
internal interface IPanelSceneServices
{
	void PlaySound( Panel panel, string sound );
	void BeforeRender();
}
