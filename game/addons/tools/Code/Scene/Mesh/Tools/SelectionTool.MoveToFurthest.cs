namespace Editor.MeshEditor;

public abstract partial class SelectionTool<T>
{
	Vector2? _furthestCenter;

	internal override void BeginMoveToFurthest()
	{
		if ( DragStarted || IsBoxSelecting || _furthestCenter.HasValue ) return;
		if ( _meshSelectionDirty ) CalculateSelectionVertices();
		if ( _vertexSelection.Count < 2 ) return;

		if ( SceneViewWidget.Current?.LastSelectedViewportWidget?.GizmoInstance is not { } gizmo ) return;
		using var scope = gizmo.Push();
		_furthestCenter = Gizmo.CursorPosition;
	}

	void UpdateMoveToFurthest()
	{
		if ( !Gizmo.HasMouseFocus ) return;
		var center = _furthestCenter.Value;
		var delta = Gizmo.CursorPosition - center;
		var direction = Vector2.Zero;
		if ( delta.Length > 14 )
			direction = MathF.Abs( delta.x ) > MathF.Abs( delta.y )
				? new Vector2( MathF.Sign( delta.x ), 0 ) : new Vector2( 0, MathF.Sign( delta.y ) );

		if ( Gizmo.WasRightMousePressed || Application.IsKeyDown( KeyCode.Escape ) )
		{
			_furthestCenter = null;
			return;
		}

		if ( !EditorShortcuts.IsDown( "mesh.move-to-furthest" ) )
		{
			_furthestCenter = null;
			if ( direction != Vector2.Zero )
				AlignVertices( CalculateSelectionBasis().ClosestAxis( Gizmo.Camera.Rotation.Right * direction.x - Gizmo.Camera.Rotation.Up * direction.y ) );
			return;
		}

		using var scope = Gizmo.Scope( "Move to Furthest" );
		Gizmo.Draw.Color = Color.White;
		DrawOption( Vector2.Left, "Left" );
		DrawOption( Vector2.Right, "Right" );
		DrawOption( Vector2.Up, "Up" );
		DrawOption( Vector2.Down, "Down" );

		void DrawOption( Vector2 axis, string name )
		{
			var pos = center + axis * new Vector2( 78, 46 );
			Gizmo.Draw.ScreenRect( new Rect( pos.x - 34, pos.y - 13, 68, 26 ), axis == direction ? Color.FromBytes( 42, 105, 191 ) : Color.Black.WithAlpha( 0.85f ), 4 );
			Gizmo.Draw.ScreenText( name, pos, flags: TextFlag.Center );
		}
	}

	void AlignVertices( Vector3 axis )
	{
		if ( _meshSelectionDirty ) CalculateSelectionVertices();
		if ( _vertexSelection.Count < 2 ) return;

		var furthest = _vertexSelection.Max( v => v.PositionWorld.Dot( axis ) );
		using var scope = SceneEditorSession.Scope();
		using var undo = SceneEditorSession.Active.UndoScope( "Move to Furthest" )
			.WithComponentChanges( _vertexSelection.Select( v => v.Component ).Distinct() ).Push();

		foreach ( var vertex in _vertexSelection )
		{
			var position = vertex.PositionWorld;
			var delta = furthest - position.Dot( axis );
			if ( delta.AlmostEqual( 0 ) ) continue;

			vertex.Component.Mesh.SetVertexPosition( vertex.Handle, vertex.Transform.PointToLocal( position + axis * delta ) );
		}

		UpdateSelectionTextures();
		Tool?.MoveMode?.OnBegin( this );
	}
}
