using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace SceneTests.Components;

[TestClass]
public class MeshComponentBuildTests
{
	Surface _previousSurface;
	bool _installedSurface;

	[TestInitialize]
	public void Initialize()
	{
		if ( Surface.FindByName( "default" ) is not null ) return;

		Surface.All.TryGetValue( 0, out _previousSurface );
		var surface = new Surface();
		surface.RegisterWeakResourceId( "surfaces/default.surface" );
		Surface.All[0] = surface;
		_installedSurface = true;
	}

	[TestCleanup]
	public void Cleanup()
	{
		if ( !_installedSurface ) return;
		if ( _previousSurface is not null )
			Surface.All[0] = _previousSurface;
		else
			Surface.All.Remove( 0 );
	}

	static PolygonMesh CreateBox( float size = 16 )
	{
		var mesh = new PolygonMesh();
		var vertices = new[]
		{
			mesh.AddVertex( new Vector3( 0, 0, 0 ) ),
			mesh.AddVertex( new Vector3( size, 0, 0 ) ),
			mesh.AddVertex( new Vector3( size, size, 0 ) ),
			mesh.AddVertex( new Vector3( 0, size, 0 ) ),
			mesh.AddVertex( new Vector3( 0, 0, size ) ),
			mesh.AddVertex( new Vector3( size, 0, size ) ),
			mesh.AddVertex( new Vector3( size, size, size ) ),
			mesh.AddVertex( new Vector3( 0, size, size ) )
		};
		mesh.AddFace( vertices[0], vertices[3], vertices[2], vertices[1] );
		mesh.AddFace( vertices[4], vertices[5], vertices[6], vertices[7] );
		mesh.AddFace( vertices[0], vertices[1], vertices[5], vertices[4] );
		mesh.AddFace( vertices[1], vertices[2], vertices[6], vertices[5] );
		mesh.AddFace( vertices[2], vertices[3], vertices[7], vertices[6] );
		mesh.AddFace( vertices[3], vertices[0], vertices[4], vertices[7] );
		return mesh;
	}

	static Mesh[] RenderMeshes( PolygonMesh mesh )
	{
		var submeshes = (IEnumerable)typeof( PolygonMesh ).GetField( "_submeshes", BindingFlags.Instance | BindingFlags.NonPublic ).GetValue( mesh );
		return submeshes.Cast<object>().Select( x => (Mesh)x.GetType().GetProperty( "Mesh" ).GetValue( x ) ).ToArray();
	}

	static List<PolygonMesh.MeshVertex>[] SubmeshVertices( PolygonMesh mesh )
	{
		var submeshes = (IEnumerable)typeof( PolygonMesh ).GetField( "_submeshes", BindingFlags.Instance | BindingFlags.NonPublic ).GetValue( mesh );
		return submeshes.Cast<object>().Select( x => (List<PolygonMesh.MeshVertex>)x.GetType().GetField( "Vertices" ).GetValue( x ) ).ToArray();
	}

	static void AssertCollision( MeshComponent component, MeshComponent.CollisionType collision )
	{
		Assert.IsNotNull( component.Model );
		Assert.IsTrue( component.Model.MeshCount > 0 );
		var parts = component.Model.Physics?.Parts ?? [];
		Assert.AreEqual( collision == MeshComponent.CollisionType.Mesh ? 1 : 0, parts.Sum( p => p.Meshes.Count ) );
		Assert.AreEqual( collision == MeshComponent.CollisionType.Hull ? 1 : 0, parts.Sum( p => p.Hulls.Count ) );
		Assert.AreEqual( collision == MeshComponent.CollisionType.None ? 0 : 1, component.Shapes.Count );
		Assert.IsTrue( component.Shapes.All( s => collision == MeshComponent.CollisionType.Mesh ? s.IsMeshShape : s.IsHullShape ) );
		Assert.IsTrue( component.Model.Trace.Ray( new Vector3( 8, 8, 32 ), new Vector3( 8, 8, -16 ) ).Run().Hit );
	}

	[TestMethod]
	[DataRow( MeshComponent.CollisionType.None, false )]
	[DataRow( MeshComponent.CollisionType.Mesh, false )]
	[DataRow( MeshComponent.CollisionType.Hull, false )]
	[DataRow( MeshComponent.CollisionType.None, true )]
	[DataRow( MeshComponent.CollisionType.Mesh, true )]
	[DataRow( MeshComponent.CollisionType.Hull, true )]
	public void BatchedEnableBuildsOnlyFinalMeshAndCollision( MeshComponent.CollisionType collision, bool hasRigidbody )
	{
		var scene = Scene.CreateEditorScene();
		try
		{
			using var scope = scene.Push();
			MeshComponent component;
			var discarded = CreateBox( 32 );
			var selected = CreateBox();
			Model enabledModel = null;
			using ( CallbackBatch.Batch() )
			{
				var gameObject = scene.CreateObject();
				if ( hasRigidbody )
					gameObject.AddComponent<Rigidbody>();
				component = gameObject.AddComponent<MeshComponent>();
				Assert.IsTrue( component.Active );
				Assert.IsFalse( component.PhysicsBody.IsValid() );
				component.Mesh = discarded;
				component.Mesh = selected;
				component.Collision = collision;
				component.OnComponentEnabled = () => enabledModel = component.Model;
				Assert.IsNull( component.Model );
				Assert.AreEqual( 0, component.Shapes.Count );
				Assert.IsTrue( discarded.IsDirty );
				Assert.IsTrue( selected.IsDirty );
			}
			AssertCollision( component, collision );
			Assert.IsTrue( discarded.IsDirty );
			Assert.IsFalse( selected.IsDirty );
			Assert.AreSame( enabledModel, component.Model );
			component.RebuildMesh();
			Assert.AreSame( enabledModel, component.Model );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void CollisionMeshSharesVerticesBetweenFaces()
	{
		var scene = Scene.CreateEditorScene();
		try
		{
			using var scope = scene.Push();
			var component = scene.CreateObject().AddComponent<MeshComponent>();
			component.Collision = MeshComponent.CollisionType.Mesh;
			component.Mesh = CreateBox();

			AssertCollision( component, MeshComponent.CollisionType.Mesh );
			var part = component.Model.Physics.Parts.Single().Meshes.Single();
			Assert.AreEqual( 8, part.GetVertices().Length );
			Assert.AreEqual( 36, part.GetIndices().Length );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// Bodies used to catch on the seams between faces and get kicked off a smooth slide.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void BodySlidesSmoothlyOverCurvedMesh( bool sphere )
	{
		const float radius = 512;
		const int rows = 48;
		const int columns = 8;
		const float width = 32;

		// A quarter pipe, falling from the left and flattening out to the right
		var mesh = new PolygonMesh();
		var vertices = new HalfEdgeMesh.VertexHandle[rows + 1, columns + 1];
		for ( int row = 0; row <= rows; row++ )
		{
			var angle = MathF.PI * 0.5f * row / rows;
			for ( int column = 0; column <= columns; column++ )
				vertices[row, column] = mesh.AddVertex( new Vector3( -radius * MathF.Cos( angle ), (column - columns * 0.5f) * width, radius - radius * MathF.Sin( angle ) ) );
		}
		for ( int row = 0; row < rows; row++ )
			for ( int column = 0; column < columns; column++ )
				mesh.AddFace( vertices[row, column], vertices[row + 1, column], vertices[row + 1, column + 1], vertices[row, column + 1] );

		var scene = new Scene();
		try
		{
			using var scope = scene.Push();
			var component = scene.CreateObject().AddComponent<MeshComponent>();
			component.Collision = MeshComponent.CollisionType.Mesh;
			component.Mesh = mesh;
			component.Enabled = false;
			component.Enabled = true;
			Assert.AreEqual( 1, component.Shapes.Count );

			const float size = 16;
			var world = scene.PhysicsWorld;
			world.Gravity = new Vector3( 0, 0, -800 );
			var center = new Vector3( 0, 0, radius );
			var start = MathF.PI * 0.15f;
			var body = new PhysicsBody( world )
			{
				BodyType = PhysicsBodyType.Dynamic,
				Position = center + new Vector3( -MathF.Cos( start ), 0, -MathF.Sin( start ) ) * (radius - size - 1),
				Rotation = Rotation.FromPitch( 90 - start.RadianToDegree() ),
				GravityEnabled = true
			};
			var shape = sphere ? body.AddSphereShape( Vector3.Zero, size ) : body.AddBoxShape( Vector3.Zero, Rotation.Identity, size );
			shape.Friction = 0;

			float kick = 0;
			for ( int step = 0; step < 200 && body.Position.x < -radius * 0.5f; step++ )
			{
				world.Step( 1f / 100 );
				var normal = (center - body.Position).WithY( 0 ).Normal;
				kick = MathF.Max( kick, body.Velocity.Dot( normal ) );
			}

			Assert.IsTrue( body.Position.x >= -radius * 0.5f, $"Body didn't slide down: position {body.Position}, velocity {body.Velocity}" );
			Assert.IsTrue( kick < 10, $"Body was kicked off the surface at {kick}" );
			Assert.IsTrue( body.AngularVelocity.Length < 5, $"Body was spun by the surface: {body.AngularVelocity}" );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// Standalone exports used to ship no surfaces, which threw in AddSurface and left every mesh without a model.
	/// </summary>
	[TestMethod]
	public void BuildsWithoutAnySurfacesLoaded()
	{
		var surfaces = Surface.All.ToArray();
		Surface.All.Clear();

		var scene = Scene.CreateEditorScene();
		try
		{
			using var scope = scene.Push();
			var component = scene.CreateObject().AddComponent<MeshComponent>();
			component.Mesh = CreateBox();
			component.Collision = MeshComponent.CollisionType.Mesh;

			AssertCollision( component, MeshComponent.CollisionType.Mesh );
		}
		finally
		{
			scene.Destroy();

			foreach ( var (index, surface) in surfaces )
				Surface.All[index] = surface;
		}
	}

	/// <summary>
	/// A mesh is on the update list in the editor only. In play an OnComponentUpdate action set on one after it's enabled
	/// still puts it on, and takes it off again when cleared.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void MeshUpdatesInPlayOnlyForItsAction( bool editor )
	{
		var scene = editor ? Scene.CreateEditorScene() : new Scene();
		try
		{
			using var scope = scene.Push();
			var mesh = scene.CreateObject().AddComponent<MeshComponent>();
			mesh.Mesh = CreateBox();

			Assert.IsInstanceOfType<Sandbox.Internal.IUpdateSubscriber>( mesh );
			Assert.AreEqual( editor, scene.updateComponents.Contains( mesh ) );
			if ( editor ) return;

			var calls = 0;
			mesh.OnComponentUpdate = () => calls++;
			Assert.IsTrue( scene.updateComponents.Contains( mesh ) );
			scene.GameTick();
			Assert.AreEqual( 1, calls );

			mesh.OnComponentUpdate = null;
			Assert.IsFalse( scene.updateComponents.Contains( mesh ) );
			scene.GameTick();
			Assert.AreEqual( 1, calls );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// A prefab's root components live on the scene itself, which has no Root.
	/// </summary>
	[TestMethod]
	public void MeshOnSceneObjectBuildsInEditor()
	{
		var scene = Scene.CreateEditorScene();
		try
		{
			using var scope = scene.Push();

			var mesh = scene.AddComponent<MeshComponent>();
			mesh.Mesh = CreateBox();

			Assert.IsNotNull( mesh.Model );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	[DataRow( true, true )]
	[DataRow( true, false )]
	[DataRow( false, true )]
	[DataRow( false, false )]
	public void ParentRigidbodyEnableOrderPreservesCollision( bool editor, bool rigidbodyFirst )
	{
		var scene = editor ? Scene.CreateEditorScene() : new Scene();
		try
		{
			using var scope = scene.Push();
			MeshComponent component;
			using ( CallbackBatch.Batch() )
			{
				var parent = scene.CreateObject();
				if ( rigidbodyFirst )
					parent.AddComponent<Rigidbody>();
				var child = scene.CreateObject();
				child.Parent = parent;
				component = child.AddComponent<MeshComponent>();
				component.Mesh = CreateBox();
				component.Collision = MeshComponent.CollisionType.Hull;
				if ( !rigidbodyFirst )
					parent.AddComponent<Rigidbody>();
				Assert.IsNull( component.Model );
			}

			AssertCollision( component, MeshComponent.CollisionType.Hull );
			var model = component.Model;
			component.Enabled = false;
			component.Enabled = true;
			Assert.AreSame( model, component.Model );
			AssertCollision( component, MeshComponent.CollisionType.Hull );
			component.Collision = MeshComponent.CollisionType.None;
			AssertCollision( component, MeshComponent.CollisionType.None );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void CollisionChangesReuseRenderMeshes()
	{
		var scene = new Scene();
		try
		{
			using var scope = scene.Push();
			var component = scene.CreateObject().AddComponent<MeshComponent>( false );
			component.Mesh = CreateBox();
			component.Enabled = true;
			var renderMeshes = RenderMeshes( component.Mesh );
			Assert.IsTrue( renderMeshes.Length > 0 && renderMeshes.All( m => m is not null ) );
			foreach ( var collision in new[] { MeshComponent.CollisionType.Mesh, MeshComponent.CollisionType.Hull, MeshComponent.CollisionType.None, MeshComponent.CollisionType.Mesh } )
			{
				component.Collision = collision;
				AssertCollision( component, collision );
				CollectionAssert.AreEqual( renderMeshes, RenderMeshes( component.Mesh ) );
				Assert.IsFalse( component.Mesh.IsDirty );
			}

			component.HideInGame = true;
			component.Collision = MeshComponent.CollisionType.Hull;
			AssertCollision( component, MeshComponent.CollisionType.Hull );
			Assert.IsFalse( scene.SceneWorld.SceneObjects.Any( x => x.Component == component && x.IsValid() ) );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void HideInGameRestoresPaintedModel()
	{
		var scene = new Scene();
		try
		{
			using var scope = scene.Push();
			var component = scene.CreateObject().AddComponent<MeshComponent>( false );
			component.Mesh = CreateBox();
			component.Enabled = true;

			component.Enabled = false;
			var mesh = component.Mesh;
			mesh.SetVertexColor( mesh.GetFaceEdges( mesh.TriangleToFace( 0 ) )[0], Color.Red );
			component.Enabled = true;

			Model VisibleModel() => scene.SceneWorld.SceneObjects.Single( x => x.IsValid() && x.Component == component ).Model;
			var painted = VisibleModel();
			Assert.AreNotSame( component.Model, painted );
			component.HideInGame = true;
			component.HideInGame = false;
			Assert.AreSame( painted, VisibleModel() );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void EditorHideInGameTagsSceneObject()
	{
		var scene = Scene.CreateEditorScene();
		try
		{
			using var scope = scene.Push();
			var component = scene.CreateObject().AddComponent<MeshComponent>();
			component.Mesh = CreateBox();
			var so = scene.SceneWorld.SceneObjects.Single( x => x.Component == component && x.IsValid() );
			Assert.IsFalse( so.Tags.Has( MeshComponent.HideInGameTag ) );

			component.HideInGame = true;
			Assert.IsTrue( so.Tags.Has( MeshComponent.HideInGameTag ) );

			component.GameObject.Tags.Add( "test" );
			Assert.IsTrue( so.Tags.Has( "test" ) );
			Assert.IsTrue( so.Tags.Has( MeshComponent.HideInGameTag ) );
			Assert.IsFalse( component.GameObject.Tags.Has( MeshComponent.HideInGameTag ) );

			component.HideInGame = false;
			Assert.IsFalse( so.Tags.Has( MeshComponent.HideInGameTag ) );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void EditorReplacementRemovalAndReenable()
	{
		var scene = Scene.CreateEditorScene();
		try
		{
			using var scope = scene.Push();
			var component = scene.CreateObject().AddComponent<MeshComponent>();
			component.Mesh = CreateBox();
			AssertCollision( component, MeshComponent.CollisionType.Mesh );
			var previous = component.Model;
			component.Mesh = CreateBox();
			Assert.AreNotSame( previous, component.Model );
			AssertCollision( component, MeshComponent.CollisionType.Mesh );

			component.Mesh = null;
			Assert.IsNull( component.Model );
			Assert.AreEqual( 0, component.Shapes.Count );
			Assert.IsFalse( scene.SceneWorld.SceneObjects.Any( x => x.Component == component && x.IsValid() ) );

			component.Enabled = false;
			var mesh = CreateBox();
			component.Mesh = mesh;
			component.Collision = MeshComponent.CollisionType.Hull;
			Assert.IsNull( component.Model );
			Assert.IsTrue( mesh.IsDirty );
			component.Enabled = true;
			AssertCollision( component, MeshComponent.CollisionType.Hull );

			var state = component.GameObject.Serialize();
			state["Components"].AsArray()[0]["Mesh"] = Json.ParseToJsonObject( Json.Serialize( CreateBox( 24 ) ) );
			using ( CallbackBatch.Batch() )
				component.GameObject.Deserialize( state, new GameObject.DeserializeOptions { IsRefreshing = true } );
			Assert.IsFalse( component.Mesh.IsDirty );
			Assert.AreEqual( 24f, component.Model.Bounds.Maxs.x, 0.01f );
			AssertCollision( component, MeshComponent.CollisionType.Hull );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void RuntimeReplacementStillWaitsForEnable()
	{
		var scene = new Scene();
		try
		{
			using var scope = scene.Push();
			var component = scene.CreateObject().AddComponent<MeshComponent>( false );
			var original = CreateBox();
			component.Mesh = original;
			component.Enabled = true;
			var model = component.Model;
			var replacement = CreateBox( 24 );
			component.Mesh = replacement;
			component.RebuildMesh();
			Assert.AreSame( model, component.Model );
			component.Collision = MeshComponent.CollisionType.Hull;
			Assert.AreEqual( 16f, component.Model.Bounds.Maxs.x, 0.01f );
			Assert.IsTrue( replacement.IsDirty );
			component.Enabled = false;
			component.Enabled = true;
			Assert.IsFalse( replacement.IsDirty );
			Assert.AreEqual( 24f, component.Model.Bounds.Maxs.x, 0.01f );
			AssertCollision( component, MeshComponent.CollisionType.Hull );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void EmptyEnabledMeshCanBuildLater()
	{
		var scene = Scene.CreateEditorScene();
		try
		{
			using var scope = scene.Push();
			var component = scene.CreateObject().AddComponent<MeshComponent>();
			Assert.IsTrue( component.PhysicsBody.IsValid() );
			Assert.IsNull( component.Model );
			component.Mesh = new PolygonMesh();
			Assert.AreEqual( 0, component.Model.MeshCount );
			component.Collision = MeshComponent.CollisionType.Hull;
			component.Mesh = CreateBox();
			AssertCollision( component, MeshComponent.CollisionType.Hull );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void CleanReenableReusesModel( bool editVertexData )
	{
		var scene = Scene.CreateEditorScene();
		try
		{
			using var scope = scene.Push();
			var component = scene.CreateObject().AddComponent<MeshComponent>();
			component.Mesh = CreateBox();
			var model = component.Model;
			var meshes = RenderMeshes( component.Mesh );
			component.Enabled = false;
			if ( editVertexData )
			{
				Assert.IsTrue( component.Mesh.GetFaceVerticesConnectedToFace( component.Mesh.TriangleToFace( 0 ), out var vertices ) );
				component.Mesh.SetVertexColor( vertices[0], Color.Red );
				Assert.IsTrue( component.Mesh.IsVertexDataDirty );
				Assert.IsFalse( component.Mesh.IsDirty );
			}
			component.Enabled = true;
			Assert.IsFalse( component.Mesh.IsVertexDataDirty );
			Assert.AreSame( model, component.Model );
			CollectionAssert.AreEqual( meshes, RenderMeshes( component.Mesh ) );
			AssertCollision( component, MeshComponent.CollisionType.Mesh );
			Assert.IsTrue( scene.SceneWorld.SceneObjects.Any( x => x.Component == component && x.IsValid() ) );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// Re-enabling a clean mesh restores rendering and collision if its cached model was destroyed.
	/// </summary>
	[TestMethod]
	public void ReenableRebuildsDestroyedModel()
	{
		var scene = Scene.CreateEditorScene();
		try
		{
			using var scope = scene.Push();
			var component = scene.CreateObject().AddComponent<MeshComponent>();
			component.Mesh = CreateBox();
			component.Enabled = false;
			var binding = component.Model.native.GetBindingPtr().ToInt64();
			component.Model.Destroy();

			Assert.IsFalse( NativeResourceCache.TryPeek<Model>( binding, out _ ), "A new model can reuse the destroyed model's binding." );
			component.Enabled = true;

			Assert.IsTrue( component.Model.IsValid() );
			AssertCollision( component, MeshComponent.CollisionType.Mesh );
			Assert.IsTrue( scene.SceneWorld.SceneObjects.Any( x => x.Component == component && x.IsValid() ) );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void UnpaintedMeshReleasesVertexData()
	{
		var scene = Scene.CreateEditorScene();
		try
		{
			using var scope = scene.Push();
			var component = scene.CreateObject().AddComponent<MeshComponent>();
			component.Mesh = CreateBox();
			AssertCollision( component, MeshComponent.CollisionType.Mesh );
			Assert.IsTrue( SubmeshVertices( component.Mesh ).All( x => x is null ) );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void PaintedMeshRemainsPickableAndSkipsUnchangedStrokes()
	{
		var scene = Scene.CreateEditorScene();
		try
		{
			using var scope = scene.Push();
			var component = scene.CreateObject().AddComponent<MeshComponent>();
			component.Mesh = CreateBox();
			var obj = scene.SceneWorld.SceneObjects.Single( x => x.Component == component );
			var corner = component.Mesh.GetFaceEdges( component.Mesh.TriangleToFace( 0 ) )[0];

			component.Mesh.SetVertexBlend( corner, Color.Red );
			component.RebuildMesh();
			var painted = obj.Model;
			Assert.AreNotSame( component.Model, painted );
			Assert.AreSame( component.Model, painted.TraceSource );
			Assert.IsTrue( painted.Trace.Ray( new Vector3( 6, 8, 32 ), new Vector3( 6, 8, -16 ) ).Run().Hit );

			component.Mesh.SetVertexBlend( corner, Color.Red );
			component.RebuildMesh();
			Assert.AreSame( painted, obj.Model );

			// An explicit rebuild must publish the latest stroke even within the same frame.
			component.Mesh.SetVertexBlend( corner, Color.Blue );
			component.RebuildMesh();
			Assert.AreNotSame( painted, obj.Model );
			Assert.IsFalse( component.Mesh.IsVertexDataDirty );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void DisplaceBakedVerticesOnlyRebuildsOnRelease( bool collapseEdge )
	{
		var scene = Scene.CreateEditorScene();
		try
		{
			using var scope = scene.Push();
			var component = scene.CreateObject().AddComponent<MeshComponent>();
			var mesh = CreateBox();
			var face = mesh.FaceHandles.Last();
			mesh.SetSubdivisionLevel( face, 3 );
			mesh.BakeSubdivision( mesh.FaceHandles );
			component.Mesh = mesh;
			var model = component.Model;
			var obj = scene.SceneWorld.SceneObjects.Single( x => x.Component == component );
			var vertex = mesh.VertexHandles.First();
			var start = mesh.GetVertexPosition( vertex );
			uint[] previewIndices = null;
			using ( var stroke = new PolygonMesh.DisplacementStroke( mesh ) )
			{
				stroke.SetVertexPosition( vertex, start );
				Assert.IsFalse( mesh.IsVertexDataDirty );
				for ( int i = 1; i <= 3; i++ )
				{
					// The baked edge has a vertex two units above the corner.
					var position = start + (collapseEdge ? Vector3.Up * (2f * i / 3f) : -Vector3.One * i);
					stroke.SetVertexPosition( vertex, position );
					component.RebuildMesh();
					Assert.AreSame( model, component.Model );
					Assert.AreSame( model, obj.Model.TraceSource );
					var data = obj.Model.ReadRenderModel( null ).Meshes.Single().VertexBuffers.Single().Data;
					var rendered = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, PolygonMesh.MeshVertex>( data.AsSpan() );
					Assert.IsTrue( rendered.ToArray().Any( v => v.Position == position ) );
					Assert.IsFalse( rendered.ToArray().Any( v => v.Position == start ) );
					previewIndices = obj.Model.GetIndices();
				}
			}
			component.RebuildMesh();
			if ( collapseEdge )
				Assert.IsTrue( component.Model.GetIndices().Length < previewIndices.Length );
			else
				CollectionAssert.AreEqual( previewIndices, component.Model.GetIndices() );
			Assert.AreNotSame( model, component.Model );
			Assert.AreSame( component.Model, obj.Model );
			AssertCollision( component, MeshComponent.CollisionType.Mesh );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void SculptUpdatesVisibleMeshAndCommitsCollisionOnRelease()
	{
		var scene = Scene.CreateEditorScene();
		try
		{
			using var scope = scene.Push();
			var component = scene.CreateObject().AddComponent<MeshComponent>();
			var mesh = CreateBox();
			var face = mesh.FaceHandles.Last();
			mesh.SetSubdivisionLevel( face, 3 );
			component.Mesh = mesh;
			var model = component.Model;
			var obj = scene.SceneWorld.SceneObjects.Single( x => x.Component == component );
			mesh.ComputeFaceNormal( face, out var normal );
			var center = mesh.GetFaceCenter( face );
			using ( var stroke = new PolygonMesh.DisplacementStroke( mesh ) )
			{
				for ( int i = 1; i <= 3; i++ )
				{
					stroke.EditOffsets( face )[^1] = normal * i;
					component.RebuildMesh();
					Assert.AreSame( model, component.Model );
					Assert.AreSame( model, obj.Model.TraceSource );
					Assert.AreEqual( center + normal * i, mesh.GetSubdivisionSurface( face ).Positions[^1] );
					var data = obj.Model.ReadRenderModel( null ).Meshes.Single().VertexBuffers.Single().Data;
					var rendered = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, PolygonMesh.MeshVertex>( data.AsSpan() );
					Assert.IsTrue( rendered.ToArray().Any( v => v.Position == center + normal * i ) );
				}
			}
			component.RebuildMesh();
			Assert.AreNotSame( model, component.Model );
			Assert.AreSame( component.Model, obj.Model );
			AssertCollision( component, MeshComponent.CollisionType.Mesh );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void PaintingSubdivisionReusesCollisionAndUpdatesTheRenderedCenter()
	{
		var scene = Scene.CreateEditorScene();
		try
		{
			using var scope = scene.Push();
			var component = scene.CreateObject().AddComponent<MeshComponent>();
			var mesh = CreateBox();
			var face = mesh.FaceHandles.First();
			mesh.SetSubdivisionLevel( face, 3 );
			component.Mesh = mesh;
			var model = component.Model;
			var meshes = RenderMeshes( mesh );
			mesh.EditSubdivisionPaint( face, false )[^1] = Color.Red;
			component.RebuildMesh();
			mesh.EditSubdivisionPaint( face, true )[^1] = Color.Green;
			component.RebuildMesh();

			Assert.AreSame( model, component.Model );
			AssertCollision( component, MeshComponent.CollisionType.Mesh );
			CollectionAssert.AreEqual( meshes, RenderMeshes( mesh ) );
			var obj = scene.SceneWorld.SceneObjects.Single( x => x.Component == component );
			var data = obj.Model.ReadRenderModel( null ).Meshes.Single().VertexBuffers.Single().Data;
			var painted = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, PolygonMesh.MeshVertex>( data.AsSpan() );
			var center = painted.ToArray().Single( x => x.Position == mesh.GetFaceCenter( face ) );
			Assert.AreEqual( (Color32)Color.Red, center.Color );
			Assert.AreEqual( (Color32)Color.Green, center.Blend );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void PaintPreservesRenderDataWithoutRetainingBuildBuffers()
	{
		var scene = Scene.CreateEditorScene();
		try
		{
			using var scope = scene.Push();
			var component = scene.CreateObject().AddComponent<MeshComponent>();
			component.Mesh = CreateBox();
			var model = component.Model;
			var obj = scene.SceneWorld.SceneObjects.Single( x => x.Component == component );
			Assert.AreSame( model, obj.Model );
			var meshes = RenderMeshes( component.Mesh );

			Assert.IsTrue( component.Mesh.GetFaceVerticesConnectedToFace( component.Mesh.TriangleToFace( 0 ), out var vertices ) );
			component.Mesh.SetVertexColor( vertices[0], Color.Red );
			component.RebuildMesh();

			Assert.IsFalse( component.Mesh.IsVertexDataDirty );
			Assert.IsFalse( component.Mesh.IsDirty );
			Assert.AreSame( model, component.Model );
			Assert.AreNotSame( model, obj.Model );
			CollectionAssert.AreEqual( meshes, RenderMeshes( component.Mesh ) );
			AssertPaint( Color.Red );

			component.Mesh.SetVertexColor( vertices[1], Color.Blue );
			component.Mesh.IsDirty = true;
			component.RebuildMesh();
			Assert.AreNotSame( model, component.Model );
			Assert.AreSame( component.Model, obj.Model );
			AssertPaint( Color.Red, Color.Blue );

			void AssertPaint( params Color32[] colors )
			{
				var snapshot = obj.Model.ReadRenderModel( null );
				var data = snapshot.Meshes.Single().VertexBuffers.Single().Data;
				var vertices = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, PolygonMesh.MeshVertex>( data.AsSpan() ).ToArray();
				Assert.AreEqual( 24, vertices.Length );
				foreach ( var color in colors )
					Assert.IsTrue( vertices.Any( v => v.Color == color ) );
				Assert.IsTrue( SubmeshVertices( component.Mesh ).All( x => x is null ) );
			}
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void DisabledMeshWaitsForNativeBody()
	{
		var scene = Scene.CreateEditorScene();
		try
		{
			using var scope = scene.Push();
			var component = scene.CreateObject().AddComponent<MeshComponent>();
			component.Mesh = CreateBox();
			component.Enabled = false;
			Assert.IsFalse( component.PhysicsBody.IsValid() );
			var mesh = CreateBox( 24 );
			var previous = component.Model;
			component.Mesh = mesh;
			component.Collision = MeshComponent.CollisionType.Hull;
			Assert.AreSame( previous, component.Model );
			Assert.IsTrue( mesh.IsDirty );
			using ( CallbackBatch.Batch() )
			{
				component.Enabled = true;
				component.RebuildMesh();
				Assert.IsTrue( component.Active );
				Assert.IsFalse( component.PhysicsBody.IsValid() );
				Assert.AreSame( previous, component.Model );
				Assert.IsTrue( mesh.IsDirty );
			}
			Assert.IsFalse( mesh.IsDirty );
			Assert.AreEqual( 24f, component.Model.Bounds.Maxs.x, 0.01f );
			AssertCollision( component, MeshComponent.CollisionType.Hull );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void DestroyBeforeEnableDoesNotBuild()
	{
		var scene = Scene.CreateEditorScene();
		try
		{
			using var scope = scene.Push();
			var mesh = CreateBox();
			MeshComponent component;
			using ( CallbackBatch.Batch() )
			{
				component = scene.CreateObject().AddComponent<MeshComponent>();
				component.Mesh = mesh;
				component.Destroy();
			}
			Assert.IsTrue( mesh.IsDirty );
			Assert.IsNull( component.Model );
			Assert.AreEqual( 0, component.Shapes.Count );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void ParameterlessRebuildSkipsCollision()
	{
		var model = CreateBox().Rebuild();
		Assert.IsTrue( model.MeshCount > 0 );
		var parts = model.Physics?.Parts ?? [];
		Assert.AreEqual( 0, parts.Sum( p => p.Meshes.Count ) );
		Assert.AreEqual( 0, parts.Sum( p => p.Hulls.Count ) );
		Assert.IsTrue( model.Trace.Ray( new Vector3( 8, 8, 32 ), new Vector3( 8, 8, -16 ) ).Run().Hit );
	}

	/// <summary>
	/// Moves its GameObject once, in fixed update, so the transform interpolates toward the new position.
	/// </summary>
	class FixedStepMover : Component, Sandbox.Internal.IFixedUpdateSubscriber
	{
		public Vector3 Target;

		protected override void OnFixedUpdate()
		{
			WorldPosition = Target;
		}
	}

	/// <summary>
	/// A mesh moved in fixed update draws at the interpolated transform, not the fixed-step one.
	/// </summary>
	[TestMethod]
	public void SceneObjectFollowsInterpolatedTransform()
	{
		var headless = typeof( Application ).GetProperty( nameof( Application.IsHeadless ) );
		var wasHeadless = Application.IsHeadless;
		headless.SetValue( null, false );

		var scene = new Scene();
		try
		{
			using var scope = scene.Push();
			var go = scene.CreateObject();

			// A transform's first set places it without interpolating
			go.WorldPosition = new Vector3( 1, 0, 0 );

			var component = go.AddComponent<MeshComponent>( false );
			component.Collision = MeshComponent.CollisionType.None;
			component.Mesh = CreateBox();
			component.Enabled = true;
			var target = new Vector3( 1000, 0, 0 );
			go.AddComponent<FixedStepMover>().Target = target;

			// Long enough for one fixed step, short enough to land before the step's end
			scene.GameTick( 0.03 );

			var so = (SceneObject)typeof( MeshComponent ).GetField( "_sceneObject", BindingFlags.Instance | BindingFlags.NonPublic ).GetValue( component );
			Assert.IsTrue( so.IsValid() );
			var interpolated = go.Transform.InterpolatedWorld.Position;
			Assert.IsTrue( interpolated.x > 1 && interpolated.x < target.x, $"Transform isn't interpolating: {interpolated}" );
			Assert.IsTrue( so.Transform.Position.AlmostEqual( interpolated ), $"{so.Transform.Position} vs {interpolated}" );
		}
		finally
		{
			scene.Destroy();
			headless.SetValue( null, wasHeadless );
		}
	}

	/// <summary>
	/// A file gets a mesh without the slots its deleted faces left; the live mesh and its other copies keep them, so its
	/// indices stay those a selection holds. The mesh read back is the same, in the same order.
	/// </summary>
	[TestMethod]
	public void FileWritesLeaveOutDeadSlots()
	{
		var mesh = CreateBox();
		// Delete the three faces meeting at vertex zero, so vertices, half edges and faces all move.
		var faces = mesh.FaceHandles.ToArray();
		mesh.RemoveFaces( [faces[0], faces[2], faces[5]] );
		var corner = mesh.GetFaceEdges( faces[1] )[0];
		mesh.SetVertexColor( corner, Color.Red );
		mesh.SetVertexBlend( corner, Color.Blue );
		mesh.SetSecondaryVertexBlend( corner, Color.Green );
		mesh.SetTextureCoord( corner, new Vector2( 5, 6 ) );
		mesh.SetCornerNormal( corner, Vector3.Up );
		var whole = Json.Serialize( mesh );

		string file;
		using ( BlobDataSerializer.Suppress() )
			file = Json.Serialize( mesh );

		Assert.AreEqual( 6, mesh.Topology.FaceCount );
		Assert.AreEqual( whole, Json.Serialize( mesh ) );
		Assert.IsTrue( file.Length < whole.Length, $"{file.Length} >= {whole.Length}" );

		var loaded = Json.Deserialize<PolygonMesh>( file );
		Assert.AreEqual( 3, loaded.Topology.FaceCount );
		Assert.AreEqual( 7, loaded.Topology.VertexCount );
		Assert.AreEqual( 18, loaded.Topology.HalfEdgeCount );
		var painted = loaded.GetFaceEdges( loaded.FaceHandles.First() )[0];
		Assert.AreEqual( (Color32)Color.Red, loaded.GetVertexColor( painted ) );
		Assert.AreEqual( (Color32)Color.Blue, loaded.GetVertexBlend( painted ) );
		Assert.AreEqual( (Color32)Color.Green, loaded.GetSecondaryVertexBlend( painted ) );
		Assert.AreEqual( new Vector2( 5, 6 ), loaded.GetTextureCoord( painted ) );
		CollectionAssert.AreEqual( mesh.FaceHandles.Select( mesh.GetFaceCenter ).ToArray(), loaded.FaceHandles.Select( loaded.GetFaceCenter ).ToArray() );
		CollectionAssert.AreEqual( mesh.Rebuild().GetVertices(), loaded.Rebuild().GetVertices() );
		using ( BlobDataSerializer.Suppress() )
		{
			Assert.AreEqual( file, Json.Serialize( loaded ) );
			mesh.RemoveFaces( mesh.FaceHandles.ToArray() );
			Assert.AreEqual( Json.Serialize( new PolygonMesh() ), Json.Serialize( mesh ) );
		}
	}
}
