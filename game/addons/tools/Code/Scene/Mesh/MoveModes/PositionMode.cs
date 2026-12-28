using Sandbox.Helpers;

namespace Editor.MeshEditor;

/// <summary>
/// Move selected Mesh Elements.<br/> <br/> 
/// <b>Ctrl</b> - toggle snap to grid<br/>
/// <b>Shift</b> - extrude selection
/// </summary>
[Title( "Move/Position" )]
[Icon( "meshtools/move_modes/move-position.png" )]
[Alias( "mesh.position.mode" )]
[Order( 0 )]
public sealed class PositionMode : MoveMode
{
	private Vector3 _moveDelta;
	private Vector3 _lastMove;
	private UndoSystem.Entry _lastEdit;
	private SelectionTool _lastTool;
	private Vector3 _origin;
	private Rotation _basis;

	public override void OnBegin( SelectionTool tool )
	{
		_basis = tool.CalculateSelectionBasis();
		_origin = tool.Pivot.Position;
		_moveDelta = default;
	}

	protected override void OnUpdate( SelectionTool tool )
	{
		var origin = tool.Pivot.Position;

		var snapTarget = FindVertexSnapTarget( tool );

		using ( Gizmo.Scope( "Tool", new Transform( origin ) ) )
		{
			Gizmo.Hitbox.DepthBias = 0.01f;
			Gizmo.Hitbox.CanInteract = CanUseGizmo;

			if ( Gizmo.Control.UpdatePosition( "position", Vector3.Zero, out var delta, out var axes, _basis ) )
			{
				_moveDelta += delta;

				var moveDelta = SnapPosition( tool, _origin, _moveDelta, _basis, axes, snapTarget ) - _origin;

				if ( tool.DragStarted || moveDelta != Vector3.Zero )
				{
					tool.StartDrag();
					_lastMove = moveDelta;
					tool.Translate( moveDelta );
					tool.UpdateDrag();
				}
			}
			Gizmo.Transform = new Transform( tool.Pivot.Position );
			Gizmo.Draw.Position( "position", _basis );
		}

		if ( Gizmo.Pressed.Any && _moveDelta != Vector3.Zero )
		{
			DrawMovementLine( _origin, tool.Pivot.Position, _basis );
		}
	}

	internal void RememberMove( SelectionTool tool )
	{
		_lastTool = tool;
		tool.Manager.CurrentSession.UndoSystem.Back.TryPeek( out _lastEdit );
	}

	internal bool CanAdjust( SelectionTool tool ) => tool == _lastTool && !tool.DragStarted && !_lastMove.IsNearZeroLength
		&& tool.Manager.CurrentSession.UndoSystem.Back.TryPeek( out var entry ) && entry == _lastEdit;

	internal void Repeat( SelectionTool tool, float? distance = null )
	{
		if ( !CanAdjust( tool ) || tool.Manager.CurrentViewport?.GizmoInstance is not { } gizmo ) return;
		var delta = distance.HasValue ? _lastMove.Normal * (distance.Value - _lastMove.Length) : _lastMove;
		if ( delta.IsNearZeroLength ) return;

		using var scope = SceneEditorSession.Scope();
		using var draw = gizmo.Push();
		if ( Gizmo.Pressed.Any || Gizmo.IsShiftPressed ) return;
		tool.StartDrag();
		tool.Translate( delta );
		tool.UpdateDrag();
		tool.EndDrag();
		if ( distance.HasValue ) _lastMove += delta;
		OnBegin( tool );
	}

	private void DrawMovementLine( Vector3 start, Vector3 end, Rotation basis )
	{
		var distance = start.Distance( end );

		if ( distance < 0.01f )
			return;

		using ( Gizmo.Scope( "MovementLine" ) )
		{
			Gizmo.Draw.IgnoreDepth = true;

			Gizmo.Draw.Color = Color.Blue.WithAlpha( 0.7f );
			Gizmo.Draw.LineThickness = 2;
			Gizmo.Draw.Line( start, end );

			Gizmo.Draw.Color = Color.White.WithAlpha( 0.7f );
			Gizmo.Draw.Sprite( start, 6, null, false );

			Gizmo.Draw.Color = Color.Cyan;
			Gizmo.Draw.Sprite( end, 8, null, false );

			var midPoint = (start + end) * 0.5f;
			var textSize = 22 * Gizmo.Settings.GizmoScale * Application.DpiScale;

			var cameraDistance = Gizmo.Camera.Position.Distance( midPoint );
			var scaledTextSize = Gizmo.Camera.Ortho ? textSize : textSize * (cameraDistance / 50.0f).Clamp( 0.5f, 1.0f );

			string distanceText;
			//Local distance
			if ( !Gizmo.Settings.GlobalSpace )
			{
				var localDelta = (end - start) * basis.Inverse;
				var localDistance = localDelta.Length;
				distanceText = $"{localDistance:0.##}";
			}
			else
			{
				distanceText = $"{distance:0.##}";
			}

			var textScope = new TextRendering.Scope
			{
				Text = distanceText,
				TextColor = Color.White,
				FontSize = scaledTextSize,
				FontName = "Roboto Mono",
				FontWeight = 600,
				LineHeight = 1,
				Outline = new TextRendering.Outline() { Color = Color.Black, Enabled = true, Size = 3 }
			};

			Gizmo.Draw.ScreenText( textScope, midPoint, new Vector2( 0, -scaledTextSize ) );

			var direction = (end - start).Normal;
			var arrowLength = Math.Min( distance * 0.2f, 5.0f );
		}
	}
}
