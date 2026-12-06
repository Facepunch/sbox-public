using Sandbox.Animation;
using System.Linq;

namespace ScriptingTests;

public partial class ScriptLoadingTests
{
	/// <summary>
	/// A weapon can compile and repeatedly run a graph-building method with typed nodes.
	/// </summary>
	[TestMethod]
	public void ScriptsBuildAnimationGraphs()
	{
		var script = Game.Scripting.CreateScript( """
			using Sandbox.Animation;
			Graph BuildGraph()
			{
				var builder = Graph.Builder;
				var speed = builder.FloatParameter( "speed", 0f, 1f );
				using var rig = Skeleton.Builder.AddBone( "root", Transform.Zero ).Create();
				builder.WithSkeleton( rig );
				var pose = builder.ReferencePose();
				GraphBuilder.BlendSpaceBuilder blend = builder.BlendSpace( speed );
				blend.Add( 0f, pose ).Add( 1f, pose );
				return builder.Create( blend );
			}
			return BuildGraph();
			""" );

		for ( var i = 0; i < 2; i++ )
		{
			using var graph = script.RunAndReturn<Graph>();
			Assert.IsNotNull( graph, script.LastError?.ToString() );
			Assert.IsTrue( graph.IsValid );
			var speed = graph.Parameters.Single();
			Assert.AreEqual( "speed", speed.Name );
			Assert.AreEqual( 0f, speed.MinValue );
			Assert.AreEqual( 1f, speed.MaxValue );
		}
	}

	/// <summary>
	/// Scripts can build a skeleton and supply bone frames and float channels to an animation clip.
	/// </summary>
	[TestMethod]
	public void ScriptsBuildAnimationClips()
	{
		var script = Game.Scripting.CreateScript( """
			using Sandbox.Animation;
			bool CheckClip()
			{
				using var rig = Skeleton.Builder.AddBone( "root", Transform.Zero )
					.AddMorphChannels( "smile" ).AddFloatChannelSet( "face", "brow" ).Create();
				var builder = Clip.Builder;
				builder.Skeleton = rig;
				var frame = new Transform[] { Transform.Zero };
				builder.AddFrame( frame ).AddFrame( frame, Transform.Zero )
					.AddMorphTrack( "smile", new float[] { 0f, 1f } )
					.AddFloatChannelTrack( "face", "brow", new float[] { 1f, 0f } );
				using var clip = builder.Create();
				float smile = 0f;
				float brow = 0f;
				return clip.FrameCount == 2
					&& clip.TryGetFloatChannel( 1f, "MorphChannel", "smile", out smile ) && smile == 1f
					&& clip.TryGetFloatChannel( 0f, "face", "brow", out brow ) && brow == 1f;
			}
			return CheckClip();
			""" );

		Assert.IsTrue( script.RunAndReturn<bool>(), script.LastError?.ToString() );
	}
}
