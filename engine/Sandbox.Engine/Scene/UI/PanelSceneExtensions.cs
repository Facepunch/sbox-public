using Sandbox.UI;

namespace Sandbox;

/// <summary>Scene ownership for panels hosted by a game object.</summary>
public static class PanelSceneExtensions
{
	extension( Panel panel )
	{
		/// <summary>The game object owning this panel, inherited from its ancestors.</summary>
		public GameObject GameObject
		{
			get => panel.HostOwner as GameObject;
			internal set => panel.HostOwner = value;
		}

		/// <summary>The scene containing this panel's owning game object.</summary>
		public Scene Scene => panel.GameObject?.Scene;
	}
}

public partial class GameObject : IPanelOwner
{
	IPanelContext IPanelOwner.PanelContext => Scene;
}

public partial class Scene : IPanelContext
{
	bool IPanelContext.IsSuspended => IsSuspended;
	void IPanelContext.AddPanel( Panel panel ) => AddObjectToDirectory( panel );
	void IPanelContext.RemovePanel( Panel panel ) => RemoveObjectFromDirectory( panel );
}
