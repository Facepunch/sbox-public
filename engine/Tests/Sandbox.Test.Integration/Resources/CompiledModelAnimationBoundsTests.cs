using NativeEngine;
using Sandbox.Resources;
using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace ResourceTests;

[TestClass]
public class CompiledModelAnimationBoundsTests
{
	const uint MDAT = 0x5441444D;
	const uint MBUF = 0x4655424D;
	const uint CTRL = 0x4C525443;
	const uint ASEQ = 0x51455341;
	const uint AGRP = 0x50524741;
	const uint ANIM = 0x4D494E41;

	const int FieldFloat = 1;
	const int FieldVector = 3;
	const int FieldQuaternion = 4;
	const int FieldInt = 5;
	const int FieldVector4D = 27;

	static string _folder;
	static string _directory;
	static byte[] _meshBuffers;
	static byte[] _meshData;
	static byte[] _modelData;

	[ClassInitialize]
	public static void ClassInitialize( TestContext context )
	{
		_folder = $"compiled_model_animation_{Guid.NewGuid():N}";
		_directory = Path.Combine( Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), "core", _folder );
		Directory.CreateDirectory( _directory );

		var model = Model.Builder.AddMesh( CompiledModelBoundsTests.Triangle() )
			.AddBone( "root", Vector3.Zero, Rotation.Identity )
			.AddBone( "arm", new Vector3( 8, 0, 0 ), Rotation.Identity, "root" )
			.Create();

		_meshBuffers = MeshGlue.SerializeMeshBuffers( model.native, 0 );

		_meshData = MeshGlue.SerializeMeshData( model.native, 0 );

		// The engine's writer leaves the skeleton out of the model block
		_modelData = CompiledModelBoundsTests.Block( JsonNode.Parse( """
			{
				"m_name": "animated",
				"m_refMeshes": [ "" ],
				"m_refMeshGroupMasks": [ 1 ],
				"m_refLODGroupMasks": [ 1 ],
				"m_lodGroupSwitchDistances": [ 0 ],
				"m_meshGroups": [ "default" ],
				"m_nDefaultMeshGroupMask": 1,
				"m_modelSkeleton":
				{
					"m_boneName": [ "root", "arm" ],
					"m_nParent": [ -1, 0 ],
					"m_boneSphere": [ 1, 1 ],
					"m_nFlag": [ 261312, 261312 ],
					"m_bonePosParent": [ [ 0, 0, 0 ], [ 8, 0, 0 ] ],
					"m_boneRotParent": [ [ 0, 0, 0, 1 ], [ 0, 0, 0, 1 ] ]
				}
			}
			""" ) );
	}

	[ClassCleanup]
	public static void ClassCleanup()
	{
		Directory.Delete( _directory, true );
	}

	record Channel( string Variable, int Type, string Elements, string Masks = "1, 65536", string Names = "\"root\", \"arm\"" );

	// What the engine writes for a root and an arm bone: elements 0 to 2 are the root's, 3 to 5 the arm's
	static Channel[] Channels() =>
	[
		new( "Position", FieldVector, "0, 3" ),
		new( "Angle", FieldQuaternion, "1, 4" ),
		new( "Scale", FieldFloat, "2, 5" )
	];

	static string Group( Channel[] channels, int elements = 6 ) => $$"""
		{
			m_nFlags = 0
			m_name = "test"
			m_localHAnimArray = [ "" ]
			m_includedGroupArray = [  ]
			m_decodeKey =
			{
				m_name = "test"
				m_boneArray =
				[
					{ m_name = "root" m_parent = -1 m_pos = [ 0.0, 0.0, 0.0 ] m_quat = [ 0.0, 0.0, 0.0, 1.0 ] m_qAlignment = [ 0.0, 0.0, 0.0, 1.0 ] m_flags = 261312 },
					{ m_name = "arm" m_parent = 0 m_pos = [ 8.0, 0.0, 0.0 ] m_quat = [ 0.0, 0.0, 0.0, 1.0 ] m_qAlignment = [ 0.0, 0.0, 0.0, 1.0 ] m_flags = 261312 },
				]
				m_userArray = [  ]
				m_morphArray = [  ]
				m_nChannelElements = {{elements}}
				m_dataChannelArray =
				[
					{{string.Join( "\n", channels.Select( x => $$"""
						{
							m_szChannelClass = "BoneChannel"
							m_szVariableName = "{{x.Variable}}"
							m_nFlags = 0
							m_nType = {{x.Type}}
							m_szGrouping = ""
							m_szDescription = ""
							m_szElementNameArray = [ {{x.Names}} ]
							m_nElementIndexArray = [ {{x.Elements}} ]
							m_nElementMaskArray = [ {{x.Masks}} ]
						},
						""" ) )}}
				]
			}
			m_szScripts = [  ]
		}
		""";

	static byte[] Floats( params float[] values ) => values.SelectMany( BitConverter.GetBytes ).ToArray();

	// The header decoding reads: decoder, field type, element count, size, then the element numbers and the frames
	static string Container( int decoder, int fieldType, int count, ushort[] elements, byte[] frames )
	{
		var bytes = new[] { (short)decoder, (short)fieldType, (short)count, (short)(8 + elements.Length * 2 + frames.Length) }
			.SelectMany( BitConverter.GetBytes )
			.Concat( elements.SelectMany( BitConverter.GetBytes ) )
			.Concat( frames );

		return string.Join( " ", bytes.Select( x => x.ToString( "X2" ) ) );
	}

	// Three frames of the arm moving along y
	static string ArmPositions( int decoder = 0, int count = 1, ushort[] elements = null ) =>
		Container( decoder, FieldVector, count, elements ?? [3], Floats( 8, 0, 0, 8, 4, 0, 8, 8, 0 ) );

	static string ArmAngles() =>
		Container( 1, FieldQuaternion, 1, [4], Floats( 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1 ) );

	record Segment( int Channel, string Container );

	static Segment[] Segments() => [new( 0, ArmPositions() ), new( 1, ArmAngles() )];

	static string Animation( Segment[] segments, string segmentIndices = "0, 1", int frames = 3, int framesPerBlock = 0, string extraAnimation = "" ) => $$"""
		{
			m_name = "test"
			m_animArray =
			[
				{
					m_name = "wave"
					fps = 30.0
					m_pData =
					{
						m_fileName = ""
						m_nFrames = {{frames}}
						m_nFramesPerBlock = {{framesPerBlock}}
						m_frameblockArray = [ { m_nStartFrame = 0 m_nEndFrame = 2 m_segmentIndexArray = [ {{segmentIndices}} ] }, ]
					}
				},
				{{extraAnimation}}
			]
			m_decoderArray =
			[
				{ m_szName = "CCompressedFullVector3" m_nVersion = 0 m_nType = 3 },
				{ m_szName = "CCompressedFullQuaternion" m_nVersion = 0 m_nType = 4 },
			]
			m_nMaxUniqueFrameIndex = {{segments.Length * 3}}
			m_segmentArray =
			[
				{{string.Join( "\n", segments.Select( ( x, i ) => $$"""
					{
						m_nUniqueFrameIndex = {{i * 3}}
						m_nLocalElementMasks = 65536
						m_nLocalChannel = {{x.Channel}}
						m_container = #[ {{x.Container}} ]
					},
					""" ) )}}
			]
		}
		""";

	static byte[] TextBlock( string text )
	{
		var kv = EngineGlue.LoadKeyValues3( text.Trim() );
		Assert.IsFalse( kv.IsNull );

		try
		{
			return kv.Save();
		}
		finally
		{
			kv.DeleteThis();
		}
	}

	static Model Load( string name, string group = null, string animation = null, string sequences = null )
	{
		var resource = new ResourceWriter { ResourceVersion = 1 };
		resource.AddExternalReference( CompiledModelBoundsTests.MaterialPath );

		var meshes = new JsonArray( new JsonObject
		{
			["name"] = "mesh0",
			["mesh_index"] = 0,
			["data_block"] = resource.RegisterAdditionalBlock( MDAT, _meshData ),
			["vbib_block"] = resource.RegisterAdditionalBlock( MBUF, _meshBuffers ),
			["morph_block"] = -1,
			["morph_texture"] = ""
		} );

		var embedded = new JsonObject
		{
			["group_data_block"] = resource.RegisterAdditionalBlock( AGRP, TextBlock( group ?? Group( Channels() ) ) ),
			["anim_data_block"] = resource.RegisterAdditionalBlock( ANIM, TextBlock( animation ?? Animation( Segments() ) ) ),
			["seqgroup_data_block"] = sequences is null ? -1 : resource.RegisterAdditionalBlock( ASEQ, TextBlock( sequences ) )
		};

		resource.RegisterAdditionalBlock( CTRL, CompiledModelBoundsTests.Block( new JsonObject { ["embedded_meshes"] = meshes, ["embedded_animation"] = embedded } ) );
		resource.SetDataBlock( _modelData );

		File.WriteAllBytes( Path.Combine( _directory, $"{name}.vmdl_c" ), resource.ToArray() );
		return Model.Load( $"{_folder}/{name}.vmdl" );
	}

	static void AssertNoAnimation( Model model )
	{
		Assert.IsTrue( model is null || model.IsError || model.AnimationCount == 0 );
	}

	/// <summary>
	/// Resource paths reach the file system lower-cased. On a case-sensitive one, a file written with capitals after
	/// startup, into a folder also made after startup (as this class's is), is still found by repairing the path's case.
	/// </summary>
	[TestMethod]
	public void ModelWrittenWithCapitalsAfterStartupLoads()
	{
		var model = Load( "Written_With_Capitals" );

		Assert.IsNotNull( model );
		Assert.IsFalse( model.IsError );
		Assert.AreEqual( 1, model.AnimationCount );
	}

	[TestMethod]
	public void WellFormedAnimationLoadsAndPlays()
	{
		var model = Load( "well_formed" );

		Assert.IsNotNull( model );
		Assert.IsFalse( model.IsError );
		Assert.AreEqual( 2, model.BoneCount );
		Assert.AreEqual( 1, model.AnimationCount );
		Assert.AreEqual( "wave", model.GetAnimationName( 0 ) );

		var world = new SceneWorld();
		try
		{
			var actor = new SceneModel( world, model, Transform.Zero ) { UseAnimGraph = false };
			actor.CurrentSequence.Name = "wave";
			actor.CurrentSequence.TimeNormalized = 1;
			actor.Update( 0 );

			Assert.AreEqual( 8f, actor.GetBoneWorldTransform( (StringToken)"arm" ).Position.y, 0.01f );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	[DataRow( "duplicate", DisplayName = "Element claimed by two channels" )]
	[DataRow( "past_end", DisplayName = "Element number past the element count" )]
	[DataRow( "negative", DisplayName = "Negative element number" )]
	[DataRow( "masks", DisplayName = "Fewer masks than elements" )]
	[DataRow( "count", DisplayName = "More elements than a segment can name" )]
	public void GroupWithElementOutsideItsDecodeKeyIsIgnored( string name )
	{
		var channels = Channels();
		var elements = 6;

		switch ( name )
		{
			case "duplicate":
				channels[0] = channels[0] with { Elements = "0, 4" };
				break;
			case "past_end":
				channels[2] = channels[2] with { Elements = "2, 6" };
				break;
			case "negative":
				channels[2] = channels[2] with { Elements = "2, -1" };
				break;
			case "masks":
				channels[2] = channels[2] with { Masks = "1" };
				break;
			case "count":
				elements = 70000;
				break;
		}

		AssertNoAnimation( Load( $"decode_key_{name}", group: Group( channels, elements ) ) );
	}

	[TestMethod]
	[DataRow( "Position", FieldVector4D, DisplayName = "Position channel that is not vectors" )]
	[DataRow( "Angle", FieldVector4D, DisplayName = "Angle channel that is not quaternions" )]
	[DataRow( "Scale", FieldInt, DisplayName = "Scale channel that is not floats" )]
	[DataRow( "Scale", 99, DisplayName = "Channel of a type that cannot be animated" )]
	public void GroupWithMistypedBoneChannelIsIgnored( string variable, int type )
	{
		// The replacement types are no smaller than the real ones, so the unchecked writes stay inside the tables
		var channels = Channels().Select( x => x.Variable == variable ? x with { Type = type } : x ).ToArray();

		AssertNoAnimation( Load( $"channel_type_{variable}_{type}", group: Group( channels ) ) );
	}

	[TestMethod]
	[DataRow( "count", DisplayName = "More elements than the decode buffer holds" )]
	[DataRow( "header", DisplayName = "Container shorter than its header" )]
	[DataRow( "elements", DisplayName = "Container shorter than its element list" )]
	[DataRow( "decoder", DisplayName = "Decoder outside the decoder table" )]
	[DataRow( "decoder_type", DisplayName = "Decoder of another type than the channel" )]
	[DataRow( "channel", DisplayName = "Channel outside the decode key" )]
	[DataRow( "foreign_element", DisplayName = "Element that belongs to another channel" )]
	[DataRow( "segment_index", DisplayName = "Frame block naming a missing segment" )]
	[DataRow( "frame_block", DisplayName = "More frames than there are frame blocks for" )]
	public void AnimationWithSegmentDecodingCannotTrustIsIgnored( string name )
	{
		var segments = Segments();
		var segmentIndices = "0, 1";
		var frames = 3;
		var framesPerBlock = 0;

		switch ( name )
		{
			case "count":
				segments[0] = segments[0] with { Container = ArmPositions( count: 11, elements: Enumerable.Repeat( (ushort)3, 11 ).ToArray() ) };
				break;
			case "header":
				segments[0] = segments[0] with { Container = "00 00 03 00" };
				break;
			case "elements":
				segments[0] = segments[0] with { Container = "00 00 03 00 40 00 0A 00 03 00" };
				break;
			case "decoder":
				segments[0] = segments[0] with { Container = ArmPositions( decoder: 9 ) };
				break;
			case "decoder_type":
				segments[0] = segments[0] with { Container = ArmPositions( decoder: 1 ) };
				break;
			case "channel":
				segments[0] = segments[0] with { Channel = 9 };
				break;
			case "foreign_element":
				segments[0] = segments[0] with { Container = ArmPositions( elements: [4] ) };
				break;
			case "segment_index":
				segmentIndices = "0, 7";
				break;
			case "frame_block":
				frames = 50;
				framesPerBlock = 10;
				break;
		}

		AssertNoAnimation( Load( $"segment_{name}", animation: Animation( segments, segmentIndices, frames, framesPerBlock ) ) );
	}

	[TestMethod]
	public void BadSegmentOnlyDropsTheAnimationsUsingIt()
	{
		Segment[] segments = [.. Segments(), new( 0, ArmPositions( elements: [4] ) )];
		var broken = """
			{
				m_name = "broken"
				fps = 30.0
				m_pData =
				{
					m_fileName = ""
					m_nFrames = 3
					m_nFramesPerBlock = 0
					m_frameblockArray = [ { m_nStartFrame = 0 m_nEndFrame = 2 m_segmentIndexArray = [ 2, 1 ] }, ]
				}
			},
			""";

		var model = Load( "segment_partial", animation: Animation( segments, extraAnimation: broken ) );

		Assert.IsNotNull( model );
		Assert.AreEqual( 1, model.AnimationCount );
		Assert.AreEqual( "wave", model.GetAnimationName( 0 ) );
	}

	record Layer( int Command, int Destination, int Source );

	const int CommandSlerp = 3;
	const int CommandSequence = 10;

	// Plays wave into a scratch result, then blends that into the sequence's own result
	static Layer[] Layers() => [new( CommandSequence, 1, 0 ), new( CommandSlerp, 0, 1 )];

	static string Sequences( Layer[] layers, bool boneMasks = true ) => $$"""
		{
			m_sName = "test"
			m_nFlags = 0
			m_localSequenceNameArray = [ "wave" ]
			m_localCmdSeqDescArray =
			[
				{
					m_sName = "blended"
					m_nFrameRangeSequence = 0
					m_nFrameCount = 3
					m_flFPS = 30.0
					m_nSubCycles = 1
					m_numLocalResults = 1
					m_cmdLayerArray =
					[
						{{string.Join( "\n", layers.Select( x => $$"""
							{ m_cmd = {{x.Command}} m_nLocalReference = 0 m_nLocalBonemask = 0 m_nDstResult = {{x.Destination}} m_nSrcResult = {{x.Source}} m_bSpline = false m_flVar1 = 0.0 m_flVar2 = 0.0 m_nLineNumber = 0 },
							""" ) )}}
					]
				},
			]
			m_localBoneMaskArray = [ {{(boneMasks ? """{ m_sName = "default" m_nLocalBoneArray = [ 0 ] m_flBoneWeightArray = [ 1.0 ] m_flDefaultMorphCtrlWeight = 1.0 },""" : "")}} ]
			m_localBoneNameArray = [ "root", "arm" ]
		}
		""";

	[TestMethod]
	[DataRow( true, DisplayName = "With a bone mask" )]
	[DataRow( false, DisplayName = "Naming a bone mask its group doesn't have" )]
	public void CommandSequenceLoadsAndPlays( bool boneMasks )
	{
		var model = Load( $"command_sequence_{boneMasks}", sequences: Sequences( Layers(), boneMasks ) );

		Assert.IsNotNull( model );
		Assert.IsTrue( model.SequenceNames.Contains( "blended" ) );

		var world = new SceneWorld();
		try
		{
			var actor = new SceneModel( world, model, Transform.Zero ) { UseAnimGraph = false };
			actor.CurrentSequence.Name = "blended";
			actor.CurrentSequence.TimeNormalized = 1;
			actor.Update( 0 );

			Assert.AreEqual( 8f, actor.GetBoneWorldTransform( (StringToken)"arm" ).Position.y, 0.01f );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	[DataRow( 9, 0, DisplayName = "Destination past the scratch results" )]
	[DataRow( 0, 9, DisplayName = "Source past the scratch results" )]
	[DataRow( 32767, 0, DisplayName = "Destination far past the scratch results" )]
	[DataRow( 0, -3, DisplayName = "Negative source" )]
	public void CommandSequenceNamingMissingResultIsIgnored( int destination, int source )
	{
		var layers = Layers();
		layers[1] = layers[1] with { Destination = destination, Source = source };

		var model = Load( $"command_sequence_{destination}_{source}", sequences: Sequences( layers ) );

		Assert.IsTrue( model is null || model.IsError || !model.SequenceNames.Contains( "blended" ) );
	}
}
