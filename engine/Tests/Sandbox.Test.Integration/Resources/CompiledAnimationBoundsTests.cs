using Sandbox.Animation;
using Sandbox.Resources;
using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace ResourceTests;

[TestClass]
public class CompiledAnimationBoundsTests
{
	static string _folder;
	static string _directory;

	[ClassInitialize]
	public static void ClassInitialize( TestContext context )
	{
		_folder = $"compiled_animation_{Guid.NewGuid():N}";
		_directory = Path.Combine( Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), "core", _folder );
		Directory.CreateDirectory( _directory );
	}

	[ClassCleanup]
	public static void ClassCleanup()
	{
		Directory.Delete( _directory, true );
	}

	static string Write( string name, JsonObject data, ushort version = 0 )
	{
		var writer = new ResourceWriter { ResourceVersion = version };
		writer.SetDataBlock( AnimationResourceGuidTests.CompileData( data ) );
		File.WriteAllBytes( Path.Combine( _directory, $"{name}_c" ), writer.ToArray() );
		return $"{_folder}/{name}";
	}

	static JsonObject SkeletonData( params int[] parents ) => new()
	{
		["m_boneIDs"] = new JsonArray( parents.Select( ( _, i ) => (JsonNode)$"bone{i}" ).ToArray() ),
		["m_parentIndices"] = new JsonArray( parents.Select( x => (JsonNode)x ).ToArray() ),
		["m_parentSpaceReferencePose"] = new JsonArray( parents.Select( _ => JsonNode.Parse( "[0,0,0,1,0,0,0,1]" ) ).ToArray() )
	};

	static JsonObject Range( float start, float length ) => new() { ["m_flRangeStart"] = start, ["m_flRangeLength"] = length };

	static JsonObject StaticTrack( float x ) => new()
	{
		["m_bIsRotationStatic"] = true,
		["m_bIsTranslationStatic"] = true,
		["m_bIsScaleStatic"] = true,
		["m_translationRangeX"] = Range( x, 0.1f ),
		["m_scaleRange"] = Range( 1, 0.1f )
	};

	static JsonObject MovingTrack( int readOffset ) => new()
	{
		["m_bIsRotationStatic"] = true,
		["m_bIsTranslationStatic"] = false,
		["m_bIsScaleStatic"] = true,
		["m_translationRangeX"] = Range( 0, 65535 ),
		["m_translationRangeY"] = Range( 0, 65535 ),
		["m_translationRangeZ"] = Range( 0, 65535 ),
		["m_scaleRange"] = Range( 1, 0.1f ),
		["m_nTrackReadOffset"] = readOffset
	};

	// Two frames, a static root and one bone whose translation is three samples a frame
	static JsonObject ClipData( string skeleton ) => new()
	{
		["m_skeleton"] = skeleton,
		["m_nNumFrames"] = 2,
		["m_flDuration"] = 1,
		["m_compressedPoseData"] = new JsonArray( 10, 20, 30, 40, 50, 60 ),
		["m_compressedPoseOffsets"] = new JsonArray( 0, 3 ),
		["m_rootMotion"] = JsonNode.Parse( """{"m_nNumFrames":2,"m_transforms":[[0,0,0,1,0,0,0,1]]}""" ),
		["m_trackCompressionSettings"] = new JsonArray( StaticTrack( 7 ), MovingTrack( 0 ) )
	};

	static JsonObject FloatChannels( int channels, int offsets = 2 ) => new()
	{
		["m_setID"] = "weights",
		["m_channelSettings"] = new JsonArray( Enumerable.Range( 0, channels ).Select( _ => (JsonNode)new JsonObject { ["m_range"] = Range( 5, 0.1f ), ["m_bIsStatic"] = true } ).ToArray() ),
		["m_compressedData"] = new JsonArray(),
		["m_compressedOffsets"] = new JsonArray( Enumerable.Range( 0, offsets ).Select( _ => (JsonNode)0 ).ToArray() )
	};

	static string TwoBoneSkeleton( string name )
	{
		var skeleton = SkeletonData( -1, 0 );
		skeleton["m_floatChannelSets"] = JsonNode.Parse( """[ { "m_ID": "weights", "m_channelIDs": [ "left" ] } ]""" );
		return Write( $"{name}.skel", skeleton );
	}

	static void AssertRejected( Resource resource )
	{
		Assert.IsTrue( resource is null || resource.IsError );
	}

	[TestMethod]
	public void WellFormedSkeletonLoads()
	{
		var skeleton = Skeleton.Load( Write( "chain.skel", SkeletonData( -1, 0, 1, 1 ) ) );

		Assert.IsNotNull( skeleton );
		Assert.IsFalse( skeleton.IsError );
		Assert.AreEqual( 4, skeleton.BoneCount );
	}

	[TestMethod]
	[DataRow( new[] { -1, 7 }, DisplayName = "Parent past the last bone" )]
	[DataRow( new[] { -1, 2, 1 }, DisplayName = "Parent after its child" )]
	[DataRow( new[] { -1, 1 }, DisplayName = "Bone that is its own parent" )]
	[DataRow( new[] { -1, -2 }, DisplayName = "Negative parent other than none" )]
	[DataRow( new[] { 0, 0 }, DisplayName = "First bone with a parent" )]
	public void SkeletonParentOutsideEarlierBonesIsRejected( int[] parents )
	{
		AssertRejected( Skeleton.Load( Write( $"parents_{string.Join( "_", parents )}.skel", SkeletonData( parents ) ) ) );
	}

	[TestMethod]
	public void WellFormedClipSamples()
	{
		var data = ClipData( TwoBoneSkeleton( "sampled" ) );
		data["m_floatChannelData"] = new JsonArray( FloatChannels( 1 ) );

		var clip = Clip.Load( Write( "sampled.anim", data ) );

		Assert.IsNotNull( clip );
		Assert.IsTrue( clip.IsBound );
		Assert.AreEqual( 7f, clip.GetLocalTransform( 0, 0 ).Position.x );
		Assert.AreEqual( new Vector3( 10, 20, 30 ), clip.GetLocalTransform( 0, 1 ).Position );
		Assert.AreEqual( new Vector3( 40, 50, 60 ), clip.GetLocalTransform( 1, 1 ).Position );
		Assert.IsTrue( clip.TryGetFloatChannel( 0, "weights", "left", out var value ) );
		Assert.AreEqual( 5f, value );
	}

	[TestMethod]
	public void FloatChannelDataWiderThanItsSetIsIgnored()
	{
		// The set's value buffer rounds up to four floats, so four channels stay inside it without the check
		var data = ClipData( TwoBoneSkeleton( "wide" ) );
		data["m_floatChannelData"] = new JsonArray( FloatChannels( 4 ) );

		var clip = Clip.Load( Write( "wide.anim", data ) );

		Assert.IsNotNull( clip );
		Assert.IsFalse( clip.TryGetFloatChannel( 0, "weights", "left", out var value ) );
		Assert.AreEqual( 0f, value );
	}

	[TestMethod]
	[DataRow( "track_offset_past_frame", DisplayName = "Track read offset past the frame" )]
	[DataRow( "track_offset_negative", DisplayName = "Negative track read offset" )]
	[DataRow( "frame_offset_past_data", DisplayName = "Frame offset past the pose data" )]
	[DataRow( "frame_longer_than_data", DisplayName = "Frame longer than the pose data" )]
	[DataRow( "float_offsets_short", DisplayName = "Float channel offsets for fewer frames" )]
	[DataRow( "float_offset_past_data", DisplayName = "Float channel offset past its data" )]
	public void ClipReadOffsetOutsideItsDataIsRejected( string name )
	{
		var data = ClipData( TwoBoneSkeleton( name ) );

		switch ( name )
		{
			case "track_offset_past_frame":
				data["m_trackCompressionSettings"][1]["m_nTrackReadOffset"] = 4096;
				break;
			case "track_offset_negative":
				data["m_trackCompressionSettings"][1]["m_nTrackReadOffset"] = -4096;
				break;
			case "frame_offset_past_data":
				data["m_compressedPoseOffsets"] = new JsonArray( 0, 4096 );
				break;
			case "frame_longer_than_data":
				data["m_compressedPoseData"] = new JsonArray( 10, 20, 30, 40 );
				break;
			case "float_offsets_short":
				data["m_floatChannelData"] = new JsonArray( FloatChannels( 1, offsets: 1 ) );
				break;
			case "float_offset_past_data":
				var channels = FloatChannels( 1 );
				channels["m_channelSettings"][0]["m_bIsStatic"] = false;
				channels["m_compressedData"] = new JsonArray( 1, 2 );
				channels["m_compressedOffsets"] = new JsonArray( 0, 4096 );
				data["m_floatChannelData"] = new JsonArray( channels );
				break;
		}

		AssertRejected( Clip.Load( Write( $"{name}.anim", data ) ) );
	}

	[TestMethod]
	public void ClipWithFewerTracksThanBonesIsNotBound()
	{
		var data = ClipData( TwoBoneSkeleton( "short" ) );
		data["m_trackCompressionSettings"] = new JsonArray( StaticTrack( 7 ) );
		data["m_compressedPoseData"] = new JsonArray( 0 );
		data["m_compressedPoseOffsets"] = new JsonArray( 0, 0 );

		var clip = Clip.Load( Write( "short.anim", data ) );

		Assert.IsTrue( clip is null || !clip.IsBound );
	}

	static JsonObject Node( string type, string fields = "{}" )
	{
		var node = JsonNode.Parse( fields ).AsObject();
		node["_class"] = type;
		return node;
	}

	// 0 passthrough (root), 1 reference pose, 2 float, 3 bool, 4 and, 5 selector, 6 layers, 7 state, 8 state machine, 9 blend 2d
	static JsonArray GraphNodes() => new(
		Node( "CPassthroughNode", """{ "m_childNodeIdx": 1 }""" ),
		Node( "CReferencePoseNode" ),
		Node( "CConstFloatNode", """{ "m_value": 1 }""" ),
		Node( "CConstBoolNode", """{ "m_value": true }""" ),
		Node( "CAndNode", """{ "m_conditionNodeIndices": [ 3 ] }""" ),
		Node( "CSelectorNode", """{ "m_optionNodeIndices": [ 1 ], "m_conditionNodeIndices": [ 4 ] }""" ),
		Node( "CLayerBlendNode", """
			{
				"m_baseNodeIdx": 1,
				"m_layerDefinitions": [ { "m_inputNodeIdx": 1, "m_weightValueNodeIdx": 2, "m_boneMaskValueNodeIdx": -1, "m_rootMotionWeightValueNodeIdx": -1 } ]
			}
			""" ),
		Node( "CStateNode", """{ "m_childNodeIdx": 1 }""" ),
		Node( "CStateMachineNode", """
			{
				"m_stateDefinition": [ { "m_stateNodeIdx": 7, "m_entryConditionNodeIdx": -1, "m_transitionDefinition": [] } ],
				"m_defaultStateIndex": 0
			}
			""" ),
		Node( "CBlend2DNode", """
			{
				"m_sourceNodeIndices": [ 1, 1, 1 ],
				"m_inputParameterNodeIdx0": 2,
				"m_inputParameterNodeIdx1": 2,
				"m_values": [ [ 0, 0 ], [ 1, 0 ], [ 0, 1 ] ],
				"m_indices": [ 0, 1, 2 ],
				"m_hullIndices": [ 0, 1, 2, 0 ]
			}
			""" ) );

	static Graph LoadGraph( string name, JsonArray nodes, JsonObject definition = null )
	{
		definition ??= new JsonObject();
		definition["m_rootNodeIdx"] = 0;
		definition["m_nodeDefinitions"] = nodes;

		var data = new JsonObject
		{
			["m_skeleton"] = Write( $"{name}.skel", SkeletonData( -1 ) ),
			["m_graphDefinition"] = definition
		};

		return Graph.Load( Write( $"{name}.ag", data, version: 1 ) );
	}

	[TestMethod]
	public void WellFormedGraphLoadsAndRuns()
	{
		var graph = LoadGraph( "well_formed", GraphNodes() );

		Assert.IsNotNull( graph );
		Assert.IsFalse( graph.IsError );

		var mesh = new Mesh( Material.Load( "materials/default/white.vmat" ) );
		mesh.CreateVertexBuffer( 3, new Vertex[]
		{
			new() { Position = new Vector3( 0, 0, 0 ), Normal = Vector3.Up },
			new() { Position = new Vector3( 32, 0, 0 ), Normal = Vector3.Up },
			new() { Position = new Vector3( 0, 32, 0 ), Normal = Vector3.Up }
		} );
		mesh.CreateIndexBuffer( 3, new[] { 0, 1, 2 } );
		mesh.Bounds = new BBox( Vector3.Zero, new Vector3( 32, 32, 0 ) );

		var model = Model.Builder.AddMesh( mesh ).AddBone( "bone0", Vector3.Zero, Rotation.Identity ).Create();
		var world = new SceneWorld();
		try
		{
			var actor = new SceneModel( world, model, Transform.Zero ) { UseAnimGraph = true };
			actor.Animation.Graph = graph;

			for ( var i = 0; i < 4; i++ )
				actor.Update( 0.125f );

			Assert.IsTrue( actor.Animation.IsValid );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	[DataRow( "edge_past_the_nodes", DisplayName = "Edge to an index past the nodes" )]
	[DataRow( "edge_negative", DisplayName = "Edge to a negative index" )]
	[DataRow( "pose_edge_to_value", DisplayName = "Pose edge to a value node" )]
	[DataRow( "bool_edge_to_float", DisplayName = "Bool edge to a float node" )]
	[DataRow( "clip_edge_to_pose", DisplayName = "Clip edge to a pose node that is not a clip" )]
	[DataRow( "velocity_blend_source", DisplayName = "Velocity blend source that is not a clip" )]
	[DataRow( "velocity_scale_child", DisplayName = "Velocity based speed scale child that is not a clip" )]
	[DataRow( "lookup_past_the_nodes", DisplayName = "Run time lookup of an index past the nodes" )]
	[DataRow( "lookup_wrong_type", DisplayName = "Run time lookup of a node of another type" )]
	[DataRow( "layer_weight_wrong_type", DisplayName = "Layer weight that is not a float node" )]
	[DataRow( "selector_tables", DisplayName = "Selector with fewer conditions than options" )]
	[DataRow( "blend_space_index", DisplayName = "Blend space triangle naming a missing source" )]
	[DataRow( "default_state", DisplayName = "State machine default state past its states" )]
	[DataRow( "external_graph_slot", DisplayName = "External graph slot on a node that is not a referenced graph" )]
	[DataRow( "external_pose_slot", DisplayName = "External pose slot on a node that is not an external pose" )]
	public void GraphEdgeToMissingOrMistypedNodeIsRejected( string name )
	{
		var nodes = GraphNodes();
		var definition = new JsonObject();

		switch ( name )
		{
			case "edge_past_the_nodes":
				nodes[0]["m_childNodeIdx"] = 40;
				break;
			case "edge_negative":
				nodes[0]["m_childNodeIdx"] = -7;
				break;
			case "pose_edge_to_value":
				nodes[0]["m_childNodeIdx"] = 2;
				break;
			case "bool_edge_to_float":
				nodes[5]["m_conditionNodeIndices"] = new JsonArray( 2 );
				break;
			case "clip_edge_to_pose":
				nodes.Add( Node( "CClipSelectorNode", """{ "m_optionNodeIndices": [ 1 ], "m_conditionNodeIndices": [ 4 ] }""" ) );
				break;
			case "velocity_blend_source":
				nodes.Add( Node( "CVelocityBlendNode", """{ "m_sourceNodeIndices": [ 1, 1 ], "m_parameterValueNodeIdx": 2 }""" ) );
				break;
			case "velocity_scale_child":
				nodes.Add( Node( "CVelocityBasedSpeedScaleNode", """{ "m_childNodeIdx": 1, "m_inputValueNodeIdx": 2, "m_defaultInputValue": 1 }""" ) );
				break;
			case "lookup_past_the_nodes":
				nodes[4]["m_conditionNodeIndices"] = new JsonArray( 40 );
				break;
			case "lookup_wrong_type":
				nodes[4]["m_conditionNodeIndices"] = new JsonArray( 2 );
				break;
			case "layer_weight_wrong_type":
				nodes[6]["m_layerDefinitions"][0]["m_weightValueNodeIdx"] = 3;
				break;
			case "selector_tables":
				nodes[5]["m_conditionNodeIndices"] = new JsonArray();
				break;
			case "blend_space_index":
				nodes[9]["m_indices"] = new JsonArray( 0, 1, 9 );
				break;
			case "default_state":
				nodes[8]["m_defaultStateIndex"] = 3;
				break;
			case "external_graph_slot":
				definition["m_externalGraphSlots"] = JsonNode.Parse( """[ { "m_nodeIdx": 1, "m_slotID": "slot" } ]""" );
				break;
			case "external_pose_slot":
				definition["m_externalPoseSlots"] = JsonNode.Parse( """[ { "m_nodeIdx": 1, "m_slotID": "slot" } ]""" );
				break;
		}

		AssertRejected( LoadGraph( name, nodes, definition ) );
	}
}
