public abstract partial class ToolMode
{
	/// <summary>
	/// Shows a grid on the hovered surface and lets the player snap tool actions to it.
	/// </summary>
	public virtual bool UseSnapGrid => false;

	/// <summary>
	/// Label for the snap hint, shown whenever this tool uses the snap grid.
	/// </summary>
	public virtual string SnapAction => UseSnapGrid && !AbsorbMouseInput ? "#tool.hint.snap" : null;

	/// <summary>
	/// The surface grid, updated before the tool handles input.
	/// </summary>
	protected SnapGrid SnapGrid { get; private set; }

	/// <summary>
	/// The highlighted surface point while the player holds snap.
	/// </summary>
	protected SelectionPoint SnappedSelection => _snapHeld ? _snapSelection : default;

	private SelectionPoint _snapSelection;
	private SelectionPoint _lockedSnapPlane;
	private bool _snapHeld;

	private void DisableSnapGrid()
	{
		SnapGrid?.Destroy();
		SnapGrid = null;
		_snapHeld = false;
		_lockedSnapPlane = default;
		_snapSelection = default;
	}

	/// <summary>
	/// While snapping, eases the view onto the grid point that was nearest the crosshair when snap was pressed.
	/// </summary>
	public virtual void OnCameraMove( Player player, ref Angles angles )
	{
		var snapped = SnappedSelection;
		if ( !snapped.IsValid() ) return;

		var eye = player.EyeTransform;
		var current = eye.Rotation.Angles();
		var target = Rotation.LookAt( snapped.WorldTransform().Position - eye.Position ).Angles();
		const float smoothing = 20f;
		angles = current.LerpTo( target, 1f - MathF.Exp( -smoothing * Time.Delta ) ) - current;
	}

	/// <summary>
	/// Override to control which objects show the snap grid. Excludes player geometry by default.
	/// </summary>
	protected virtual bool ShouldDisplaySnapGrid( GameObject go )
	{
		return !go.Tags.Has( "player" );
	}

	/// <summary>
	/// Handles the active tool's input after its snap target has been updated.
	/// </summary>
	public virtual void OnControl()
	{
		DispatchActions();
	}

	internal void UpdateSnapTarget()
	{
		if ( !UseSnapGrid || AbsorbMouseInput )
		{
			_snapHeld = false;
			_snapSelection = default;
			SnapGrid?.Hide();
			return;
		}

		var player = Toolgun?.Owner;
		if ( !player.IsValid() )
		{
			DisableSnapGrid();
			return;
		}

		var ray = AimRay;
		var held = Input.Down( "snap" );
		if ( held && !_snapHeld )
		{
			// Keep the face under the crosshair at press selected while player snaps on it.
			_lockedSnapPlane = TraceFromRay( ray, ToolTraceDistance, player.GameObject );
		}

		_snapHeld = held;
		_snapSelection = default;

		var preview = held ? _lockedSnapPlane : TraceFromRay( ray, ToolTraceDistance, player.GameObject );
		if ( !preview.IsValid() || !ShouldDisplaySnapGrid( preview.GameObject ) )
		{
			SnapGrid?.Hide();
			return;
		}

		var surface = preview.WorldTransform();

		SnapGrid ??= new SnapGrid();
		SnapGrid.Update( Scene.SceneWorld, preview.GameObject, surface.Position, surface.Forward );
		if ( !SnapGrid.HasValidSnap ) return;

		surface.Position = SnapGrid.LastSnapWorldPos;
		surface.Rotation = Rotation.LookAt( SnapGrid.LastSnapWorldNormal );
		preview.LocalTransform = preview.GameObject.WorldTransform.ToLocal( surface );
		_snapSelection = preview;
		if ( held ) _lockedSnapPlane = preview;
	}
}
