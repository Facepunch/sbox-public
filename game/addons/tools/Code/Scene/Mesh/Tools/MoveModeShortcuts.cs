namespace Editor.MeshEditor;

/// <summary>
/// The keys that change how the selection is moved. The buttons for it are at the top of the side panel (<see cref="MeshTool.CreateToolbarWidget"/>).
/// </summary>
sealed class MoveModeShortcuts( Widget parent, MeshTool tool ) : Widget( parent )
{
	/// <summary>
	/// The shortcut that changes to a move mode, if it has one.
	/// </summary>
	public static string For( TypeDescription mode )
	{
		if ( mode.TargetType == typeof( PositionMode ) ) return "tools.position-tool";
		if ( mode.TargetType == typeof( RotateMode ) ) return "tools.rotate-tool";
		if ( mode.TargetType == typeof( ScaleMode ) ) return "tools.scale-tool";
		if ( mode.TargetType == typeof( PivotMode ) ) return "tools.pivot-tool";
		if ( mode.TargetType == typeof( ResizeMode ) ) return "tools.resize-tool";
		return null;
	}

	[Shortcut( "tools.position-tool", "w", typeof( SceneViewWidget ) )]
	public void ActivatePositionMode() => tool.SetMoveMode<PositionMode>();

	[Shortcut( "tools.rotate-tool", "e", typeof( SceneViewWidget ) )]
	public void ActivateRotateMode() => tool.SetMoveMode<RotateMode>();

	[Shortcut( "tools.scale-tool", "r", typeof( SceneViewWidget ) )]
	public void ActivateScaleMode() => tool.SetMoveMode<ScaleMode>();

	[Shortcut( "tools.pivot-tool", "t", typeof( SceneViewWidget ) )]
	public void ActivatePivotMode() => tool.SetMoveMode<PivotMode>();

	[Shortcut( "tools.resize-tool", "SHIFT+S", typeof( SceneViewWidget ) )]
	public void ActivateResizeMode() => tool.SetMoveMode<ResizeMode>();
}
