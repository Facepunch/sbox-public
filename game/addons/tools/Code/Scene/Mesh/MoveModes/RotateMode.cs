
namespace Editor.MeshEditor;

/// <summary>
/// Rotate selected Mesh Elements.<br/> <br/> 
/// <b>Ctrl</b> - toggle snap to grid
/// <b>Shift</b> - extrude selection
/// </summary>
[Title( "Rotate" )]
[Icon( "meshtools/move_modes/rotate.png" )]
[Alias( "mesh.rotate.mode" )]
[Order( 1 )]
public sealed class RotateMode : MoveMode
{
	private Rotation _moveDelta;
	private Vector3 _origin;
	private Rotation _basis;

	Vector3 _lastOrigin;
	Rotation _lastBasis;
	(string Ring, Vector3 Axis, float Angle) _lastDrag;

	internal override string AdjustmentLabel => _lastDrag.Ring is null ? null : "Last rotation (degrees)";

	internal override void ApplyAdjustment( SelectionTool tool, float? value )
	{
		var angle = value ?? _lastDrag.Angle;
		var delta = Rotation.FromAxis( _lastDrag.Axis, value.HasValue ? angle - _lastDrag.Angle : angle );
		if ( delta == Rotation.Identity ) return;

		tool.StartAdjustment( !value.HasValue );
		tool.Rotate( _lastOrigin, _lastBasis, delta );
		_lastDrag.Angle = angle;
	}

	// Read the signed angle directly from the ring before it wraps into a rotation.
	static (string Ring, Vector3 Axis, float Angle)? ReadDrag()
	{
		using var scale = Gizmo.GizmoControls.PushFixedScale();
		using var scope = Gizmo.Scope( "rotation" );
		return ReadAxis( "pitch", Rotation.LookAt( Vector3.Left ) )
			?? ReadAxis( "yaw", Rotation.LookAt( Vector3.Up ) )
			?? ReadAxis( "roll", Rotation.LookAt( Vector3.Forward ) )
			?? ReadAxis( "view", Gizmo.Transform.Rotation.Inverse * Gizmo.Camera.Rotation );

		static (string, Vector3, float)? ReadAxis( string name, Rotation frame )
		{
			using var ring = Gizmo.Scope( name, 0, frame );
			if ( !Gizmo.Control.UpdateRotationAxis( name, out var angle ) ) return null;
			if ( Gizmo.Settings.SnapToAngles != Gizmo.IsCtrlPressed )
				angle = angle.SnapToGrid( Gizmo.Settings.AngleSpacing );

			return (name, frame.Forward, angle);
		}
	}

	public override void OnBegin( SelectionTool tool )
	{
		_moveDelta = Rotation.Identity;
		_basis = tool.CalculateSelectionBasis();
		_origin = tool.Pivot.Position;
	}

	protected override void OnUpdate( SelectionTool tool )
	{
		using ( Gizmo.Scope( "Tool", new Transform( _origin, _basis ) ) )
		{
			Gizmo.Hitbox.DepthBias = 0.01f;
			Gizmo.Hitbox.CanInteract = CanUseGizmo;

			if ( ReadDrag() is { } drag )
			{
				_moveDelta = Rotation.FromAxis( drag.Axis, drag.Angle );

				if ( tool.DragStarted || _moveDelta != Rotation.Identity )
				{
					tool.StartDrag();
					(_lastOrigin, _lastBasis) = (_origin, _basis);
					_lastDrag = drag;
					tool.Rotate( _origin, _basis, _moveDelta );
					tool.UpdateDrag();
				}
			}
			if ( !tool.GlobalSpace )
				Gizmo.Transform = Gizmo.Transform.WithRotation( _basis * _moveDelta );
			Gizmo.Draw.Rotate( "rotation" );
		}

		if ( Gizmo.Pressed.Any && _moveDelta != Rotation.Identity )
		{
			DrawRotationAngle();
		}
	}

	private void DrawRotationAngle()
	{
		using ( Gizmo.Scope( "RotationAngle" ) )
		{
			Gizmo.Draw.IgnoreDepth = true;

			var textSize = 22 * Gizmo.Settings.GizmoScale * Application.DpiScale;
			var cameraDistance = Gizmo.Camera.Position.Distance( _origin );
			var scaledTextSize = textSize * (cameraDistance / 50.0f).Clamp( 0.5f, 1.0f );

			var textPosition = _origin + Vector3.Up * 2;

			Gizmo.Draw.Color = Color.White;

			var textScope = new TextRendering.Scope
			{
				Text = $"{char.ToUpperInvariant( _lastDrag.Ring[0] )}:{_lastDrag.Angle:0.##}°",
				TextColor = Color.White,
				FontSize = scaledTextSize,
				FontName = "Roboto Mono",
				FontWeight = 400,
				LineHeight = 1,
				Outline = new TextRendering.Outline() { Color = Color.Black, Enabled = true, Size = 3 }
			};

			Gizmo.Draw.ScreenText( textScope, textPosition, 0 );
		}
	}
}
