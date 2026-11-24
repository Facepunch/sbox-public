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
}
