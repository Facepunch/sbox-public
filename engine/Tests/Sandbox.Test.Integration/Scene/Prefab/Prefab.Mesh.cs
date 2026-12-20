using HalfEdgeMesh;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace SceneTests.Prefab;

public partial class InstancesTest
{
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void ApplyingMeshInstanceToPrefabPreservesGeometry( bool ambientCapture )
	{
		const string path = "___prefab_mesh_apply.prefab";
		var scene = new Scene();
		using var scope = scene.Push();
		var instance = CreateMeshBlock( "ApplyMesh" );
		Editor.EditorUtility.Prefabs.ConvertGameObjectToPrefab( instance, path, true );
		var file = ResourceLibrary.Get<PrefabFile>( path );
		try
		{
			for ( var i = 0; i < 2; i++ )
			{
				using ( var capture = ambientCapture ? BlobDataSerializer.Capture() : null )
					Editor.EditorUtility.Prefabs.WriteInstanceToPrefab( instance, skipDiskWrite: true );
				instance.UpdateFromPrefab();
				var clone = GameObject.GetPrefab( path ).Clone();
				foreach ( var root in new[] { instance, clone } )
				{
					Assert.IsTrue( root.IsOutermostPrefabInstanceRoot );
					var mesh = root.Components.Get<MeshComponent>().Mesh;
					Assert.AreEqual( 4, mesh.VertexHandles.Count() );
					Assert.AreEqual( 1, mesh.FaceHandles.Count() );
				}
				clone.Destroy();
			}
		}
		finally
		{
			Game.Resources.Unregister( file );
		}
	}

	static GameObject CreateSparseMeshBlock( string name )
	{
		var go = CreateMeshBlock( name );
		var mesh = go.Components.Get<MeshComponent>().Mesh;
		var vertices = mesh.VertexHandles.ToArray();
		var extra = mesh.AddFace( vertices[1], vertices[0], mesh.AddVertex( new Vector3( 0, -64, 0 ) ) );
		mesh.RemoveFaces( [extra] );
		return go;
	}

	static readonly Vector2 BentLightmapOffset = new( 16, 32 );

	// Two quads folded 90 degrees along a shared edge, smoothed by angle and placed in a lightmap, as a prefab file.
	static IDisposable RegisterBentMeshPrefab( string path, bool binary )
	{
		var go = CreateMeshBlock( "BentMesh" );
		var component = go.Components.Get<MeshComponent>();
		var mesh = component.Mesh;
		var v = mesh.VertexHandles.ToArray();
		mesh.AddFace( v[2], v[1], mesh.AddVertex( new Vector3( 64, 0, 64 ) ), mesh.AddVertex( new Vector3( 64, 64, 64 ) ) );
		component.SmoothingAngle = 45;
		component.LightmapOffset = BentLightmapOffset;
		if ( !binary )
			return Helpers.RegisterPrefabFromJson( path, go.Serialize().ToJsonString() );

		JsonObject root;
		byte[] data;
		using ( var capture = BlobDataSerializer.Capture() )
		{
			root = go.Serialize();
			data = capture.ToByteArray();
		}
		var file = new PrefabFile { RootObject = root, BinaryData = data };
		file.RegisterWeakResourceId( path );
		file.Register( path );
		return new Registration( file );
	}

	sealed class Registration( PrefabFile file ) : IDisposable
	{
		public void Dispose() => Game.Resources.Unregister( file );
	}

	static MeshComponent CachedMesh( string path ) => GameObject.GetPrefab( path ).Components.Get<MeshComponent>();

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void PrefabTemplateMeshStaysDeferredAcrossCloneAndSerialize( bool binary )
	{
		const string path = "___prefab_mesh_deferred.prefab";
		using var scope = new Scene().Push();
		using var registration = RegisterBentMeshPrefab( path, binary );
		var template = CachedMesh( path );
		var pending = template.Mesh.PendingData;
		Assert.IsNotNull( pending );

		var json = template.Serialize()["Mesh"].ToJsonString();
		Assert.AreSame( pending, template.Mesh.PendingData );

		// An independent inline load should share the same bytes, even for a binary prefab.
		var reloaded = Json.Deserialize<PolygonMesh>( json );
		Assert.AreSame( pending, reloaded.PendingData );

		// Enabling a live component needs geometry for its model and collision.
		PolygonMesh CloneMesh() => template.GameObject.Clone( Transform.Zero, startEnabled: false )
			.Components.Get<MeshComponent>( includeDisabled: true ).Mesh;
		var firstMesh = CloneMesh();
		var secondMesh = CloneMesh();
		Assert.AreSame( pending, firstMesh.PendingData );
		Assert.AreSame( pending, secondMesh.PendingData );

		Assert.AreEqual( 6, firstMesh.VertexHandles.Count() );
		Assert.IsNull( firstMesh.PendingData );
		firstMesh.SetVertexPosition( firstMesh.VertexHandles.First(), new Vector3( 9, 8, 7 ) );
		var edited = Json.Deserialize<PolygonMesh>( Json.Serialize( firstMesh ) );
		Assert.AreEqual( new Vector3( 9, 8, 7 ), edited.GetVertexPosition( edited.VertexHandles.First() ) );
		Assert.AreEqual( Vector3.Zero, reloaded.GetVertexPosition( reloaded.VertexHandles.First() ) );

		Assert.AreSame( pending, secondMesh.PendingData );
		Assert.AreSame( pending, template.Mesh.PendingData );
		Assert.AreEqual( Vector3.Zero, secondMesh.GetVertexPosition( secondMesh.VertexHandles.First() ) );
		Assert.IsNull( secondMesh.PendingData );
		Assert.AreEqual( json, template.Serialize()["Mesh"].ToJsonString() );
		Assert.AreEqual( Vector3.Zero, template.Mesh.GetVertexPosition( template.Mesh.VertexHandles.First() ) );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void FirstMeshAccessOnPrefabTemplateRestoresSmoothingAndLightmapOffset( bool binary )
	{
		const string path = "___prefab_mesh_first_access.prefab";
		using var scope = new Scene().Push();
		using var registration = RegisterBentMeshPrefab( path, binary );
		var template = CachedMesh( path );

		var mesh = template.Mesh;
		Assert.IsNotNull( mesh.PendingData );
		Assert.AreEqual( 6, mesh.VertexHandles.Count() );
		Assert.IsNull( mesh.PendingData );
		Assert.AreSame( mesh, template.Mesh );
		Assert.IsFalse( mesh.HalfEdgeHandles.Any( mesh.IsEdgeSmooth ) );
		template.SmoothingAngle = 120;
		Assert.IsTrue( mesh.HalfEdgeHandles.Any( mesh.IsEdgeSmooth ) );

		var uvs = new Dictionary<HalfEdgeHandle, Vector2>();
		mesh.ComputeLightmapUvs( 1, Vector3.One, uvs );
		Assert.IsTrue( uvs.Count > 0 );
		template.LightmapOffset = null;
		var plainUvs = new Dictionary<HalfEdgeHandle, Vector2>();
		mesh.ComputeLightmapUvs( 1, Vector3.One, plainUvs );
		foreach ( var (edge, uv) in uvs )
			Assert.AreEqual( plainUvs[edge] + BentLightmapOffset, uv );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void MalformedMeshOnPrefabTemplateKeepsPreviousMeshAndAppliesOtherProperties( bool binary )
	{
		const string path = "___prefab_mesh_malformed.prefab";
		using var scope = new Scene().Push();
		using var registration = RegisterBentMeshPrefab( path, binary );
		var template = CachedMesh( path );
		var mesh = template.Mesh;
		var pending = mesh.PendingData;
		Assert.IsNotNull( pending );

		var node = (JsonObject)template.Serialize();
		node["Mesh"] = new JsonObject { ["Data"] = "!!not base64!!" };
		node["SmoothingAngle"] = 75f;
		template.DeserializeImmediately( node );

		Assert.AreEqual( 75f, template.SmoothingAngle );
		Assert.AreSame( mesh, template.Mesh );
		Assert.AreSame( pending, template.Mesh.PendingData );
		Assert.AreEqual( 6, template.Mesh.VertexHandles.Count() );
	}

	[TestMethod]
	public void CreatingAndApplyingPrefabKeepsLiveMeshSlotsWithoutOverrides()
	{
		const string path = "___prefab_mesh_sparse.prefab";
		var scene = new Scene();
		using var scope = scene.Push();
		var instance = CreateSparseMeshBlock( "SparseMesh" );
		var component = instance.Components.Get<MeshComponent>();
		using ( BlobDataSerializer.Capture() )
			Editor.EditorUtility.Prefabs.ConvertGameObjectToPrefab( instance, path, true );
		var file = ResourceLibrary.Get<PrefabFile>( path );
		try
		{
			// Read the file, not a clone built from the already compacted diff source.
			PolygonMesh Stored() => Json.Deserialize<PolygonMesh>( file.RootObject["Components"][0]["Mesh"].ToJsonString() );
			Assert.AreEqual( 1, Stored().Topology.FaceCount );
			Assert.AreEqual( 2, component.Mesh.Topology.FaceCount );
			Assert.IsFalse( instance.PrefabInstance.IsComponentModified( component ) );

			var moved = new Vector3( 5, 6, 7 );
			component.Mesh.SetVertexPosition( component.Mesh.VertexHandles.First(), moved );
			instance.PrefabInstance.RefreshPatch( [component] );
			Assert.IsTrue( instance.PrefabInstance.IsPropertyOverridden( component, nameof( MeshComponent.Mesh ) ) );
			instance.PrefabInstance.ApplyComponentChangesToPrefab( component );

			var saved = Stored();
			Assert.AreEqual( moved, saved.GetVertexPosition( saved.VertexHandles.First() ) );
			Assert.AreEqual( 1, saved.Topology.FaceCount );
			Assert.AreEqual( 2, component.Mesh.Topology.FaceCount );
			Assert.IsFalse( instance.PrefabInstance.IsComponentModified( component ) );
			instance.PrefabInstance.RefreshPatch( [component] );
			Assert.IsFalse( instance.PrefabInstance.IsComponentModified( component ) );
		}
		finally
		{
			Game.Resources.Unregister( file );
		}
	}

	[TestMethod]
	[DataRow( false, false )]
	[DataRow( true, false )]
	[DataRow( false, true )]
	[DataRow( true, true )]
	public void UnchangedMeshPrefabStaysUnmodifiedAfterRefreshAndRevert( bool binarySource, bool sparseSource )
	{
		const string path = "___prefab_mesh_unchanged.prefab";
		var scene = new Scene();
		using var scope = scene.Push();
		var source = sparseSource ? CreateSparseMeshBlock( "UnchangedMesh" ) : CreateMeshBlock( "UnchangedMesh" );
		JsonObject root;
		byte[] data;
		using ( var capture = binarySource ? BlobDataSerializer.Capture() : null )
		{
			root = source.Serialize();
			data = capture?.ToByteArray();
		}
		var file = new PrefabFile { RootObject = root, BinaryData = data };
		file.RegisterWeakResourceId( path );
		file.Register( path );
		try
		{
			var instance = GameObject.GetPrefab( path ).Clone();
			for ( var i = 0; i < 3; i++ )
			{
				using ( BlobDataSerializer.Capture() )
					instance.PrefabInstance.RefreshPatch();
				Assert.IsFalse( Editor.EditorUtility.Prefabs.IsInstanceModified( instance ) );
				Assert.IsFalse( Editor.EditorUtility.Prefabs.IsGameObjectInstanceModified( instance ) );
				Editor.EditorUtility.Prefabs.RevertGameObjectInstanceChanges( instance );
				instance.UpdateFromPrefab();
				Assert.AreEqual( 4, instance.Components.Get<MeshComponent>().Mesh.VertexHandles.Count() );
			}
		}
		finally
		{
			Game.Resources.Unregister( file );
		}
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void PrefabMeshSurvivesEditingSavingAndReopening( bool ambientCapture )
	{
		const string path = "___prefab_mesh_resave.prefab";
		var scene = new Scene();
		using var scope = scene.Push();
		var source = new GameObject( "MeshPrefab" );
		var child = CreateMeshBlock( "MeshChild" );
		child.Parent = source;
		var vertices = child.Components.Get<MeshComponent>().Mesh.VertexHandles.Count();
		var faces = child.Components.Get<MeshComponent>().Mesh.FaceHandles.Count();
		Assert.IsTrue( vertices > 0 && faces > 0 );
		using var registration = Helpers.RegisterPrefabFromJson( path, source.Serialize().ToJsonString() );
		var file = ResourceLibrary.Get<PrefabFile>( path );
		var instance = GameObject.GetPrefab( path ).Clone();
		var editor = PrefabScene.CreateForEditing();
		try
		{
			Assert.IsTrue( editor.Load( file ) );
			for ( var i = 0; i < 2; i++ )
			{
				editor.Children.Single().Enabled = i != 0;
				using ( var capture = ambientCapture ? BlobDataSerializer.Capture() : null )
					editor.ToPrefabFile();

				// Round-trip the saved JSON after the save context has ended.
				file.RootObject = JsonNode.Parse( file.RootObject.ToJsonString() ).AsObject();
				Assert.IsTrue( editor.Load( file ) );
				instance.UpdateFromPrefab();
				foreach ( var root in new GameObject[] { editor, instance } )
				{
					var meshChild = root.Children.Single();
					Assert.AreEqual( i != 0, meshChild.Enabled );
					var component = meshChild.Components.Get<MeshComponent>( includeDisabled: true );
					Assert.IsNotNull( component );
					var mesh = component.Mesh;
					Assert.AreEqual( vertices, mesh.VertexHandles.Count() );
					Assert.AreEqual( faces, mesh.FaceHandles.Count() );
				}
			}
		}
		finally
		{
			editor.Destroy();
		}
	}

}
