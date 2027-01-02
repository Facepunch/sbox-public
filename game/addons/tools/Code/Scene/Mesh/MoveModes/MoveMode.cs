using Sandbox.Helpers;

namespace Editor.MeshEditor;

/// <summary>
/// Base class for moving mesh elements (move, rotate, scale)
/// </summary>
public abstract class MoveMode
{
	/// <summary>
	/// All of them, in the order they're shown.
	/// </summary>
	internal static IEnumerable<TypeDescription> Types => EditorTypeLibrary.GetTypes<MoveMode>().Where( x => !x.IsAbstract ).OrderBy( x => x.Order );

	/// <summary>
	/// If false, the standard Gizmo.Select() (scene object selection) will be skipped
	/// while this mode is active.
	/// </summary>
	protected virtual bool PickingPivot => Application.IsKeyDown( KeyCode.Tab );
	public bool AllowSceneSelection => !PickingPivot;

	bool _dirty = true;
	bool _globalSpace;
	Transform _workPlane = Transform.Zero;

	protected bool CanUseGizmo = true;
	private Vector2 _lastCursorPos;

	UndoSystem.Entry _lastEdit;
	SelectionTool _lastTool;
	int _lastSelection;

	internal virtual string AdjustmentLabel => null;
	internal virtual void ApplyAdjustment( SelectionTool tool, float? value ) { }

	void FinishDrag( SelectionTool tool )
	{
		tool.EndDrag();
		_lastTool = tool;
		_lastSelection = tool.Selection.GetHashCode();
		tool.Manager.CurrentSession.UndoSystem.Back.TryPeek( out _lastEdit );
	}

	internal bool CanAdjust( SelectionTool tool ) => tool == _lastTool && tool.Manager.CurrentSubTool == tool && !tool.DragStarted && AdjustmentLabel is not null
		&& tool.Tool.MoveMode == this && tool.Selection.GetHashCode() == _lastSelection
		&& tool.Manager.CurrentSession.UndoSystem.Back.TryPeek( out var entry ) && entry == _lastEdit;

	internal void Repeat( SelectionTool tool, float? value = null )
	{
		if ( !CanAdjust( tool ) || tool.Manager.CurrentViewport?.GizmoInstance is not { } gizmo ) return;

		using var scope = SceneEditorSession.Scope();
		using var draw = gizmo.Push();
		if ( Gizmo.Pressed.Any || Gizmo.IsShiftPressed ) return;

		ApplyAdjustment( tool, value );
		if ( !tool.DragStarted ) return;

		tool.UpdateDrag();
		FinishDrag( tool );
		OnBegin( tool );
	}

	public void Update( SelectionTool tool )
	{
		if ( tool.DragStarted )
		{
			if ( Gizmo.Pressed.Any == false )
			{
				FinishDrag( tool );

				_dirty = true;
			}
		}
		else if ( _globalSpace != tool.GlobalSpace || _workPlane != WorkPlane.Current )
		{
			_dirty = true;
		}

		_globalSpace = tool.GlobalSpace;
		_workPlane = WorkPlane.Current;

		if ( _dirty || Gizmo.WasLeftMousePressed )
		{
			OnBegin( tool );

			_dirty = false;
		}

		if ( PickingPivot && !tool.DragStarted )
		{
			if ( Gizmo.HasMouseFocus ) PivotMode.Pick( tool );
			_dirty = true;
			return;
		}

		UpdateGizmoFromCursor();
		OnUpdate( tool );
		if ( tool.DragStarted && Gizmo.WasLeftMouseReleased )
		{
			FinishDrag( tool );
			_dirty = true;
		}
	}

	protected static Vector3? FindVertexSnapTarget( SelectionTool tool, bool movingPivot = false )
	{
		var meshTool = tool.Manager?.CurrentTool as MeshTool;
		if ( meshTool?.VertexSnappingEnabled != true || !Gizmo.IsLeftMouseDown )
			return null;

		var gizmoSize = 0.5f * Gizmo.Settings.GizmoScale * Application.DpiScale;
		var moving = movingPivot ? null : tool;
		var closestVertex = tool.MeshTrace.GetClosestVertex( 8, out _, moving );

		if ( closestVertex.IsValid() )
		{
			DrawVertexIndicator( "VertexSnapTarget", closestVertex.PositionWorld, gizmoSize, EditorPreferences.MeshOverlays.SnapTarget, drawSprite: true );
			return closestVertex.PositionWorld;
		}

		var nearbyVertex = tool.MeshTrace.GetClosestVertex( 50, out _, moving );
		if ( nearbyVertex.IsValid() && Vector3.DistanceBetween( nearbyVertex.PositionWorld, tool.Pivot.Position ) > 5f )
			DrawVertexIndicator( "VertexNearby", nearbyVertex.PositionWorld, gizmoSize, EditorPreferences.MeshOverlays.NearbyVertex );

		return null;
	}

	static void DrawVertexIndicator( string name, Vector3 position, float gizmoSize, Color color, bool drawSprite = false )
	{
		var cameraDistance = Gizmo.Camera.Position.Distance( position );
		var scaledGizmo = Gizmo.Camera.Ortho
			? SceneEditorExtensions.GetGizmoSize( position, gizmoSize * 8 )
			: gizmoSize * (cameraDistance / 50.0f).Clamp( 0.1f, 4.0f );

		using ( Gizmo.Scope( name ) )
		{
			Gizmo.Draw.IgnoreDepth = true;
			Gizmo.Draw.Color = color;

			if ( drawSprite )
				Gizmo.Draw.Sprite( position, 8, null, false );

			Gizmo.Transform = new Transform( position, Rotation.LookAt( Gizmo.LocalCameraTransform.Rotation.Backward ) );
			Gizmo.Draw.LineThickness = 2;
			Gizmo.Draw.LineCircle( 0, Vector3.Forward, scaledGizmo );
		}
	}

	protected static Vector3 SnapPosition( SelectionTool tool, Vector3 start, Vector3 delta, Rotation basis, Vector3 axes, Vector3? target )
	{
		if ( target is not { } vertex ) return tool.SnapTranslation( start, delta, basis );
		var local = basis.Inverse * (vertex - start);
		return start + basis * (local * axes);
	}

	protected void UpdateGizmoFromCursor()
	{
		if ( Gizmo.IsLeftMouseDown )
		{
			CanUseGizmo = false;
			_lastCursorPos = Gizmo.CursorPosition;
		}
		else if ( !CanUseGizmo && Gizmo.CursorPosition.DistanceSquared( _lastCursorPos ) > 4f )
		{
			CanUseGizmo = true;
		}
	}

	protected virtual void OnUpdate( SelectionTool tool )
	{
	}

	public virtual void OnBegin( SelectionTool tool )
	{
	}
}
