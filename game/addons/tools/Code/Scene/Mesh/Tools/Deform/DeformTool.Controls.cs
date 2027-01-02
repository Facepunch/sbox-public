namespace Editor.MeshEditor;

partial class DeformTool
{
	readonly record struct Edit( MeshDeformer Layer, Direction Direction, int[] Points, LatticeDeformer ResizeSource );
	Edit? _drag;
	Vector3? _dragOrigin;
	bool _selectOnClick;
	Vector3 _moveStart;
	Vector3 _movement;
	Edit State => new( _layer with { }, LengthAxis, _points, _resizeSource );

	void Record( string name, Edit before )
	{
		var after = State;
		if ( before == after ) return;
		_undo.Push( name, () => Restore( before ), () => Restore( after ) );
	}

	void Restore( Edit edit )
	{
		// Keep the working instance bound to the sidebar. Arrays are replaced on edit.
		_direction = edit.Direction;
		foreach ( var property in LayerType.Properties )
		{
			if ( property.IsSetMethodPublic && !property.IsStatic )
				property.SetValue( _layer, property.GetValue( edit.Layer ) );
		}
		_resizeSource = edit.ResizeSource;
		_points = edit.Points;
		UpdatePreview();
	}

	LatticeDeformer Cage => (LatticeDeformer)_layer;
	PathDeformer Path => (PathDeformer)_layer;

	Vector3 Grid( int index ) => (LatticeDeformer.GridPoint( Divisions, index ) - 0.5f) * _layer.Size;
	Vector3 Position( int index ) => _layer is PathDeformer ? Path.Points[index].Position : Grid( index ) + Cage.Offsets[index];

	// A point is a single index. A cage edge selects both endpoints, keeping the original pivot.
	bool SelectPoints( int a, int b, bool add, bool remove )
	{
		var selected = _points.Contains( a ) && _points.Contains( b );
		if ( remove && (!add || selected) )
		{
			_points = _points.Where( i => i != a && i != b ).ToArray();
			return false;
		}

		if ( !selected )
		{
			int[] picked = a == b ? [a] : [a, b];
			_points = add ? _points.Union( picked ).ToArray() : picked;
		}

		return true;
	}

	public override bool HasBoxSelectionMode() => _layer is LatticeDeformer or PathDeformer;
	public override bool HasLassoSelectionMode() => HasBoxSelectionMode() && !Gizmo.Pressed.Any;
	internal override bool WantsLasso => base.WantsLasso || EditorShortcuts.IsDown( "mesh.lasso-select" );

	protected override void OnBoxSelect( Frustum frustum, Rect screenRect, bool isFinal )
	{
		if ( isFinal ) SelectRegion( screenRect, null );
	}

	protected override void OnLassoSelect( List<Vector2> lassoPoints, bool isFinal )
	{
		if ( isFinal && lassoPoints.Count >= 3 ) SelectRegion( default, lassoPoints );
	}

	void SelectRegion( Rect rect, List<Vector2> lasso )
	{
		var camera = Gizmo.Camera;
		var add = Gizmo.IsShiftPressed;
		var remove = Gizmo.IsCtrlPressed;
		var count = _layer is LatticeDeformer ? Cage.Offsets.Length : Path.Points.Length;
		HashSet<int> selected = add || remove ? [.. _points] : [];
		for ( int i = 0; i < count; i++ )
		{
			var world = World( Position( i ) );
			if ( Vector3.Dot( world - camera.Position, camera.Rotation.Forward ) <= 0 ) continue;
			var point = camera.ToScreen( world );
			if ( lasso == null ? !rect.IsInside( point ) : !IsPointInLasso( point, lasso ) ) continue;

			if ( remove && (selected.Remove( i ) || !add) ) continue;
			selected.Add( i );
		}
		_points = selected.ToArray();
	}

	void MovePoint( int index, Vector3 position )
	{
		if ( position == Position( index ) ) return;
		if ( _layer is PathDeformer )
		{
			var before = (_drag?.Layer as PathDeformer)?.Points;
			var points = before ?? Path.Points;
			var offset = position - points[index].Position;
			Path.Points = EditPoints( Path.Points, before );
			foreach ( var i in _points )
				Path.Points[i] = points[i] with { Position = points[i].Position + offset };
			return;
		}

		_resizeSource = null;
		var offsets = (_drag?.Layer as LatticeDeformer)?.Offsets;
		var start = offsets ?? Cage.Offsets;
		var delta = position - (Grid( index ) + start[index]);
		Cage.Offsets = EditPoints( Cage.Offsets, offsets );
		foreach ( var point in _points )
			Cage.Offsets[point] = start[point] + delta;
	}

	void SetPoint( Spline.Point point )
	{
		Path.Points = EditPoints( Path.Points, (_drag?.Layer as PathDeformer)?.Points );
		Path.Points[Point] = point;
	}

	// Detach from the undo snapshot once per drag. Sidebar edits own their own snapshots.
	T[] EditPoints<T>( T[] points, T[] before )
	{
		_last = null;
		return before == null || points == before ? (T[])points.Clone() : points;
	}

	void ImportLine()
	{
		var menu = new Menu();
		foreach ( var line in Scene.GetAllComponents<LineRenderer>() )
		{
			// Both line modes feed world positions directly to SceneLineObject.
			var positions = line.UseVectorPoints ? line.VectorPoints :
				line.Points?.Where( go => go.IsValid() && go.Active ).Select( go => go.WorldPosition ).ToList();
			if ( positions is not { Count: >= 2 } ) continue;
			menu.AddOption( line.GameObject.Name, "timeline", () =>
			{
				var before = State;
				var points = positions.Select( p => new Spline.Point { Position = Local( p ) } ).ToArray();
				var loop = points.Length > 3 && points[0].Position.AlmostEqual( points[^1].Position );
				Path.Points = loop ? points[..^1] : points;
				Path.Loop = loop;
				_points = [0];
				Record( "Import Line", before );
			} );
		}
		menu.OpenAtCursor();
	}

	void InsertPoint()
	{
		if ( _points.Length != 1 ) return;
		var before = State;
		var points = Path.Points.ToList();
		var p = points[Point];
		var next = Point + 1;
		var position = next == points.Count && !Path.Loop
			? p.Position * 2 - points[Point - 1].Position
			: (p.Position + points[next % points.Count].Position) * 0.5f;
		points.Insert( next, p with { Position = position } );
		Path.Points = points.ToArray();
		_points = [next];
		Record( "Insert Path Point", before );
	}

	bool CanDeletePoint => _points.Length == 1 && Path.Points.Length > (Path.Loop ? 3 : 2);

	void DeletePoint()
	{
		if ( !CanDeletePoint ) return;
		var before = State;
		var points = Path.Points.ToList();
		points.RemoveAt( Point );
		_points = [Math.Min( Point, points.Count - 1 )];
		Path.Points = points.ToArray();
		Record( "Delete Path Point", before );
	}

	void ResetPoints()
	{
		var before = State;
		if ( _layer is PathDeformer )
		{
			Path.Reset();
			_points = [1];
		}
		else
		{
			_resizeSource = null;
			Cage.Offsets = new Vector3[Cage.Offsets.Length];
		}
		Record( "Reset Control Points", before );
	}

	Vector3 Local( Vector3 p ) => _layer.MeshToVolume.PointToWorld( _targets[0].Transform.PointToLocal( p ) );
	Vector3 World( Vector3 p ) => _targets[0].Transform.PointToWorld( _layer.MeshToVolume.PointToLocal( p ) );

	readonly List<(int A, int B)> _edges = [];
	Vector3Int _edgeDivisions;

	void UpdateEdges()
	{
		if ( _edgeDivisions == Divisions ) return;
		_edgeDivisions = Divisions;
		_edges.Clear();
		var row = Divisions.x + 1;
		var plane = row * (Divisions.y + 1);
		for ( int i = 0; i < Cage.Offsets.Length; i++ )
		{
			if ( i % row != 0 ) _edges.Add( (i - 1, i) );
			if ( i % plane >= row ) _edges.Add( (i - row, i) );
			if ( i >= plane ) _edges.Add( (i - plane, i) );
		}
	}

	void DrawControls()
	{
		using var scope = Gizmo.Scope( "Deformer" );
		Gizmo.Draw.IgnoreDepth = true;
		Gizmo.Draw.Color = Color.Cyan;
		Gizmo.Draw.LineThickness = 2;
		if ( _layer is not (PathDeformer or LatticeDeformer) )
		{
			if ( _prepared == null ) return;
			var p = Vector3.Backward * _layer.Size.x * 0.5f;
			var previous = World( _prepared.Map( p ) );
			for ( int i = 1; i <= 48; i++ )
			{
				var next = World( _prepared.Map( p.WithX( p.x + _layer.Size.x * i / 48 ) ) );
				Gizmo.Draw.Line( previous, next );
				previous = next;
			}

			if ( _layer is BendDeformer bend )
			{
				var pivot = Vector3.Forward * ((bend.Pivot - 0.5f) * bend.Size.x);
				var axis = bend.Axis == BendDeformer.BendAxis.Y ? Vector3.Left : Vector3.Up;
				var extent = axis * bend.Size * 0.5f;
				Gizmo.Draw.Color = Color.Yellow;
				Gizmo.Draw.Line( World( pivot - extent ), World( pivot + extent ) );
				Gizmo.Draw.Sprite( World( pivot ), 10, null, false );
			}
			return;
		}

		if ( _prepared is PathDeformer path )
		{
			for ( int i = 1; i < path.Frames.Length; i++ )
				Gizmo.Draw.Line( World( path.Frames[i - 1].Position ), World( path.Frames[i].Position ) );
		}

		var lattice = _layer is LatticeDeformer;
		var count = lattice ? Cage.Offsets.Length : Path.Points.Length;
		if ( lattice ) UpdateEdges();

		// Resolve the press against the last frame before drawing the moved cage and its hitboxes.
		if ( PressedIndex( "Points", count ) is { } point )
			DragHandle( point, point );
		else if ( lattice && PressedIndex( "Edges", _edges.Count ) is { } edge )
			DragHandle( _edges[edge].A, _edges[edge].B );
		else if ( Gizmo.WasLeftMousePressed && Gizmo.HasMouseFocus && !Gizmo.Pressed.Any &&
			!Gizmo.IsShiftPressed && !Gizmo.IsCtrlPressed )
			_points = [];

		if ( !Gizmo.IsLeftMouseDown ) _dragOrigin = null;
		if ( _points.Length > 0 ) DrawMoveHandle();
		if ( lattice ) DrawCage();
		else DrawPathPoints();

		if ( _drag is { } drag && !Gizmo.IsLeftMouseDown )
		{
			Record( _points.Length > 1 ? "Move Control Points" : "Move Control Point", drag );
			_drag = null;
			_movement = default;
		}
	}

	static int? PressedIndex( string name, int count )
	{
		using var scope = Gizmo.Scope( name );
		if ( !Gizmo.Pressed.IsChild ) return null;
		for ( int i = 0; i < count; i++ )
		{
			using var handle = Gizmo.Scope();
			if ( Gizmo.Pressed.This ) return i;
		}
		return null;
	}

	void DragHandle( int a, int b )
	{
		if ( Gizmo.WasLeftMousePressed )
		{
			// A plain click isolates a selected handle, but dragging it moves the whole selection.
			_selectOnClick = !Gizmo.IsShiftPressed && !Gizmo.IsCtrlPressed && _points.Length > (a == b ? 1 : 2);
			if ( !SelectPoints( a, b, Gizmo.IsShiftPressed, Gizmo.IsCtrlPressed ) ) return;
			_dragOrigin = World( Position( a ) );
		}

		if ( _dragOrigin is not { } start ) return;
		var offset = Gizmo.GetMouseDrag( start, Gizmo.Camera.Rotation.Forward );
		if ( offset.IsNearlyZero() && !_drag.HasValue )
		{
			if ( _selectOnClick && Gizmo.WasLeftMouseReleased ) _points = a == b ? [a] : [a, b];
			return;
		}
		_drag ??= State;
		MovePoint( a, Local( Gizmo.Snap( start - offset, -offset ) ) );
	}

	void DrawMoveHandle()
	{
		var target = _targets[0];
		var rotation = target.Transform.Rotation * _layer.MeshToVolume.Rotation.Inverse;
		var position = World( PointPosition );
		using var handleScope = Gizmo.Scope( "Selected", position );
		if ( !_dragOrigin.HasValue && Gizmo.Control.UpdatePosition( "Move", Vector3.Zero, out var delta, rotation ) )
		{
			if ( !_drag.HasValue )
			{
				_drag = State;
				_moveStart = position;
			}
			_movement += delta;
			var moved = Gizmo.Snap( _moveStart, _movement, rotation );
			if ( !position.AlmostEqual( moved ) ) MovePoint( Point, Local( moved ) );
		}

		Gizmo.Transform = new Transform( World( PointPosition ) );
		Gizmo.Draw.Position( "Move", rotation );
	}

	void DrawPathPoints()
	{
		using var points = Gizmo.Scope( "Points" );
		for ( int i = 0; i < Path.Points.Length; i++ )
		{
			using var handle = Gizmo.Scope();
			if ( _points.Length > 0 && i == Point && !_dragOrigin.HasValue ) continue;
			var p = World( Position( i ) );
			Gizmo.Hitbox.Sprite( p, 12, false );
			var selected = _points.Contains( i );
			Gizmo.Draw.Color = Gizmo.IsHovered ? Color.Green : selected ? Color.Yellow : Color.White;
			Gizmo.Draw.Sprite( p, Gizmo.IsHovered || selected ? 12 : 8, null, false );
		}
	}

	void DrawCage()
	{
		Span<Vector3> positions = stackalloc Vector3[Cage.Offsets.Length];
		Span<bool> selected = stackalloc bool[positions.Length];
		selected.Clear();
		for ( int i = 0; i < positions.Length; i++ )
			positions[i] = World( Position( i ) );

		if ( _points.Length > 0 )
		{
			var bounds = BBox.FromPositionAndSize( positions[Point] );
			foreach ( var point in _points )
			{
				selected[point] = true;
				bounds = bounds.AddPoint( positions[point] );
			}

			if ( _points.Length > 1 ) DimensionDisplay.DrawBounds( bounds );
		}

		using ( Gizmo.Scope( "Edges" ) )
		{
			foreach ( var (a, b) in _edges )
			{
				using var edge = Gizmo.Scope();
				var from = positions[a];
				var to = positions[b];
				var center = (from + to) * 0.5f;
				// Orthographic line hits use the view height, while sprite hits use camera distance.
				if ( Gizmo.Camera.Ortho )
					Gizmo.Hitbox.DepthBias *= Gizmo.Camera.Position.Distance( center ) / Gizmo.Camera.OrthoHeight;

				using ( Gizmo.Hitbox.LineScope() )
					Gizmo.Hitbox.AddPotentialLine( from, to, SceneEditorExtensions.GetGizmoSize( center, 10 ) );

				var highlight = selected[a] && selected[b];
				Gizmo.Draw.LineThickness = highlight || Gizmo.IsHovered ? 2 : 1;
				Gizmo.Draw.Color = Gizmo.IsHovered ? Color.Green : highlight ? Color.Yellow : Color.Cyan.WithAlpha( 0.6f );
				Gizmo.Draw.Line( from, to );
			}
		}

		using var points = Gizmo.Scope( "Points" );
		// Points take priority over the edges and axes crossing them.
		Gizmo.Hitbox.DepthBias *= 0.5f;
		for ( int i = 0; i < positions.Length; i++ )
		{
			using var handle = Gizmo.Scope();
			Gizmo.Hitbox.Sprite( positions[i], 12, false );
			Gizmo.Draw.Color = Gizmo.IsHovered ? Color.Green : selected[i] ? Color.Yellow : Color.White;
			Gizmo.Draw.Sprite( positions[i], Gizmo.IsHovered || selected[i] ? 12 : 8, null, false );
		}
	}
}
