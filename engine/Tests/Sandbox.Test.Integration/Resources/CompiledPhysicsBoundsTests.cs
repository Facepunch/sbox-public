using NativeEngine;
using Sandbox.Resources;
using System;
using System.IO;
using System.Linq;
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

	static PhysicsGroupDescription Load( string name, JsonObject physics )
	{
		var kv = EngineGlue.JsonToKeyValues3( physics.ToJsonString() );

		try
		{
			using var buffer = kv.Save();

			var resource = new ResourceWriter { ResourceVersion = 1 };
			resource.SetDataBlock( buffer.ToArray() );
			File.WriteAllBytes( Path.Combine( _directory, $"{name}.vphys_c" ), resource.ToArray() );
		}
		finally
		{
			kv.DeleteThis();
		}

		return PhysicsGroupDescription.Load( $"{_folder}/{name}.vphys" );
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
			var group = ((PhysicsWorld3d)world._world).native.CreateAggregateInstance( physics.ResourcePath, Transform.Zero, 0, PhysicsMotionType.Static );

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
