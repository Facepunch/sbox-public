using Sandbox.Helpers;

namespace Editor.MeshEditor;

[Alias( "tools.clip-tool" )]
public partial class ClipTool : EditorTool
{
	Plane? _hitPlane;
	Plane? _plane;
	Vector3 _point1;
	Vector3 _point2;
	int _quarterTurns;
	bool _faceSelection;
	bool _applying;

	readonly List<MeshEdge> _newEdges = [];

	sealed class Target( PolygonMesh mesh, HashSet<HalfEdgeMesh.FaceHandle> faces = null )
	{
		public PolygonMesh Mesh { get; } = mesh;
		public HashSet<HalfEdgeMesh.FaceHandle> Faces { get; } = faces;
		public PolygonMesh Preview { get; set; }
	}

	readonly Dictionary<MeshComponent, Target> _targets = [];
	UndoSystem _undo;

	public bool CapNewSurfaces
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;

			EditorCookie.Set( "ClipTool.CapNewSurfaces", value );

			ApplyClipPreview();
		}
	}

	public enum ClipKeepMode
	{
		Front, Back, Both
	}

	public ClipKeepMode KeepMode
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;

			EditorCookie.Set( "ClipTool.KeepMode", value );

			ApplyClipPreview();
		}
	}

	void Reset()
	{
		RestorePreviews();
		_plane = default;
		_hitPlane = default;
		_point1 = default;
		_point2 = default;
		_quarterTurns = 0;

		_newEdges.Clear();
	}

	void CacheSelectedMeshes()
	{
		Reset();
		_targets.Clear();

		_faceSelection = false;

		foreach ( var go in Selection.OfType<GameObject>() )
		{
			var mc = go.GetComponent<MeshComponent>();
			if ( mc.IsValid() && mc.Mesh is not null ) _targets[mc] = new Target( mc.Mesh );
		}

		if ( _targets.Count == 0 )
		{
			_faceSelection = true;

			foreach ( var group in Selection.OfType<MeshFace>().Where( f => f.IsValid ).GroupBy( f => f.Component ) )
			{
				var selectedFaces = new HashSet<HalfEdgeMesh.FaceHandle>( group.Select( f => f.Handle ) );
				var targetFaces = selectedFaces.Count == group.Key.Mesh.FaceHandles.Count() ? null : selectedFaces;
				_targets[group.Key] = new Target( group.Key.Mesh, targetFaces );
			}
		}
	}

	public override void OnEnabled()
	{
		KeepMode = EditorCookie.Get( "ClipTool.KeepMode", ClipKeepMode.Front );
		CapNewSurfaces = EditorCookie.Get( "ClipTool.CapNewSurfaces", false );

		_undo = Manager.CurrentSession.UndoSystem;
		_undo.OnUndo += OnUndoRedo;
		_undo.OnRedo += OnUndoRedo;
		CacheSelectedMeshes();
	}

	// Undo can replace the mesh without changing the selection.
	void OnUndoRedo( UndoSystem.Entry _ ) => CacheSelectedMeshes();

	public override void OnSelectionChanged()
	{
		if ( _applying ) return;

		CacheSelectedMeshes();
	}

	public override void OnDisabled()
	{
		if ( _undo is null ) return;

		_undo.OnUndo -= OnUndoRedo;
		_undo.OnRedo -= OnUndoRedo;
		_undo = null;

		Reset();
		_targets.Clear();
	}

	Vector3 SnapToPlaneGrid( Vector3 point, Vector3 planeNormal )
	{
		if ( Manager.CurrentTool is MeshTool { VertexSnappingEnabled: true } )
		{
			var vertex = MeshTrace.GetClosestVertex( 8 );
			if ( vertex.IsValid() ) return new Plane( point, planeNormal ).SnapToPlane( vertex.PositionWorld );
		}

		var frame = WorkPlane.Current;
		point = frame.PointToLocal( point );
		planeNormal = frame.NormalToLocal( planeNormal );
		var plane = new Plane( point, planeNormal );
		plane.Distance = MathF.Floor( plane.Distance / 0.01f + 0.5f ) * 0.01f;

		var spacing = Gizmo.Settings.GridSpacing;
		if ( Gizmo.Settings.SnapToGrid == Gizmo.IsCtrlPressed || spacing == 0.0f )
			return frame.PointToWorld( plane.SnapToPlane( point ) );

		var min = new Vector3(
			MathF.Floor( point.x / spacing ) * spacing,
			MathF.Floor( point.y / spacing ) * spacing,
			MathF.Floor( point.z / spacing ) * spacing );
		var max = new Vector3(
			MathF.Ceiling( point.x / spacing ) * spacing,
			MathF.Ceiling( point.y / spacing ) * spacing,
			MathF.Ceiling( point.z / spacing ) * spacing );

		var best = point;
		var bestDistance = float.MaxValue;
		for ( var axis = 0; axis < 3; axis++ )
		{
			var firstAxis = axis == 0 ? 1 : 0;
			var secondAxis = axis == 2 ? 1 : 2;

			for ( var corner = 0; corner < 4; corner++ )
			{
				var start = min;
				start[firstAxis] = (corner & 2) == 0 ? min[firstAxis] : max[firstAxis];
				start[secondAxis] = (corner & 1) == 0 ? min[secondAxis] : max[secondAxis];
				start[axis] -= 1;

				var length = max[axis] - min[axis] + 2;
				var denominator = plane.Normal[axis] * length;
				if ( denominator == 0.0f )
					continue;

				var fraction = -plane.GetDistance( start ) / denominator;
				if ( fraction < 0.0f || fraction > 1.0f )
					continue;

				var hit = start;
				hit[axis] += length * fraction;

				var distance = point.Distance( hit );
				if ( distance >= bestDistance )
					continue;

				best = hit;
				bestDistance = distance;
			}
		}

		return frame.PointToWorld( best );
	}

	Vector3 _dragStartP1;
	Vector3 _dragStartP2;

	public override void OnUpdate()
	{
		UpdatePoints();

		foreach ( var (component, data) in _targets )
			DrawMesh( component, data.Mesh );

		DrawNewEdges();

		if ( !_hitPlane.HasValue )
			return;

		var normal = _hitPlane.Value.Normal;

		Gizmo.Draw.IgnoreDepth = true;
		Gizmo.Draw.Color = Color.White;

		using ( Gizmo.Scope( "clip_p1", _point1 ) )
		{
			Gizmo.Hitbox.Sprite( 0, 12, false );

			if ( Gizmo.WasLeftMousePressed && Gizmo.IsHovered )
				_dragStartP1 = _point1;

			if ( Gizmo.Pressed.This )
			{
				var drag = Gizmo.GetMouseDrag( 0, normal );
				_point1 = SnapToPlaneGrid( _dragStartP1 - drag, normal );
				UpdateClipPlane();
			}

			Gizmo.Draw.Sprite( 0, Gizmo.IsHovered ? 12 : 10, null, false );
		}

		using ( Gizmo.Scope( "clip_p2", _point2 ) )
		{
			Gizmo.Hitbox.Sprite( 0, 12, false );

			if ( Gizmo.WasLeftMousePressed && Gizmo.IsHovered )
				_dragStartP2 = _point2;

			if ( Gizmo.Pressed.This )
			{
				var drag = Gizmo.GetMouseDrag( 0, normal );
				_point2 = SnapToPlaneGrid( _dragStartP2 - drag, normal );
				UpdateClipPlane();
			}

			Gizmo.Draw.Sprite( 0, Gizmo.IsHovered ? 12 : 10, null, false );
		}

		using ( Gizmo.Scope( "clip_line" ) )
		{
			using var _ = Gizmo.Hitbox.LineScope();

			if ( Gizmo.WasLeftMousePressed && Gizmo.IsHovered )
			{
				_dragStartP1 = _point1;
				_dragStartP2 = _point2;
			}

			if ( Gizmo.Pressed.This )
			{
				var drag = Gizmo.GetMouseDrag( _dragStartP1, normal );

				_point1 = SnapToPlaneGrid( _dragStartP1 - drag, normal );
				_point2 = _dragStartP2 + (_point1 - _dragStartP1);

				UpdateClipPlane();
			}

			Gizmo.Draw.LineThickness = Gizmo.IsHovered ? 5 : 4;
			Gizmo.Draw.Line( _point1, _point2 );
		}
	}

	void RotatePlane( int turns )
	{
		if ( !CanApply ) return;

		_quarterTurns = (_quarterTurns + turns + 4) % 4;
		UpdateClipPlane();
	}

	void UpdateClipPlane()
	{
		if ( !_hitPlane.HasValue )
			return;

		var up = _hitPlane.Value.Normal;
		var right = _point2 - _point1;

		if ( right.LengthSquared.AlmostEqual( 0.0f ) )
		{
			RestorePreviews();
			_plane = null;
			_newEdges.Clear();
			return;
		}

		// Rotate about the drawn line, keeping its handles on the original surface.
		var forward = up.Cross( right ).Normal;
		var normal = _quarterTurns switch
		{
			1 => up,
			2 => -forward,
			3 => -up,
			_ => forward
		};

		_plane = new Plane( _point1, normal );

		ApplyClipPreview();
	}

	SceneTraceResult TracePlane()
	{
		static Vector3 SnapNormalToAxis( Vector3 n )
		{
			var abs = n.Abs();

			if ( abs.x >= abs.y && abs.x >= abs.z ) return new Vector3( MathF.Sign( n.x ), 0, 0 );
			if ( abs.y >= abs.z ) return new Vector3( 0, MathF.Sign( n.y ), 0 );

			return new Vector3( 0, 0, MathF.Sign( n.z ) );
		}

		static SceneTraceResult PlaneTrace( Plane plane )
		{
			SceneTraceResult tr = default;

			if ( plane.TryTrace( Gizmo.CurrentRay, out var hit, true ) )
			{
				tr.Hit = true;
				tr.Normal = plane.Normal;
				tr.HitPosition = hit;
			}

			return tr;
		}

		if ( Gizmo.IsLeftMouseDown && !Gizmo.WasLeftMousePressed && _hitPlane is { } locked )
			return PlaneTrace( locked );

		if ( WorkPlane.IsActive )
			return PlaneTrace( new Plane( WorkPlane.Current.Position,
				Gizmo.Camera.Ortho ? -Gizmo.Camera.Rotation.Forward : WorkPlane.Current.Rotation.Up ) );

		if ( Gizmo.Camera.Ortho )
			return PlaneTrace( new Plane( SnapNormalToAxis( -Gizmo.Camera.Rotation.Forward ), 0 ) );

		var tr = MeshTrace.Run();
		if ( tr.Hit )
		{
			return tr;
		}

		tr = PlaneTrace( _hitPlane ?? new Plane( Vector3.Up, 0 ) );
		if ( tr.Hit ) return tr;

		var normal = SnapNormalToAxis( -Gizmo.Camera.Rotation.Forward );
		return PlaneTrace( new Plane( Gizmo.CurrentRay.Project( 512f ), normal ) );
	}

	void UpdatePoints()
	{
		if ( !Gizmo.HasMouseFocus || Gizmo.HasHovered || Gizmo.Pressed.Any ) return;

		// The mouse button is global. Only follow a drag that started in this viewport.
		var pressed = Gizmo.WasLeftMousePressed || Gizmo.IsLeftMouseDown;
		if ( pressed && Gizmo.Pressed.Ray == default ) return;

		var cursor = pressed ? Gizmo.Pressed.CursorPosition : Gizmo.CursorPosition;
		if ( !Manager.CurrentViewport.Renderer.LocalRect.IsInside( cursor ) ) return;

		var tr = TracePlane();
		if ( !tr.Hit ) return;

		var point = SnapToPlaneGrid( tr.HitPosition, tr.Normal );

		Gizmo.Draw.IgnoreDepth = true;
		Gizmo.Draw.Color = Color.White;
		Gizmo.Draw.Sprite( point, 10, null, false );

		if ( Gizmo.WasLeftMousePressed )
		{
			Reset();
			_hitPlane = new Plane( point, tr.Normal );
			_point1 = point;
			_point2 = point;
		}
		else if ( Gizmo.IsLeftMouseDown && _hitPlane.HasValue && !point.AlmostEqual( _point2 ) )
		{
			_point2 = point;
			UpdateClipPlane();
		}
	}

	bool CanApply => _plane.HasValue && _targets.Count > 0;

	void Apply()
	{
		Apply( true );
	}

	void Apply( bool closeTool = true )
	{
		if ( !CanApply ) return;

		_applying = true;
		try
		{
			CommitClip( closeTool );
		}
		finally
		{
			_applying = false;
			Reset();
		}

		if ( closeTool )
		{
			EditorToolManager.SetSubTool( _faceSelection ? nameof( FaceTool ) : nameof( ObjectSelection ) );
		}
		else if ( _faceSelection )
		{
			CacheSelectedMeshes();
		}
	}

	void CommitClip( bool closeTool )
	{
		var components = _targets.Keys.Where( x => x.IsValid() ).ToArray();

		_newEdges.Clear();

		using var scope = SceneEditorSession.Scope();

		RestorePreviews();

		using ( SceneEditorSession.Active.UndoScope( "Clip" )
			.WithComponentChanges( components )
			.WithGameObjectCreations()
			.Push() )
		{
			if ( closeTool || _faceSelection )
				Selection.Clear();

			foreach ( var component in components )
			{
				var data = _targets[component];

				if ( _faceSelection == false && KeepMode == ClipKeepMode.Both )
				{
					var newMesh = ApplyClipBoth( component, data.Faces );
					if ( closeTool )
						Selection.Add( newMesh.GameObject );
				}
				else
				{
					ApplyClip( component, _plane.Value, KeepMode, data.Faces );
				}

				if ( closeTool && _faceSelection == false )
				{
					Selection.Add( component.GameObject );
				}
			}

			if ( _faceSelection )
			{
				SelectionTool.ClearPreviousSelections<MeshEdge>();
				foreach ( var (component, data) in _targets )
				{
					if ( !component.IsValid() || data.Faces is not null ) continue;
					foreach ( var face in component.Mesh.FaceHandles )
						Selection.Add( new MeshFace( component, face ) );
				}

				foreach ( var edge in _newEdges )
				{
					if ( !edge.IsValid() ) continue;
					SelectionTool.AddToPreviousSelections( edge );

					if ( _targets[edge.Component].Faces is null ) continue;
					edge.Component.Mesh.GetFacesConnectedToEdge( edge.Handle, out var faceA, out var faceB );
					if ( faceA.IsValid ) Selection.Add( new MeshFace( edge.Component, faceA ) );
					if ( faceB.IsValid ) Selection.Add( new MeshFace( edge.Component, faceB ) );
				}
			}
		}
	}

	void RestorePreviews()
	{
		foreach ( var (component, data) in _targets )
		{
			// Only replace our own preview. Undo may already have restored a different mesh.
			if ( data.Preview is not null && component.IsValid() && component.Mesh == data.Preview )
				component.Mesh = data.Mesh;

			data.Preview = null;
		}
	}

	void Cancel()
	{
		var hadLine = _plane.HasValue;
		Reset();

		if ( !hadLine )
		{
			EditorToolManager.SetSubTool( _faceSelection ? nameof( FaceTool ) : nameof( ObjectSelection ) );
		}
	}

	MeshComponent ApplyClipBoth( MeshComponent mesh, HashSet<HalfEdgeMesh.FaceHandle> faces )
	{
		var newMesh = new PolygonMesh();
		newMesh.Transform = mesh.Mesh.Transform;
		newMesh.MergeMesh( mesh.Mesh, Transform.Zero, out _, out _, out var newFaces );

		var go = new GameObject( true, mesh.GameObject.Name );
		go.MakeNameUnique();
		go.WorldTransform = mesh.WorldTransform;
		go.IsStatic = mesh.GameObject.IsStatic;

		var mc = go.Components.Create<MeshComponent>( false );
		mc.Mesh = newMesh;

		HashSet<HalfEdgeMesh.FaceHandle> remappedFaces = null;

		if ( faces is not null )
		{
			remappedFaces = [.. faces.Where( newFaces.ContainsKey ).Select( f => newFaces[f] )];
		}

		var plane = _plane.Value;

		ApplyClip( mesh, plane, ClipKeepMode.Front, faces );
		ApplyClip( mc, plane, ClipKeepMode.Back, remappedFaces );

		mc.Enabled = true;

		return mc;
	}

	void ApplyClipPreview()
	{
		if ( !_plane.HasValue ) return;

		_newEdges.Clear();

		foreach ( var (component, data) in _targets )
		{
			if ( !component.IsValid() ) continue;

			var mesh = new PolygonMesh();
			mesh.Transform = data.Mesh.Transform;
			mesh.MergeMesh( data.Mesh, Transform.Zero, out _, out _, out var newFaces );
			data.Preview = mesh;
			component.Mesh = mesh;

			HashSet<HalfEdgeMesh.FaceHandle> faces = null;

			if ( data.Faces is not null )
			{
				faces = [.. data.Faces.Where( newFaces.ContainsKey ).Select( f => newFaces[f] )];
			}

			ApplyClip( component, _plane.Value, KeepMode, faces );
		}
	}

	void ApplyClip( MeshComponent mesh, Plane plane, ClipKeepMode keepMode, HashSet<HalfEdgeMesh.FaceHandle> faces )
	{
		if ( keepMode == ClipKeepMode.Front )
			plane = new Plane( -plane.Normal, -plane.Distance );

		var transform = mesh.WorldTransform;
		// Include scale so the cut stays on the drawn line even on a non-uniformly scaled mesh.
		var normal = (transform.NormalToLocal( plane.Normal ) * transform.Scale).Normal;
		plane = new Plane( transform.PointToLocal( plane.Position ), normal );

		var faceSet = faces ?? mesh.Mesh.FaceHandles;
		var newEdges = new List<HalfEdgeMesh.HalfEdgeHandle>();

		mesh.Mesh.ClipFacesByPlaneAndCap( [.. faceSet], plane, keepMode != ClipKeepMode.Both, CapNewSurfaces, newEdges );
		mesh.Mesh.ComputeFaceTextureCoordinatesFromParameters();
		mesh.RebuildMesh();

		foreach ( var edge in newEdges )
			_newEdges.Add( new MeshEdge( mesh, edge ) );
	}

	void DrawNewEdges()
	{
		if ( _newEdges.Count == 0 ) return;

		Gizmo.Draw.IgnoreDepth = true;
		Gizmo.Draw.Color = Color.Orange;
		Gizmo.Draw.LineThickness = 2;

		foreach ( var edge in _newEdges )
		{
			edge.Component.Mesh.GetEdgeVertexPositions( edge.Handle, edge.Component.WorldTransform, out var start, out var end );
			Gizmo.Draw.Line( start, end );
		}
	}

	static void DrawMesh( MeshComponent component, PolygonMesh mesh )
	{
		if ( !component.IsValid() ) return;

		using ( Gizmo.ObjectScope( component.GameObject, component.WorldTransform ) )
		using ( Gizmo.Scope( "Edges" ) )
		{
			var edgeColor = new Color( 0.3137f, 0.7843f, 1f, 1f );

			Gizmo.Draw.LineThickness = 1;
			Gizmo.Draw.IgnoreDepth = true;
			Gizmo.Draw.Color = edgeColor.Darken( 0.3f ).WithAlpha( 0.2f );
			Gizmo.Draw.Lines( mesh.GetVisibleEdges() );

			Gizmo.Draw.Color = edgeColor;
			Gizmo.Draw.IgnoreDepth = false;
			Gizmo.Draw.LineThickness = 2;
			Gizmo.Draw.Lines( mesh.GetVisibleEdges() );
		}
	}

	void CycleMode()
	{
		// Shift+X also activates this tool. Only cycle the sides of an actual cut.
		if ( !_plane.HasValue ) return;

		KeepMode = KeepMode switch
		{
			ClipKeepMode.Front => ClipKeepMode.Back,
			ClipKeepMode.Back => ClipKeepMode.Both,
			_ => ClipKeepMode.Front
		};
	}
}
