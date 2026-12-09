/// <summary>
/// Toolgun mode for selecting objects in the world.
/// </summary>
[Icon( "arrow_selector_tool" )]
[Title( "#tool.name.select" )]
[ClassName( "select" )]
public sealed class SelectTool : ToolMode
{
	/// <summary>
	/// Explains what the Select tool edits.
	/// </summary>
	public override string Description => "#tool.hint.select.description";

	/// <summary>
	/// Holds the view still while the mouse adjusts a MidPip setting.
	/// </summary>
	public override bool AbsorbMouseInput => Scene.Get<SpawnMenuHost>()?.IsScrubbing == true;

	protected override IEnumerable<ToolHint> ExtraHints => [new( "#tool.hint.select.add", ["run", "attack1"] )];

	protected override void OnStart()
	{
		base.OnStart();
		RegisterAction( ToolInput.Primary, () => "#tool.hint.select.inspect", Inspect );
	}

	internal Vector2? CrosshairPosition { get; private set; }

	/// <summary>
	/// Draws the crosshair over the pips and tracks its position for third-person aiming.
	/// </summary>
	public override void DrawHud( Painter painter, Vector2 crosshair )
	{
		CrosshairPosition = crosshair;

		if ( SpawnMenuHost.IsOpen )
		{
			base.DrawHud( painter, crosshair );
			return;
		}

		using var overlay = Scene.Camera.BeginOverlay();
		base.DrawHud( overlay, crosshair );
	}

	void Inspect()
	{
		if ( SpawnMenuHost.IsOpen && !InspectCursor.IsOpen ) return;

		var host = Scene.Get<SpawnMenuHost>();
		if ( host is null ) return;

		if ( host.TryActivateHoveredPip() ) return;

		var pip = host.HoveredPip;
		if ( pip.IsValid() && !AllowsSelection( pip, Player.Network.Owner ) ) return;
		host.SelectObject( pip );
	}
}
