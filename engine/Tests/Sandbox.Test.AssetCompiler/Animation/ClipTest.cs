using System.Globalization;
using System.Text.Json;
using Borealis.Source2.Resources;
using Sandbox.AssetCompiler;

namespace TestAssetCompiler;

/// <summary>Clips made from nothing but the clip's own document, for a skeleton that came without its source.</summary>
[TestClass]
public class ClipTest
{
	sealed class CompiledSkeleton : TypeCompiler
	{
		public override string Identifier => "TestSkeleton";
		public override string Extension => "skel";
		public override IReadOnlyList<(string, uint)> Versions => [("Test", 1)];
		public override void Compile( CompileContext context ) => context.WriteData( Kv3TextSerializer.Parse( context.ReadSourceText() ).Root );
	}

	const string Header = "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:generic:version{7412167c-06e9-4698-aff2-e63eb59037e7} -->\n";

	static readonly string skeleton = Header + """
		{
			m_boneIDs = [ "root", "arm" ]
			m_parentIndices = [ -1, 0 ]
			m_parentSpaceReferencePose = [ [ 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0 ], [ 10.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.6, 0.8 ] ]
			m_floatChannelSets = [ { m_ID = "Face" m_channelIDs = [ "blink", "frown" ] } ]
			m_numBonesToSampleAtLowLOD = 1
			m_bSyntheticRootBone = SYNTHETIC
			m_flGlobalScale = 0.5
		}
		""";

	static TestContent Content( bool syntheticRoot = false )
	{
		var content = new TestContent();
		var source = content.Write( "a.skel", skeleton.Replace( "SYNTHETIC", syntheticRoot ? "true" : "false" ) );
		using var made = new MemoryStream();
		var session = content.Compile( source, null, new CompiledSkeleton() );
		Assert.IsFalse( session.Failed, string.Join( "\n", session.Messages ) );
		content.Write( "a.skel_c", session.Outputs[^1].Data );
		File.Delete( source );
		return content;
	}

	static CompileSession Compile( TestContent content, string clip ) => content.Compile( content.Write( "a.anim", Header + "{\n" + clip + "\n}" ) );

	static Dictionary<string, object> Build( TestContent content, string clip )
	{
		var session = Compile( content, clip );
		Assert.IsFalse( session.Failed, string.Join( "\n", session.Messages ) );
		return (Dictionary<string, object>)Kv3.Read( ResourceFile.Read( session.Outputs[^1].Data ).Block( "DATA" ) );
	}

	static Dictionary<string, object> Object( object value ) => (Dictionary<string, object>)value;
	static Dictionary<string, object>[] Objects( object value ) => [.. ((object[])value).Cast<Dictionary<string, object>>()];
	static double Number( object value ) => Convert.ToDouble( value, CultureInfo.InvariantCulture );

	const string Blink = """
		m_animationSkeletonName = "a.skel"
		m_morphFrameWeights = [ { morph = "Blink" weight = 0.75 } ]
		""";

	[TestMethod]
	public void MorphsMakeOneFrame()
	{
		using var content = Content();
		var clip = Build( content, Blink );
		Assert.AreEqual( 1, Number( clip["m_nNumFrames"] ) );
		Assert.AreEqual( 0, Number( clip["m_flDuration"] ) );
		Assert.IsFalse( (bool)clip["m_bIsAdditive"] );

		var arm = Objects( clip["m_trackCompressionSettings"] )[1];
		Assert.IsTrue( (bool)arm["m_bIsRotationStatic"] && (bool)arm["m_bIsTranslationStatic"] && (bool)arm["m_bIsScaleStatic"] );
		Assert.AreEqual( 10, Number( Object( arm["m_translationRangeX"] )["m_flRangeStart"] ) );
		Assert.AreEqual( 0.6, Number( ((object[])arm["m_constantRotation"])[2] ), 1e-6 );

		var channels = Objects( clip["m_floatChannelData"] ).Single();
		Assert.AreEqual( "Face", channels["m_setID"] );
		CollectionAssert.AreEqual( new[] { 0.75, 0 }, Objects( channels["m_channelSettings"] ).Select( x => Number( Object( x["m_range"] )["m_flRangeStart"] ) ).ToArray() );
		Assert.AreEqual( 1, ((object[])Object( clip["m_rootMotion"] )["m_transforms"]).Length );
	}

	[TestMethod]
	public void AdditiveLeavesWhatItAdds()
	{
		foreach ( var synthetic in new[] { false, true } )
		{
			using var content = Content( synthetic );
			var clip = Build( content, Blink + "\nm_additiveType = \"RelativeToSkeleton\"" );
			Assert.IsTrue( (bool)clip["m_bIsAdditive"] );
			foreach ( var bone in Objects( clip["m_trackCompressionSettings"] ) )
			{
				Assert.AreEqual( 0, Number( Object( bone["m_translationRangeX"] )["m_flRangeStart"] ), 1e-6 );
				Assert.AreEqual( 0, Number( Object( bone["m_scaleRange"] )["m_flRangeStart"] ), 1e-6 );
				Assert.AreEqual( 1, Number( ((object[])bone["m_constantRotation"])[3] ), 1e-6 );
			}
		}
	}

	[TestMethod]
	public void BonesInModelSpaceBringTheirParents()
	{
		using var content = Content();
		var clip = Build( content, Blink + "\nm_bonesToSampleInModelSpace = [ \"arm\", \"root\" ]" );
		CollectionAssert.AreEqual( new[] { "1 0 1", "0 -1 -1" }, Objects( clip["m_modelSpaceSamplingChain"] )
			.Select( x => $"{x["m_nBoneIdx"]} {x["m_nParentBoneIdx"]} {x["m_nParentChainLinkIdx"]}" ).ToArray() );
		CollectionAssert.AreEqual( new[] { 1.0, 0 }, ((object[])clip["m_modelSpaceBoneSamplingIndices"]).Select( Number ).ToArray() );
	}

	[TestMethod]
	public void EventsKeepWhatTheyHave()
	{
		using var content = Content();
		var clip = Build( content, Blink + """

			m_eventTracks =
			[
				{ m_eventClassName = "CFootEvent" m_bIsSyncTrack = true m_events = [ { m_startTime = 0.0 m_duration = 0.0 m_phase = 0 } ] },
				{ m_eventClassName = "CGenericEvent" m_events = [ { m_startTime = 0.0 m_duration = 3.0 m_name = "AE_MANAGED_EVENT" m_eventData = { Type = "T" Data = { a = 1 b = [ "x", true, 0.5 ] } } } ] },
				{ m_eventClassName = "CGenericEvent" m_events = [ { m_startTime = 9.0 m_duration = 0.0 m_name = "late" } ] },
				{ m_eventClassName = "CGenericEvent" m_bIsDisabled = true m_events = [ { m_startTime = 0.0 m_name = "off" } ] },
				{ m_eventClassName = "CNothing" m_events = [ { m_startTime = 0.0 } ] },
			]
			""" );
		var events = Objects( clip["m_events"] );
		CollectionAssert.AreEqual( new[] { "CFootEvent", "CGenericEvent" }, events.Select( x => x["_class"] ).ToArray() );
		Assert.AreEqual( 0, Number( events[1]["m_duration"] ), "Cut to the clip" );

		using var json = JsonDocument.Parse( (string)Object( events[1]["m_eventData"] )["Data"] );
		Assert.AreEqual( """{"a":1,"b":["x",true,0.5]}""", json.RootElement.GetRawText() );

		var marker = Objects( Object( clip["m_syncTrack"] )["m_syncEvents"] ).Single();
		Assert.AreEqual( 1377454944, Number( marker["m_ID"] ), "LeftFootDown, as native compiled clips have it" );
		Assert.AreEqual( 1, Number( marker["m_duration"] ), "Until the end" );
	}

	[TestMethod]
	public void SaysWhatsWrong()
	{
		using var content = Content();
		void Fails( string clip, string says )
		{
			var session = Compile( content, clip );
			Assert.IsTrue( session.Failed, clip );
			StringAssert.Contains( string.Join( "\n", session.Messages.Select( x => x.Text ) ), says );
		}

		Fails( "m_morphFrameWeights = []", "m_animationSkeletonName" );
		Fails( "m_animationSkeletonName = \"b.skel\"\nm_morphFrameWeights = []", "b.skel" );
		Fails( "m_animationSkeletonName = \"a.skel\"", "m_sourceFilename" );
		Fails( "m_animationSkeletonName = \"a.skel\"\nm_morphFrameWeights = [ { morph = \"wink\" weight = 1.0 } ]", "wink" );
		Fails( "m_animationSkeletonName = \"a.skel\"\nm_morphFrameWeights = [ { morph = \"blink\" } ]", "weight" );
		Fails( Blink + "\nm_flImportScale = 0.0", "scaled by 0" );
		Fails( Blink + "\nm_nStartLoopFrame = 1", "frame 1" );
		Fails( Blink + "\nm_bLinearDelta = true\nm_additiveType = \"RelativeToFrame\"", "at once" );
		Fails( Blink + "\nm_additiveType = \"RelativeToClip\"", "m_additiveBaseFilename" );
		Fails( Blink + "\nm_preExtractionTranslation = [ 1.0, 2.0 ]", "m_preExtractionTranslation" );
		Fails( Blink + "\nm_eventTracks = [ { m_eventClassName = \"CFootEvent\" m_bIsSyncTrack = true m_events = [ { m_startTime = 0.0 m_phase = 0 }, { m_startTime = 0.0 m_phase = 1 } ] } ]", "sync track" );
	}
}
