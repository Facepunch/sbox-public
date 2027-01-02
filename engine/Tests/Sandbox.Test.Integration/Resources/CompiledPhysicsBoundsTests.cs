using NativeEngine;
using Sandbox.Resources;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace ResourceTests;

[TestClass]
public class CompiledPhysicsBoundsTests
{
	static string _folder;
	static string _directory;

	[ClassInitialize]
	public static void ClassInitialize( TestContext context )
	{
		_folder = $"compiled_physics_{Guid.NewGuid():N}";
		_directory = Path.Combine( Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), "core", _folder );
		Directory.CreateDirectory( _directory );
	}

	[ClassCleanup]
	public static void ClassCleanup()
	{
		Directory.Delete( _directory, true );
	}

	static JsonObject Shape( string member, JsonObject shape ) => new()
	{
		["m_nCollisionAttributeIndex"] = 0,
		["m_nSurfacePropertyIndex"] = 0,
		["m_UserFriendlyName"] = "",
		[member] = shape
	};

	static JsonObject Sphere() => Shape( "m_Sphere", JsonNode.Parse( """{ "m_vCenter": [ 0, 0, 0 ], "m_flRadius": 4 }""" ).AsObject() );

	// A tetrahedron, each half edge followed by its twin
	static JsonObject Hull() => Shape( "m_Hull", JsonNode.Parse( """
		{
			"m_vCentroid": [ 2, 2, 2 ],
			"m_flMaxAngularRadius": 8,
			"m_Vertices": [ [ 0, 0, 0 ], [ 8, 0, 0 ], [ 0, 8, 0 ], [ 0, 0, 8 ] ],
			"m_Planes":
			[
				{ "m_vNormal": [ 0, 0, -1 ], "m_flOffset": 0 },
				{ "m_vNormal": [ 0, -1, 0 ], "m_flOffset": 0 },
				{ "m_vNormal": [ -1, 0, 0 ], "m_flOffset": 0 },
				{ "m_vNormal": [ 0.57735, 0.57735, 0.57735 ], "m_flOffset": 4.6188 }
			],
			"m_Edges":
			[
				{ "m_nNext": 8, "m_nTwin": 1, "m_nOrigin": 0, "m_nFace": 1 },
				{ "m_nNext": 2, "m_nTwin": 0, "m_nOrigin": 1, "m_nFace": 0 },
				{ "m_nNext": 7, "m_nTwin": 3, "m_nOrigin": 0, "m_nFace": 0 },
				{ "m_nNext": 4, "m_nTwin": 2, "m_nOrigin": 2, "m_nFace": 2 },
				{ "m_nNext": 11, "m_nTwin": 5, "m_nOrigin": 0, "m_nFace": 2 },
				{ "m_nNext": 0, "m_nTwin": 4, "m_nOrigin": 3, "m_nFace": 1 },
				{ "m_nNext": 10, "m_nTwin": 7, "m_nOrigin": 1, "m_nFace": 3 },
				{ "m_nNext": 1, "m_nTwin": 6, "m_nOrigin": 2, "m_nFace": 0 },
				{ "m_nNext": 5, "m_nTwin": 9, "m_nOrigin": 1, "m_nFace": 1 },
				{ "m_nNext": 6, "m_nTwin": 8, "m_nOrigin": 3, "m_nFace": 3 },
				{ "m_nNext": 9, "m_nTwin": 11, "m_nOrigin": 2, "m_nFace": 3 },
				{ "m_nNext": 3, "m_nTwin": 10, "m_nOrigin": 3, "m_nFace": 2 }
			],
			"m_Faces": [ { "m_nEdge": 2 }, { "m_nEdge": 0 }, { "m_nEdge": 4 }, { "m_nEdge": 6 } ],
			"m_vOrthographicAreas": [ 0.5, 0.5, 0.5 ],
			"m_MassProperties": [ 1, 0, 0, 2, 0, 1, 0, 2, 0, 0, 1, 2 ],
			"m_flVolume": 85.33,
			"m_flMaxMotionRadius": 0,
			"m_flMinMotionThickness": 0,
			"m_Bounds": { "m_vMinBounds": [ 0, 0, 0 ], "m_vMaxBounds": [ 8, 8, 8 ] },
			"m_nFlags": 0
		}
		""" ).AsObject() );

	const uint Leaf = 3u << 30;

	static JsonObject Node( uint children, uint triangleOffset ) => new()
	{
		["m_vMin"] = new JsonArray( 0, 0, 0 ),
		["m_nChildren"] = children,
		["m_vMax"] = new JsonArray( 32, 32, 0 ),
		["m_nTriangleOffset"] = triangleOffset
	};

	// Two triangles, one leaf each, under a root node
	static JsonObject Mesh() => Shape( "m_Mesh", new JsonObject
	{
		["m_vMin"] = new JsonArray( 0, 0, 0 ),
		["m_vMax"] = new JsonArray( 32, 32, 0 ),
		["m_Nodes"] = new JsonArray( Node( 2, 0 ), Node( Leaf | 1, 0 ), Node( Leaf | 1, 1 ) ),
		["m_Vertices"] = JsonNode.Parse( "[ [ 0, 0, 0 ], [ 32, 0, 0 ], [ 32, 32, 0 ], [ 0, 32, 0 ] ]" ),
		["m_Triangles"] = JsonNode.Parse( """[ { "m_nIndex": [ 0, 1, 2 ] }, { "m_nIndex": [ 0, 2, 3 ] } ]""" ),
		["m_TriangleFlags"] = new JsonArray( 0, 0 ),
		["m_Materials"] = new JsonArray(),
		["m_vOrthographicAreas"] = new JsonArray( 0, 0, 1 )
	} );

	static JsonObject Part( JsonObject sphere = null, JsonObject hull = null, JsonObject mesh = null ) => new()
	{
		["m_nFlags"] = 0,
		["m_flMass"] = 1,
		["m_rnShape"] = new JsonObject
		{
			["m_spheres"] = sphere is null ? [] : new JsonArray( sphere ),
			["m_capsules"] = new JsonArray(),
			["m_hulls"] = hull is null ? [] : new JsonArray( hull ),
			["m_meshes"] = mesh is null ? [] : new JsonArray( mesh ),
			["m_CollisionAttributeIndices"] = new JsonArray()
		},
		["m_nCollisionAttributeIndex"] = 0,
		["m_flInertiaScale"] = 1,
		["m_flGravityScale"] = 1
	};

	static JsonObject Physics( params JsonObject[] parts )
	{
		var names = Enumerable.Range( 0, parts.Length ).Select( x => $"bone{x}" ).ToArray();
		var hashes = names.Select( x => EngineGlue.GetStringToken( x ) ).ToArray();
		var indices = Enumerable.Range( 0, parts.Length );

		return new JsonObject
		{
			["m_nFlags"] = 0,
			["m_nRefCounter"] = 0,
			["m_bonesHash"] = new JsonArray( hashes.Select( x => (JsonNode)x ).ToArray() ),
			["m_boneNames"] = new JsonArray( names.Select( x => (JsonNode)x ).ToArray() ),
			["m_indexNames"] = new JsonArray( indices.Select( x => (JsonNode)x ).ToArray() ),
			["m_indexHash"] = new JsonArray( indices.OrderBy( x => hashes[x] ).Select( x => (JsonNode)x ).ToArray() ),
			["m_bindPose"] = new JsonArray( indices.Select( x => JsonNode.Parse( "[ 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0 ]" ) ).ToArray() ),
			["m_parts"] = new JsonArray( parts ),
			["m_constraints2"] = new JsonArray(),
			["m_joints"] = new JsonArray(),
			["m_boneParents"] = new JsonArray( indices.Select( x => (JsonNode)x ).ToArray() ),
			["m_surfacePropertyHashes"] = new JsonArray(),
			["m_collisionAttributes"] = new JsonArray(),
			["m_debugPartNames"] = new JsonArray(),
			["m_embeddedKeyvalues"] = ""
		};
	}

	static JsonObject HullOf( JsonObject physics ) => physics["m_parts"][0]["m_rnShape"]["m_hulls"][0]["m_Hull"].AsObject();
	static JsonObject MeshOf( JsonObject physics ) => physics["m_parts"][0]["m_rnShape"]["m_meshes"][0]["m_Mesh"].AsObject();

	static PhysicsGroupDescription Load( string name, JsonObject physics )
	{
		var kv = EngineGlue.JsonToKeyValues3( physics.ToJsonString() );

		try
		{
			var buffer = kv.Save();

			var resource = new ResourceWriter { ResourceVersion = 1 };
			resource.SetDataBlock( buffer );
			File.WriteAllBytes( Path.Combine( _directory, $"{name}.vphys_c" ), resource.ToArray() );
		}
		finally
		{
			kv.DeleteThis();
		}

		return PhysicsGroupDescription.Load( $"{_folder}/{name}.vphys" );
	}

	[TestMethod]
	public void ReloadingSavedMapsOverUnsavedEditsInvalidatesTheColliderRevision()
	{
		var storage = new TerrainStorage();
		storage.SetResolution( 32 );
		var saved = storage.Serialize();
		storage.HeightMap[0] = ushort.MaxValue;
		storage.MapsChanged();
		var editedRevision = storage.MapsRevision;

		using var blobs = BlobDataSerializer.LoadFromMemory( storage.BinaryData );
		storage.Deserialize( saved );
		Assert.AreEqual( (ushort)0, storage.HeightMap[0] );
		Assert.AreNotEqual( editedRevision, storage.MapsRevision );
	}

	[TestMethod]
	public void SceneSaveMakesEmbeddedTerrainBakeable()
	{
		var scene = new Scene();
		try
		{
			using var scope = scene.Push();
			var terrain = scene.CreateObject().Components.Create<Terrain>( false );
			var storage = new TerrainStorage { EmbeddedResource = new EmbeddedResource { ResourceCompiler = "embed" } };
			storage.SetResolution( 32 );
			terrain.Storage = storage;
			terrain.Enabled = true;

			Guid savedId;
			using ( BlobDataSerializer.Capture() )
			{
				var json = terrain.Serialize();
				Assert.AreNotEqual( Guid.Empty, Guid.Parse( (string)json["Storage"]["data"]["Maps"]["x0_y0"]["$blob"] ) );
				savedId = storage.MapsContentId;
			}

			// Editor inspection also serializes components, without capturing scene blobs.
			terrain.Serialize();
			Assert.AreNotEqual( Guid.Empty, savedId );
			Assert.AreEqual( savedId, storage.MapsContentId );
			Assert.IsTrue( terrain.SerializeCollisionForBake().Length > 0 );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[DataTestMethod]
	[DataRow( false, false )]
	[DataRow( true, false )]
	[DataRow( false, true )]
	[DataRow( true, true )]
	public void BakedTerrainSurvivesSceneSerializationAndRejectsEditedMaps( bool resize, bool collisionOnly )
	{
		var scene = new Scene();
		try
		{
			using var scope = scene.Push();
			var storage = new TerrainStorage();
			storage.SetResolution( 64 );
			storage.TerrainSize = 640;
			storage.TerrainHeight = resize ? 50 : 100;
			void SetSamples()
			{
				Array.Fill( storage.HeightMap, ushort.MaxValue );
				storage.ControlMap[5 * 64 + 7] = new CompactTerrainMaterial( 0, 0, 0, true ).Packed;
			}

			if ( resize ) SetSamples();
			storage.Serialize();

			var terrain = scene.CreateObject().Components.Create<Terrain>( false );
			terrain.Storage = storage;
			terrain.Enabled = true;

			var other = scene.CreateObject().Components.Create<Terrain>( false );
			other.Storage = storage;
			other.Enabled = true;
			if ( resize )
			{
				storage.TerrainHeight = 100;
				other.Create();
			}
			else
			{
				SetSamples();
				other.ApplyStorageChanges( Terrain.SyncFlags.Height | Terrain.SyncFlags.Control, new RectInt( 0, 0, 64, 64 ) );
			}
			storage.Serialize();
			var editedShape = other.Shapes.Single();
			other.SerializeCollisionForBake();
			Assert.AreSame( editedShape, other.Shapes.Single(), "Baking should reuse the collider that received the edit." );
			other.Enabled = false;
			Assert.IsNull( ((Editor.ISceneCompile)other).GetWork().Run );
			var filename = $"terrain_{Guid.NewGuid():N}.vphys";
			var path = $"{_folder}/{filename}";
			File.WriteAllBytes( Path.Combine( _directory, filename + "_c" ), terrain.SerializeCollisionForBake() );
			terrain.Enabled = false;

			var bake = new JsonObject
			{
				["Physics"] = Json.ToNode( PhysicsGroupDescription.Load( path ), typeof( PhysicsGroupDescription ) ),
				["MapsId"] = storage.MapsContentId
			};
			terrain.DeserializeImmediately( new JsonObject { ["__enabled"] = false, ["BakedCollision"] = bake } );
			Assert.IsTrue( JsonNode.DeepEquals( bake, terrain.Serialize()["BakedCollision"] ) );
			Assert.IsNotNull( ((IHasPhysicsDescription)terrain).Physics );

			// Different live samples make an accidental recook observable on the first restore.
			Array.Clear( storage.HeightMap );
			Array.Clear( storage.ControlMap );
			terrain.Enabled = true;

			SceneTraceResult Drop( int x, int y ) => scene.Trace.Ray(
				new Vector3( (x + 0.75f) * 10, (y + 0.75f) * 10, 200 ),
				new Vector3( (x + 0.75f) * 10, (y + 0.75f) * 10, -100 ) ).Run();

			Assert.AreEqual( 100f, Drop( 3, 2 ).HitPosition.z, 0.1f );
			Assert.IsFalse( Drop( 7, 5 ).Hit );

			if ( collisionOnly )
			{
				var revision = storage.MapsRevision;
				terrain.UpdateCollision( Terrain.SyncFlags.Height | Terrain.SyncFlags.Control, new RectInt( 0, 0, 64, 64 ) );
				Assert.AreEqual( revision, storage.MapsRevision );
			}
			else
			{
				storage.MapsChanged();
				storage.Serialize();
			}

			Assert.IsNull( ((IHasPhysicsDescription)terrain).Physics );
			terrain.EnableCollision = false;
			terrain.EnableCollision = true;
			var filled = Drop( 7, 5 );
			Assert.IsTrue( filled.Hit );
			Assert.AreEqual( 0f, filled.HitPosition.z, 0.1f );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[DataTestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void TerrainBuildsLiveCollisionWithoutABakedResource( bool missingFile )
	{
		var scene = new Scene();
		try
		{
			using var scope = scene.Push();
			var storage = new TerrainStorage();
			storage.SetResolution( 32 );
			storage.TerrainSize = 320;
			storage.TerrainHeight = 75;
			Array.Fill( storage.HeightMap, ushort.MaxValue );
			storage.Serialize();

			var terrain = scene.CreateObject().Components.Create<Terrain>( false );
			terrain.Storage = storage;
			var json = new JsonObject { ["__enabled"] = false };
			if ( missingFile )
			{
				json["BakedCollision"] = new JsonObject
				{
					["Physics"] = new JsonObject { ["Path"] = $"{_folder}/missing.vphys" },
					["MapsId"] = storage.MapsContentId
				};
			}

			terrain.DeserializeImmediately( json );
			terrain.Enabled = true;
			var hit = scene.Trace.Ray( new Vector3( 35, 25, 150 ), new Vector3( 35, 25, -100 ) ).Run();
			Assert.IsTrue( hit.Hit );
			Assert.AreEqual( 75f, hit.HitPosition.z, 0.1f );
		}
		finally
		{
			scene.Destroy();
		}
	}

	static void AssertRejected( PhysicsGroupDescription physics )
	{
		Assert.IsTrue( physics is null || !physics.IsValid || physics.Parts.Count == 0 );
	}

	[TestMethod]
	public void WellFormedPhysicsLoads()
	{
		var physics = Load( "well_formed", Physics( Part( hull: Hull() ), Part( mesh: Mesh() ), Part( sphere: Sphere() ) ) );

		Assert.IsNotNull( physics );
		Assert.IsTrue( physics.IsValid );
		Assert.AreEqual( 3, physics.Parts.Count );
		Assert.AreEqual( 1, physics.Parts[0].Hulls.Count );
		Assert.AreEqual( 1, physics.Parts[1].Meshes.Count );
		Assert.AreEqual( 6, physics.Parts[1].Meshes[0].GetIndices().Length );
		Assert.AreEqual( "bone2", physics.Parts[2].BoneName );

		var world = new PhysicsWorld();
		try
		{
			var group = world._world.SetupPhysicsFromResource( physics.ResourcePath, Transform.Zero, PhysicsMotionType.Static );

			Assert.IsNotNull( group );
			Assert.AreEqual( 3, group.BodyCount );
			Assert.AreEqual( PhysicsShapeType.SHAPE_HULL, group.GetBody( "bone0" ).Shapes.Single().ShapeType );
			Assert.AreEqual( PhysicsShapeType.SHAPE_MESH, group.GetBody( "bone1" ).Shapes.Single().ShapeType );
			Assert.AreEqual( group.GetBody( 2 ), group.GetBody( "bone2" ) );
			Assert.IsNull( group.GetBody( "bone3" ) );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	public void EngineWrittenPhysicsLoads()
	{
		const int size = 24;

		var vertices = new Vector3[size * size];
		for ( var i = 0; i < vertices.Length; i++ )
			vertices[i] = new Vector3( i % size * 16, i / size * 16, (i * 7 % 5) * 4 );

		var indices = new List<uint>();
		for ( var y = 0; y < size - 1; y++ )
		{
			for ( var x = 0; x < size - 1; x++ )
			{
				var i = (uint)(y * size + x);
				indices.AddRange( [i, i + 1, i + size + 1, i, i + size + 1, i + size] );
			}
		}

		var mesh = new PhysicsBodyBuilder().SetBoneName( "mesh" ).AddMesh( vertices, CollectionsMarshal.AsSpan( indices ), [] );
		var hull = new PhysicsBodyBuilder().SetBoneName( "hull" ).AddHull( vertices.AsSpan( 0, 48 ) ).AddBox( new Vector3( 8 ) );

		File.WriteAllBytes( Path.Combine( _directory, "engine_written.vphys_c" ), VPhysWriter.Write( [mesh, hull] ) );
		var physics = PhysicsGroupDescription.Load( $"{_folder}/engine_written.vphys" );

		Assert.IsNotNull( physics );
		Assert.IsTrue( physics.IsValid );
		Assert.AreEqual( 2, physics.Parts.Count );
		Assert.AreEqual( indices.Count, physics.Parts[0].Meshes.Single().GetIndices().Length );
		Assert.AreEqual( 2, physics.Parts[1].Hulls.Count );
	}

	[TestMethod]
	[DataRow( "m_nOrigin", DisplayName = "Edge origin past the vertices" )]
	[DataRow( "m_nNext", DisplayName = "Next edge past the edges" )]
	[DataRow( "m_nTwin", DisplayName = "Twin edge past the edges" )]
	[DataRow( "m_nFace", DisplayName = "Edge face past the faces" )]
	public void HullEdgeOutOfRangeIsRejected( string member )
	{
		var physics = Physics( Part( hull: Hull() ) );

		// 13 stays inside the allocation the unchecked origin write lands in
		HullOf( physics )["m_Edges"][11][member] = 13;

		AssertRejected( Load( $"hull_edge_{member}", physics ) );
	}

	[TestMethod]
	public void HullFaceEdgeOutOfRangeIsRejected()
	{
		var physics = Physics( Part( hull: Hull() ) );
		HullOf( physics )["m_Faces"][3]["m_nEdge"] = 12;

		AssertRejected( Load( "hull_face_edge", physics ) );
	}

	[TestMethod]
	public void HullWithFewerPlanesThanFacesIsRejected()
	{
		var physics = Physics( Part( hull: Hull() ) );
		HullOf( physics )["m_Planes"].AsArray().RemoveAt( 3 );

		AssertRejected( Load( "hull_planes", physics ) );
	}

	[TestMethod]
	[DataRow( 4, DisplayName = "Index past the vertices" )]
	[DataRow( -1, DisplayName = "Negative index" )]
	[DataRow( int.MaxValue, DisplayName = "Huge index" )]
	public void MeshTriangleIndexOutOfRangeIsRejected( int index )
	{
		var physics = Physics( Part( mesh: Mesh() ) );
		MeshOf( physics )["m_Triangles"][1]["m_nIndex"][2] = index;

		AssertRejected( Load( $"mesh_index_{index}", physics ) );
	}

	[TestMethod]
	[DataRow( 0, Leaf | 1, 2u, DisplayName = "Leaf triangles past the triangle array" )]
	[DataRow( 0, Leaf | 0x3fffffffu, 0u, DisplayName = "Leaf triangle count that overflows" )]
	[DataRow( 2, Leaf | 1, 0xffffffffu, DisplayName = "Leaf triangle offset that overflows" )]
	[DataRow( 0, 3u, 0u, DisplayName = "Child past the node array" )]
	[DataRow( 0, 0u, 0u, DisplayName = "Node that is its own child" )]
	[DataRow( 0, 1u, 0u, DisplayName = "Both children are the same node" )]
	public void MeshNodeOutOfRangeIsRejected( int node, uint children, uint triangleOffset )
	{
		var physics = Physics( Part( mesh: Mesh() ) );
		MeshOf( physics )["m_Nodes"][node] = Node( children, triangleOffset );

		AssertRejected( Load( $"mesh_node_{node}_{children}_{triangleOffset}", physics ) );
	}

	[TestMethod]
	public void MeshTreeDeeperThanTheTraversalStackIsRejected()
	{
		const int depth = 300;

		var nodes = new JsonArray();
		for ( var i = 0; i < depth; i++ )
		{
			nodes.Add( Node( 2, 0 ) );
			nodes.Add( Node( Leaf | 1, 0 ) );
		}
		nodes.Add( Node( Leaf | 1, 1 ) );

		var physics = Physics( Part( mesh: Mesh() ) );
		MeshOf( physics )["m_Nodes"] = nodes;

		AssertRejected( Load( "mesh_tree_depth", physics ) );
	}

	[TestMethod]
	public void BoneLookupNamingMissingBodyIsRejected()
	{
		var physics = Physics( Part( sphere: Sphere() ), Part( sphere: Sphere() ) );
		physics["m_indexHash"][0] = 2;

		AssertRejected( Load( "bone_index", physics ) );
	}

	[TestMethod]
	[DataRow( "m_indexHash" )]
	[DataRow( "m_bindPose" )]
	[DataRow( "m_boneNames" )]
	[DataRow( "m_parts" )]
	public void BoneTablesOfDifferentLengthsAreRejected( string member )
	{
		var physics = Physics( Part( sphere: Sphere() ), Part( sphere: Sphere() ) );
		physics[member].AsArray().RemoveAt( 1 );

		AssertRejected( Load( $"bone_table_{member}", physics ) );
	}

	[TestMethod]
	public void BoneParentNamingMissingBoneIsRejected()
	{
		var physics = Physics( Part( sphere: Sphere() ), Part( sphere: Sphere() ) );
		physics["m_boneParents"][1] = 2;

		AssertRejected( Load( "bone_parent", physics ) );
	}
}
