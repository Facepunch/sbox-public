namespace Editor.MeshEditor;

/// <summary>
/// Set the location of the gizmo for the current selection.
/// <br/><b>Tab (any transform tool) or Space (Pivot tool)</b> - Snap pivot to scene/vertices
/// </summary>
[Title( "Pivot Tool" )]
[Icon( "meshtools/move_modes/pivot_tool.png" )]
[Alias( "mesh.pivot.mode" )]
[Order( 3 )]
public sealed class PivotMode : MoveMode
{
	/// <summary>
	/// How close to a vertex the cursor has to be, on screen, before we snap to it.
	/// </summary>
	private const int SnapScreenDistance = 20;

	private Vector3 _unsnappedPivot;
	private Vector3 _moveDelta;
	private Rotation _basis;
	private SelectionPivot.State? _dragStart;

	protected override bool PickingPivot => base.PickingPivot || Application.IsKeyDown( KeyCode.Space );

	public override void OnBegin( SelectionTool tool )
	{
		_unsnappedPivot = tool.Pivot.Position;
		_moveDelta = default;
		_basis = tool.CalculateSelectionBasis();
	}

	protected override void OnUpdate( SelectionTool tool )
	{
		EndDrag( tool );

		UpdateGizmo( tool );
	}

	/// <summary>
	/// Install the pivot, remembering where it was so the whole drag undoes in one step.
	/// </summary>
	private void Install( SelectionTool tool, Vector3 position )
	{
		_dragStart ??= tool.Pivot.Current;

		tool.Pivot.Install( position );
	}

	private void EndDrag( SelectionTool tool )
	{
		if ( !_dragStart.HasValue ) return;
		if ( Gizmo.Pressed.Any || Gizmo.IsLeftMouseDown ) return;

		tool.Pivot.AddUndo( _dragStart.Value, "Move Pivot" );

		_dragStart = null;
	}

	private void UpdateGizmo( SelectionTool tool )
	{
		var origin = tool.Pivot.Position;

		// Make sure our unsnapped pivot is set to the snapped pivot when not dragging.
		if ( Gizmo.WasLeftMousePressed || !Gizmo.Pressed.Any )
		{
			_unsnappedPivot = origin;
			_moveDelta = default;
		}

		var snapTarget = FindVertexSnapTarget( tool, movingPivot: true );
		using ( Gizmo.Scope( "Tool", new Transform( origin ) ) )
		{
			Gizmo.Hitbox.DepthBias = 0.01f;

			if ( Gizmo.Control.UpdatePosition( "position", Vector3.Zero, out var delta, out var axes, _basis ) )
			{
				_moveDelta += delta;
				Install( tool, SnapPosition( tool, _unsnappedPivot, _moveDelta, _basis, axes, snapTarget ) );
			}
			Gizmo.Transform = new Transform( tool.Pivot.Position );
			DrawPivotMarker( tool.Pivot.Position );
			Gizmo.Draw.Position( "position", _basis );
		}
	}

	internal static void Pick( SelectionTool tool )
	{
		var target = TraceTarget( tool );
		if ( !target.HasValue ) return;

		DrawPicker( tool, target.Value );

		if ( Gizmo.WasLeftMousePressed )
			tool.Pivot.Place( target.Value );
	}

	/// <summary>
	/// Where the pivot would land - the nearest vertex of whatever is under the cursor,
	/// otherwise a plane at the pivot's height.
	/// </summary>
	private static Vector3? TraceTarget( SelectionTool tool )
	{
		var vertex = tool.MeshTrace.GetClosestVertex( SnapScreenDistance, out _ );
		if ( vertex.IsValid ) return vertex.PositionWorld;

		var trace = tool.MeshTrace.Run();
		if ( trace.Hit ) return WorkPlane.Snap( trace.HitPosition );

		var plane = new Plane( tool.Pivot.Position, Gizmo.Camera.Ortho ? -Gizmo.Camera.Rotation.Forward : WorkPlane.Current.Rotation.Up );

		return plane.TryTrace( Gizmo.CurrentRay, out var hit )
			? WorkPlane.Snap( hit )
			: null;
	}

	/// <summary>
	/// Keep gizmo geometry the same size on screen however far away it is.
	/// </summary>
	private static float ScreenSize( Vector3 position, float scale )
	{
		return SceneEditorExtensions.GetGizmoSize( position, scale );
	}

	private static void DrawPivotMarker( Vector3 origin )
	{
		var radius = ScreenSize( origin, 18.0f );

		Gizmo.Draw.IgnoreDepth = true;
		Gizmo.Draw.LineThickness = 1.5f;
		Gizmo.Draw.Color = Theme.Yellow;

		Gizmo.Draw.LineCircle( Vector3.Zero, Vector3.Up, radius, sections: 4 );
		Gizmo.Draw.LineCircle( Vector3.Zero, Vector3.Forward, radius, sections: 4 );
		Gizmo.Draw.LineCircle( Vector3.Zero, Vector3.Left, radius, sections: 4 );
	}

	private static void DrawPicker( SelectionTool tool, Vector3 target )
	{
		using ( Gizmo.Scope( "Pivot Pick" ) )
		{
			Gizmo.Draw.IgnoreDepth = true;

			Gizmo.Transform = new Transform( target );
			Gizmo.Draw.Color = Theme.Yellow;
			Gizmo.Draw.SolidSphere( Vector3.Zero, ScreenSize( target, 5.0f ) );

			Gizmo.Draw.Color = Color.White.WithAlpha( 0.8f );
			Gizmo.Draw.Line( Vector3.Zero, Vector3.Up * 16 );
			Gizmo.Draw.Line( Vector3.Zero, Vector3.Forward * 16 );
			Gizmo.Draw.Line( Vector3.Zero, Vector3.Left * 16 );

			Gizmo.Transform = new Transform( tool.Pivot.Position );
			Gizmo.Draw.Color = Gizmo.Colors.Up;
			Gizmo.Draw.Line( Vector3.Zero, Vector3.Up * 16 );
			Gizmo.Draw.Color = Gizmo.Colors.Forward;
			Gizmo.Draw.Line( Vector3.Zero, Vector3.Forward * 16 );
			Gizmo.Draw.Color = Gizmo.Colors.Left;
			Gizmo.Draw.Line( Vector3.Zero, Vector3.Left * 16 );

			Gizmo.Draw.Color = Color.White;
			DrawPivotMarker( tool.Pivot.Position );
		}
	}
}
