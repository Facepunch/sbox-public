using HalfEdgeMesh;
using System.Runtime.InteropServices;

namespace Editor.MeshEditor;

/// <summary>
/// Select and edit edges.
/// </summary>
[Title( "Edge Tool" )]
[Icon( "meshtools/sub-tools/edge_tool.png" )]
[Alias( "tools.edge-tool" )]
[Group( "2" )]
public sealed partial class EdgeTool( MeshTool tool ) : SelectionTool<MeshEdge>( tool )
{
	readonly List<Vector2> _hoverHashPositions = [];
	MeshEdgeHashMarks _hoverHashMarks;
	Color _hoverHashColor;
	SceneWorld _hoverHashWorld;
	ToolRenderable _hoverHashRenderable;

	public override void BuildSceneContextMenu( Menu menu, Ray ray, SceneTraceResult? trace )
	{
		base.BuildSceneContextMenu( menu, ray, trace );

		var edges = Selection.OfType<MeshEdge>().Where( x => x.IsValid() ).ToArray();
		int count = edges.Length;
		if ( count == 0 ) return;

		bool canFill = edges.Any( x => x.IsOpen );

		menu.AddSeparator();

		var ops = menu.AddMenu( "Edge Operations", "build" );
		AddMenuOption( ops, "Merge Edges", "meshtools/edge_tool_button/merge_1.png", "mesh.merge", CanMerge( edges ) );
		AddMenuOption( ops, "Merge to Last Edge", "last_page", "mesh.merge-to-last", count == 2 && CanMerge( edges ) );
		AddMenuOption( ops, "Snap Edge to Edge", "meshtools/edge_tool_button/snap_edge_to_edge.png", "mesh.snap-edge-to-edge", count == 2 );
		AddMenuOption( ops, "Split Edges", "meshtools/edge_tool_button/split.png", "mesh.split", true );
		AddMenuOption( ops, "Bridge Edges", "meshtools/edge_tool_button/bridge.png", "mesh.bridge-tool", count > 1 );
		AddMenuOption( ops, "Fill Hole", "meshtools/edge_tool_button/fill_hole.png", "mesh.fill-hole", canFill );
		AddMenuOption( ops, "Connect Edges", "meshtools/edge_tool_button/connect_1.png", "mesh.connect", count > 1 );
		AddMenuOption( ops, "Bevel Edges", "meshtools/edge_tool_button/bevel_1.png", "mesh.edge-bevel", true );
		AddMenuOption( ops, "Dissolve Edges", "meshtools/edge_tool_button/dissolve.png", "mesh.dissolve", true );
		AddMenuOption( ops, "Collapse Edges", "meshtools/edge_tool_button/collapse.png", "mesh.collapse", true );

		var sel = menu.AddMenu( "Edge Selection", "select_all" );
		AddMenuOption( sel, "Select Loop", "meshtools/edge_tool_button/select_loop.png", "mesh.select-loop", true );
		AddMenuOption( sel, "Select Ring", "meshtools/edge_tool_button/select_ring.png", "mesh.select-ring", true );
		AddMenuOption( sel, "Select Ribs", "meshtools/edge_tool_button/select_ribs.png", "mesh.select-ribs", true );
		AddMenuOption( sel, "Select Path", "meshtools/edge_tool_button/select_path.png", "mesh.select-path", count == 2 && edges[0].Component == edges[1].Component );
		AddMenuOption( sel, "Invert Selection", "swap_vert", InvertCurrentSelection, "mesh.invert-selection", true );
		sel.AddOption( "Select All", "select_all", () => InvokeShortcut( "mesh.select-all" ), "mesh.select-all" );
	}

	public override void OnUpdate()
	{
		base.OnUpdate();

		using var scope = Gizmo.Scope( "EdgeTool" );

		var canHover = Manager.IsCurrentViewFocused && Gizmo.HasMouseFocus && !Gizmo.IsRightMouseDown;
		var closestEdge = canHover ? MeshTrace.UseRenderMeshes( true, MeshTool.BackEdgeSelection ).GetClosestEdge( 8 ) : default;
		if ( closestEdge.IsValid() )
		{
			Gizmo.Hitbox.TrySetHovered( closestEdge.Transform.PointToWorld( closestEdge.Line.Center ) );
		}
		else if ( canHover )
		{
			var result = MeshTrace.Run();
			if ( result.Hit && result.Component is MeshComponent )
			{
				Gizmo.Hitbox.TrySetHovered( result.EndPosition );
			}
		}

		var canSelect = CanSelectHoveredElement( closestEdge, canHover );
		UpdateHoverHashMarks( canSelect ? closestEdge : default );
		if ( canSelect )
		{
			SelectEdge( closestEdge );
		}

		UpdateMoveMode();

		var edges = SelectedMeshElements;

		DrawSelectedElements();

		DrawBounds();

		if ( edges.Count == 2 )
			AngleFromEdges( edges[0], edges[1] );
	}

	public override void OnDisabled()
	{
		EndSlide();
		_hoverHashRenderable?.Dispose();
		_hoverHashRenderable = null;
		_hoverHashMarks = default;
		_hoverHashWorld = null;
		base.OnDisabled();
	}

	protected override IEnumerable<MeshEdge> GetBoundaryElements() => BoundaryEdges();

	protected override IEnumerable<MeshEdge> ConvertSelectionToCurrentType()
	{
		var selectedFaces = Selection.OfType<MeshFace>().ToHashSet();
		var selectedVertices = Selection.OfType<MeshVertex>().ToHashSet();

		foreach ( var face in selectedFaces )
		{
			if ( !face.IsValid() )
				continue;

			var mesh = face.Component.Mesh;
			var edges = mesh.GetFaceEdges( face.Handle );

			foreach ( var edge in edges )
			{
				if ( edge.IsValid )
					yield return new MeshEdge( face.Component, edge );
			}
		}

		var candidateEdges = new HashSet<MeshEdge>();

		foreach ( var vertex in selectedVertices )
		{
			if ( !vertex.IsValid() )
				continue;

			var mesh = vertex.Component.Mesh;
			mesh.GetEdgesConnectedToVertex( vertex.Handle, out var edges );

			foreach ( var edge in edges )
			{
				if ( edge.IsValid )
					candidateEdges.Add( new MeshEdge( vertex.Component, edge ) );
			}
		}

		foreach ( var edge in candidateEdges )
		{
			var mesh = edge.Component.Mesh;
			mesh.GetEdgeVertices( edge.Handle, out var vertexA, out var vertexB );

			bool bothVerticesSelected =
				selectedVertices.Contains( new MeshVertex( edge.Component, vertexA ) ) &&
				selectedVertices.Contains( new MeshVertex( edge.Component, vertexB ) );

			if ( bothVerticesSelected )
			{
				yield return edge;
			}
		}
	}

	public override Rotation CalculateSelectionBasis()
	{
		if ( GlobalSpace ) return WorkPlane.Current.Rotation;

		var edge = Selection.OfType<MeshEdge>().FirstOrDefault();
		if ( edge.IsValid() )
		{
			var line = edge.Line;
			var normal = (line.End - line.Start).Normal;
			var vAxis = ComputeTextureVAxis( normal );
			var basis = Rotation.LookAt( normal, vAxis * -1.0f );
			return edge.Transform.RotationToWorld( basis );
		}

		return Rotation.Identity;
	}

	private static void AngleFromEdges( MeshEdge edge1, MeshEdge edge2 )
	{
		if ( !edge1.IsValid() || !edge2.IsValid() )
			return;

		var line1 = edge1.Line;
		var line2 = edge2.Line;

		// Convert start and end points to world space
		var a1 = edge1.Transform.PointToWorld( line1.Start );
		var b1 = edge1.Transform.PointToWorld( line1.End );
		var a2 = edge2.Transform.PointToWorld( line2.Start );
		var b2 = edge2.Transform.PointToWorld( line2.End );

		// Check for a shared vertex
		Vector3? sharedVertex = null;
		if ( a1 == a2 || a1 == b2 ) sharedVertex = a1;
		else if ( b1 == a2 || b1 == b2 ) sharedVertex = b1;

		if ( sharedVertex.HasValue )
		{
			var vec1 = (a1 == sharedVertex.Value) ? b1 - a1 : a1 - b1;
			var vec2 = (a2 == sharedVertex.Value) ? b2 - a2 : a2 - b2;

			vec1 = vec1.Normal;
			vec2 = vec2.Normal;

			// Calculate angle
			float angle = vec1.Angle( vec2 );

			// Check if Alt key is pressed and flip the angle
			var newStart = -90f;
			if ( Gizmo.KeyboardModifiers.HasFlag( KeyboardModifiers.Alt ) && Application.FocusWidget.IsValid() )
			{
				angle = 360f - angle;
				newStart = 270f + angle;
			}

			Vector3 midPoint = sharedVertex.Value;

			// Draw angle text at midpoint of the arc
			Gizmo.Draw.Color = Color.White;
			var textSize = 16 * Gizmo.Settings.GizmoScale * Application.DpiScale;
			var cameraDistance = Gizmo.Camera.Position.Distance( midPoint );
			Gizmo.Draw.ScreenText( $"{angle:0.##}°", midPoint + ((vec1 + vec2) / 2).Normal * 7 * (cameraDistance / 100).Clamp( 1, 2f ), 0, size: textSize, flags: TextFlag.Center );

			//Draw line from the center of the arc
			Gizmo.Draw.Line( midPoint + ((vec1 + vec2) / 2).Normal * 4 * (cameraDistance / 100).Clamp( 1, 2f ), midPoint + ((vec1 + vec2) / 2).Normal * 6 * (cameraDistance / 100).Clamp( 1, 2f ) );

			using ( Gizmo.Scope( "Angle Arc" ) )
			{
				Gizmo.Draw.IgnoreDepth = true;
				Gizmo.Draw.Color = Color.White;
				Gizmo.Draw.LineThickness = 2;

				Gizmo.Transform = new Transform( midPoint, Rotation.LookAt( vec1, -vec2 ) * Rotation.FromYaw( 270f ) * Rotation.FromRoll( newStart ) );
				Gizmo.Draw.LineCircle( 0, (Gizmo.Camera.Position.Distance( midPoint ) / 20).Clamp( 5, 10 ), 0, angle );
				Gizmo.Draw.Color = Color.White.WithAlpha( 0.2f );
				Gizmo.Draw.SolidCircle( 0, (Gizmo.Camera.Position.Distance( midPoint ) / 20).Clamp( 5, 10 ), 0, -angle );
			}
		}
	}

	protected override bool OnDoubleClick( IMeshElement element )
	{
		var targetEdge = element is MeshEdge target ? target : default;
		if ( !targetEdge.IsValid() )
			return false;

		var mesh = targetEdge.Component.Mesh;
		mesh.FindEdgeLoopForEdges( [targetEdge.Handle], out var loop );
		IEnumerable<HalfEdgeHandle> edges = loop;

		if ( Gizmo.IsShiftPressed && !Gizmo.IsCtrlPressed )
		{
			// Use the selection to find the span, then limit it to the clicked loop.
			var selected = Selection.OfType<MeshEdge>()
				.Where( edge => edge.Component == targetEdge.Component && !edge.Equals( targetEdge ) && IsSelectableElement( edge ) )
				.Select( edge => edge.Handle ).Append( targetEdge.Handle ).ToArray();

			if ( selected.Length > 1 )
			{
				mesh.FindEdgeLoopForEdges( selected, out var loops );
				edges = loops.Intersect( loop );
			}
		}

		ApplyElementSelection( edges.Select( edge => (IMeshElement)new MeshEdge( targetEdge.Component, edge ) ),
			Gizmo.KeyboardModifiers, "Select Edge Loop" );
		return true;
	}

	internal static List<MeshEdge> FindShortestEdgePath( MeshEdge start, MeshEdge end )
	{
		if ( !start.IsValid() || !end.IsValid() || start.Component != end.Component )
			return null;

		var mesh = start.Component.Mesh;
		if ( mesh.IsEdgeHidden( start.Handle ) || mesh.IsEdgeHidden( end.Handle ) )
			return null;
		var queue = new Queue<HalfEdgeHandle>();
		var visited = new HashSet<HalfEdgeHandle>();
		var parent = new Dictionary<HalfEdgeHandle, HalfEdgeHandle>();

		var startHandle = start.Handle.Index < mesh.GetOppositeHalfEdge( start.Handle ).Index ?
			start.Handle : mesh.GetOppositeHalfEdge( start.Handle );
		var endHandle = end.Handle.Index < mesh.GetOppositeHalfEdge( end.Handle ).Index ?
			end.Handle : mesh.GetOppositeHalfEdge( end.Handle );

		queue.Enqueue( startHandle );
		visited.Add( startHandle );

		while ( queue.Count > 0 )
		{
			var current = queue.Dequeue();

			if ( current == endHandle || mesh.GetOppositeHalfEdge( current ) == endHandle )
			{
				var path = new List<MeshEdge>();
				var step = current;

				while ( step.IsValid )
				{
					path.Add( new MeshEdge( start.Component, step ) );
					if ( step == startHandle || mesh.GetOppositeHalfEdge( step ) == startHandle )
						break;
					if ( !parent.TryGetValue( step, out step ) )
						break;
				}

				path.Reverse();
				return path;
			}

			mesh.GetEdgeVertices( current, out var vertexA, out var vertexB );

			mesh.GetEdgesConnectedToVertex( vertexA, out var edgesA );
			mesh.GetEdgesConnectedToVertex( vertexB, out var edgesB );

			foreach ( var neighbor in edgesA.Concat( edgesB ) )
			{
				if ( neighbor.IsValid && !mesh.IsEdgeHidden( neighbor ) && !visited.Contains( neighbor ) )
				{
					var oppositeNeighbor = mesh.GetOppositeHalfEdge( neighbor );
					if ( !visited.Contains( oppositeNeighbor ) )
					{
						visited.Add( neighbor );
						visited.Add( oppositeNeighbor );
						parent[neighbor] = current;
						parent[oppositeNeighbor] = current;
						queue.Enqueue( neighbor );
					}
				}
			}
		}

		return null;
	}

	private void UpdateHoverHashMarks( MeshEdge edge )
	{
		MeshEdgeHashMarks.TryCreate( edge, out var marks );
		var world = Gizmo.World;
		if ( marks != default )
			_hoverHashWorld = world;
		else if ( _hoverHashWorld != world )
		{
			_hoverHashRenderable?.Update( world );
			return;
		}

		if ( _hoverHashMarks != marks || _hoverHashColor != EditorPreferences.MeshOverlays.EdgeHover )
		{
			_hoverHashMarks = marks;
			_hoverHashColor = EditorPreferences.MeshOverlays.EdgeHover;
			_hoverHashRenderable?.MarkDirty();
		}
		if ( marks != default )
			_hoverHashRenderable ??= new ToolRenderable( RenderHoverHashMarks ) { ViewDependent = true };
		_hoverHashRenderable?.Update( world, marks != default ? new ToolRenderView( Gizmo.Camera ) : default );
	}

	private void RenderHoverHashMarks( ToolRenderContext context )
	{
		_hoverHashPositions.Clear();
		_hoverHashMarks.AddPositions( context.View, _hoverHashPositions );
		context.Color = _hoverHashColor;
		context.RenderOrder = 20;
		context.DrawScreenLines( CollectionsMarshal.AsSpan( _hoverHashPositions ) );
	}

	private void SelectEdge( MeshEdge edge )
	{
		if ( edge.IsValid() )
		{
			using ( Gizmo.ObjectScope( edge.Component.GameObject, edge.Transform ) )
			{
				using ( Gizmo.Scope( "Edge Hover" ) )
				{
					Gizmo.Draw.IgnoreDepth = true;
					var style = EditorPreferences.MeshOverlays;
					Gizmo.Draw.Color = style.EdgeHover;
					Gizmo.Draw.LineThickness = edge.IsOpen ? style.HighlightWidth * 0.5f : style.HighlightWidth;

					var line = edge.Line;
					Gizmo.Draw.Line( line );

					var textSize = 22 * Gizmo.Settings.GizmoScale * Application.DpiScale;
					var distance = line.Start.Distance( line.End );

					var textScope = new TextRendering.Scope
					{
						Text = $"{distance:0.##}",
						TextColor = Color.White,
						FontSize = textSize,
						FontName = "Roboto Mono",
						FontWeight = 400,
						LineHeight = 1,
						Outline = new TextRendering.Outline() { Color = Color.Black, Enabled = true, Size = 3 }
					};

					Gizmo.Draw.ScreenText( textScope, edge.Transform.PointToWorld( line.Center ), 0 );
				}
			}
		}

		UpdateSelection( edge );
	}

	protected override IEnumerable<IMeshElement> GetAllSelectedElements()
	{
		foreach ( var component in SelectedMeshes )
		{
			foreach ( var edge in component.Mesh.GetVisibleEdgeHandles() )
				yield return new MeshEdge( component, edge );
		}
	}

	public override List<MeshFace> ExtrudeSelection( Vector3 delta = default )
	{
		var groups = Selection.OfType<MeshEdge>()
			.GroupBy( face => face.Component );

		var connectingFaces = new List<MeshFace>();
		if ( !groups.Any() )
			return connectingFaces;

		var selectedEdges = new List<MeshEdge>();

		var components = groups.Select( x => x.Key );

		using ( SceneEditorSession.Active.UndoScope( "Extrude Edges" ).WithComponentChanges( components ).Push() )
		{
			var extrudeWidth = EditorScene.GizmoSettings.GridSpacing * 0.25f;

			foreach ( var group in groups )
			{
				var component = group.Key;
				var mesh = component.Mesh;

				if ( group.Any( x => !x.IsOpen ) )
				{
					var newFaces = new List<FaceHandle>();
					var edges = group.Select( x => x.Handle ).ToList();
					if ( !mesh.BevelEdges( edges, PolygonMesh.BevelEdgesMode.LeaveOriginalEdges, 1, extrudeWidth, 0.0f, null, null, newFaces ) )
						continue;

					foreach ( var edge in edges )
					{
						selectedEdges.Add( new MeshEdge( component, edge ) );
					}

					foreach ( var face in newFaces )
					{
						connectingFaces.Add( new MeshFace( component, face ) );
					}
				}
				else
				{
					var edges = group.Select( x => x.Handle ).ToList();
					if ( !mesh.ExtendEdges( edges, 0.0f, out var newEdges, out var newFaces ) )
						continue;

					foreach ( var face in newFaces )
					{
						connectingFaces.Add( new MeshFace( component, face ) );
					}

					foreach ( var edge in newEdges )
					{
						selectedEdges.Add( new MeshEdge( component, edge ) );
					}
				}
			}
		}

		Selection.Clear();

		foreach ( var edge in selectedEdges )
		{
			Selection.Add( edge );
		}

		CalculateSelectionVertices();
		if ( delta != Vector3.Zero )
			NudgeVertices( delta );

		// A nudge gives the distance to move the new edges by. A drag moves them itself.
		if ( delta != default )
		{
			var vertices = new HashSet<MeshVertex>();

			foreach ( var edge in selectedEdges )
			{
				edge.Component.Mesh.GetEdgeVertices( edge.Handle, out var hVertexA, out var hVertexB );
				vertices.Add( new MeshVertex( edge.Component, hVertexA ) );
				vertices.Add( new MeshVertex( edge.Component, hVertexB ) );
			}

			foreach ( var vertex in vertices )
			{
				var transform = vertex.Transform;
				var position = transform.PointToWorld( vertex.Component.Mesh.GetVertexPosition( vertex.Handle ) ) + delta;
				vertex.Component.Mesh.SetVertexPosition( vertex.Handle, transform.PointToLocal( position ) );
			}
		}

		return connectingFaces;
	}

	protected override IEnumerable<MeshEdge> GetConnectedSelectionElements()
	{
		var unique = new HashSet<MeshEdge>();

		foreach ( var component in SelectedMeshObjects() )
		{
			foreach ( var edge in component.Mesh.HalfEdgeHandles )
			{
				unique.Add( new MeshEdge( component, edge ) );
			}
		}

		foreach ( var face in Selection.OfType<MeshFace>() )
		{
			face.Component.Mesh.GetEdgesConnectedToFace( face.Handle, out var edges );

			foreach ( var edge in edges )
			{
				unique.Add( new MeshEdge( face.Component, edge ) );
			}
		}

		foreach ( var vertex in Selection.OfType<MeshVertex>() )
		{
			vertex.Component.Mesh.GetEdgesConnectedToVertex( vertex.Handle, out var edges );

			foreach ( var edge in edges )
			{
				unique.Add( new MeshEdge( vertex.Component, edge ) );
			}
		}

		return unique;
	}
}
