using NativeEngine;
using Sandbox.Resources;
using System;
using System.IO;
using System.Text.Json.Nodes;

namespace ResourceTests;

[TestClass]
public class CompiledModelBoundsTests
{
	const uint MDAT = 0x5441444D;
	const uint MBUF = 0x4655424D;
	const uint MRPH = 0x4850524D;
	const uint CTRL = 0x4C525443;

	const string MaterialPath = "materials/default/white.vmat";

	static string _folder;
	static string _directory;
	static byte[] _meshBuffers;
	static byte[] _modelData;
	static byte[] _twoMeshModelData;

	[ClassInitialize]
	public static void ClassInitialize( TestContext context )
	{
		_folder = $"compiled_model_{Guid.NewGuid():N}";
		_directory = Path.Combine( Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), "core", _folder );
		Directory.CreateDirectory( _directory );

		var model = Model.Builder.AddMesh( Triangle() ).Create();

		using var buffers = MeshGlue.SerializeMeshBuffers( model.native, 0 );
		_meshBuffers = buffers.ToArray();

		using var data = MeshGlue.SerializeModelData( model.native );
		_modelData = data.ToArray();

		using var twoMeshData = MeshGlue.SerializeModelData( Model.Builder.AddMesh( Triangle() ).AddMesh( Triangle() ).Create().native );
		_twoMeshModelData = twoMeshData.ToArray();
	}

	static Mesh Triangle()
	{
		var mesh = new Mesh( Material.Load( MaterialPath ) );
		mesh.CreateVertexBuffer( 3, new Vertex[]
		{
			new() { Position = new Vector3( 0, 0, 0 ), Normal = Vector3.Up },
			new() { Position = new Vector3( 32, 0, 0 ), Normal = Vector3.Up },
			new() { Position = new Vector3( 0, 32, 0 ), Normal = Vector3.Up }
		} );
		mesh.CreateIndexBuffer( 3, new[] { 0, 1, 2 } );
		mesh.Bounds = new BBox( Vector3.Zero, new Vector3( 32, 32, 0 ) );
		return mesh;
	}

	[ClassCleanup]
	public static void ClassCleanup()
	{
		Directory.Delete( _directory, true );
	}

	static JsonObject MeshData() => JsonNode.Parse( $$"""
		{
			"_class": "CRenderMesh",
			"m_sceneObjects":
			[
				{
					"m_vMinBounds": [ 0, 0, 0 ],
					"m_vMaxBounds": [ 32, 32, 0 ],
					"m_drawCalls":
					[
						{
							"m_nPrimitiveType": "RENDER_PRIM_TRIANGLES",
							"m_nBaseVertex": 0,
							"m_nVertexCount": 3,
							"m_nStartIndex": 0,
							"m_nIndexCount": 3,
							"m_nStartInstance": 0,
							"m_nInstanceCount": 0,
							"m_flUvDensity": 0,
							"m_vTintColor": [ 1, 1, 1 ],
							"m_CullDataIndex": -1,
							"m_nMeshID": 0,
							"m_indexBuffer": { "m_hBuffer": 0, "m_nBindOffsetBytes": 0 },
							"m_material": "{{MaterialPath}}",
							"m_vertexBuffers": [ { "m_hBuffer": 0, "m_nBindOffsetBytes": 0 } ]
						}
					],
					"m_drawCullData": [],
					"m_vTintColor": [ 0, 0, 0, 0 ]
				}
			],
			"m_constraints": [],
			"m_skeleton": { "m_bones": [], "m_boneParents": [], "m_nBoneWeightCount": 4 },
			"traceDataAllocated": 0,
			"m_attachments": [],
			"m_hitboxsets": [],
			"m_morphSet": null
		}
		""" ).AsObject();

	static JsonObject DrawCall( JsonObject mesh ) => mesh["m_sceneObjects"][0]["m_drawCalls"][0].AsObject();

	static JsonObject Attachment( int influences ) => JsonNode.Parse( $$"""
		{
			"key": "hand",
			"value":
			{
				"m_name": "hand",
				"m_influenceNames": [ "", "", "" ],
				"m_vInfluenceOffsets": [ [ 0, 0, 0 ], [ 0, 0, 0 ], [ 0, 0, 0 ] ],
				"m_vInfluenceRotations": [ [ 0, 0, 0, 1 ], [ 0, 0, 0, 1 ], [ 0, 0, 0, 1 ] ],
				"m_influenceWeights": [ 1, 0, 0 ],
				"m_bInfluenceRootTransform": [ true, false, false ],
				"m_nInfluences": {{influences}},
				"m_bIgnoreRotation": false
			}
		}
		""" ).AsObject();

	static JsonObject MorphData() => JsonNode.Parse( """
		{
			"m_nWidth": 0,
			"m_nHeight": 0,
			"m_nLookupType": "LOOKUP_TYPE_VERTEX_ID",
			"m_nEncodingType": "ENCODING_TYPE_OBJECT_SPACE",
			"m_bundleTypes": [],
			"m_morphDatas": [],
			"m_pTextureAtlas": "",
			"m_FlexDesc": [ { "m_szFacs": "smile" } ],
			"m_FlexControllers": [ { "m_szName": "smile", "m_szType": "default", "min": 0, "max": 1 } ],
			"m_FlexRules": [ { "m_nFlex": 0, "m_FlexOps": [ { "m_OpCode": "FLEX_OP_FETCH1", "m_Data": 0 } ] } ]
		}
		""" ).AsObject();

	static byte[] Block( JsonNode json )
	{
		var kv = EngineGlue.JsonToKeyValues3( json.ToJsonString() );

		try
		{
			// JSON can't mark a string as a resource reference, and the mesh loader only resolves those
			var sceneObjects = kv.FindMember( "m_sceneObjects" );
			for ( var i = 0; !sceneObjects.IsNull && i < sceneObjects.GetArrayLength(); i++ )
			{
				var drawCalls = sceneObjects.GetArrayElement( i ).FindMember( "m_drawCalls" );
				for ( var j = 0; j < drawCalls.GetArrayLength(); j++ )
					drawCalls.GetArrayElement( j ).FindMember( "m_material" ).SetValueResourceString( MaterialPath );
			}

			using var buffer = kv.Save();
			return buffer.ToArray();
		}
		finally
		{
			kv.DeleteThis();
		}
	}

	static Model Load( string name, JsonObject mesh = null, byte[] buffers = null, JsonObject morph = null, byte[] modelData = null, int meshEntries = 1 )
	{
		var resource = new ResourceWriter { ResourceVersion = 1 };
		resource.AddExternalReference( MaterialPath );

		var vbibBlock = resource.RegisterAdditionalBlock( MBUF, buffers ?? _meshBuffers );
		var dataBlock = resource.RegisterAdditionalBlock( MDAT, Block( mesh ?? MeshData() ) );
		var morphBlock = morph is null ? -1 : resource.RegisterAdditionalBlock( MRPH, Block( morph ) );

		var meshes = new JsonArray();
		for ( var i = 0; i < meshEntries; i++ )
		{
			meshes.Add( new JsonObject
			{
				["name"] = $"mesh{i}",
				["mesh_index"] = i,
				["data_block"] = dataBlock,
				["vbib_block"] = vbibBlock,
				["morph_block"] = morphBlock,
				["morph_texture"] = ""
			} );
		}

		resource.RegisterAdditionalBlock( CTRL, Block( new JsonObject { ["embedded_meshes"] = meshes } ) );
		resource.SetDataBlock( modelData ?? _modelData );

		File.WriteAllBytes( Path.Combine( _directory, $"{name}.vmdl_c" ), resource.ToArray() );
		return Model.Load( $"{_folder}/{name}.vmdl" );
	}

	static void AssertRejected( Model model )
	{
		Assert.IsTrue( model is null || model.IsError );
	}

	[TestMethod]
	public void WellFormedModelLoads()
	{
		var mesh = MeshData();
		mesh["m_attachments"].AsArray().Add( Attachment( 3 ) );

		var model = Load( "well_formed", mesh, morph: MorphData() );

		Assert.IsNotNull( model );
		Assert.IsFalse( model.IsError );
		Assert.AreEqual( 1, model.MeshInfo.TotalDrawCalls );
		Assert.AreEqual( 1, model.AttachmentCount );
		Assert.AreEqual( 1, model.MorphCount );
	}

	[TestMethod]
	public void DrawCallWithTooManyVertexBuffersIsRejected()
	{
		var mesh = MeshData();
		var vertexBuffers = DrawCall( mesh )["m_vertexBuffers"].AsArray();
		while ( vertexBuffers.Count < 5 )
			vertexBuffers.Add( new JsonObject { ["m_hBuffer"] = 0, ["m_nBindOffsetBytes"] = 0 } );

		// Without the limit the fifth binding lands on the vector's own count, 1 keeps that load survivable
		vertexBuffers[4]["m_hBuffer"] = 1;

		AssertRejected( Load( "vertex_buffer_count", mesh ) );
	}

	[TestMethod]
	public void AttachmentWithTooManyInfluencesIsRejected()
	{
		var mesh = MeshData();
		mesh["m_attachments"].AsArray().Add( Attachment( 4 ) );

		AssertRejected( Load( "attachment_influences", mesh ) );
	}

	[TestMethod]
	public void DrawCallNamingMissingBufferIsRejected()
	{
		var indexBuffer = MeshData();
		DrawCall( indexBuffer )["m_indexBuffer"]["m_hBuffer"] = 7;
		AssertRejected( Load( "index_buffer_binding", indexBuffer ) );

		var vertexBuffer = MeshData();
		DrawCall( vertexBuffer )["m_vertexBuffers"][0]["m_hBuffer"] = 0x7fff00000000;
		AssertRejected( Load( "vertex_buffer_binding", vertexBuffer ) );
	}

	[TestMethod]
	public void EmbeddedMeshCountMustMatchMeshSlots()
	{
		AssertRejected( Load( "missing_embedded_mesh", modelData: _twoMeshModelData ) );
		AssertRejected( Load( "extra_embedded_mesh", meshEntries: 2 ) );
	}

	static byte[] MeshBuffers( bool indexBuffer, int elementCount, int elementSize, int dataSize )
	{
		var bytes = new byte[_meshBuffers.Length + Math.Min( dataSize, 64 )];
		_meshBuffers.CopyTo( bytes, 0 );

		var array = indexBuffer ? 8 : 0;
		var entry = array + BitConverter.ToInt32( bytes, array );
		BitConverter.TryWriteBytes( bytes.AsSpan( entry ), elementCount );
		BitConverter.TryWriteBytes( bytes.AsSpan( entry + 4 ), elementSize );
		BitConverter.TryWriteBytes( bytes.AsSpan( entry + 16 ), _meshBuffers.Length - (entry + 16) );
		BitConverter.TryWriteBytes( bytes.AsSpan( entry + 20 ), dataSize );
		return bytes;
	}

	[TestMethod]
	public void WellFormedMeshBufferLoads()
	{
		var model = Load( "mesh_buffer", buffers: MeshBuffers( true, 3, 4, 12 ) );

		Assert.IsNotNull( model );
		Assert.IsFalse( model.IsError );
	}

	[TestMethod]
	[DataRow( true, 3, 4, 1, DisplayName = "Index data that does not decode" )]
	[DataRow( true, 3, 1, 3, DisplayName = "Index size other than 2 or 4" )]
	[DataRow( true, 4, 4, 1, DisplayName = "Encoded index count that is not whole triangles" )]
	[DataRow( false, 1, 1024, 1, DisplayName = "Encoded vertex size above the decoder limit" )]
	[DataRow( false, 1, 6, 1, DisplayName = "Encoded vertex size that is not a multiple of 4" )]
	[DataRow( true, 0x40000000, 4, 1, DisplayName = "Size that overflows 32 bits" )]
	[DataRow( true, -1, 4, 1, DisplayName = "Negative element count" )]
	[DataRow( true, 3, 4, 0x10000, DisplayName = "Data past the end of the block" )]
	public void MalformedMeshBufferIsRejected( bool indexBuffer, int elementCount, int elementSize, int dataSize )
	{
		AssertRejected( Load( $"mesh_buffer_{indexBuffer}_{elementCount}_{elementSize}_{dataSize}", buffers: MeshBuffers( indexBuffer, elementCount, elementSize, dataSize ) ) );
	}

	[TestMethod]
	public void FlexRuleForMissingFlexIsRejected()
	{
		var morph = MorphData();
		morph["m_FlexRules"][0]["m_nFlex"] = 1;

		AssertRejected( Load( "flex_rule_index", morph: morph ) );
	}

	[TestMethod]
	[DataRow( "FLEX_OP_COMBO", 0 )]
	[DataRow( "FLEX_OP_COMBO", -8 )]
	[DataRow( "FLEX_OP_DOMINATE", 0 )]
	[DataRow( "FLEX_OP_DOMINATE", -8 )]
	[DataRow( "FLEX_OP_DOMINATE", int.MaxValue )]
	public void FlexRuleWithBadOperandCountIsRejected( string op, int count )
	{
		var morph = MorphData();
		morph["m_FlexRules"][0]["m_FlexOps"].AsArray().Add( new JsonObject { ["m_OpCode"] = op, ["m_Data"] = count } );

		AssertRejected( Load( $"flex_rule_{op}_{count}", morph: morph ) );
	}
}
