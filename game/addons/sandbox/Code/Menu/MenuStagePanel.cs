using Sandbox.UI;

namespace Sandbox.Menu;

/// <summary>
/// Full-screen background hit-catcher panel behind the menu buttons that forwards
/// mouse clicks, drags, wheel events, and pointer-leave notifications to <see cref="SandboxMenuInteraction"/>.
/// </summary>
public sealed class MenuStagePanel : Panel
{
	public SandboxMenuInteraction Interaction { get; set; }

	protected override void OnMouseDown( MousePanelEvent e )
	{
		base.OnMouseDown( e );
		Interaction?.HandleMouseDown( e.MouseButton, Mouse.Position );
	}

	protected override void OnMouseUp( MousePanelEvent e )
	{
		base.OnMouseUp( e );
		Interaction?.HandleMouseUp( e.MouseButton, Mouse.Position );
	}

	protected override void OnMouseMove( MousePanelEvent e )
	{
		base.OnMouseMove( e );
		Interaction?.HandleMouseMove( Mouse.Position );
	}

	public override void OnMouseWheel( Vector2 value )
	{
		base.OnMouseWheel( value );
		Interaction?.HandleMouseWheel( value );
	}

	protected override void OnMouseOut( MousePanelEvent e )
	{
		base.OnMouseOut( e );
		Interaction?.HandlePointerLeave();
	}
}
