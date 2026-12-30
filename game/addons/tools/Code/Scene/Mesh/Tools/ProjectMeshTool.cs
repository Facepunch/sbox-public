using HalfEdgeMesh;

namespace Editor.MeshEditor;

/// <summary>Project selected control vertices onto the visible geometry of other objects.</summary>
sealed partial class ProjectMeshTool : EditorTool
{
	const string Cookie = "Mesh.ProjectMesh";

	public enum ProjectionDirection
	{
		ViewDirection,
		SurfaceNormal,
		[Title( "Worldspace Down" )] WorldDown,
		ObjectSpaceDown
	}

	public record struct Settings()
	{
		/// <summary>Cast parallel to the view, inward along each vertex normal, or down in world or local space.</summary>
		public ProjectionDirection Direction { get; set; } = ProjectionDirection.SurfaceNormal;

		/// <summary>Pull the result back along the projection ray.</summary>
		[Range( -10, 10, clamped: false ), Step( 0.01f )]
		public float SurfaceOffset { get; set; }

		/// <summary>Lift the result along the normal of the surface it landed on.</summary>
		[Range( -10, 10, clamped: false ), Step( 0.01f )]
		public float NormalOffset { get; set; }

		/// <summary>Start this far behind the vertex to catch surfaces that already intersect the mesh.</summary>
		[Range( 0, 128, clamped: false ), Step( 0.1f )]
		public float StartOffset { get; set => field = value.Clamp( 0, 1000 ); }

		/// <summary>How far to search forward from the original vertex. Vertices that miss stay in place.</summary>
		[Range( 0, 1000, clamped: false ), Step( 0.1f )]
		public float MaxDistance { get; set => field = value.Clamp( 0, 10000 ); } = 1000;

		/// <summary>Allow the ray to hit the back of a triangle.</summary>
		public bool HitBackfaces { get; set; }
	}

	public Settings Parameters { get; set; } = EditorCookie.Get( Cookie, new Settings() );

	readonly Target[] _targets;
	readonly SelectionTool _source;
	readonly int _selection;
	readonly int _total;
	readonly ToolUndoStack _undo = new();
	Settings? _last;
	Vector3 _view;
	int _hits;

	public static void Open( SelectionTool source )
	{
		var targets = source.GetProjectionVertices().Where( v => v.IsValid )
			.GroupBy( v => v.Component ).Select( group => new Target( group ) ).ToArray();
		if ( targets.Length == 0 ) return;

		source.Tool.CurrentTool = new ProjectMeshTool( targets, source ) { Manager = source.Manager };
	}

	ProjectMeshTool( Target[] targets, SelectionTool source )
	{
		_targets = targets;
		_source = source;
		_selection = source.Selection.GetHashCode();
		_total = targets.Sum( t => t.Vertices.Length );
	}

	public override void OnEnabled()
	{
		_undo.Push( "Activate Project Mesh", () => EditorToolManager.SetSubTool( _source.GetType().Name ) );
		foreach ( var target in _targets )
		{
			target.Flags = target.Component.EditorRenderFlags;
			target.Component.EditorRenderFlags |= MeshComponent.MeshRenderFlags.Wireframe;
			target.Component.Mesh = target.Preview;
		}
		Refresh();
	}

	public override void OnDisabled()
	{
		_undo.Clear();
		RestoreMeshes();
		foreach ( var target in _targets )
		{
			target.Stroke.Dispose();
			if ( target.Component.IsValid() )
				target.Component.EditorRenderFlags = target.Flags;
		}
	}

	// Keep the view fixed while the user orbits to inspect the result. Space captures a new direction.
	void Refresh()
	{
		_view = SceneViewWidget.Current?.LastSelectedViewportWidget?.State.CameraRotation.Forward ?? Vector3.Down;
		UpdateProjection( force: true );
	}

	public override void OnUpdate() => UpdateProjection();

	void UpdateProjection( bool force = false )
	{
		// A hierarchy edit or undo can replace the selection or a mesh underneath the tool.
		if ( Selection.GetHashCode() != _selection || Array.Exists( _targets, t => !t.IsCurrent ) )
		{
			_hits = 0;
			Cancel();
			return;
		}

		var settings = Parameters;
		if ( !force && _last == settings ) return;

		// Neither final offset changes the intersection. Scrubbing them needs no scene queries.
		var retrace = force || _last is not { } last || last.Direction != settings.Direction ||
			last.HitBackfaces != settings.HitBackfaces || last.StartOffset != settings.StartOffset ||
			last.MaxDistance != settings.MaxDistance;

		var trace = Scene.Trace;
		if ( retrace )
		{
			trace = trace.UsePhysicsWorld( false ).UseRenderMeshes( true, settings.HitBackfaces ).WithoutTags( "trigger" );
			foreach ( var target in _targets )
				trace = trace.IgnoreGameObject( target.Component.GameObject );
		}

		_hits = 0;
		foreach ( var target in _targets )
			_hits += target.Project( settings, _view, trace, retrace );

		_last = settings;
	}

	void RestoreMeshes()
	{
		foreach ( var target in _targets )
		{
			if ( target.IsCurrent )
				target.Component.Mesh = target.Original;
		}
	}

	void Apply()
	{
		UpdateProjection();
		if ( _hits == 0 ) return;

		using var scope = SceneEditorSession.Scope();
		_undo.Clear();
		RestoreMeshes();
		using ( SceneEditorSession.Active.UndoScope( "Project Mesh" )
			.WithComponentChanges( _targets.Select( t => t.Component ) ).Push() )
		{
			// Edit the original handles so selection, topology and unselected attributes survive.
			foreach ( var target in _targets )
			{
				foreach ( var v in target.Vertices )
				{
					if ( v.Hit )
						target.Original.SetVertexPosition( v.Source, target.Preview.GetVertexPosition( v.Destination ) );
				}
			}
		}
		Cancel();
	}

	void Cancel() => _source.Tool.CurrentTool = _source;

	struct Vertex( VertexHandle source, VertexHandle destination )
	{
		public readonly VertexHandle Source = source;
		public readonly VertexHandle Destination = destination;
		public Vector3 Direction;
		public Vector3 Position;
		public Vector3 Normal;
		public bool Hit;
	}

	sealed class Target
	{
		public readonly MeshComponent Component;
		public readonly PolygonMesh Original;
		public readonly PolygonMesh Preview;
		public readonly Vertex[] Vertices;
		public readonly PolygonMesh.DisplacementStroke Stroke;
		public MeshComponent.MeshRenderFlags Flags;
		public bool IsCurrent => Component.IsValid() && Component.Mesh == Preview;

		public Target( IGrouping<MeshComponent, MeshVertex> selection )
		{
			Component = selection.Key;
			Original = Component.Mesh;
			Preview = new PolygonMesh { Transform = Component.WorldTransform };
			Preview.MergeMesh( Original, Transform.Zero, out var map, out _, out _ );
			Stroke = new( Preview );
			Vertices = selection.Select( v => new Vertex( v.Handle, map[v.Handle] ) ).ToArray();
		}

		public int Project( Settings settings, Vector3 view, SceneTrace trace, bool retrace )
		{
			var transform = Component.WorldTransform;
			var hits = 0;
			// Scale normals by the areas of the perpendicular faces, including mirrored axes.
			var scale = transform.Scale;
			var normalScale = new Vector3( scale.y * scale.z, scale.x * scale.z, scale.x * scale.y );

			foreach ( ref var vertex in Vertices.AsSpan() )
			{
				var position = Original.GetVertexPosition( vertex.Source );
				if ( retrace )
				{
					var direction = settings.Direction switch
					{
						ProjectionDirection.ViewDirection => view,
						ProjectionDirection.SurfaceNormal => -transform.NormalToWorld( normalScale * MeshVertex.ComputeNormal( Original, vertex.Source ) ),
						ProjectionDirection.ObjectSpaceDown => transform.Rotation.Down,
						_ => Vector3.Down
					};

					var world = transform.PointToWorld( position );
					var start = world - direction * settings.StartOffset;
					var end = world + direction * settings.MaxDistance;
					var result = start == end ? default : trace.Ray( start, end ).Run();
					vertex.Hit = result.Hit;
					vertex.Direction = direction;
					vertex.Position = result.HitPosition;
					vertex.Normal = result.Normal;
				}

				if ( vertex.Hit )
				{
					hits++;
					position = transform.PointToLocal( vertex.Position - vertex.Direction * settings.SurfaceOffset + vertex.Normal * settings.NormalOffset );
				}

				Stroke.SetVertexPosition( vertex.Destination, position );
			}

			Component.RebuildMesh();
			return hits;
		}
	}
}
