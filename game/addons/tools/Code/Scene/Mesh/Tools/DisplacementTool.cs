using HalfEdgeMesh;

namespace Editor.MeshEditor;

/// <summary>
/// Sculpt and displace mesh vertices.
/// </summary>
[Title( "Displacement Tool" )]
[Icon( "meshtools/sub-tools/displacement_tool.png" )]
[Alias( "tools.displacement-tool" )]
[Group( "7" )]
public partial class DisplacementTool( MeshTool tool ) : EditorTool
{
	protected MeshTool Tool { get; private init; } = tool;

	public enum DisplaceMode
	{
		[Icon( "arrow_upward" )] Raise,
		[Icon( "arrow_downward" )] Lower,
		[Icon( "blur_on" )] Smooth,
		[Icon( "horizontal_rule" )] Flatten,
		[Icon( "compress" )] Pinch,
		[Icon( "open_with" )] Move,
	}

	public enum NormalMode
	{
		/// <summary>
		/// Average of the surface normals inside the brush radius.
		/// </summary>
		[Icon( "auto_awesome" )] Average,
		/// <summary>
		/// Normal sampled at the stroke start, stays fixed for the whole stroke.
		/// </summary>
		[Icon( "push_pin" )] MouseDown,
		/// <summary>
		/// World-space X axis.
		/// </summary>
		[Icon( "arrow_forward" )] X,
		/// <summary>
		/// World-space Y axis.
		/// </summary>
		[Icon( "arrow_upward" )] Y,
		/// <summary>
		/// World-space Z (up axis).
		/// </summary>
		[Icon( "vertical_align_top" )] Z,
	}

	public enum FlattenMode
	{
		/// <summary>
		/// Push vertices toward the flatten plane from both sides.
		/// </summary>
		[Icon( "horizontal_rule" )] Center,
		/// <summary>
		/// Only raise vertices up to the flatten plane.
		/// </summary>
		[Icon( "arrow_upward" )] RaiseOnly,
		/// <summary>
		/// Only lower vertices down to the flatten plane.
		/// </summary>
		[Icon( "arrow_downward" )] LowerOnly,
	}

	enum DisplaceLimitMode
	{
		[Icon( "public" )] Everything,
		[Icon( "category" )] Objects,
		[Icon( "square" )] Faces,
		[Icon( "fiber_manual_record" )] Vertices
	}

	[WideMode]
	DisplaceLimitMode LimitMode
	{
		get => _limitMode;
		set { _limitMode = value; RebuildSelection(); }
	}
	DisplaceLimitMode _limitMode = DisplaceLimitMode.Objects;

	[WideMode] DisplaceMode Mode { get; set; } = DisplaceMode.Raise;
	[WideMode] FlattenMode FlattenSubMode { get; set; } = FlattenMode.Center;
	[WideMode] NormalMode NormalDir { get; set; } = NormalMode.Average;

	[WideMode, Range( 10, 1000 )] float Radius { get; set; } = 50;
	[WideMode, Range( 0, 1 )] float Strength { get; set; } = 0.5f;
	[WideMode, Range( 0, 1 )] float Hardness { get; set; } = 0.5f;

	[Description( "When enabled the brush radius scales with camera distance so the brush covers a constant screen size." )]
	bool ScaleWithDistance { get; set; } = false;

	const float BrushReferenceDistance = 500f;

	bool PaintBackfacing { get; set; } = false;
	bool ShowVerts { get; set; } = true;

	readonly HashSet<MeshComponent> _selectedMeshes = [];
	readonly HashSet<VertexHandle> _allowedVertices = [];
	readonly HashSet<FaceHandle> _allowedFaces = [];

	PolygonMesh _activeMesh;
	readonly List<VertexHandle> _brushVertices = [];
	PolygonMesh.DisplacementStroke _stroke;
	bool _editingGrid;

	Vector3 _lastCheckedPos;
	float _distanceSinceLastDrop;
	Vector3 _lastHitPos;
	Vector3 _lastHitNormal;

	Vector3 _lastDisplaceNormal;
	Vector2? _cursorLockPosition;

	Vector3 _flattenPlanePoint;
	Vector3 _flattenPlaneNormal;

	Vector3 _strokeNormal;
	Vector3 _moveLastHitPos;

	const float DropSpacing = 8.0f;
	const float DisplaceAmplitude = 16f;
	IDisposable _undoScope;

	/// <summary>
	/// Brush radius in world units. When <see cref="ScaleWithDistance"/> is enabled the
	/// radius scales with camera distance so the brush covers a constant screen size.
	/// </summary>
	float GetWorldRadius( Vector3 position )
	{
		if ( !ScaleWithDistance )
			return Radius;

		var distance = MathF.Max( Gizmo.Camera.Position.Distance( position ), 1f );
		return Radius * (distance / BrushReferenceDistance);
	}

	public override void OnEnabled()
	{
		RebuildSelection();
	}
	public override void OnSelectionChanged() => RebuildSelection();


	void RebuildSelection()
	{
		_selectedMeshes.Clear();
		_allowedVertices.Clear();
		_allowedFaces.Clear();

		switch ( LimitMode )
		{
			case DisplaceLimitMode.Everything:
				break;

			case DisplaceLimitMode.Objects:
				_selectedMeshes.UnionWith( Selection
				.OfType<GameObject>()
				.Select( go => go.GetComponent<MeshComponent>() )
				.Where( mc => mc.IsValid() ) );

				foreach ( var face in SelectionTool.GetAllSelected<MeshFace>() )
					if ( face.IsValid() ) _selectedMeshes.Add( face.Component );

				foreach ( var edge in SelectionTool.GetAllSelected<MeshEdge>() )
					if ( edge.IsValid() ) _selectedMeshes.Add( edge.Component );

				foreach ( var vert in SelectionTool.GetAllSelected<MeshVertex>() )
					if ( vert.IsValid() ) _selectedMeshes.Add( vert.Component );
				break;

			case DisplaceLimitMode.Faces:
				foreach ( var face in SelectionTool.GetAllSelected<MeshFace>() )
				{
					if ( !face.IsValid() ) continue;
					_allowedFaces.Add( face.Handle );
					face.Component.Mesh.GetVerticesConnectedToFace( face.Handle, out var vertices );
					if ( vertices != null )
						foreach ( var v in vertices )
							if ( v.IsValid ) _allowedVertices.Add( v );
				}
				break;

			case DisplaceLimitMode.Vertices:
				foreach ( var vert in SelectionTool.GetAllSelected<MeshVertex>() )
					if ( vert.IsValid() ) _allowedVertices.Add( vert.Handle );
				break;
		}
	}


	public override void OnDisabled() => EndStroke();

	public override void OnUpdate()
	{
		if ( _activeMesh is not null && !Gizmo.IsLeftMouseDown ) EndStroke();
		if ( LimitMode != DisplaceLimitMode.Everything && Gizmo.IsShiftPressed && Gizmo.WasRightMousePressed )
		{
			var addFace = MeshTrace.TraceFace( out _ );
			if ( addFace.IsValid() )
			{
				var component = addFace.Component;
				var addMesh = component.Mesh;

				switch ( LimitMode )
				{
					case DisplaceLimitMode.Objects:
						_selectedMeshes.Add( component );
						Selection.Add( component.GameObject );
						break;

					case DisplaceLimitMode.Faces:
						_allowedFaces.Add( addFace.Handle );
						addMesh.GetVerticesConnectedToFace( addFace.Handle, out var verts );
						if ( verts != null )
							foreach ( var v in verts )
								if ( v.IsValid ) _allowedVertices.Add( v );
						SelectionTool.AddToPreviousSelections( addFace );
						break;
				}
			}
			return;
		}

		var face = LimitMode != DisplaceLimitMode.Everything
		? TraceSelectedFace( out var hitPosition )
		: MeshTrace.TraceFace( out hitPosition );

		if ( !face.IsValid() )
			return;

		var mesh = face.Component.Mesh;
		mesh.ComputeFaceNormal( face.Handle, out var faceNormal );

		if ( Application.MouseButtons.HasFlag( MouseButtons.Middle ) )
		{
			_cursorLockPosition ??= Application.UnscaledCursorPosition;
			var d = Application.UnscaledCursorPosition - _cursorLockPosition.Value;

			if ( Gizmo.IsShiftPressed )
				Radius = (Radius + d.x * 0.25f).Clamp( 10, 1000 );
			else if ( Gizmo.IsCtrlPressed )
			{
				Strength = (Strength - d.y * 0.002f).Clamp( 0, 1 );
				Hardness = (Hardness + d.x * 0.002f).Clamp( 0, 1 );
			}

			Application.UnscaledCursorPosition = _cursorLockPosition.Value;
			SceneOverlay.Parent.Cursor = CursorShape.Blank;

			DrawBrushAdjustText();
			DrawBrush( _lastHitPos, _lastHitNormal, mesh );
			return;
		}
		else
		{
			if ( _cursorLockPosition.HasValue )
				SceneOverlay.Parent.Cursor = CursorShape.None;
			_cursorLockPosition = null;
		}

		_lastHitPos = hitPosition;
		_lastHitNormal = faceNormal;

		if ( Gizmo.WasLeftMousePressed )
			BeginStroke( face, hitPosition, faceNormal );

		_lastDisplaceNormal = GetDisplacementNormal( mesh, hitPosition, faceNormal );

		if ( _activeMesh != null && mesh != _activeMesh )
			return;

		if ( !Gizmo.IsLeftMouseDown )
		{
			DrawBrush( hitPosition, faceNormal, mesh );
			return;
		}

		var frameDist = hitPosition.Distance( _lastCheckedPos );
		_distanceSinceLastDrop += frameDist;
		_lastCheckedPos = hitPosition;

		if ( !Gizmo.WasLeftMousePressed && _distanceSinceLastDrop < DropSpacing && Mode != DisplaceMode.Move )
		{
			DrawBrush( hitPosition, faceNormal, mesh );
			return;
		}

		_distanceSinceLastDrop = 0f;
		ApplyDisplacement( hitPosition, faceNormal );
		DrawBrush( hitPosition, faceNormal, mesh );
	}


	MeshFace TraceSelectedFace( out Vector3 hitPosition )
	{
		var ray = Gizmo.CurrentRay;
		var depth = Gizmo.RayDepth;

		for ( int i = 0; i < 32 && depth > 0f; i++ )
		{
			var result = MeshTrace.Ray( ray, depth ).Run();
			if ( !result.Hit ) break;

			var advance = result.Distance + 0.01f;
			ray = new Ray( ray.Project( advance ), ray.Forward );
			depth -= advance;

			if ( result.Component is not MeshComponent component ) continue;

			var f = new MeshFace( component, component.Mesh.TriangleToFace( result.Triangle ) );
			if ( f.IsValid() && IsFaceAllowed( f ) )
			{
				hitPosition = result.HitPosition;
				return f;
			}
		}

		hitPosition = default;
		return default;
	}

	bool IsFaceAllowed( MeshFace face )
	{
		return LimitMode switch
		{
			DisplaceLimitMode.Everything => true,
			DisplaceLimitMode.Objects => _selectedMeshes.Contains( face.Component ),
			DisplaceLimitMode.Faces => _allowedFaces.Contains( face.Handle ),
			_ => HasAllowedVertex( face )
		};
	}

	bool HasAllowedVertex( MeshFace face )
	{
		face.Component.Mesh.GetVerticesConnectedToFace( face.Handle, out var vertices );
		return vertices?.Any( _allowedVertices.Contains ) ?? false;
	}

	bool IsVertexAllowed( VertexHandle vertex )
	{
		return LimitMode switch
		{
			DisplaceLimitMode.Everything => true,
			DisplaceLimitMode.Objects => true,
			_ => _allowedVertices.Contains( vertex )
		};
	}


	void BeginStroke( MeshFace face, Vector3 hitWorldPos, Vector3 hitLocalNormal )
	{
		var component = face.Component;
		_editingGrid = LimitMode != DisplaceLimitMode.Vertices && component.Mesh.GetSubdivisionLevel( face.Handle ) > 0;
		_stroke = new( component.Mesh );
		_activeMesh = component.Mesh;

		_undoScope ??= SceneEditorSession.Active
		.UndoScope( "Displacement Stroke" )
		.WithComponentChanges( component )
		.Push();

		_flattenPlanePoint = _activeMesh.Transform.PointToLocal( hitWorldPos );
		_flattenPlaneNormal = hitLocalNormal;

		_strokeNormal = hitLocalNormal;
		_moveLastHitPos = hitWorldPos;

		_lastCheckedPos = hitWorldPos;
		_distanceSinceLastDrop = 0f;
	}

	void EndStroke()
	{
		_stroke?.Dispose();
		_stroke = null;
		_activeMesh = null;

		_undoScope?.Dispose();
		_undoScope = null;
	}


	void ApplyDisplacement( Vector3 hitWorldPos, Vector3 hitLocalNormal )
	{
		if ( _activeMesh == null )
			return;

		var mesh = _activeMesh;
		var worldRadius = GetWorldRadius( hitWorldPos );
		var radiusSq = worldRadius * worldRadius;

		var effectiveMode = Mode;

		if ( Gizmo.IsShiftPressed )
		{
			effectiveMode = DisplaceMode.Smooth;
		}
		else if ( Gizmo.IsCtrlPressed )
		{
			effectiveMode = Mode switch
			{
				DisplaceMode.Raise => DisplaceMode.Lower,
				DisplaceMode.Lower => DisplaceMode.Raise,
				_ => Mode
			};
		}

		var displaceNormal = _lastDisplaceNormal;
		var localHitPos = mesh.Transform.PointToLocal( hitWorldPos );

		var localMoveDelta = Vector3.Zero;
		if ( effectiveMode == DisplaceMode.Move )
		{
			var movePlane = new Plane( _moveLastHitPos, Gizmo.Camera.Rotation.Forward );
			if ( movePlane.TryTrace( Gizmo.CurrentRay, out var worldPos, true ) )
			{
				localMoveDelta = mesh.Transform.PointToLocal( worldPos ) - mesh.Transform.PointToLocal( _moveLastHitPos );
				_moveLastHitPos = worldPos;
			}
		}

		if ( _editingGrid )
		{
			foreach ( var face in mesh.SubdividedFaces )
			{
				if ( LimitMode == DisplaceLimitMode.Faces && !_allowedFaces.Contains( face ) ) continue;
				var surface = mesh.GetSubdivisionSurface( face, new Sphere( hitWorldPos, worldRadius ) );
				var points = surface.Positions;
				if ( points.IsEmpty ) continue;
				mesh.ComputeFaceNormal( face, out var normal );
				if ( !PaintBackfacing && hitLocalNormal.Dot( normal ) < 0 ) continue;

				Span<Vector3> offsets = default;
				for ( int i = 0; i < points.Length; i++ )
				{
					var distSq = ((points[i] - localHitPos) * mesh.Transform.Scale).LengthSquared;
					if ( distSq > radiusSq ) continue;
					var target = effectiveMode == DisplaceMode.Smooth ? surface.SmoothTarget( i ) : default;
					var delta = Displacement( points[i], distSq, target );
					if ( delta == Vector3.Zero ) continue;
					if ( offsets.IsEmpty ) offsets = _stroke.EditOffsets( face );
					offsets[i] += delta;
				}
			}
			return;
		}

		mesh.GetVerticesInSphere( new Sphere( hitWorldPos, worldRadius ), _brushVertices );
		foreach ( var vertex in _brushVertices )
		{
			if ( !IsVertexAllowed( vertex ) ) continue;

			var localPos = mesh.GetVertexPosition( vertex );
			var distSq = ((localPos - localHitPos) * mesh.Transform.Scale).LengthSquared;

			if ( !PaintBackfacing )
			{
				var vertNormal = ComputeVertexNormal( mesh, vertex );
				if ( hitLocalNormal.Dot( vertNormal ) < 0f ) continue;
			}

			var target = effectiveMode == DisplaceMode.Smooth ? ComputeSmoothTarget( mesh, vertex ) : default;
			_stroke.SetVertexPosition( vertex, localPos + Displacement( localPos, distSq, target ) );
		}

		Vector3 Displacement( Vector3 position, float distSq, Vector3 smoothTarget )
		{
			var t = MathF.Sqrt( distSq ) / worldRadius;
			var falloff = Hardness >= 1f ? 1f : 1f - t.LerpInverse( Hardness, 1f );
			float amount = Strength * falloff;
			switch ( effectiveMode )
			{
				case DisplaceMode.Raise:
					return displaceNormal * (DisplaceAmplitude * amount);
				case DisplaceMode.Lower:
					return -displaceNormal * (DisplaceAmplitude * amount);
				case DisplaceMode.Smooth:
					return (smoothTarget - position) * amount;
				case DisplaceMode.Flatten:
					float distance = Vector3.Dot( position - _flattenPlanePoint, _flattenPlaneNormal );
					if ( FlattenSubMode == FlattenMode.RaiseOnly && distance >= 0f ) return default;
					if ( FlattenSubMode == FlattenMode.LowerOnly && distance <= 0f ) return default;
					return -_flattenPlaneNormal * (distance * amount);
				case DisplaceMode.Pinch:
					var toCenter = localHitPos - position;
					float length = toCenter.Length;
					if ( length < 0.001f ) return default;
					return toCenter * Math.Min( 1f, DisplaceAmplitude * amount / length ) * (Gizmo.IsCtrlPressed ? -1 : 1);
				case DisplaceMode.Move:
					return localMoveDelta * falloff;
				default:
					return default;
			}
		}
	}

	Vector3 GetDisplacementNormal( PolygonMesh mesh, Vector3 hitWorldPos, Vector3 hitLocalNormal )
	{
		return NormalDir switch
		{
			NormalMode.Average => ComputeAverageNormalInRadius( mesh, hitWorldPos ),
			NormalMode.MouseDown => _stroke is null ? hitLocalNormal : _strokeNormal,
			NormalMode.X => (mesh.Transform.Rotation.Inverse * Vector3.Right).Normal,
			NormalMode.Y => (mesh.Transform.Rotation.Inverse * Vector3.Forward).Normal,
			NormalMode.Z => (mesh.Transform.Rotation.Inverse * Vector3.Up).Normal,
			_ => hitLocalNormal,
		};
	}

	Vector3 ComputeAverageNormalInRadius( PolygonMesh mesh, Vector3 hitWorldPos )
	{
		var sum = Vector3.Zero;
		mesh.GetVerticesInSphere( new Sphere( hitWorldPos, GetWorldRadius( hitWorldPos ) ), _brushVertices );
		foreach ( var vertex in _brushVertices )
			sum += ComputeVertexNormal( mesh, vertex );

		return sum.LengthSquared > 0.001f ? sum.Normal : Vector3.Up;
	}

	Vector3 ComputeVertexNormal( PolygonMesh mesh, VertexHandle vertex )
	{
		var first = vertex.Edge;
		if ( !first.IsValid ) return Vector3.Up;

		var sum = Vector3.Zero;
		var edge = first;
		do
		{
			if ( edge.Face.IsValid )
			{
				mesh.ComputeFaceNormal( edge.Face, out var normal );
				sum += normal;
			}
			edge = edge.OppositeEdge.NextEdge;
		}
		while ( edge != first );

		return sum.LengthSquared > 0 ? sum.Normal : Vector3.Up;
	}

	static Vector3 ComputeSmoothTarget( PolygonMesh mesh, VertexHandle vertex )
	{
		var sum = Vector3.Zero;
		int count = 0;
		var first = vertex.Edge;
		if ( first.IsValid )
		{
			var edge = first;
			bool boundary = false;
			do
			{
				bool open = !edge.Face.IsValid || !edge.OppositeEdge.Face.IsValid;
				if ( open && !boundary )
				{
					sum = default;
					count = 0;
					boundary = true;
				}
				if ( open == boundary )
				{
					sum += mesh.GetVertexPosition( edge.Vertex );
					count++;
				}
				edge = edge.OppositeEdge.NextEdge;
			}
			while ( edge != first );
		}
		return count > 0 ? sum / count : mesh.GetVertexPosition( vertex );
	}

	void DrawBrush( Vector3 position, Vector3 normal, PolygonMesh mesh = null )
	{
		var brushColor = GetBrushColor();
		var worldRadius = GetWorldRadius( position );
		var sections = (int)(MathF.Sqrt( worldRadius ) * 5.0f).Clamp( 16, 64 );

		var scopeRot = Rotation.LookAt( normal );
		var dispNormal = _lastDisplaceNormal.LengthSquared > 0.001f ? _lastDisplaceNormal : normal;
		var arrowDir = scopeRot.Inverse * dispNormal;
		using ( Gizmo.Scope( "DisplacementBrush", position, scopeRot ) )
		{
			var length = MathX.LerpTo( 25f * 0.75f, 25f * 2f, Strength );

			Gizmo.Draw.IgnoreDepth = true;
			Gizmo.Draw.Color = brushColor;
			Gizmo.Draw.LineThickness = 4;
			Gizmo.Draw.Line( Vector3.Zero, arrowDir * length );
			Gizmo.Draw.SolidSphere( arrowDir * length, 2 );
			Gizmo.Draw.LineCircle( Vector3.Zero, worldRadius, 32, sections: sections );

			Gizmo.Draw.LineThickness = 1;
			Gizmo.Draw.Color = brushColor.WithAlpha( 0.4f );
			Gizmo.Draw.LineCircle( Vector3.Zero, worldRadius * Hardness, 32, sections: sections );
		}

		if ( ShowVerts && mesh is not null )
			DrawVertexIndicators( position, mesh );
	}

	Color GetBrushColor()
	{
		if ( Gizmo.IsShiftPressed )
			return Color.Cyan;

		var effectiveMode = Mode;
		if ( Gizmo.IsCtrlPressed && (Mode == DisplaceMode.Raise || Mode == DisplaceMode.Lower) )
			effectiveMode = Mode == DisplaceMode.Raise ? DisplaceMode.Lower : DisplaceMode.Raise;

		return effectiveMode switch
		{
			DisplaceMode.Raise => Color.Green,
			DisplaceMode.Lower => Color.Red,
			DisplaceMode.Smooth => Color.Cyan,
			DisplaceMode.Flatten => Color.Yellow,
			DisplaceMode.Pinch => Gizmo.IsCtrlPressed ? new Color( 0.4f, 0.8f, 1f ) : new Color( 0.7f, 0.3f, 1f ),
			DisplaceMode.Move => new Color( 1f, 0.6f, 0.1f ),
			_ => Color.White,
		};
	}

	void DrawBrushAdjustText()
	{
		var textScope = new TextRendering.Scope
		{
			TextColor = Color.White,
			FontSize = 16 * Gizmo.Settings.GizmoScale * Application.DpiScale,
			FontName = "Roboto Mono",
			FontWeight = 600,
			LineHeight = 1,
			Outline = new TextRendering.Outline() { Color = Color.Black, Enabled = true, Size = 3 }
		};

		var offset = Vector2.Up * 24;

		if ( Gizmo.IsShiftPressed )
		{
			textScope.Text = $"Radius: {Radius:0.#}";
			Gizmo.Draw.ScreenText( textScope, _lastHitPos, offset );
		}
		else if ( Gizmo.IsCtrlPressed )
		{
			textScope.Text = $"Strength: {Strength:0.##}";
			Gizmo.Draw.ScreenText( textScope, _lastHitPos, offset + Vector2.Up * 18 );

			textScope.Text = $"Hardness: {Hardness:0.##}";
			Gizmo.Draw.ScreenText( textScope, _lastHitPos, offset );
		}
	}

	void DrawVertexIndicators( Vector3 brushWorldPos, PolygonMesh mesh )
	{
		var indicatorRadius = GetWorldRadius( brushWorldPos ) * 2f;
		var radiusSq = indicatorRadius * indicatorRadius;

		using ( Gizmo.Scope( "VertexIndicators" ) )
		{
			Gizmo.Draw.IgnoreDepth = true;
			Gizmo.Draw.Color = Color.White.WithAlpha( 0.7f );
			var transform = mesh.Transform;
			var center = transform.PointToLocal( brushWorldPos );
			Span<Vector3> batch = stackalloc Vector3[256];
			int count = 0;
			if ( LimitMode != DisplaceLimitMode.Vertices )
			{
				var brush = new Sphere( brushWorldPos, indicatorRadius );
				foreach ( var face in mesh.SubdividedFaces )
				{
					if ( LimitMode == DisplaceLimitMode.Faces && !_allowedFaces.Contains( face ) ) continue;
					foreach ( var point in mesh.GetSubdivisionSurface( face, brush ).Positions )
					{
						if ( ((point - center) * transform.Scale).LengthSquared > radiusSq ) continue;
						batch[count++] = transform.PointToWorld( point );
						if ( count < batch.Length ) continue;
						Gizmo.Draw.Sprites( batch, 4f, null, false );
						count = 0;
					}
				}
			}

			Gizmo.Draw.Sprites( batch[..count], 4f, null, false );
			count = 0;
			mesh.GetVerticesInSphere( new Sphere( brushWorldPos, indicatorRadius ), _brushVertices );
			foreach ( var vertex in _brushVertices )
			{
				if ( !IsVertexAllowed( vertex ) ) continue;

				batch[count++] = transform.PointToWorld( mesh.GetVertexPosition( vertex ) );
				if ( count < batch.Length ) continue;
				Gizmo.Draw.Sprites( batch, 6f, null, false );
				count = 0;
			}
			Gizmo.Draw.Sprites( batch[..count], 6f, null, false );
		}
	}
}
