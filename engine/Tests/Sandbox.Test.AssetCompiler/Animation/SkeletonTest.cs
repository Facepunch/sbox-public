using System.Globalization;
using Borealis.Source2.Resources;
using Sandbox.AssetCompiler;
using static TestAssetCompiler.FbxFile;

namespace TestAssetCompiler;

/// <summary>Skeletons, and clips for them, from model files.</summary>
[TestClass]
public class SkeletonTest
{
	const string Header = "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:generic:version{7412167c-06e9-4698-aff2-e63eb59037e7} -->\n";

	/// <summary>
	/// Bones in inches with Z up, at 30 frames a second. A bone's <c>Moves</c> are its positions along the file's X at each
	/// frame.
	/// </summary>
	static byte[] Fbx( params (string Name, string Parent, Vector3 Position, float[] Moves)[] bones )
	{
		const long Frame = 46186158000 / 30;
		const long Attributes = 100, Models = 200, Nodes = 300, Curves = 400, Stack = 500, Layer = 501;

		var file = new FbxFile().Setting( "UpAxis", 2L ).Setting( "FrontAxis", 1L ).Setting( "FrontAxisSign", -1L ).Setting( "TimeMode", 6L );
		var last = bones.Max( x => x.Moves?.Length ?? 0 ) - 1;
		if ( last >= 0 )
		{
			file.Add( "AnimationStack", Stack, "Take 001", "", Properties( ("LocalStart", [0L]), ("LocalStop", [last * Frame]) ) );
			file.Add( "AnimationLayer", Layer, "BaseLayer", "" ).Connect( Layer, Stack );
		}
		for ( var i = 0; i < bones.Length; i++ )
		{
			var (name, parent, position, moves) = bones[i];
			file.Add( "NodeAttribute", Attributes + i, "", "LimbNode" );
			file.Add( "Model", Models + i, name, "LimbNode", Properties( ("Lcl Translation", [(double)position.x, (double)position.y, (double)position.z]) ) );
			file.Connect( Attributes + i, Models + i ).Connect( Models + i, parent is null ? 0 : Models + Array.FindIndex( bones, x => x.Name == parent ) );
			if ( moves is null ) continue;

			file.Add( "AnimationCurveNode", Nodes + i, "T", "", Properties( ("d|X", [(double)position.x]), ("d|Y", [(double)position.y]), ("d|Z", [(double)position.z]) ) );
			file.Add( "AnimationCurve", Curves + i, "", "",
				Node( "KeyTime", [moves.Select( ( _, frame ) => frame * Frame ).ToArray()] ), Node( "KeyValueFloat", [moves] ), Node( "KeyAttrFlags", [new[] { 4 }] ),
				Node( "KeyAttrDataFloat", [new[] { 0f, 0, 0, 0 }] ), Node( "KeyAttrRefCount", [new[] { moves.Length }] ) );
			file.Connect( Nodes + i, Layer ).Connect( Nodes + i, Models + i, "Lcl Translation" ).Connect( Curves + i, Nodes + i, "d|X" );
		}
		return file.ToBinary();
	}

	static Dictionary<string, object> Data( ResourceFile file ) => (Dictionary<string, object>)Kv3.Read( file.Block( "DATA" ) );
	static double[] Numbers( object value ) => [.. ((object[])value).Select( x => Convert.ToDouble( x, CultureInfo.InvariantCulture ) )];

	[TestMethod]
	public void SeveralRootsGoUnderOne()
	{
		using var content = new TestContent();
		content.Write( "a.fbx", Fbx( ("hips", null, new( 0, 0, 4 ), null), ("rig:tail", "hips", new( 2, 0, 0 ), null), ("leg", "hips", new( 0, 0, -4 ), null), ("prop", null, new( 8, 0, 0 ), null) ) );
		var data = Data( content.Build( content.Write( "a.skel", Header + """
			{
				m_sourceFilename = "a.fbx"
				m_flGlobalScale = 0.5
				m_highLODBones = [ "tail" ]
				m_floatChannelSets = [ { m_ID = "Face" m_channelIDs = [ "blink" ] } ]
				m_boneMaskSetDefinitions = [ { m_ID = "Legs" m_primaryWeightList = { m_boneIDs = [ "leg" ] m_weights = [ 0.5 ] } } ]
			}
			""" ) ) );
		CollectionAssert.AreEqual( new[] { "root", "hips", "leg", "prop", "tail" }, (object[])data["m_boneIDs"] );
		CollectionAssert.AreEqual( new double[] { -1, 0, 1, 0, 1 }, Numbers( data["m_parentIndices"] ) );
		Assert.AreEqual( 4, Numbers( new[] { data["m_numBonesToSampleAtLowLOD"] } )[0] );
		Assert.IsTrue( (bool)data["m_bSyntheticRootBone"] );

		// Whichever way the file's axes turn it, up stays up
		var pose = ((object[])data["m_parentSpaceReferencePose"]).Select( Numbers ).ToArray();
		Assert.AreEqual( 2, pose[1][2], 1e-5 );
		Assert.AreEqual( -2, pose[2][2], 1e-5 );
		Assert.AreEqual( 1, Math.Sqrt( pose[4].Take( 3 ).Sum( x => x * x ) ), 1e-5 );
		var mask = (Dictionary<string, object>)((object[])data["m_maskDefinitions"]).Single();
		Assert.AreEqual( "Legs", mask["m_ID"] );
	}

	[TestMethod]
	public void SaysWhatsWrong()
	{
		using var content = new TestContent();
		content.Write( "a.fbx", Fbx( ("hips", null, default, null) ) );
		void Fails( string skeleton, string says )
		{
			var session = content.Compile( content.Write( "a.skel", Header + "{\n" + skeleton + "\n}" ) );
			Assert.IsTrue( session.Failed, skeleton );
			StringAssert.Contains( string.Join( "\n", session.Messages.Select( x => x.Text ) ), says );
		}

		Fails( "", "m_sourceFilename" );
		Fails( "m_sourceFilename = \"b.fbx\"", "b.fbx" );
		Fails( "m_sourceFilename = \"a.fbx\"\nm_rootBoneName = \"spine\"", "hips" );
		Fails( "m_sourceFilename = \"a.fbx\"\nm_floatChannelSets = [ { m_ID = \"Face\" m_channelIDs = [ \"hips\" ] } ]", "is a bone" );
		Fails( "m_sourceFilename = \"a.fbx\"\nm_boneMaskSetDefinitions = [ { m_ID = \"A\" m_primaryWeightList = { m_boneIDs = [ \"hips\" ] m_weights = [] } } ]", "0 weights" );
	}

	[TestMethod]
	public void ClipsFollowTheirSource()
	{
		using var content = new TestContent();
		content.Write( "a.fbx", Fbx( ("hips", null, new( 0, 0, 4 ), null), ("tail", "hips", new( 2, 0, 0 ), null) ) );
		content.Write( "walk.fbx", Fbx( ("hips", null, new( 0, 0, 4 ), [0, 3, 6, 9, 12]), ("tail", "hips", new( 2, 0, 0 ), null) ) );
		content.Write( "a.skel", Header + "{\n m_sourceFilename = \"a.fbx\" \n}" );
		var source = content.Write( "walk.anim", Header + """
			{
				m_sourceFilename = "walk.fbx"
				m_animationSkeletonName = "a.skel"
				m_bExtractMotion = true
				m_bExtractMotionTZ = true
				m_eventTracks = [ { m_eventClassName = "CIDEvent" m_bIsSyncTrack = true m_events = [ { m_startTime = 1.0 m_duration = 2.0 m_ID = "step" } ] } ]
			}
			""" );
		var file = content.Build( source );
		var data = Data( file );
		Assert.AreEqual( 5, Numbers( new[] { data["m_nNumFrames"] } )[0] );
		Assert.AreEqual( 4 / 30.0, Numbers( new[] { data["m_flDuration"] } )[0], 1e-6 );

		// All of it is the character moving, so the bones stay still
		foreach ( var bone in ((object[])data["m_trackCompressionSettings"]).Cast<Dictionary<string, object>>() ) Assert.IsTrue( (bool)bone["m_bIsTranslationStatic"] );
		var motion = (Dictionary<string, object>)data["m_rootMotion"];
		var path = ((object[])motion["m_transforms"]).Select( Numbers ).Select( x => Math.Sqrt( x[0] * x[0] + x[1] * x[1] + x[2] * x[2] ) ).ToArray();
		CollectionAssert.AreEqual( new double[] { 0, 3, 6, 9, 12 }, path.Select( x => Math.Round( x, 4 ) ).ToArray() );
		Assert.AreEqual( 90, Numbers( new[] { motion["m_flAverageLinearVelocity"] } )[0], 1e-3 );

		var clipEvent = (Dictionary<string, object>)((object[])data["m_events"]).Single();
		Assert.AreEqual( 0.25, Numbers( new[] { clipEvent["m_startTime"] } )[0] );
		Assert.AreEqual( 0.5, Numbers( new[] { clipEvent["m_duration"] } )[0] );

		var inputs = Sandbox.AssetCompiler.Resources.EditInfo.Read( file.Block( "REDI" ) ).Inputs.Select( x => x.Path ).ToArray();
		foreach ( var input in new[] { "walk.anim", "walk.fbx", "a.skel", "a.fbx" } ) CollectionAssert.Contains( inputs, input );
	}
}
