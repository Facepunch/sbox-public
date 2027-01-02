
using HalfEdgeMesh;

namespace Editor.MeshEditor;

/// <summary>
/// Select and edit objects.
/// </summary>
[Title( "Object Selection" )]
[Icon( "meshtools/sub-tools/object_selection.png" )]
[Alias( "tools.object-selection" )]
[Group( "5" )]
public sealed partial class ObjectSelection( MeshTool tool ) : SelectionTool( tool )
{
	internal override IEnumerable<MeshVertex> GetProjectionVertices()
	{
		foreach ( var go in Selection.OfType<GameObject>() )
		{
			var component = go.GetComponent<MeshComponent>();
			if ( component?.Mesh is not { } mesh ) continue;

			foreach ( var vertex in mesh.VertexHandles )
				yield return new MeshVertex( component, vertex );
		}
	}

	readonly Dictionary<GameObject, Transform> _startPoints = [];
	MeshResize[] _resize;

	sealed class MeshResize( MeshComponent component )
	{
		public readonly MeshComponent Component = component;
		public readonly PolygonMesh.DisplacementStroke Stroke = new( component.Mesh );
		public readonly (VertexHandle Handle, Vector3 Position)[] Vertices = component.Mesh.VertexHandles
			.Select( v => (v, component.WorldTransform.PointToWorld( component.Mesh.GetVertexPosition( v ) )) ).ToArray();
	}

	IDisposable _undoScope;

	MeshComponent[] _meshes = [];
	GameObject[] _objects = [];

	protected override bool ShowSelectionBoundsDefault => true;

	readonly Dictionary<MeshComponent, FaceTextureParameters[]> _startFaceParameters = [];

	readonly record struct FaceTextureParameters( FaceHandle Face, Vector4 AxisU, Vector4 AxisV, Vector2 Scale );
	readonly record struct MeshTopology( int VertexCount, int EdgeCount, int FaceCount );

	public override void BuildSceneContextMenu( Menu menu, Ray ray, SceneTraceResult? trace )
	{
		menu.AddSeparator();

		bool hasMeshes = _meshes.Length > 0;
		bool manyMeshes = _meshes.Length > 1;
		bool hasObjects = _objects.Length > 0;

		if ( hasObjects )
		{
			var selection = menu.AddMenu( "Selection", "select_all" );
			AddMenuOption( selection, "Select Similar", "filter_center_focus", SelectSimilar, "mesh.select-similar", true );
		}

		bool convertible = _objects
			.Select( x => x.GetComponent<ModelRenderer>() )
			.Any( x => x.IsValid() && x.Model.IsValid() && x.Model.HasRenderMeshes() );

		if ( manyMeshes || convertible || hasMeshes )
		{
			var ops = menu.AddMenu( "Object Operations", "build" );
			AddMenuOption( ops, "Merge Meshes", "meshtools/object_selection_buttons/merge_meshes.png", "mesh.merge-meshes", manyMeshes );
			AddMenuOption( ops, "Boolean Tool", "meshtools/object_selection_buttons/boolean_tool.png", "mesh.boolean-tool", manyMeshes );
			AddMenuOption( ops, "Convert To Mesh", "meshtools/object_selection_buttons/convert_to_mesh.png", "mesh.convert-model-to-mesh", convertible );
			AddMenuOption( ops, "Apply Material", "format_color_fill", "mesh.apply-material", hasMeshes );
			AddMenuOption( ops, "Flip Faces", "meshtools/object_selection_buttons/flip_faces.png", "mesh.flip-all-mesh-faces", hasMeshes );
		}

		if ( hasMeshes )
		{
			var transform = menu.AddMenu( "Transform", "straighten" );
			AddMenuOption( transform, "Bake Scale", "meshtools/object_selection_buttons/bake_scale.png", "mesh.bake-scale", true );
			AddMenuOption( transform, "Bake Rotation", "rotate_right", "mesh.bake-rotation", true );
			AddMenuOption( transform, "Set Origin To Pivot", "meshtools/object_selection_buttons/set_origin_to_pivot.png", "mesh.set-origin-to-pivot", hasObjects );
			AddMenuOption( transform, "Center Origin", "meshtools/object_selection_buttons/center_origin.png", "mesh.center-origin", true );
			AddMenuOption( transform, "Align To View", "visibility", "gameObject.align-to-view", true );
			transform.AddSeparator();
			AddMenuOption( transform, "Align Down Local", "vertical_align_bottom", "mesh.align-down-local", true );
			AddMenuOption( transform, "Align Down World", "vertical_align_bottom", "mesh.align-down-world", true );
			AddMenuOption( transform, "Align To Closest Normal", "swap_vert", "mesh.align-to-closest-normal", true );
			transform.AddSeparator();
			AddMenuOption( transform, "Flip Horizontal", "swap_horiz", "mesh.flip-horizontal", true );
			AddMenuOption( transform, "Flip Vertical", "swap_vert", "mesh.flip-vertical", true );
		}

		if ( hasObjects )
		{
			var pivot = menu.AddMenu( "Pivot", "my_location" );
			AddMenuOption( pivot, "Previous", "meshtools/pivot_tools/previous.png", "mesh.previous-pivot", true );
			AddMenuOption( pivot, "Next", "meshtools/pivot_tools/next.png", "mesh.next-pivot", true );
			AddMenuOption( pivot, "Clear", "meshtools/pivot_tools/clear.png", "mesh.clear-pivot", true );
			AddMenuOption( pivot, "Center", "meshtools/pivot_tools/center.png", "mesh.center-pivot", true );
			AddMenuOption( pivot, "World Origin", "meshtools/pivot_tools/world_origin.png", "mesh.zero-pivot", true );
		}
	}

	protected override void OnStartDrag()
	{
		if ( _startPoints.Count > 0 ) return;

		if ( DuplicateOnDrag )
		{
			_undoScope ??= SceneEditorSession.Active.UndoScope( "Duplicate Object(s)" )
				.WithGameObjectCreations()
				.WithComponentChanges( _meshes )
				.Push();

			DuplicateSelectionKeepingPivot();
		}
		else
		{
			_undoScope ??= SceneEditorSession.Active.UndoScope( "Transform Object(s)" )
				.WithGameObjectChanges( _objects, GameObjectUndoFlags.Properties )
				.WithComponentChanges( _meshes )
				.Push();
		}

		foreach ( var go in _objects )
		{
			_startPoints[go] = go.WorldTransform;
		}

		if ( Tool?.MoveMode is ResizeMode ) return;

		foreach ( var mesh in _meshes )
		{
			var parameters = new List<FaceTextureParameters>();

			foreach ( var face in mesh.Mesh.FaceHandles )
			{
				mesh.Mesh.GetFaceTextureParameters( face, out var axisU, out var axisV, out var scale );
				parameters.Add( new FaceTextureParameters( face, axisU, axisV, scale ) );
			}

			_startFaceParameters[mesh] = parameters.ToArray();
		}
	}

	protected override void OnEndDrag()
	{
		if ( _resize is not null )
		{
			foreach ( var edit in _resize )
			{
				edit.Stroke.Dispose();
				if ( !edit.Component.IsValid() ) continue;
				if ( ShouldLockTexture() ) edit.Component.Mesh.ComputeFaceTextureParametersFromCoordinates();
				edit.Component.RebuildMesh();
			}
			_resize = null;
		}

		_startPoints.Clear();
		_startFaceParameters.Clear();
		_transformKind = TextureLockTransform.Move;

		_undoScope?.Dispose();
		_undoScope = null;
	}

	public override void Translate( Vector3 delta )
	{
		_transformKind = TextureLockTransform.Move;

		foreach ( var entry in _startPoints )
		{
			entry.Key.WorldPosition = entry.Value.Position + delta;
		}

		Pivot.Drag( delta );
	}

	public override void Rotate( Vector3 origin, Rotation basis, Rotation delta )
	{
		_transformKind = TextureLockTransform.Rotate;

		foreach ( var entry in _startPoints )
		{
			var rot = basis * delta * basis.Inverse;
			var position = entry.Value.Position - origin;
			position *= rot;
			position += origin;
			rot *= entry.Value.Rotation;
			var scale = entry.Value.Scale;
			entry.Key.WorldTransform = new Transform( position, rot, scale );
		}
	}

	public override void Scale( Vector3 origin, Rotation basis, Vector3 deltaScale )
	{
		_transformKind = TextureLockTransform.Scale;

		var scaleFromIndividualOrigins = !GlobalSpace && _startPoints.Count > 1;

		foreach ( var entry in _startPoints )
		{
			var position = entry.Value.Position;

			if ( !scaleFromIndividualOrigins )
			{
				position -= origin;
				position *= basis.Inverse;
				position *= deltaScale;
				position *= basis;
				position += origin;
			}

			entry.Key.WorldTransform = new Transform(
				position,
				entry.Value.Rotation,
				entry.Value.Scale * deltaScale
			);
		}
	}

	public override void Resize( Vector3 origin, Rotation basis, Vector3 scale )
	{
		_transformKind = TextureLockTransform.Scale;

		_resize ??= _meshes.Select( mesh => new MeshResize( mesh ) ).ToArray();

		var inverse = basis.Inverse;
		Vector3 ResizePoint( Vector3 point ) => origin + basis * ((inverse * (point - origin)) * scale);

		foreach ( var (obj, start) in _startPoints )
		{
			var position = ResizePoint( start.Position );
			if ( obj.GetComponent<MeshComponent>() is { } component && component.IsValid() )
				component.Mesh.SetTransform( start.WithPosition( position ) );
			else
				obj.WorldTransform = new Transform( position, start.Rotation, start.Scale * scale );
		}

		foreach ( var edit in _resize )
		{
			var component = edit.Component;
			var mesh = component.Mesh;
			component.WorldTransform = mesh.Transform;

			foreach ( var (vertex, position) in edit.Vertices )
				edit.Stroke.SetVertexPosition( vertex, mesh.Transform.PointToLocal( ResizePoint( position ) ) );

			if ( !ShouldLockTexture() ) mesh.ComputeFaceTextureCoordinatesFromParameters();
			component.RebuildMesh();
		}
	}

	protected override void OnUpdateDrag()
	{
		if ( _resize is not null || ShouldLockTexture() )
			return;

		foreach ( var (mesh, parameters) in _startFaceParameters )
		{
			if ( !mesh.IsValid() )
				continue;

			foreach ( var p in parameters )
			{
				if ( !p.Face.IsValid )
					continue;

				mesh.Mesh.SetFaceTextureParameters( p.Face, p.AxisU, p.AxisV, p.Scale );
			}

			mesh.RebuildMesh();
		}
	}

	public override void Nudge( Vector2 direction )
	{
		if ( _objects.Length == 0 ) return;

		var viewport = SceneViewWidget.Current?.LastSelectedViewportWidget;
		if ( !viewport.IsValid() ) return;

		var gizmo = viewport.GizmoInstance;
		if ( gizmo is null ) return;

		using var gizmoScope = gizmo.Push();
		if ( Gizmo.Pressed.Any ) return;

		using var scope = SceneEditorSession.Scope();
		var duplicate = Gizmo.IsShiftPressed;

		var rotation = CalculateSelectionBasis();
		var delta = Gizmo.Nudge( rotation, direction );

		Pivot.BeginDrag();

		using ( duplicate
			? SceneEditorSession.Active.UndoScope( "Duplicate Object(s)" )
				.WithGameObjectCreations()
				.WithComponentChanges( _meshes )
				.Push()
			: SceneEditorSession.Active.UndoScope( "Nudge Mesh(s)" )
				.WithGameObjectChanges( _objects, GameObjectUndoFlags.Properties )
				.Push() )
		{
			if ( duplicate )
			{
				DuplicateSelectionKeepingPivot();
			}

			foreach ( var go in _objects )
			{
				go.WorldPosition -= delta;
			}

			Pivot.Translate( -delta );
		}

		Pivot.EndDrag();

		Tool?.MoveMode?.OnBegin( this );
	}

	public override void NudgeRotation( Vector2 direction )
	{
		if ( !Selection.Any() ) return;

		var viewport = SceneViewWidget.Current?.LastSelectedViewportWidget;
		if ( !viewport.IsValid() ) return;

		var gizmo = viewport.GizmoInstance;
		if ( gizmo is null ) return;

		using var gizmoScope = gizmo.Push();
		if ( Gizmo.Pressed.Any ) return;

		var basis = CalculateSelectionBasis();
		var screenLeft = -Gizmo.Nudge( basis, Vector2.Left ).Normal;
		var screenUp = -Gizmo.Nudge( basis, Vector2.Up ).Normal;
		var faceNormal = screenLeft.Cross( screenUp ).Normal;

		var axis = direction.x != 0.0f
			? faceNormal
			: screenLeft;

		var angle = direction.x != 0.0f
			? direction.x * Gizmo.Settings.AngleSpacing
			: -direction.y * Gizmo.Settings.AngleSpacing;

		var delta = Rotation.FromAxis( axis, angle );

		StartDrag();

		try
		{
			Rotate( Pivot.Position, Rotation.Identity, delta );
			UpdateDrag();
		}
		finally
		{
			EndDrag();
		}

		Tool?.MoveMode?.OnBegin( this );
	}

	public override BBox CalculateLocalBounds()
	{
		var invBasis = CalculateSelectionBasis().Inverse;

		var points = _objects
			.Where( x => x.IsValid() )
			.SelectMany( go =>
			{
				if ( go.GetComponent<MeshComponent>() is { } mc && mc.IsValid() )
					return mc.Mesh.VertexHandles.Select( v => invBasis * mc.WorldTransform.PointToWorld( mc.Mesh.GetVertexPosition( v ) ) );

				return go.GetBounds().Corners.Select( c => invBasis * c );
			} );

		return BBox.FromPoints( points );
	}

	public override Rotation CalculateSelectionBasis()
	{
		if ( GlobalSpace ) return WorkPlane.Current.Rotation;

		var mesh = _objects.FirstOrDefault();
		return mesh.IsValid() ? mesh.WorldRotation : Rotation.Identity;
	}

	public override void OnEnabled()
	{
		var objects = Selection.OfType<GameObject>()
			.ToArray();

		var connectedObjects = Selection.OfType<IMeshElement>()
			.Select( x => InstanceOrObject( x.Component.GameObject ) ).Distinct()
			.ToArray();

		Selection.Clear();

		foreach ( var go in objects ) Selection.Add( go );
		foreach ( var go in connectedObjects ) Selection.Add( go );

		// Only restore previous selection if we don't have any selected objects ready to go.
		if ( Manager.CurrentSession.EditingInstance is null && !Selection.OfType<GameObject>().Any() )
		{
			RestorePreviousSelection<GameObject>();
		}

		OnSelectionChanged();

		SubscribeUndo();
	}

	public override void OnDisabled()
	{
		if ( DragStarted ) EndDrag();
		UnsubscribeUndo();

		SetSelectionOverlay( false );
		SaveCurrentSelection<GameObject>();
	}

	internal override bool MovesVertex( MeshVertex vertex )
	{
		foreach ( var obj in _objects )
		{
			if ( vertex.Component.GameObject.IsAncestor( obj ) ) return true;
		}

		return false;
	}

	protected override void OnAfterUndoRedo() => RebuildSelectionCache();

	public override bool CancelOperation() => base.CancelOperation()
		|| (Selection.Count == 0 && Manager.CurrentViewport?.SceneView.ExitEditInPlace() == true);

	public override void OnUpdate()
	{
		SetSelectionOverlay( Tool.OverlaySelection );
		GlobalSpace = Gizmo.Settings.GlobalSpace;

		Pivot.Update();
		UpdateMoveMode();
		UpdateHovered();
		if ( IsAllowedToSelect ) DeselectOnEmptyClick();

		DrawBounds();
	}

	void UpdateMoveMode()
	{
		if ( Tool is null ) return;
		if ( Tool.MoveMode is null ) return;
		if ( _objects.Length == 0 ) return;

		Tool.MoveMode.Update( this );
	}

	public override Vector3 CalculateSelectionOrigin()
	{
		if ( _objects.Length == 0 ) return default;
		if ( _objects.Length == 1 || !EditorPreferences.CenterHammerGizmos )
			return _objects[0].IsValid() ? _objects[0].WorldPosition : default;

		var sum = Vector3.Zero;
		int count = 0;
		foreach ( var go in _objects )
		{
			if ( !go.IsValid() ) continue;
			sum += go.WorldPosition;
			count++;
		}
		return count == 0 ? default : sum / count;
	}

	public override BBox CalculateSelectionBounds()
	{
		return BBox.FromBoxes( _objects
			.Where( x => x.IsValid() )
			.Select( x => x.GetBounds() ) );
	}

	public override void OnSelectionChanged()
	{
		// Undo restores the selection, reselecting the same objects. That isn't a change,
		// so the pivot stays where it is. Ids are used because a restore rebuilds the objects.
		var previous = _objects.Select( x => x?.Id ).ToHashSet();

		RebuildSelectionCache();

		if ( !previous.SetEquals( _objects.Select( x => x?.Id ) ) )
			Pivot.Reset();
	}

	/// <summary>
	/// Duplicating swaps the selection for copies sat in the same place. That isn't a selection
	/// change as far as the pivot is concerned, so refresh the cache without resetting it.
	/// </summary>
	void DuplicateSelectionKeepingPivot()
	{
		DuplicateSelection();
		RebuildSelectionCache();
	}

	bool _overlay;

	void SetSelectionOverlay( bool show )
	{
		if ( show == _overlay ) return;
		_overlay = show;
		foreach ( var mesh in _meshes )
		{
			if ( !mesh.IsValid() ) continue;
			if ( show ) mesh.EditorRenderFlags |= MeshComponent.MeshRenderFlags.Selection;
			else mesh.EditorRenderFlags &= ~MeshComponent.MeshRenderFlags.Selection;
		}
	}

	void RebuildSelectionCache()
	{
		SetSelectionOverlay( false );
		_objects = Selection.OfType<GameObject>().ToArray();
		_meshes = Selection.OfType<GameObject>()
			.Select( x => x.GetComponent<MeshComponent>() )
			.Where( x => x.IsValid() )
			.ToArray();
	}

	public void SelectSimilar()
	{
		var meshTopologies = _meshes
			.Where( x => x.IsValid() && x.Mesh is not null )
			.Select( GetTopology )
			.ToHashSet();

		var models = _objects
			.Select( x => x.GetComponent<ModelRenderer>() )
			.Where( x => x.IsValid() && x.Model.IsValid() )
			.Select( x => x.Model )
			.ToHashSet();

		if ( meshTopologies.Count == 0 && models.Count == 0 )
			return;

		using var scope = SceneEditorSession.Scope();
		using var undoScope = SceneEditorSession.Active
			.UndoScope( "Select Similar Objects" )
			.Push();

		var root = Manager.CurrentSession.EditingInstance ?? Scene;
		foreach ( var go in root.GetAllObjects( true ) )
		{
			if ( go == root || go.Tags.Has( "hidden" ) )
				continue;

			bool matchingMesh = go.GetComponent<MeshComponent>() is { } meshComponent
				&& meshComponent.IsValid()
				&& meshComponent.Mesh is not null
				&& meshTopologies.Contains( GetTopology( meshComponent ) );

			bool matchingModel = go.GetComponent<ModelRenderer>() is { } modelRenderer
				&& modelRenderer.IsValid()
				&& modelRenderer.Model.IsValid()
				&& models.Contains( modelRenderer.Model );

			if ( matchingMesh || matchingModel )
				Selection.Add( go );
		}
	}

	private static MeshTopology GetTopology( MeshComponent component )
	{
		var mesh = component.Mesh;

		return new MeshTopology(
			mesh.VertexHandles.Count(),
			mesh.HalfEdgeHandles.Count() / 2,
			mesh.FaceHandles.Count()
		);
	}

	GameObject InstanceOrObject( GameObject go )
	{
		var result = go;
		var root = Manager.CurrentSession.EditingInstance;
		for ( var parent = go.Parent; parent.IsValid() && parent != Scene && parent != root; parent = parent.Parent )
			if ( Manager.CurrentSession.IsInstance( parent ) ) result = parent;

		return result;
	}

	void UpdateHovered()
	{
		if ( IsBoxSelecting ) return;

		if ( !IsAllowedToSelect ) return;

		var tr = MeshTrace.Run();

		if ( !tr.Hit ) return;
		if ( tr.Component is not MeshComponent component ) return;
		if ( Manager.CurrentSession.EditingInstance is { } root && tr.GameObject.Parent?.IsAncestor( root ) != true ) return;

		var target = InstanceOrObject( tr.GameObject );
		using ( Gizmo.ObjectScope( target, tr.GameObject.WorldTransform ) )
		{
			Gizmo.Hitbox.DepthBias = 1;
			Gizmo.Hitbox.TrySetHovered( tr.Distance );

			if ( !Gizmo.IsHovered ) return;

			if ( component.IsValid() && component.Model.IsValid() && !Selection.Contains( target ) )
			{
				Gizmo.Draw.Color = Gizmo.Colors.Active.WithAlpha( MathF.Sin( RealTime.Now * 20.0f ).Remap( -1, 1, 0.3f, 0.8f ) );
				Gizmo.Draw.LineBBox( component.Model.Bounds );
			}
		}
	}

	protected override void OnBoxSelect( Frustum frustum, Rect screenRect, bool isFinal )
	{
		SelectObjectsInBox( frustum, isFinal );
	}

	public override void SelectAll()
	{
		if ( Manager.CurrentSession.EditingInstance is not { } root )
		{
			base.SelectAll();
			return;
		}

		using var undo = Manager.CurrentSession.UndoScope( "Select All" ).Push();
		Selection.Clear();
		foreach ( var child in root.Children )
			if ( child.Active && !child.Tags.Has( "hidden" ) ) Selection.Add( child );
	}

	public override bool HasBoxSelectionMode() => true;

	public override void AlignDown( bool useLocalDown )
	{
		if ( useLocalDown )
			SceneEditorMenus.AlignToGroundLocal();
		else
			SceneEditorMenus.AlignToGround();
	}

	public override void AlignToClosestNormal()
	{
		SceneEditorMenus.AlignToClosestNormal();
	}
}
