
using HalfEdgeMesh;
using System.Text.Json.Nodes;

namespace Editor.MeshEditor;

partial class ObjectSelection
{
	public override Widget CreateToolSidebar()
	{
		return new ObjectSelectionWidget( GetSerializedSelection(), this );
	}

	public partial class ObjectSelectionWidget : ToolSidebarWidget
	{
		readonly MeshComponent[] _meshes;
		readonly ModelRenderer[] _modelRenderers;
		readonly GameObject[] _gos;
		readonly ObjectSelection _tool;

		public ObjectSelectionWidget( SerializedObject so, ObjectSelection tool ) : base()
		{
			_tool = tool;

			AddTitle( "Object Mode", "layers" );

			_meshes = so.Targets.OfType<GameObject>()
				.Select( x => x.GetComponent<MeshComponent>() )
				.Where( x => x.IsValid() )
				.ToArray();

			_modelRenderers = so.Targets.OfType<GameObject>()
				.Select( x => x.GetComponent<ModelRenderer>() )
				.Where( x => x.IsValid() && x.Model.IsValid() && x.Model.HasRenderMeshes() )
				.ToArray();

			_gos = so.Targets.OfType<GameObject>()
				.ToArray();

			{
				var group = AddGroup( "Move Mode" );
				var row = group.AddRow();
				row.Spacing = 8;
				tool.Tool.CreateMoveModeButtons( row );
			}

			{
				var group = AddGroup( "Operations" );

				{
					var grid = Layout.Row();
					grid.Spacing = 4;

					CreateButton( "Set Origin To Pivot", "meshtools/object_selection_buttons/set_origin_to_pivot.png", "mesh.set-origin-to-pivot", SetOriginToPivot, _gos.Length > 0, grid );
					CreateButton( "Center Origin", "meshtools/object_selection_buttons/center_origin.png", "mesh.center-origin", CenterOrigin, _meshes.Length > 0, grid );
					CreateButton( "Merge Meshes", "meshtools/object_selection_buttons/merge_meshes.png", "mesh.merge-meshes", MergeMeshes, _meshes.Length > 1, grid );
					CreateButton( "Merge Meshes By Edge", "meshtools/object_selection_buttons/merge_meshes_by_edge.png", null, MergeMeshesByEdge, _meshes.Length > 1, grid );
					CreateButton( "Separate Mesh Components", "meshtools/object_selection_buttons/separate_mesh_components.png", "mesh.separate-components", SeparateComponents, _meshes.Length > 0, grid );

					grid.AddStretchCell();

					group.Add( grid );
				}

				{
					var grid = Layout.Row();
					grid.Spacing = 4;

					CreateButton( "Flip Faces", "meshtools/face_tool/flip_all_faces.png", "mesh.flip-all-mesh-faces", FlipMesh, _meshes.Length > 0, grid );
					CreateButton( "Remove Bad Geometry", "meshtools/face_tool/remove_bad_faces.png", "mesh.remove-bad-geometry", RemoveBadGeometry, _meshes.Length > 0, grid );
					CreateButton( "Bake Scale", "meshtools/object_selection_buttons/bake_scale.png", "mesh.bake-scale", BakeScale, _meshes.Length > 0, grid );
					CreateButton( "Bake Rotation", "rotate_right", "mesh.bake-rotation", BakeRotation, _meshes.Length > 0, grid );
					CreateButton( "Convert To Mesh", "meshtools/object_selection_buttons/convert_to_mesh.png", "mesh.convert-model-to-mesh", ConvertModelsToMeshes, _modelRenderers.Length > 0, grid );
					CreateButton( "Save To Model", "meshtools/object_selection_buttons/save_to_model.png", null, SaveToModel, _meshes.Length > 0, grid );
					CreateButton( "Export Selected Meshes…", "file_upload", null, () => MeshExportDialog.Show( _meshes ), _meshes.Length > 0, grid );

					grid.AddStretchCell();

					group.Add( grid );
				}
			}

			this.AddPivotButtons( _tool, _gos.Length > 0 );

			{
				var group = AddGroup( "Tools" );

				var grid = Layout.Row();
				grid.Spacing = 4;

				CreateButton( "Clipping Tool", "meshtools/face_tool/clipping_tool.png", "mesh.open-clipping-tool", OpenClippingTool, _meshes.Length > 0, grid );
				CreateButton( "Mirror Tool", "meshtools/object_selection_buttons/mirror_tool.png", "mesh.mirror-tool", OpenMirrorTool, _gos.Length > 0, grid );
				CreateButton( "Boolean Tool", "meshtools/object_selection_buttons/boolean_tool.png", "mesh.boolean-tool", OpenBooleanTool, _meshes.Length == 2, grid );
				this.AddProjectMeshButton( tool, _meshes.Length > 0, grid );

				grid.AddStretchCell();

				group.Add( grid );
			}

			AddDeformers();
			Layout.AddStretchCell();

			{
				var group = AddGroup( "Visualization" );
				group.Add( ControlSheetRow.Create(
					tool.GetSerialized().GetProperty( nameof( ShowSelectionBounds ) )
				) );
			}
		}

		[Shortcut( "mesh.exit-instance", "CTRL+Backspace", typeof( SceneViewWidget ) )]
		void ExitInstance()
		{
			if ( SceneViewWidget.Current?.ExitEditInPlace() != true )
				EditorShortcuts.PassShortcut = true;
		}

		[Shortcut( "mesh.separate-components", "ALT+N", typeof( SceneViewWidget ) )]
		void SeparateComponents()
		{
			if ( _meshes.Length == 0 ) return;

			using var scope = SceneEditorSession.Scope();

			var options = new GameObject.SerializeOptions();

			using ( SceneEditorSession.Active.UndoScope( "Separate Mesh Components" )
				.WithComponentChanges( _meshes )
				.WithGameObjectCreations()
				.WithGameObjectDestructions( _meshes.Select( x => x.GameObject ) )
				.Push() )
			{
				var selection = SceneEditorSession.Active.Selection;
				selection.Clear();

				var newSelection = new List<GameObject>();

				foreach ( var meshComponent in _meshes )
				{
					var mesh = meshComponent.Mesh;
					if ( mesh is null ) continue;

					var allFaces = mesh.FaceHandles.ToList();
					mesh.FindFaceIslands( allFaces, out var islands );

					if ( islands.Count <= 1 )
					{
						newSelection.Add( meshComponent.GameObject );
						continue;
					}

					foreach ( var island in islands )
					{
						var go = new GameObject( meshComponent.GameObject.Name );
						go.WorldTransform = meshComponent.WorldTransform;
						go.IsStatic = meshComponent.GameObject.IsStatic;
						go.MakeNameUnique();

						meshComponent.GameObject.AddSibling( go, false );

						var newMeshComponent = go.Components.Create<MeshComponent>( true );
						var json = meshComponent.Serialize( options );
						SceneUtility.MakeIdGuidsUnique( json as JsonObject );

						newMeshComponent.DeserializeImmediately( json as JsonObject );

						var newMesh = newMeshComponent.Mesh;
						var islandIndices = new HashSet<int>( island.Select( f => f.Index ) );

						var facesToRemove = newMesh.FaceHandles
							.Where( f => !islandIndices.Contains( f.Index ) )
							.ToArray();

						newMesh.RemoveFaces( facesToRemove );

						var bounds = newMesh.CalculateBounds( go.WorldTransform );
						var center = bounds.Center;
						var localCenter = go.WorldTransform.PointToLocal( center );

						newMesh.ApplyTransform( new Transform( -localCenter ) );
						go.WorldPosition = center;

						newMeshComponent.RebuildMesh();

						newSelection.Add( go );
					}

					meshComponent.GameObject.Destroy();
				}

				if ( newSelection.Count > 0 )
				{
					foreach ( var go in newSelection )
						selection.Add( go );
				}
			}
		}

		[Shortcut( "mesh.mirror-tool", "SHIFT+F", typeof( SceneViewWidget ) )]
		void OpenMirrorTool()
		{
			var tool = new MirrorTool( nameof( ObjectSelection ) );
			tool.Manager = _tool.Tool.Manager;
			_tool.Tool.CurrentTool = tool;
		}

		[Shortcut( "mesh.boolean-tool", "", typeof( SceneViewWidget ) )]
		void OpenBooleanTool()
		{
			var tool = new BooleanTool( nameof( ObjectSelection ) );
			tool.Manager = _tool.Tool.Manager;
			_tool.Tool.CurrentTool = tool;
		}

		[Shortcut( "mesh.open-clipping-tool", "SHIFT+X", typeof( SceneViewWidget ) )]
		void OpenClippingTool()
		{
			var tool = new ClipTool();
			tool.Manager = _tool.Tool.Manager;
			_tool.Tool.CurrentTool = tool;
		}

		[Shortcut( "mesh.set-origin-to-pivot", "Ctrl+D", typeof( SceneViewWidget ) )]
		public void SetOriginToPivot()
		{
			using var scope = SceneEditorSession.Scope();

			var session = SceneEditorSession.Active;
			if ( _gos.Length == 1 && session.IsInstance( _gos[0] ) )
			{
				session.SetInstanceOrigin( _gos[0], _tool.Pivot.Position );
				return;
			}

			var boundsObjects = _gos
				.Where( x => x.IsValid() && x.GetComponent<MeshComponent>() is null )
				.ToArray();

			using ( SceneEditorSession.Active.UndoScope( "Set Origin To Pivot" )
				.WithGameObjectChanges( _meshes.Select( x => x.GameObject ).Concat( boundsObjects ), GameObjectUndoFlags.Properties )
				.WithComponentChanges( _meshes.Cast<Component>().Concat( boundsObjects.SelectMany( x => x.Components.GetAll() ) ) )
				.Push() )
			{
				foreach ( var mesh in _meshes )
				{
					SetMeshOrigin( mesh, _tool.Pivot.Position );
				}

				foreach ( var go in boundsObjects )
				{
					SetObjectOrigin( go, _tool.Pivot.Position );
				}
			}
		}

		[Shortcut( "mesh.center-origin", "End", typeof( SceneViewWidget ) )]
		public void CenterOrigin()
		{
			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Center Origin" )
				.WithGameObjectChanges( _meshes.Select( x => x.GameObject ), GameObjectUndoFlags.Properties )
				.WithComponentChanges( _meshes )
				.Push() )
			{
				foreach ( var mesh in _meshes )
				{
					CenterMeshOrigin( mesh );
				}
			}

			_tool.Pivot.Reset();
		}

		[Shortcut( "mesh.bake-scale", "", typeof( SceneViewWidget ) )]
		public void BakeScale()
		{
			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Bake Scale" )
				.WithGameObjectChanges( _meshes.Select( x => x.GameObject ), GameObjectUndoFlags.Properties )
				.WithComponentChanges( _meshes )
				.Push() )
			{
				foreach ( var mesh in _meshes )
				{
					BakeScale( mesh );
				}
			}
		}

		static bool CanBakeRotation( MeshComponent mesh )
		{
			var scale = mesh.WorldScale;
			return mesh.Mesh is not null && scale.x != 0 && scale.y != 0 && scale.z != 0;
		}

		[Shortcut( "mesh.bake-rotation", "", typeof( SceneViewWidget ) )]
		public void BakeRotation()
		{
			// Baking a parent changes its children's local rotation. Process parents first.
			var meshes = _meshes.Where( CanBakeRotation )
				.OrderBy( m => m.GameObject.GetComponentsInParent<MeshComponent>( true ).Count() )
				.ToArray();
			if ( meshes.All( m => m.LocalRotation == Rotation.Identity ) ) return;

			using var scope = SceneEditorSession.Scope();
			var objects = meshes.Select( m => m.GameObject );
			using ( SceneEditorSession.Active.UndoScope( "Bake Rotation" )
				.WithGameObjectChanges( objects.Concat( objects.SelectMany( go => go.Children ) ).Distinct(), GameObjectUndoFlags.Properties )
				.WithComponentChanges( meshes )
				.Push() )
			{
				foreach ( var mesh in meshes )
				{
					if ( mesh.LocalRotation != Rotation.Identity )
						BakeRotation( mesh );
				}
			}

			_tool.Pivot.Reset();
		}

		static void BakeRotation( MeshComponent component )
		{
			var children = component.GameObject.Children.Select( child => (child, child.WorldTransform) ).ToArray();

			// Transform.ToWorld combines parent and local scales before rotating a vertex.
			// Bake in that same space so a non-uniform parent doesn't distort the mesh.
			var scale = component.WorldScale;
			var baked = new PolygonMesh();
			baked.MergeMesh( component.Mesh, new Transform( Vector3.Zero, component.LocalRotation, scale ), out _, out _, out _ );
			baked.Scale( Vector3.One / scale );
			baked.ComputeFaceTextureParametersFromCoordinates();
			component.LocalRotation = Rotation.Identity;
			component.Mesh = baked;

			foreach ( var (child, transform) in children )
				child.WorldTransform = transform;
		}

		[Shortcut( "mesh.flip-all-mesh-faces", "F", typeof( SceneViewWidget ) )]
		public void FlipMesh()
		{
			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Flip Mesh" )
				.WithComponentChanges( _meshes )
				.Push() )
			{
				foreach ( var mesh in _meshes )
				{
					mesh.Mesh.FlipAllFaces();
				}
			}
		}

		[Shortcut( "mesh.flip-horizontal", "CTRL+L", typeof( SceneViewWidget ) )]
		public void FlipHorizontal() => Flip( true );

		[Shortcut( "mesh.flip-vertical", "CTRL+I", typeof( SceneViewWidget ) )]
		public void FlipVertical() => Flip( false );

		/// <summary>
		/// Mirror the selected meshes in place, about the pivot. Like the mirror tool,
		/// but on a fixed axis and without leaving a copy behind.
		/// </summary>
		void Flip( bool horizontal )
		{
			if ( _meshes.Length == 0 ) return;

			var pivot = _tool.Pivot.Position;

			var axis = FlipAxis( horizontal, pivot );
			if ( !axis.HasValue ) return;

			_tool._transformKind = TextureLockTransform.Move;
			var lockTexture = _tool.ShouldLockTexture();

			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( horizontal ? "Flip Horizontal" : "Flip Vertical" )
				.WithComponentChanges( _meshes )
				.Push() )
			{
				foreach ( var component in _meshes )
				{
					MirrorMesh( component, pivot, axis.Value, lockTexture );
				}
			}
		}

		/// <summary>
		/// Horizontal and vertical are relative to how the selection looks from where the
		/// camera is, we build a view basis from the camera to the pivot and take whichever
		/// world axis is closest to the screen's right or up.
		/// </summary>
		static Vector3? FlipAxis( bool horizontal, Vector3 pivot )
		{
			var viewport = SceneViewWidget.Current?.LastSelectedViewportWidget;
			if ( !viewport.IsValid() ) return null;

			var gizmo = viewport.GizmoInstance;
			if ( gizmo is null ) return null;

			using var gizmoScope = gizmo.Push();

			var forward = (pivot - Gizmo.Camera.Position).Normal;

			var rotation = MathF.Abs( forward.Dot( Vector3.Up ) ) > 0.99f || forward.IsNearlyZero()
				? Gizmo.Camera.Rotation
				: Rotation.LookAt( forward, Vector3.Up );

			return NearestAxis( horizontal ? rotation.Right : rotation.Up );
		}

		static Vector3 NearestAxis( Vector3 direction )
		{
			var abs = direction.Abs();

			if ( abs.x >= abs.y && abs.x >= abs.z ) return Vector3.Forward;
			if ( abs.y >= abs.z ) return Vector3.Left;

			return Vector3.Up;
		}

		static void MirrorMesh( MeshComponent component, Vector3 pivot, Vector3 axis, bool lockTexture )
		{
			var mesh = component.Mesh;
			if ( mesh is null ) return;

			var transform = component.WorldTransform;
			var normal = transform.NormalToLocal( axis ).Normal;
			var origin = transform.PointToLocal( pivot );

			foreach ( var handle in mesh.VertexHandles )
			{
				var position = mesh.GetVertexPosition( handle );
				var distance = Vector3.Dot( position - origin, normal );

				mesh.SetVertexPosition( handle, position - normal * distance * 2.0f );
			}

			mesh.FlipAllFaces();

			if ( lockTexture )
			{
				MirrorTextureAxes( mesh, axis.Normal, Vector3.Dot( axis.Normal, pivot ) );
			}
			else
			{
				mesh.ComputeFaceTextureCoordinatesFromParameters();
			}

			component.RebuildMesh();
		}

		static void MirrorTextureAxes( PolygonMesh mesh, Vector3 normal, float distance )
		{
			foreach ( var face in mesh.FaceHandles )
			{
				mesh.GetFaceTextureParameters( face, out var axisU, out var axisV, out var scale );

				mesh.SetFaceTextureParameters( face,
					MirrorTextureAxis( axisU, normal, distance, scale.x ),
					MirrorTextureAxis( axisV, normal, distance, scale.y ),
					scale );
			}
		}

		static Vector4 MirrorTextureAxis( Vector4 axis, Vector3 normal, float distance, float scale )
		{
			var direction = (Vector3)axis;
			var dot = Vector3.Dot( direction, normal );

			var mirrored = direction - normal * dot * 2.0f;
			var offset = axis.w + (scale.AlmostEqual( 0.0f ) ? 0.0f : 2.0f * distance * dot / scale);

			return new Vector4( mirrored, offset );
		}

		[Shortcut( "mesh.remove-bad-geometry", "", typeof( SceneViewWidget ) )]
		public void RemoveBadGeometry()
		{
			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Remove Bad Geometry" )
				.WithComponentChanges( _meshes )
				.Push() )
			{
				foreach ( var mesh in _meshes )
				{
					mesh.Mesh.RemoveBadGeometry();
				}
			}
		}

		[Shortcut( "mesh.convert-model-to-mesh", "CTRL+SHIFT+T", typeof( SceneViewWidget ) )]
		public void ConvertModelsToMeshes()
		{
			if ( _modelRenderers.Length == 0 ) return;

			using var scope = SceneEditorSession.Scope();
			var destroyedComponents = _modelRenderers
				.SelectMany( x => x.GameObject.Components.GetAll().Where( c => c.IsValid() && c is not MeshComponent ) )
				.ToArray();

			using ( SceneEditorSession.Active.UndoScope( "Convert Model(s) To Mesh" )
				.WithComponentChanges( _modelRenderers )
				.WithComponentCreations()
				.WithComponentDestructions( destroyedComponents )
				.WithGameObjectChanges( _modelRenderers.Select( x => x.GameObject ), GameObjectUndoFlags.Properties )
				.Push() )
			{
				var newSelection = new List<GameObject>( _modelRenderers.Length );
				var failed = 0;

				foreach ( var modelRenderer in _modelRenderers )
				{
					if ( !TryBuildMeshFromModel( modelRenderer, out var polygonMesh ) )
					{
						failed++;
						continue;
					}

					var gameObject = modelRenderer.GameObject;
					var meshComponent = gameObject.Components.GetOrCreate<MeshComponent>();
					meshComponent.Mesh = polygonMesh;
					meshComponent.SmoothingAngle = 180.0f;

					meshComponent.RebuildMesh();
					foreach ( var component in gameObject.Components.GetAll().Where( c => c.IsValid() && c != meshComponent ).ToArray() )
					{
						component.Destroy();
					}

					newSelection.Add( gameObject );
				}

				if ( newSelection.Count > 0 )
					SceneEditorSession.Active.Selection.Set( newSelection.ToArray() );

				if ( newSelection.Count == 0 )
				{
					Log.Warning( "Convert To Mesh failed: no usable render mesh data on selected ModelRenderer(s)." );
				}
				else if ( failed > 0 )
				{
					Log.Warning( $"Convert To Mesh partially failed: converted {newSelection.Count}, skipped {failed}." );
				}
			}
		}

		[Shortcut( "mesh.merge-meshes", "M", typeof( SceneViewWidget ) )]
		public void MergeMeshes()
		{
			if ( _meshes.Length < 2 ) return;

			using var scope = SceneEditorSession.Scope();
			var target = MergeTarget( _meshes );
			var sources = _meshes.Where( m => m != target ).ToArray();

			using ( SceneEditorSession.Active.UndoScope( "Merge Meshes" )
				.WithGameObjectDestructions( sources.Select( m => m.GameObject ) )
				.WithComponentChanges( target )
				.Push() )
			{
				MergeInto( target, sources );
				SceneEditorSession.Active.Selection.Set( target.GameObject );
			}
		}

		// Destroying an ancestor would also destroy the result, including the root of a prefab.
		static MeshComponent MergeTarget( IEnumerable<MeshComponent> meshes )
		{
			var target = meshes.First();
			foreach ( var mesh in meshes )
			{
				if ( target.GameObject.IsAncestor( mesh.GameObject ) )
					target = mesh;
			}
			return target;
		}

		static void MergeInto( MeshComponent target, MeshComponent[] sources )
		{
			var mesh = target.Mesh;
			const float tolerance = 0.01f;
			var boundaries = new Dictionary<Vector3Int, List<(HalfEdgeHandle edge, MeshComponent owner)>>();
			var seams = new List<(HalfEdgeHandle a, HalfEdgeHandle b)>();

			// Index open edges by their start. Search all cells touching the opposite
			// endpoint's tolerance box, then check both endpoints before stitching.
			static IEnumerable<Vector3Int> CellsNear( Vector3 point )
			{
				var min = (Vector3Int)(point - tolerance);
				var max = (Vector3Int)(point + tolerance);
				for ( int x = min.x; x <= max.x; x++ )
					for ( int y = min.y; y <= max.y; y++ )
						for ( int z = min.z; z <= max.z; z++ )
							yield return new( x, y, z );
			}

			bool Pair( MeshComponent owner, HalfEdgeHandle edge, Line line )
			{
				foreach ( var cell in CellsNear( line.End ) )
				{
					if ( !boundaries.TryGetValue( cell, out var candidates ) ) continue;
					for ( int i = 0; i < candidates.Count; i++ )
					{
						var other = candidates[i];
						if ( other.owner == owner ) continue;

						var opposite = mesh.GetEdgeLine( other.edge );
						if ( opposite.Start.Distance( line.End ) >= tolerance || opposite.End.Distance( line.Start ) >= tolerance ) continue;

						seams.Add( (other.edge, edge) );
						candidates.RemoveAt( i );
						return true;
					}
				}
				return false;
			}

			void Collect( MeshComponent owner, IEnumerable<HalfEdgeHandle> edges )
			{
				foreach ( var edge in edges )
				{
					if ( edge.Face.IsValid ) continue;

					var line = mesh.GetEdgeLine( edge );
					if ( Pair( owner, edge, line ) ) continue;

					var cell = (Vector3Int)line.Start;
					if ( !boundaries.TryGetValue( cell, out var bucket ) )
						boundaries[cell] = bucket = [];
					bucket.Add( (edge, owner) );
				}
			}

			Collect( target, mesh.HalfEdgeHandles );
			foreach ( var source in sources )
			{
				mesh.MergeMesh( source.Mesh, target.WorldTransform.ToLocal( source.WorldTransform ), out _, out var edges, out _ );
				Collect( source, edges.Values );
			}

			foreach ( var (a, b) in seams )
			{
				if ( a.IsValid && b.IsValid && !a.Face.IsValid && !b.Face.IsValid )
					mesh.MergeEdges( a, b, out _ );
			}

			foreach ( var source in sources )
				source.GameObject.Destroy();

			target.RebuildMesh();
		}

		[Shortcut( "mesh.frame-selection", "SHIFT+A", typeof( SceneViewWidget ) )]
		private void FrameSelection()
		{
			if ( _gos.Length == 0 )
				return;

			var bounds = _gos[0].GetBounds()
				.AddBBox( BBox.FromPositionAndSize( _gos[0].WorldPosition, 16 ) );

			for ( var i = 1; i < _gos.Length; i++ )
			{
				bounds = bounds.AddBBox( _gos[i].GetBounds() );
				bounds = bounds.AddBBox( BBox.FromPositionAndSize( _gos[i].WorldPosition, 16 ) );
			}

			_gos[0].Scene.Editor.FrameTo( bounds );
		}

		[Shortcut( "mesh.select-similar", "CTRL+ALT+O", typeof( SceneViewWidget ) )]
		public void SelectSimilar() => _tool.SelectSimilar();

		public void MergeMeshesByEdge()
		{
			if ( _meshes.Length < 2 ) return;

			var touching = new List<(int a, int b)>();
			for ( int i = 0; i < _meshes.Length; i++ )
			{
				for ( int j = i + 1; j < _meshes.Length; j++ )
				{
					if ( HasTouchingVertices( _meshes[i], _meshes[j], 0.1f ) )
						touching.Add( (i, j) );
				}
			}

			if ( touching.Count == 0 )
				return;

			var parent = Enumerable.Range( 0, _meshes.Length ).ToArray();
			int Find( int x ) => parent[x] == x ? x : parent[x] = Find( parent[x] );
			void Union( int x, int y ) => parent[Find( x )] = Find( y );

			foreach ( var (a, b) in touching )
				Union( a, b );

			var groups = Enumerable.Range( 0, _meshes.Length )
				.GroupBy( Find )
				.Where( g => g.Count() > 1 )
				.Select( g => g.Select( i => _meshes[i] ).ToArray() )
				.ToArray();

			using var scope = SceneEditorSession.Scope();
			var targets = groups.Select( MergeTarget ).ToArray();
			var sources = groups.SelectMany( g => g ).Except( targets ).ToArray();

			using ( SceneEditorSession.Active.UndoScope( "Merge Meshes By Edge" )
				.WithGameObjectDestructions( sources.Select( m => m.GameObject ) )
				.WithComponentChanges( targets )
				.Push() )
			{
				foreach ( var (group, target) in groups.Zip( targets ) )
				{
					foreach ( var source in group )
					{
						if ( source == target ) continue;

						target.Mesh.MergeMesh( source.Mesh, target.WorldTransform.ToLocal( source.WorldTransform ), out _, out _, out _ );
					}

					target.Mesh.MergeVerticesWithinDistance( target.Mesh.VertexHandles.ToList(), 0.01f, true, false, out _ );
					target.Mesh.ComputeFaceTextureCoordinatesFromParameters();
					target.RebuildMesh();
				}

				foreach ( var source in sources )
					source.GameObject.Destroy();

				SceneEditorSession.Active.Selection.Set( targets[0].GameObject );
			}
		}

		static bool HasTouchingVertices( MeshComponent meshA, MeshComponent meshB, float threshold )
		{
			var boundsA = meshA.GetWorldBounds();
			var boundsB = meshB.GetWorldBounds();

			var expandedB = new BBox( boundsB.Mins - threshold, boundsB.Maxs + threshold );

			if ( !boundsA.Overlaps( expandedB ) )
				return false;

			foreach ( var vA in meshA.Mesh.VertexHandles )
			{
				meshA.Mesh.GetVertexPosition( vA, meshA.WorldTransform, out var posA );
				foreach ( var vB in meshB.Mesh.VertexHandles )
				{
					meshB.Mesh.GetVertexPosition( vB, meshB.WorldTransform, out var posB );
					if ( posA.Distance( posB ) < threshold )
						return true;
				}
			}
			return false;
		}

		static void CenterMeshOrigin( MeshComponent meshComponent )
		{
			if ( !meshComponent.IsValid() ) return;

			var mesh = meshComponent.Mesh;
			if ( mesh is null ) return;

			var children = meshComponent.GameObject.Children
				.Select( x => (GameObject: x, Transform: x.WorldTransform) )
				.ToArray();

			var world = meshComponent.WorldTransform;
			var bounds = mesh.CalculateBounds( world );
			var center = bounds.Center;
			var localCenter = world.PointToLocal( center );
			meshComponent.WorldPosition = center;
			meshComponent.Mesh.ApplyTransform( new Transform( -localCenter ) );
			meshComponent.RebuildMesh();

			foreach ( var child in children )
			{
				child.GameObject.WorldTransform = child.Transform;
			}
		}

		static void SetMeshOrigin( MeshComponent meshComponent, Vector3 origin )
		{
			if ( !meshComponent.IsValid() ) return;

			var mesh = meshComponent.Mesh;
			if ( mesh is null ) return;

			var world = meshComponent.WorldTransform;
			var localCenter = world.PointToLocal( origin );
			meshComponent.Mesh.ApplyTransform( new Transform( -localCenter ) );
			meshComponent.WorldPosition = origin;
			meshComponent.RebuildMesh();
		}

		static void SetObjectOrigin( GameObject go, Vector3 origin )
		{
			if ( !go.IsValid() ) return;

			var oldTransform = go.WorldTransform;
			go.WorldPosition = origin;
			var newTransform = go.WorldTransform;

			foreach ( var component in go.Components.GetAll() )
			{
				var serialized = component.GetSerialized();
				if ( serialized is null ) continue;

				foreach ( var prop in serialized.Where( p => p.PropertyType == typeof( BBox ) && p.IsEditable ) )
				{
					var bounds = prop.GetValue<BBox>();

					var worldMins = oldTransform.PointToWorld( bounds.Mins );
					var worldMaxs = oldTransform.PointToWorld( bounds.Maxs );

					prop.SetValue( new BBox(
						newTransform.PointToLocal( worldMins ),
						newTransform.PointToLocal( worldMaxs ) ) );
				}
			}
		}

		static void BakeScale( MeshComponent meshComponent )
		{
			if ( !meshComponent.IsValid() ) return;

			var scale = meshComponent.WorldScale;
			meshComponent.WorldScale = 1.0f;
			meshComponent.Mesh.Scale( scale );
			meshComponent.Mesh.ComputeFaceTextureParametersFromCoordinates();
			meshComponent.RebuildMesh();
		}

		void SaveToModel()
		{
			if ( _meshes.Length == 0 ) return;

			var targetPath = EditorUtility.SaveFileDialog( "Create Model..", "vmdl", "" );
			if ( targetPath is null ) return;

			EditorUtility.CreateModelFromMeshComponents( _meshes, targetPath );
		}

		static bool TryBuildMeshFromModel( ModelRenderer renderer, out PolygonMesh polygonMesh )
		{
			return TryBuildMeshFromRenderData( renderer, out polygonMesh );
		}

		static bool TryBuildMeshFromRenderData( ModelRenderer renderer, out PolygonMesh polygonMesh )
		{
			polygonMesh = null;
			if ( !renderer.IsValid() || !renderer.Model.IsValid() || !renderer.Model.HasRenderMeshes() )
				return false;

			var vertices = renderer.Model.GetVertices();
			var indices = renderer.Model.GetIndices();
			if ( vertices is null || indices is null || vertices.Length == 0 || indices.Length < 3 )
				return false;

			polygonMesh = new PolygonMesh
			{
				Transform = renderer.WorldTransform
			};

			var mesh = polygonMesh;

			var hasAnyFaces = false;
			var vertexMap = new Dictionary<(int, int, int), VertexHandle>( vertices.Length );
			var cornerNormals = new Dictionary<(FaceHandle, VertexHandle), Vector3>( vertices.Length );
			var usedDrawCalls = false;
			var materialSlots = renderer.Model.Materials;

			// Compiled models split vertices at every normal, uv and material seam. Weld them back by
			// position so the mesh is manifold again, otherwise every edge stays open and reads as hard.
			VertexHandle GetOrAddVertex( int index )
			{
				const float weldScale = 10000.0f;

				var position = vertices[index].Position;
				var key = ((int)MathF.Round( position.x * weldScale ),
					(int)MathF.Round( position.y * weldScale ),
					(int)MathF.Round( position.z * weldScale ));

				if ( !vertexMap.TryGetValue( key, out var handle ) )
				{
					handle = mesh.AddVertex( position );
					vertexMap[key] = handle;
				}

				return handle;
			}

			FaceHandle AddTriangle( int ia, int ib, int ic )
			{
				var va = GetOrAddVertex( ia );
				var vb = GetOrAddVertex( ib );
				var vc = GetOrAddVertex( ic );

				if ( va == vb || vb == vc || vc == va )
					return FaceHandle.Invalid;

				var face = mesh.AddFace( new[] { va, vb, vc } );

				// Welding made this corner non-manifold, keep the triangle as its own island rather than dropping it
				if ( !face.IsValid )
				{
					va = mesh.AddVertex( vertices[ia].Position );
					vb = mesh.AddVertex( vertices[ib].Position );
					vc = mesh.AddVertex( vertices[ic].Position );

					face = mesh.AddFace( new[] { va, vb, vc } );
					if ( !face.IsValid )
						return face;
				}

				cornerNormals[(face, va)] = vertices[ia].Normal;
				cornerNormals[(face, vb)] = vertices[ib].Normal;
				cornerNormals[(face, vc)] = vertices[ic].Normal;

				return face;
			}

			for ( int drawCall = 0; drawCall < materialSlots.Length; drawCall++ )
			{
				var indexStart = renderer.Model.GetIndexStart( drawCall );
				var indexCount = renderer.Model.GetIndexCount( drawCall );
				var baseVertex = renderer.Model.GetBaseVertex( drawCall );
				if ( indexCount < 3 || indexStart < 0 )
					continue;

				var material = ResolveRenderMaterial( renderer, drawCall );
				usedDrawCalls = true;

				var end = Math.Min( indices.Length, indexStart + indexCount );
				for ( int i = indexStart; i + 2 < end; i += 3 )
				{
					var ia = baseVertex + (int)indices[i];
					var ib = baseVertex + (int)indices[i + 1];
					var ic = baseVertex + (int)indices[i + 2];

					if ( ia < 0 || ib < 0 || ic < 0 || ia >= vertices.Length || ib >= vertices.Length || ic >= vertices.Length )
						continue;

					var face = AddTriangle( ia, ib, ic );
					if ( !face.IsValid )
						continue;

					polygonMesh.SetFaceTextureCoords( face, new[]
					{
						new Vector2( vertices[ia].TexCoord0.x, vertices[ia].TexCoord0.y ),
						new Vector2( vertices[ib].TexCoord0.x, vertices[ib].TexCoord0.y ),
						new Vector2( vertices[ic].TexCoord0.x, vertices[ic].TexCoord0.y )
					} );

					if ( material is not null )
						polygonMesh.SetFaceMaterial( face, material );

					hasAnyFaces = true;
				}
			}

			if ( !hasAnyFaces && !usedDrawCalls )
			{
				var material = ResolveRenderMaterial( renderer, 0 );

				for ( int i = 0; i + 2 < indices.Length; i += 3 )
				{
					var ia = (int)indices[i];
					var ib = (int)indices[i + 1];
					var ic = (int)indices[i + 2];

					if ( ia < 0 || ib < 0 || ic < 0 || ia >= vertices.Length || ib >= vertices.Length || ic >= vertices.Length )
						continue;

					var face = AddTriangle( ia, ib, ic );
					if ( !face.IsValid )
						continue;

					polygonMesh.SetFaceTextureCoords( face, new[]
					{
						new Vector2( vertices[ia].TexCoord0.x, vertices[ia].TexCoord0.y ),
						new Vector2( vertices[ib].TexCoord0.x, vertices[ib].TexCoord0.y ),
						new Vector2( vertices[ic].TexCoord0.x, vertices[ic].TexCoord0.y )
					} );

					if ( material is not null )
						polygonMesh.SetFaceMaterial( face, material );

					hasAnyFaces = true;
				}
			}

			if ( !hasAnyFaces )
			{
				polygonMesh = null;
				return false;
			}

			// Compiled models only carry smoothing as normal discontinuities across their split
			// vertices, so classify each shared edge by comparing the source normals either side.
			RestoreEdgeSmoothing();

			polygonMesh.ComputeFaceTextureParametersFromCoordinates();

			return true;

			void RestoreEdgeSmoothing()
			{
				const float smoothTolerance = 0.9999f;

				foreach ( var hFace in mesh.FaceHandles )
				{
					mesh.GetFaceVerticesConnectedToFace( hFace, out var hEdges );

					foreach ( var hEdge in hEdges )
					{
						var hOpposite = hEdge.OppositeEdge;
						if ( !hOpposite.IsValid )
							continue;

						var hOtherFace = hOpposite.Face;
						if ( !hOtherFace.IsValid )
							continue;

						if ( !mesh.GetVerticesConnectedToEdge( hEdge, hFace, out var vA, out var vB ) )
							continue;

						if ( !cornerNormals.TryGetValue( (hFace, vA), out var nearA ) ) continue;
						if ( !cornerNormals.TryGetValue( (hFace, vB), out var nearB ) ) continue;
						if ( !cornerNormals.TryGetValue( (hOtherFace, vA), out var farA ) ) continue;
						if ( !cornerNormals.TryGetValue( (hOtherFace, vB), out var farB ) ) continue;

						var smooth = nearA.Dot( farA ) > smoothTolerance && nearB.Dot( farB ) > smoothTolerance;
						var mode = smooth ? PolygonMesh.EdgeSmoothMode.Soft : PolygonMesh.EdgeSmoothMode.Hard;

						mesh.SetEdgeSmoothing( hEdge, mode );
						mesh.SetEdgeSmoothing( hOpposite, mode );
					}
				}
			}
		}

		static Material ResolveRenderMaterial( ModelRenderer renderer, int drawCall )
		{
			if ( renderer.MaterialOverride is not null )
				return renderer.MaterialOverride;

			var overrideMaterial = renderer.Materials.GetOverride( drawCall );
			if ( overrideMaterial is not null )
				return overrideMaterial;

			var originalMaterial = renderer.Materials.GetOriginal( drawCall );
			if ( originalMaterial is not null )
				return originalMaterial;

			return renderer.Model.Materials.ElementAtOrDefault( drawCall );
		}

	}
}
