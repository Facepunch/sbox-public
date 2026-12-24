using Sandbox.Audio;
using Sandbox.UI;

namespace Sandbox.Engine;

/// <summary>Scene and audio integration installed by full-engine hosts.</summary>
internal sealed class EnginePanelSceneServices : IPanelSceneServices
{
	public void BeforeRender() => ScenePanel.RenderPending();

	public void PlaySound( Panel panel, string sound )
	{
		var h = Sound.Play( sound );
		if ( !h.IsValid() )
			return;

		if ( panel.FindRootPanel() is UI.WorldPanel worldPanel )
		{
			// Calculate world position of the element, not just the root WorldPanel
			var worldPosition = worldPanel.Position;
			var panelPosition = panel.Box.Rect.Position;
			var worldRotation = worldPanel.Rotation * new Angles( 0, 90, 0 );
			var worldOffset = new Vector3( panelPosition.x, panelPosition.y, 0 );
			worldOffset = worldRotation * (worldOffset * ScenePanelObject.ScreenToWorldScale);
			h.TargetMixer = Mixer.FindMixerByName( "Game" );
			h.Position = worldPosition + worldOffset;
		}
		else
		{
			var normalizedScreenPosition = panel.Box.Rect.Center / Screen.Size;
			normalizedScreenPosition -= 0.5f;
			h.TargetMixer = Mixer.FindMixerByName( "UI" );
			h.Position = new Vector3( 64.0f, normalizedScreenPosition.x.Clamp( -1, 1 ) * -256.0f, -normalizedScreenPosition.y.Clamp( -1, 1 ) * 64.0f );
			h.ListenLocal = true;
		}
	}
}
