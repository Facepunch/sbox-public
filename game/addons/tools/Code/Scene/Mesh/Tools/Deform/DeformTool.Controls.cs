namespace Editor.MeshEditor;

partial class DeformTool
{
	readonly record struct Edit( MeshDeformer Layer, Direction Direction, int Point, LatticeDeformer ResizeSource );
	Edit? _drag;
	Vector3? _dragOrigin;
	Vector3 _moveStart;
	Vector3 _movement;
	Edit State => new( _layer with { }, LengthAxis, _point, _resizeSource );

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
		_point = edit.Point;
		UpdatePreview();
	}

	LatticeDeformer Cage => (LatticeDeformer)_layer;
	PathDeformer Path => (PathDeformer)_layer;

	Vector3 Grid( int index ) => (LatticeDeformer.GridPoint( Divisions, index ) - 0.5f) * _layer.Size;
	Vector3 Position( int index ) => _layer is PathDeformer ? Path.Points[index].Position : Grid( index ) + Cage.Offsets[index];

	void MovePoint( Vector3 position )
	{
		if ( position == PointPosition ) return;
		if ( _layer is PathDeformer )
		{
			SetPoint( Path.Points[_point] with { Position = position } );
			return;
		}

		_resizeSource = null;
		Cage.Offsets = EditPoints( Cage.Offsets, (_drag?.Layer as LatticeDeformer)?.Offsets );
		Cage.Offsets[_point] = position - Grid( _point );
	}

	void SetPoint( Spline.Point point )
	{
		Path.Points = EditPoints( Path.Points, (_drag?.Layer as PathDeformer)?.Points );
		Path.Points[_point] = point;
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
				_point = 0;
				Record( "Import Line", before );
			} );
		}
		menu.OpenAtCursor();
	}

	void InsertPoint()
	{
		var before = State;
		var points = Path.Points.ToList();
		var p = points[_point];
		var next = _point + 1;
		var position = next == points.Count && !Path.Loop
			? p.Position * 2 - points[_point - 1].Position
			: (p.Position + points[next % points.Count].Position) * 0.5f;
		points.Insert( next, p with { Position = position } );
		Path.Points = points.ToArray();
		_point = next;
		Record( "Insert Path Point", before );
	}

	bool CanDeletePoint => Path.Points.Length > (Path.Loop ? 3 : 2);

	void DeletePoint()
	{
		if ( !CanDeletePoint ) return;
		var before = State;
		var points = Path.Points.ToList();
		points.RemoveAt( _point );
		_point = Math.Min( _point, points.Count - 1 );
		Path.Points = points.ToArray();
		Record( "Delete Path Point", before );
	}

	void ResetPoints()
	{
		var before = State;
		if ( _layer is PathDeformer )
		{
			Path.Reset();
			_point = 1;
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

	readonly List<string> _pointNames = [];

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

		if ( _layer is PathDeformer )
		{
			if ( _prepared is PathDeformer path )
			{
				for ( int i = 1; i < path.Frames.Length; i++ )
					Gizmo.Draw.Line( World( path.Frames[i - 1].Position ), World( path.Frames[i].Position ) );
			}
		}
		else
		{
			DrawCage();
		}

		var count = _layer is PathDeformer ? Path.Points.Length : Cage.Offsets.Length;
		while ( _pointNames.Count < count )
			_pointNames.Add( $"Point{_pointNames.Count}" );

		for ( int i = 0; i < count; i++ )
		{
			if ( i == _point && !_dragOrigin.HasValue ) continue;
			using var handle = Gizmo.Scope( _pointNames[i], World( Position( i ) ) );
			Gizmo.Hitbox.Sprite( 0, 12, false );
			Gizmo.Draw.Color = Gizmo.IsHovered ? Color.Yellow : Color.White;
			Gizmo.Draw.Sprite( 0, Gizmo.IsHovered ? 12 : 8, null, false );
			if ( Gizmo.WasLeftMousePressed && Gizmo.IsHovered )
			{
				_point = i;
				_dragOrigin = World( PointPosition );
			}
			if ( Gizmo.Pressed.This && _dragOrigin is { } start )
			{
				var offset = Gizmo.GetMouseDrag( 0, Gizmo.Camera.Rotation.Forward );
				if ( offset.IsNearlyZero() && !_drag.HasValue ) continue;
				_drag ??= State;
				MovePoint( Local( Gizmo.Snap( start - offset, -offset ) ) );
			}
		}

		if ( !Gizmo.IsLeftMouseDown ) _dragOrigin = null;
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
			if ( !position.AlmostEqual( moved ) ) MovePoint( Local( moved ) );
		}

		Gizmo.Transform = new Transform( World( PointPosition ) );
		Gizmo.Draw.Position( "Move", rotation );

		if ( _drag is { } drag && !Gizmo.IsLeftMouseDown )
		{
			Record( "Move Control Point", drag );
			_drag = null;
			_movement = default;
		}
	}

	void DrawCage()
	{
		Gizmo.Draw.LineThickness = 1;
		Gizmo.Draw.Color = Color.Cyan.WithAlpha( 0.6f );
		var row = Divisions.x + 1;
		var plane = row * (Divisions.y + 1);
		for ( int i = 0; i < Cage.Offsets.Length; i++ )
		{
			var p = World( Position( i ) );
			if ( i % row != 0 ) Gizmo.Draw.Line( p, World( Position( i - 1 ) ) );
			if ( i % plane >= row ) Gizmo.Draw.Line( p, World( Position( i - row ) ) );
			if ( i >= plane ) Gizmo.Draw.Line( p, World( Position( i - plane ) ) );
		}
	}
}
