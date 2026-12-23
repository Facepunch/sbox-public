
using HalfEdgeMesh;

namespace Editor.MeshEditor;

partial class EdgeTool
{
	static bool CanMerge( MeshEdge[] edges )
	{
		if ( edges.Length < 2 || edges.Any( edge => !edge.IsValid ) ) return false;
		if ( edges.All( edge => edge.IsOpen ) ) return true;
		return edges.Length == 2 && SharedQuadEdge( edges[0], edges[1] ).IsValid;
	}

	// Opposite edges of a quad can be joined by collapsing its two sides,
	// even when one or both of the selected edges already have two faces.
	static HalfEdgeHandle SharedQuadEdge( MeshEdge a, MeshEdge b )
	{
		if ( a.Component != b.Component ) return default;
		var edge = a.Handle;
		if ( Matches( edge ) ) return edge;
		return Matches( edge.OppositeEdge ) ? edge.OppositeEdge : default;

		bool Matches( HalfEdgeHandle side )
		{
			if ( !side.Face.IsValid ) return false;
			var opposite = side.NextEdge.NextEdge;
			return opposite.NextEdge.NextEdge == side && (opposite == b.Handle || opposite == b.Handle.OppositeEdge);
		}
	}

	static void MergeAcrossQuad( MeshEdge source, MeshEdge target, bool toLast )
	{
		var edge = SharedQuadEdge( source, target );
		if ( !edge.IsValid ) return;

		// Only commit if both collapses preserve valid topology.
		var component = source.Component;
		var mesh = new PolygonMesh { Transform = component.Mesh.Transform };
		mesh.MergeMesh( component.Mesh, Transform.Zero, out _, out var edges, out _ );
		var first = edges[edge].NextEdge;
		var second = first.NextEdge.NextEdge;
		if ( !mesh.CollapseEdge( first, toLast ? 1 : 0.5f, out var a, out _ ) ||
			!mesh.CollapseEdge( second, toLast ? 0 : 0.5f, out var b, out _ ) )
			return;

		var merged = mesh.FindEdgeConnectingVertices( a, b );
		if ( !merged.IsValid ) return;

		using var undo = SceneEditorSession.Active.UndoScope( "Merge Edges" ).WithComponentChanges( component ).Push();
		component.Mesh = mesh;
		SceneEditorSession.Active.Selection.Set( new MeshEdge( component, merged ) );
	}

	public override Widget CreateToolSidebar()
	{
		return new EdgeSelectionWidget( GetSerializedSelection(), this );
	}

	public class EdgeSelectionWidget : ToolSidebarWidget
	{
		private readonly MeshEdge[] _edges = null;
		private readonly List<IGrouping<MeshComponent, MeshEdge>> _edgeGroups;
		private readonly List<MeshComponent> _components;
		readonly MeshTool _tool;

		[Range( 0, 16 ), Step( 1 ), WideMode]
		private int NumCuts = 1;

		public EdgeSelectionWidget( SerializedObject selection, EdgeTool tool ) : base()
		{
			AddTitle( "Edge Mode", "show_chart" );

			{
				var group = AddGroup( "Move Mode" );
				var row = group.AddRow();
				row.Spacing = 8;
				tool.Tool.CreateMoveModeButtons( row );
			}

			_tool = tool.Tool;

			_edges = selection.Targets
				.OfType<MeshEdge>()
				.ToArray();

			_edgeGroups = _edges.GroupBy( x => x.Component ).ToList();
			_components = _edgeGroups.Select( x => x.Key ).ToList();

			this.AddPivotGroup( tool );
			this.AddPivotButtons( tool, _edges.Length > 0 );

			var slideRow = AddGroup( "Edge Slide" ).AddRow();
			var slide = slideRow.Add( new FloatSlider( this )
			{
				Minimum = -1,
				Maximum = 1,
				Value = 0,
				Enabled = _edges.Length > 0,
				ToolTip = "Slide an edge chain or loop along its neighboring faces"
			}, 1 );
			slide.EditingStarted = () => tool.BeginSlide( _edges );
			slide.OnValueEdited = () => tool.UpdateSlide( slide.Value );
			slide.EditingFinished = () =>
			{
				tool.EndSlide();
				slide.Value = 0;
			};

			{
				var group = AddGroup( "Modify" );

				var row = new Widget { Layout = Layout.Row() };
				row.Layout.Spacing = 4;

				CreateButton( "Dissolve", "meshtools/edge_tool_button/dissolve.png", "mesh.dissolve", Dissolve, CanDissolve(), row.Layout );
				CreateButton( "Collapse", "meshtools/edge_tool_button/collapse.png", "mesh.collapse", Collapse, CanCollapse(), row.Layout );
				CreateButton( "Connect", "meshtools/edge_tool_button/connect_1.png", "mesh.connect", Connect, CanConnect(), row.Layout );
				CreateButton( "Extend", "meshtools/edge_tool_button/extend.png", "mesh.extend", Extend, CanExtend(), row.Layout );

				row.Layout.AddStretchCell();

				group.Add( row );
			}

			{
				var group = AddGroup( "Construct" );

				var row = new Widget { Layout = Layout.Row() };
				row.Layout.Spacing = 4;

				CreateButton( "Merge", "meshtools/edge_tool_button/merge_1.png", "mesh.merge", Merge, CanMerge( _edges ), row.Layout );
				CreateButton( "Merge to Last Edge", "last_page", "mesh.merge-to-last", MergeToLast, _edges.Length == 2 && CanMerge( _edges ), row.Layout );
				CreateButton( "Split", "meshtools/edge_tool_button/split.png", "mesh.split", Split, CanSplit(), row.Layout );
				CreateButton( "Snap Edge to Edge", "meshtools/edge_tool_button/snap_edge_to_edge.png", "mesh.snap-edge-to-edge", SnapEdgeToEdge, _edges.Length == 2, row.Layout );
				CreateButton( "Fill Hole", "meshtools/edge_tool_button/fill_hole.png", "mesh.fill-hole", FillHole, CanFillHole(), row.Layout );
				CreateButton( "Bridge", "meshtools/edge_tool_button/bridge.png", "mesh.bridge-edges", BridgeEdges, CanBridgeEdges(), row.Layout );
				row.Layout.AddStretchCell();

				group.Add( row );
			}

			{
				var group = AddGroup( "Normals" );
				var row = new Widget { Layout = Layout.Row() };
				row.Layout.Spacing = 4;

				CreateButton( "Hard Normals", "meshtools/edge_tool_button/hard_normals.png", "mesh.hard-normals", HardNormals, _edges.Length > 0, row.Layout );
				CreateButton( "Soft Normals", "meshtools/edge_tool_button/soft_normals.png", "mesh.soft-normals", SoftNormals, _edges.Length > 0, row.Layout );
				CreateButton( "Default Normals", "meshtools/edge_tool_button/default_normals.png", "mesh.default-normals", DefaultNormals, _edges.Length > 0, row.Layout );

				row.Layout.AddStretchCell();

				group.Add( row );
			}

			{
				var group = AddGroup( "UV" );
				var row = new Widget { Layout = Layout.Row() };
				row.Layout.Spacing = 4;

				CreateButton( "Weld UVs", "meshtools/edge_tool_button/weld_uvs.png", "mesh.edge-weld-uvs", WeldUVs, _edges.Length > 0, row.Layout );

				row.Layout.AddStretchCell();

				group.Add( row );
			}

			{
				var group = AddGroup( "Selection" );
				var row = new Widget { Layout = Layout.Row() };
				row.Layout.Spacing = 4;

				CreateButton( "Select Loop", "meshtools/edge_tool_button/select_loop.png", "mesh.select-loop", SelectLoop, CanSelectLoop(), row.Layout );
				CreateButton( "Select Ring", "meshtools/edge_tool_button/select_ring.png", "mesh.select-ring", SelectRing, CanSelectRing(), row.Layout );
				CreateButton( "Select Ribs", "meshtools/edge_tool_button/select_ribs.png", "mesh.select-ribs", SelectRibs, CanSelectRibs(), row.Layout );
				CreateButton( "Select Path", "meshtools/edge_tool_button/select_path.png", "mesh.select-path", SelectPath, CanSelectPath(), row.Layout );

				row.Layout.AddStretchCell();

				group.Add( row );
			}

			{
				var group = AddGroup( "Tools" );

				{
					var row = new Widget { Layout = Layout.Row() };
					row.Layout.Spacing = 4;

					CreateButton( "Bevel", "meshtools/edge_tool_button/bevel_1.png", "mesh.edge-bevel", Bevel, CanBevel(), row.Layout );
					CreateButton( "Edge Cut Tool", "meshtools/edge_tool_button/edge_cut_tool_1.png", "mesh.edge-cut-tool", OpenEdgeCutTool, true, row.Layout );
					CreateButton( "Edge Arch", "meshtools/edge_tool_button/edge_arch.png", "mesh.edge-arch-tool", OpenEdgeArchTool, CanArch(), row.Layout );
					CreateButton( "Bridge", "meshtools/face_tool/bridge_1.png", "mesh.bridge-tool", OpenBridgeTool, CanBridgeEdges(), row.Layout );
					var btn = CreateButton( "Extrude Along Path", "meshtools/texture_tool_buttons/justify_bottom.png", "mesh.path-extrude", PathExtrude, CanPathExtrude(), row.Layout );
					btn.ToolTip += "<br/> <br/>Extrude the selected profile edges along a path defined by the selected path edges. Select the profile edges first, then the path edges.";
					row.Layout.AddStretchCell();

					group.Add( row );
				}

				{
					var row = new Widget { Layout = Layout.Row() };
					row.Layout.Spacing = 4;

					var numCutsControl = ControlWidget.Create( this.GetSerialized().GetProperty( nameof( NumCuts ) ) );
					numCutsControl.FixedHeight = Theme.ControlHeight;
					CreateButton( "Quick Bevel", "meshtools/edge_tool_button/quick_bevel.png", "mesh.edge-quick-bevel", QuickBevel, CanBevel(), row.Layout );
					row.Layout.Add( numCutsControl );

					row.Layout.AddStretchCell();

					group.Add( row );
				}
			}

			Layout.AddStretchCell();

			{
				var group = AddGroup( "Visualization" );
				group.Add( ControlSheetRow.Create( tool.GetSerialized().GetProperty( nameof( ShowSelectionBounds ) ) ) );
				group.Add( ControlSheetRow.Create( tool.GetSerialized().GetProperty( nameof( ShowSubdivisionGrid ) ) ) );
			}

			AddShortcuts(
				("Loop Select", "Double Click"),
				("Path Select", "Shift + Double Click"),
				("Lasso Select", "Alt+Shift+Drag"),
				("Lasso Deselect", "Alt+Ctrl+Drag"),
				("Grow Selection", "Numpad +"),
				("Shrink Selection", "Numpad -")
			);
		}

		[Shortcut( "mesh.bridge-tool", "ALT+B", typeof( SceneViewWidget ) )]
		void OpenBridgeTool()
		{
			if ( !CanBridgeEdges() )
				return;

			var tool = new BridgeTool( _edges );
			tool.Manager = _tool.Manager;
			_tool.CurrentTool = tool;
		}

		[Shortcut( "mesh.edge-cut-tool", "C", typeof( SceneViewWidget ) )]
		void OpenEdgeCutTool()
		{
			var tool = new EdgeCutTool( nameof( EdgeTool ) );
			tool.Manager = _tool.Manager;
			_tool.CurrentTool = tool;
		}

		private void SetNormals( PolygonMesh.EdgeSmoothMode mode )
		{
			using ( SceneEditorSession.Active.UndoScope( "Set Normals" )
				.WithComponentChanges( _components )
				.Push() )
			{
				foreach ( var edge in _edges )
					edge.EdgeSmoothing = mode;
			}
		}

		[Shortcut( "mesh.edge-weld-uvs", "CTRL+F", typeof( SceneViewWidget ) )]
		private void WeldUVs()
		{
			if ( _edges.Length < 1 )
				return;

			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Weld UVs" )
				.WithComponentChanges( _components )
				.Push() )
			{
				foreach ( var group in _edgeGroups )
				{
					var component = group.Key;
					var mesh = component.Mesh;
					mesh.AverageEdgeUVs( group.Select( x => x.Handle ).ToList() );
				}
			}
		}

		[Shortcut( "mesh.edge-quick-bevel", "F", typeof( SceneViewWidget ) )]
		private void QuickBevel()
		{
			if ( !CanBevel() )
				return;

			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Quick Bevel Edges" )
				.WithComponentChanges( _components )
				.Push() )
			{
				var selection = SceneEditorSession.Active.Selection;
				var newEdges = new Dictionary<MeshComponent, List<HalfEdgeHandle>>();

				var bevelWidth = EditorScene.GizmoSettings.GridSpacing;
				int steps = NumCuts;
				const float shape = 1.0f;
				const bool softEdges = false;

				foreach ( var group in _edgeGroups )
				{
					var component = group.Key;
					var mesh = component.Mesh;
					var edges = group.Select( x => x.Handle ).ToList();

					var newOuterEdges = new List<HalfEdgeHandle>();
					var newInnerEdges = new List<HalfEdgeHandle>();
					var facesNeedingUVs = new List<FaceHandle>();
					var newFaces = new List<FaceHandle>();

					if ( !mesh.BevelEdges( edges, PolygonMesh.BevelEdgesMode.RemoveClosedEdges, steps, bevelWidth, shape, newOuterEdges, newInnerEdges, newFaces, facesNeedingUVs ) )
						continue;

					var smoothMode = softEdges
						? PolygonMesh.EdgeSmoothMode.Soft
						: PolygonMesh.EdgeSmoothMode.Default;

					foreach ( var edgeHandle in newInnerEdges )
					{
						mesh.SetEdgeSmoothing( edgeHandle, smoothMode );
					}

					foreach ( var hFace in facesNeedingUVs )
					{
						mesh.TextureAlignToGrid( mesh.Transform, hFace );
					}

					mesh.ComputeFaceTextureParametersFromCoordinates( newFaces );

					newEdges[component] = newOuterEdges.Concat( newInnerEdges ).ToList();
				}

				selection.Clear();
				foreach ( var edgeGroup in newEdges )
				{
					foreach ( var edge in edgeGroup.Value )
					{
						selection.Add( new MeshEdge( edgeGroup.Key, edge ) );
					}
				}
			}
		}

		private bool CanBevel()
		{
			return _edges.Length != 0;
		}

		[Shortcut( "mesh.edge-bevel", "ALT+F", typeof( SceneViewWidget ) )]
		private void Bevel()
		{
			if ( !CanBevel() )
				return;

			_tool.CurrentTool = new BevelTool( _edgeGroups ) { Manager = _tool.Manager };
		}

		private static MeshEdge MergeMeshesOfEdges( MeshEdge edgeA, MeshEdge edgeB )
		{
			if ( edgeB.Component != edgeA.Component )
			{
				var meshA = edgeA.Component;
				var meshB = edgeB.Component;

				var transform = meshA.WorldTransform.ToLocal( meshB.WorldTransform );
				meshA.Mesh.MergeMesh( meshB.Mesh, transform, out _, out var newHalfEdges, out _ );

				edgeB = new MeshEdge( meshA, newHalfEdges[edgeB.Handle] );
				meshB.DestroyGameObject();
			}

			return edgeB;
		}

		[Shortcut( "mesh.merge", "M", typeof( SceneViewWidget ) )]
		private void Merge() => MergeEdges( false );

		[Shortcut( "mesh.merge-to-last", "Shift+M", typeof( SceneViewWidget ) )]
		private void MergeToLast() => MergeEdges( true );

		private void MergeEdges( bool toLast )
		{
			if ( !CanMerge( _edges ) || (toLast && _edges.Length != 2) )
				return;

			using var scope = SceneEditorSession.Scope();

			if ( _edges.Length == 2 )
			{
				var edgeA = _edges[0];
				var edgeB = _edges[1];

				if ( !edgeA.IsOpen || !edgeB.IsOpen )
				{
					// Preserve the boundary when merging an interior edge into it.
					MergeAcrossQuad( edgeA, edgeB, toLast || edgeB.IsOpen );
					return;
				}

				// Preserve the parent if one of the selected meshes owns the other.
				var swap = edgeA.Component != edgeB.Component && edgeA.Component.GameObject.IsAncestor( edgeB.Component.GameObject );
				if ( swap ) (edgeA, edgeB) = (edgeB, edgeA);

				var undoScope = SceneEditorSession.Active.UndoScope( "Merge Edges" ).WithComponentChanges( edgeA.Component );

				if ( edgeA.Component != edgeB.Component )
				{
					undoScope = undoScope.WithGameObjectDestructions( edgeB.Component.GameObject );
				}

				using ( undoScope.Push() )
				{
					edgeB = MergeMeshesOfEdges( edgeA, edgeB );
					var mesh = edgeA.Component.Mesh;

					var fraction = toLast ? (swap ? 0f : 1f) : 0.5f;
					if ( mesh.MergeEdges( edgeA.Handle, edgeB.Handle, fraction, out var hEdge ) )
					{
						var selection = SceneEditorSession.Active.Selection;
						selection.Set( new MeshEdge( edgeA.Component, hEdge ) );
					}
				}

				return;
			}

			var target = _components[0];
			var vertexSet = new HashSet<VertexHandle>();
			var vertices = new List<VertexHandle>();

			using ( SceneEditorSession.Active.UndoScope( "Merge Edges" )
				.WithComponentChanges( _components )
				.WithGameObjectDestructions( _components.Skip( 1 ).Select( x => x.GameObject ).ToList() )
				.Push() )
			{
				foreach ( var group in _edgeGroups )
				{
					Dictionary<VertexHandle, VertexHandle> remapVertices = null;
					var sourceMesh = group.Key.Mesh;

					if ( group.Key != target )
					{
						var transform = target.WorldTransform.ToLocal( group.Key.WorldTransform );
						target.Mesh.MergeMesh( sourceMesh, transform, out remapVertices, out _, out _ );
					}

					foreach ( var edge in group )
					{
						sourceMesh.GetEdgeVertices( edge.Handle, out var a, out var b );

						if ( remapVertices != null ) { a = remapVertices[a]; b = remapVertices[b]; }

						if ( vertexSet.Add( a ) ) vertices.Add( a );
						if ( vertexSet.Add( b ) ) vertices.Add( b );
					}

					if ( group.Key != target )
					{
						group.Key.DestroyGameObject();
					}
				}

				var selection = SceneEditorSession.Active.Selection;
				selection.Clear();

				var resultVertices = target.Mesh.MergeVerticesWithinDistance( vertices, 0.1f, false, false, out var finalVertices ) > 0 ? finalVertices : vertices;

				var resultVertexSet = new HashSet<VertexHandle>( resultVertices );
				var addedEdges = new HashSet<int>();
				foreach ( var hVertex in resultVertices )
				{
					target.Mesh.GetEdgesConnectedToVertex( hVertex, out var edges );
					foreach ( var hEdge in edges )
					{
						target.Mesh.GetEdgeVertices( hEdge, out var a, out var b );
						if ( !resultVertexSet.Contains( a ) || !resultVertexSet.Contains( b ) )
							continue;

						var canonical = Math.Min( hEdge.Index, target.Mesh.GetOppositeHalfEdge( hEdge ).Index );
						if ( addedEdges.Add( canonical ) )
							selection.Add( new MeshEdge( target, hEdge ) );
					}
				}
			}
		}

		private bool CanSplit()
		{
			return _edges.Length != 0;
		}

		[Shortcut( "mesh.split", "ALT+N", typeof( SceneViewWidget ) )]
		private void Split()
		{
			if ( !CanSplit() )
				return;

			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Split Edges" )
				.WithComponentChanges( _components )
				.Push() )
			{
				var selection = SceneEditorSession.Active.Selection;
				selection.Clear();

				foreach ( var group in _edgeGroups )
				{
					var mesh = group.Key.Mesh;
					mesh.SplitEdges( group.Select( x => x.Handle ).ToArray(), out var newEdgesA, out var newEdgesB );
					if ( newEdgesA is not null )
					{
						foreach ( var hEdge in newEdgesA )
							selection.Add( new MeshEdge( group.Key, hEdge ) );
					}
					if ( newEdgesB is not null )
					{
						foreach ( var hEdge in newEdgesB )
							selection.Add( new MeshEdge( group.Key, hEdge ) );
					}
				}
			}
		}

		[Shortcut( "editor.delete", "DEL", typeof( SceneViewWidget ) )]
		private void DeleteSelection()
		{
			var groups = _edges.GroupBy( face => face.Component );

			if ( !groups.Any() )
				return;

			var components = groups.Select( x => x.Key ).ToArray();

			using ( SceneEditorSession.Active.UndoScope( "Delete Edges" ).WithComponentChanges( components ).Push() )
			{
				foreach ( var group in groups )
					group.Key.Mesh.RemoveEdges( group.Select( x => x.Handle ) );
			}
		}

		private bool CanConnect()
		{
			return _edges.Length > 1;
		}

		[Shortcut( "mesh.connect", "V", typeof( SceneViewWidget ) )]
		private void Connect()
		{
			if ( !CanConnect() )
				return;

			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Connect Edges" )
				.WithComponentChanges( _components )
				.Push() )
			{
				var selection = SceneEditorSession.Active.Selection;
				selection.Clear();

				foreach ( var group in _edgeGroups )
				{
					var mesh = group.Key.Mesh;
					mesh.ConnectEdges( group.Select( x => x.Handle ).ToArray(), out var newEdges );
					foreach ( var hEdge in newEdges )
						selection.Add( new MeshEdge( group.Key, hEdge ) );

					mesh.ComputeFaceTextureCoordinatesFromParameters();
				}
			}
		}

		private bool CanExtend()
		{
			return _edges.Any( x => x.IsOpen );
		}

		[Shortcut( "mesh.extend", "N", typeof( SceneViewWidget ) )]
		private void Extend()
		{
			if ( !CanExtend() )
				return;

			using var scope = SceneEditorSession.Scope();

			var amount = EditorScene.GizmoSettings.GridSpacing;

			using ( SceneEditorSession.Active.UndoScope( "Extend Edges" )
				.WithComponentChanges( _components )
				.Push() )
			{
				var selection = SceneEditorSession.Active.Selection;
				selection.Clear();

				foreach ( var group in _edgeGroups )
				{
					if ( !group.Key.Mesh.ExtendEdges( group.Select( x => x.Handle ).ToArray(), amount, out var newEdges, out _ ) )
						continue;

					if ( newEdges is not null )
					{
						foreach ( var hEdge in newEdges )
						{
							selection.Add( new MeshEdge( group.Key, hEdge ) );
						}
					}
				}
			}
		}

		[Shortcut( "mesh.bridge-edges", "B", typeof( SceneViewWidget ) )]
		void BridgeEdges()
		{
			if ( !CanBridgeEdges() )
				return;

			using var scope = SceneEditorSession.Scope();

			var groups = _edges.GroupBy( e => e.Component ).ToList();
			if ( groups.Count == 2 && groups[0].Count() != groups[1].Count() )
				return;

			var undo = SceneEditorSession.Active.UndoScope( "Bridge Edges" )
				.WithComponentChanges( groups[0].Key );

			if ( groups.Count == 2 )
				undo = undo.WithGameObjectDestructions( groups[1].Key.GameObject );

			if ( groups.Count == 2 )
			{
				var compA = groups[0].Key;
				var compB = groups[1].Key;

				var meshA = new PolygonMesh();
				meshA.Transform = compA.Mesh.Transform;
				meshA.MergeMesh( compA.Mesh, Transform.Zero, out _, out var remapEdgesA, out _ );
				var meshB = compB.Mesh;

				var edgesA = groups[0].Select( e => remapEdgesA[e.Handle] ).ToList();
				var edgesB = groups[1].Select( e => e.Handle ).ToList();

				var transform = compA.WorldTransform.ToLocal( compB.WorldTransform );
				meshA.MergeMesh( meshB, transform, out _, out var remapEdges, out _ );

				for ( int i = 0; i < edgesB.Count; i++ )
					edgesB[i] = remapEdges[edgesB[i]];

				if ( !meshA.BridgeEdges( edgesA, edgesB ) )
				{
					Log.Warning( "Bridge Edges failed: select two matching open edge lists or loops." );
					return;
				}

				using ( undo.Push() )
				{
					compA.Mesh = meshA;
					compB.DestroyGameObject();
				}

				return;
			}

			using ( undo.Push() )
			{
				var comp = groups[0].Key;
				var mesh = comp.Mesh;

				var edges = groups[0].Select( e => e.Handle ).ToList();

				mesh.FindOpenEdgeIslands( edges, out var fullIslands );

				if ( fullIslands.Count == 2 )
				{
					mesh.BridgeEdges( fullIslands[0], fullIslands[1] );
				}
				else if ( edges.Count == 2 )
				{
					mesh.BridgeEdges( edges[0], edges[1], out _ );
				}
			}
		}
		bool CanBridgeEdges()
		{
			if ( _edges.Length < 2 )
				return false;

			var groups = _edges.GroupBy( e => e.Component ).ToList();
			if ( groups.Count is < 1 or > 2 )
				return false;

			if ( _edges.Any( e => !e.IsValid() || !e.IsOpen ) )
				return false;

			return groups.Count != 2 || groups[0].Count() == groups[1].Count();
		}

		bool CanPathExtrude() => PathExtrudeTool.CanExtrude( _edgeGroups, _edges );

		[Shortcut( "mesh.path-extrude", "ALT+X", typeof( SceneViewWidget ) )]
		void PathExtrude()
		{
			if ( !CanPathExtrude() )
				return;

			var tool = new PathExtrudeTool( _edgeGroups, _edges );
			tool.Manager = _tool.Manager;
			_tool.CurrentTool = tool;
		}

		private bool CanDissolve()
		{
			return _edges.Length != 0;
		}

		[Shortcut( "mesh.dissolve", "Backspace", typeof( SceneViewWidget ) )]
		private void Dissolve()
		{
			if ( !CanDissolve() )
				return;

			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Dissolve Edges" )
				.WithComponentChanges( _components )
				.Push() )
			{
				var selection = SceneEditorSession.Active.Selection;
				selection.Clear();

				foreach ( var group in _edgeGroups )
				{
					var mesh = group.Key.Mesh;
					mesh.DissolveEdges( group.Select( x => x.Handle ).ToArray(), false, PolygonMesh.DissolveRemoveVertexCondition.InteriorOrColinear );
					mesh.ComputeFaceTextureCoordinatesFromParameters();
				}
			}
		}

		private bool CanCollapse()
		{
			return _edges.Length != 0;
		}

		[Shortcut( "mesh.collapse", "SHIFT+O", typeof( SceneViewWidget ) )]
		private void Collapse()
		{
			if ( !CanCollapse() )
				return;

			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Collapse Edges" )
				.WithComponentChanges( _components )
				.Push() )
			{
				var selection = SceneEditorSession.Active.Selection;
				selection.Clear();

				foreach ( var group in _edgeGroups )
				{
					group.Key.Mesh.CollapseEdges( group.Select( x => x.Handle ).ToArray() );
				}
			}
		}

		private bool CanFillHole()
		{
			return _edges.Any( x => x.IsOpen );
		}

		[Shortcut( "mesh.fill-hole", "P", typeof( SceneViewWidget ) )]
		private void FillHole()
		{
			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Fill Hole" )
				.WithComponentChanges( _components )
				.Push() )
			{
				foreach ( var edge in _edges )
				{
					edge.Component.Mesh.CreateFaceInEdgeLoop( edge.Handle, out var _ );
				}
			}
		}

		private bool CanSelectRibs()
		{
			return _edges.Length != 0;
		}

		[Shortcut( "mesh.select-ribs", "CTRL+G", typeof( SceneViewWidget ) )]
		private void SelectRibs()
		{
			if ( !CanSelectRibs() )
				return;

			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Select Edge Ribs" ).Push() )
			{
				var selection = SceneEditorSession.Active.Selection;
				selection.Clear();

				foreach ( var group in _edgeGroups )
				{
					var mesh = group.Key.Mesh;
					if ( mesh is null )
						continue;

					mesh.FindEdgeIslands( group.Select( x => x.Handle ).ToArray(), out var edgeIslands );

					foreach ( var edgeIsland in edgeIslands )
					{
						var numRibs = mesh.FindEdgeRibs( edgeIsland, out var leftEdgeRibs, out var rightEdgeRibs );
						for ( var i = 0; i < numRibs; ++i )
						{
							var leftRib = leftEdgeRibs[i];
							var rightRib = rightEdgeRibs[i];

							foreach ( var rib in leftRib )
								selection.Add( new MeshEdge( group.Key, rib ) );

							foreach ( var rib in rightRib )
								selection.Add( new MeshEdge( group.Key, rib ) );
						}
					}
				}
			}
		}

		private bool CanSelectRing()
		{
			return _edges.Length != 0;
		}

		[Shortcut( "mesh.select-ring", "G", typeof( SceneViewWidget ) )]
		private void SelectRing()
		{
			if ( !CanSelectRing() )
				return;

			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Select Edge Ring" ).Push() )
			{
				var selection = SceneEditorSession.Active.Selection;
				selection.Clear();

				foreach ( var hEdge in _edges )
				{
					if ( !hEdge.IsValid )
						continue;

					hEdge.Component.Mesh.FindEdgeRing( hEdge.Handle, out var edgeRing );
					foreach ( var hNewEdge in edgeRing )
						selection.Add( new MeshEdge( hEdge.Component, hNewEdge ) );
				}
			}
		}

		private bool CanSelectLoop()
		{
			return _edges.Length != 0;
		}

		[Shortcut( "mesh.select-loop", "L", typeof( SceneViewWidget ) )]
		private void SelectLoop()
		{
			if ( !CanSelectLoop() )
				return;

			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Select Edge Loop" ).Push() )
			{
				var selection = SceneEditorSession.Active.Selection;
				selection.Clear();

				foreach ( var group in _edgeGroups )
				{
					group.Key.Mesh.FindEdgeLoopForEdges( group.Select( x => x.Handle ).ToArray(), out var edgeLoop );
					foreach ( var hNewEdge in edgeLoop )
						selection.Add( new MeshEdge( group.Key, hNewEdge ) );
				}
			}
		}

		private bool CanSelectPath()
		{
			return _edges.Length == 2 && _edges[0].Component == _edges[1].Component;
		}

		[Shortcut( "mesh.select-path", "CTRL+L", typeof( SceneViewWidget ) )]
		private void SelectPath()
		{
			if ( !CanSelectPath() )
				return;

			var path = FindShortestEdgePath( _edges[0], _edges[1] );
			if ( path is null || path.Count == 0 )
				return;

			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Select Edge Path" ).Push() )
			{
				var selection = SceneEditorSession.Active.Selection;
				foreach ( var edge in path )
					selection.Add( edge );
			}
		}

		[Shortcut( "mesh.snap-edge-to-edge", "I", typeof( SceneViewWidget ) )]
		private void SnapEdgeToEdge()
		{
			if ( _edges.Length != 2 )
				return;

			var edgeA = _edges[0];
			if ( !edgeA.IsValid() )
				return;

			var edgeB = _edges[1];
			if ( !edgeB.IsValid() )
				return;

			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Snap Edges" )
				.WithComponentChanges( [edgeA.Component, edgeB.Component] )
				.Push() )
			{
				var meshA = edgeA.Component.Mesh;
				var meshB = edgeB.Component.Mesh;

				meshB.GetEdgeVertices( edgeB.Handle, out var hVertexA, out var hVertexB );
				var targetPosA = edgeB.Transform.PointToWorld( meshB.GetVertexPosition( hVertexA ) );
				var targetPosB = edgeB.Transform.PointToWorld( meshB.GetVertexPosition( hVertexB ) );
				var edgeDirB = targetPosB - targetPosA;

				meshA.GetEdgeVertices( edgeA.Handle, out hVertexA, out hVertexB );
				var currentPosA = edgeA.Transform.PointToWorld( meshA.GetVertexPosition( hVertexA ) );
				var currentPosB = edgeA.Transform.PointToWorld( meshA.GetVertexPosition( hVertexB ) );
				var edgeDirA = currentPosB - currentPosA;

				if ( edgeDirA.Dot( edgeDirB ) < 0 )
					(targetPosA, targetPosB) = (targetPosB, targetPosA);

				meshA.SetVertexPosition( hVertexA, edgeA.Transform.PointToLocal( targetPosA ) );
				meshA.SetVertexPosition( hVertexB, edgeA.Transform.PointToLocal( targetPosB ) );
			}
		}

		[Shortcut( "mesh.hard-normals", "H", typeof( SceneViewWidget ) )]
		void HardNormals()
		{
			SetNormals( PolygonMesh.EdgeSmoothMode.Hard );
		}

		[Shortcut( "mesh.soft-normals", "J", typeof( SceneViewWidget ) )]
		void SoftNormals()
		{
			SetNormals( PolygonMesh.EdgeSmoothMode.Soft );
		}

		[Shortcut( "mesh.default-normals", "K", typeof( SceneViewWidget ) )]
		void DefaultNormals()
		{
			SetNormals( PolygonMesh.EdgeSmoothMode.Default );
		}
		private bool CanArch()
		{
			return _edges.Any( x => x.IsOpen );
		}

		[Shortcut( "mesh.edge-arch-tool", "Y", typeof( SceneViewWidget ) )]
		void OpenEdgeArchTool()
		{
			if ( !CanArch() )
				return;

			var edgeGroups = new List<EdgeArchEdges>();

			foreach ( var group in _edgeGroups )
			{
				var component = group.Key;
				var mesh = component.Mesh;

				var originalMesh = new PolygonMesh();
				originalMesh.Transform = mesh.Transform;
				originalMesh.MergeMesh( mesh, Transform.Zero, out _, out var newEdges, out _ );

				var openEdges = group
					.Where( x => x.IsOpen )
					.Select( x => newEdges[x.Handle].Index )
					.ToList();

				if ( openEdges.Count > 0 )
				{
					edgeGroups.Add( new EdgeArchEdges
					{
						Component = component,
						Mesh = originalMesh,
						Edges = openEdges
					} );
				}
			}

			if ( edgeGroups.Count == 0 )
				return;

			var tool = new EdgeArchTool( edgeGroups.ToArray() );
			tool.Manager = _tool.Manager;
			_tool.CurrentTool = tool;
		}

		[Shortcut( "mesh.grow-selection", "KP_ADD", typeof( SceneViewWidget ) )]
		private void GrowSelection()
		{
			if ( _edges.Length == 0 ) return;

			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Grow Selection" )
				.WithComponentChanges( _components )
				.Push() )
			{
				var selection = SceneEditorSession.Active.Selection;
				var newEdges = new HashSet<MeshEdge>();

				foreach ( var edge in _edges )
				{
					if ( !edge.IsValid() )
						continue;

					newEdges.Add( edge );
				}

				foreach ( var edge in _edges )
				{
					if ( !edge.IsValid() )
						continue;

					var mesh = edge.Component.Mesh;

					mesh.GetEdgeVertices( edge.Handle, out var vertexA, out var vertexB );

					mesh.GetEdgesConnectedToVertex( vertexA, out var edgesA );
					mesh.GetEdgesConnectedToVertex( vertexB, out var edgesB );

					foreach ( var adjacentEdge in edgesA.Concat( edgesB ) )
					{
						if ( adjacentEdge.IsValid )
							newEdges.Add( new MeshEdge( edge.Component, adjacentEdge ) );
					}
				}

				selection.Clear();
				foreach ( var edge in newEdges )
				{
					if ( edge.IsValid() )
						selection.Add( edge );
				}
			}
		}

		[Shortcut( "mesh.shrink-selection", "KP_MINUS", typeof( SceneViewWidget ) )]
		private void ShrinkSelection()
		{
			if ( _edges.Length == 0 ) return;

			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Shrink Selection" )
				.WithComponentChanges( _components )
				.Push() )
			{
				var selection = SceneEditorSession.Active.Selection;
				var edgesToKeep = new HashSet<MeshEdge>();

				foreach ( var edge in _edges )
				{
					if ( !edge.IsValid() )
						continue;

					var mesh = edge.Component.Mesh;
					mesh.GetEdgeVertices( edge.Handle, out var vertexA, out var vertexB );

					mesh.GetEdgesConnectedToVertex( vertexA, out var edgesA );
					bool allEdgesASelected = edgesA.All( e =>
						_edges.Any( selectedEdge => selectedEdge.Component == edge.Component && selectedEdge.Handle == e )
					);

					mesh.GetEdgesConnectedToVertex( vertexB, out var edgesB );
					bool allEdgesBSelected = edgesB.All( e =>
						_edges.Any( selectedEdge => selectedEdge.Component == edge.Component && selectedEdge.Handle == e )
					);

					if ( allEdgesASelected && allEdgesBSelected )
					{
						edgesToKeep.Add( edge );
					}
				}

				selection.Clear();
				foreach ( var edge in edgesToKeep )
				{
					if ( edge.IsValid() )
						selection.Add( edge );
				}
			}
		}

		[Shortcut( "mesh.snap-to-grid", "CTRL+B", typeof( SceneViewWidget ) )]
		private void SnapToGrid()
		{
			if ( _edges.Length == 0 )
				return;

			using var scope = SceneEditorSession.Scope();

			var grid = EditorScene.GizmoSettings.GridSpacing;
			if ( grid <= 0 )
				return;

			using ( SceneEditorSession.Active.UndoScope( "Snap Edges To Grid" )
				.WithComponentChanges( _components )
				.Push() )
			{
				foreach ( var group in _edges.GroupBy( e => e.Component ) )
				{
					var component = group.Key;
					var mesh = component.Mesh;

					var uniqueVertices = new HashSet<VertexHandle>();

					foreach ( var edge in group )
					{
						mesh.GetVerticesConnectedToEdge(
							edge.Handle,
							out var hA,
							out var hB
						);

						uniqueVertices.Add( hA );
						uniqueVertices.Add( hB );
					}

					foreach ( var hVertex in uniqueVertices )
					{
						var world = new MeshVertex( component, hVertex ).PositionWorld;

						world = WorkPlane.Snap( WorkPlane.Current, world, grid );

						var local = component.WorldTransform.PointToLocal( world );
						mesh.SetVertexPosition( hVertex, local );
					}
				}
			}
		}

		[Shortcut( "mesh.frame-selection", "SHIFT+A", typeof( SceneViewWidget ) )]
		private void FrameSelection()
		{
			if ( _edges.Length == 0 )
				return;

			var points = new List<Vector3>();

			foreach ( var edge in _edges )
			{
				var mesh = edge.Component.Mesh;

				mesh.GetVerticesConnectedToEdge(
					edge.Handle,
					out var hA,
					out var hB
				);

				points.Add( new MeshVertex( edge.Component, hA ).PositionWorld );
				points.Add( new MeshVertex( edge.Component, hB ).PositionWorld );
			}

			SelectionFrameUtil.FramePoints( points );
		}
	}
}
