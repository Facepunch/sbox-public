using System;
using System.Collections.Generic;
using System.Threading;
using Change = Sandbox.Rendering.SceneObjectChange;

namespace SceneTests.Components;

#pragma warning disable CS0618

/// <summary>
/// The animation pass spreads independent models over the job dispatcher's threads. Whatever thread runs a model, and in
/// whatever order, the poses, bone objects and attachments it ends up with are the same as one thread running them in turn.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SceneAnimationParallelTests
{
	static Model HumanModel => Model.Load( "models/citizen_human/human.vmdl" );

	static void SetHumanModel( SkinnedModelRenderer renderer )
	{
		renderer.Model = HumanModel;
		// This fixture drives legacy parameters and constraints. Don't depend on the model's default graph.
		renderer.AnimationGraph = AnimationGraph.Load( "models/citizen_human/animgraphs/human.vanmgrph" );
		Assert.IsFalse( renderer.AnimationGraph.IsError, "The legacy human animation graph must be available" );
	}

	/// <summary>
	/// A crowd of walking humans, each with a bone-merged copy (clothing), some with bone objects and a second skinned model
	/// held in a hand bone (a hierarchy child, animated after its parent), others with a skinned child on the root object.
	/// </summary>
	static List<SkinnedModelRenderer> BuildCrowd( Scene scene, int count )
	{
		var renderers = new List<SkinnedModelRenderer>();

		for ( int i = 0; i < count; i++ )
		{
			var go = scene.CreateObject();
			go.Name = $"citizen {i}";
			go.WorldPosition = new Vector3( (i % 6) * 80, (i / 6) * 80, 0 );
			go.WorldRotation = Rotation.FromYaw( i * 23 );

			var body = go.Components.Create<SkinnedModelRenderer>( false );
			SetHumanModel( body );
			body.CreateBoneObjects = i % 3 == 0;
			body.Enabled = true;
			Assert.IsTrue( body.SceneModel.HasLegacyAnimationGraph, "The legacy human graph must be running" );

			var speed = 30 + (i * 37) % 170;
			body.Set( "move_x", speed );
			body.Set( "wish_x", speed );
			body.Set( "move_groundspeed", speed );
			body.Set( "b_grounded", true );
			body.Set( "duck", (i % 4) * 0.25f );
			renderers.Add( body );

			var clothingGo = scene.CreateObject();
			clothingGo.SetParent( go, false );
			var clothing = clothingGo.Components.Create<SkinnedModelRenderer>( false );
			SetHumanModel( clothing );
			clothing.BoneMergeTarget = body;
			clothing.Enabled = true;
			renderers.Add( clothing );

			// Clothing on an object of its own (a root of its own, merged onto the body), with something merged onto it
			var looseGo = scene.CreateObject();
			looseGo.Name = $"loose clothing {i}";
			var loose = looseGo.Components.Create<SkinnedModelRenderer>( false );
			SetHumanModel( loose );
			loose.CreateBoneObjects = i % 4 == 1;
			loose.BoneMergeTarget = body;
			loose.Enabled = true;
			renderers.Add( loose );

			var layerGo = scene.CreateObject();
			layerGo.SetParent( looseGo, false );
			var layer = layerGo.Components.Create<SkinnedModelRenderer>( false );
			SetHumanModel( layer );
			layer.BoneMergeTarget = loose;
			layer.Enabled = true;
			renderers.Add( layer );

			// Every fifth one wears something that sits in the previous citizen's hierarchy: a merge across two of them
			if ( i % 5 == 4 )
			{
				var across = renderers[renderers.Count - 9].GameObject;
				var strayGo = scene.CreateObject();
				strayGo.SetParent( across, false );
				var stray = strayGo.Components.Create<SkinnedModelRenderer>( false );
				SetHumanModel( stray );
				stray.BoneMergeTarget = body;
				stray.Enabled = true;
				renderers.Add( stray );
			}

			var holder = body.CreateBoneObjects ? body.GetBoneObject( "hand_R" ) : go;
			Assert.IsNotNull( holder, "The human's hand bone object should exist" );

			var heldGo = scene.CreateObject();
			heldGo.SetParent( holder, false );
			heldGo.LocalPosition = new Vector3( 4, 0, 0 );
			var held = heldGo.Components.Create<SkinnedModelRenderer>( false );
			SetHumanModel( held );
			held.CreateBoneObjects = i % 2 == 0;
			held.Enabled = true;
			held.Set( "move_x", 200 - speed );
			held.Set( "b_grounded", i % 2 == 0 );
			renderers.Add( held );
		}

		return renderers;
	}

	/// <summary>
	/// Every renderer's world bones, its scene model's transform and every object under the crowd, after some frames.
	/// </summary>
	static List<Transform> RunCrowd( int parallelism, int frames )
	{
		var previous = JobDispatcher.MaxDegreeOfParallelism;
		JobDispatcher.MaxDegreeOfParallelism = parallelism;

		var scene = new Scene();
		try
		{
			using var sceneScope = scene.Push();
			var renderers = BuildCrowd( scene, 24 );

			for ( int i = 0; i < frames; i++ )
				scene.GameTick( 1.0 / 30.0 );

			var result = new List<Transform>();
			foreach ( var renderer in renderers )
			{
				result.Add( renderer.SceneModel.Transform );
				result.AddRange( renderer.GetBoneTransforms( true ) );
			}

			foreach ( var go in scene.GetAllObjects( true ) )
				result.Add( go.WorldTransform );

			return result;
		}
		finally
		{
			scene.Destroy();
			JobDispatcher.MaxDegreeOfParallelism = previous;
		}
	}

	// Bit for bit: Vector3's and Rotation's == allow a little difference
	static bool Same( Vector3 a, Vector3 b ) => a.x.Equals( b.x ) && a.y.Equals( b.y ) && a.z.Equals( b.z );
	static bool Same( in Transform a, in Transform b ) => Same( a.Position, b.Position ) && Same( a.Scale, b.Scale )
		&& a.Rotation.x.Equals( b.Rotation.x ) && a.Rotation.y.Equals( b.Rotation.y ) && a.Rotation.z.Equals( b.Rotation.z ) && a.Rotation.w.Equals( b.Rotation.w );

	static bool Close( in Transform a, in Transform b ) => a.IsValid && b.IsValid && a.Position.AlmostEqual( b.Position, 0.001f )
		&& a.Scale.AlmostEqual( b.Scale, 0.001f ) && a.Rotation.AlmostEqual( b.Rotation, 0.00001f );

	/// <summary>
	/// The same crowd animated on one thread and on all of them comes out the same.
	/// </summary>
	[TestMethod]
	public void ParallelPosesMatchSerial()
	{
		if ( JobDispatcher.Workers.Count == 0 ) Assert.Inconclusive( "No workers to run in parallel on." );

		// Use the motion check to load the model and graph and exercise the full
		// animation path before either side of the comparison.
		var nextFrame = RunCrowd( 1, 21 );
		var serial = RunCrowd( 1, 20 );
		var parallel = RunCrowd( JobDispatcher.Workers.Count + 1, 20 );

		Assert.AreEqual( serial.Count, parallel.Count, "The same objects and bones" );
		Assert.AreEqual( serial.Count, nextFrame.Count, "The same objects and bones on the next frame" );

		var moved = false;
		for ( int i = 0; i < serial.Count; i++ )
		{
			var a = serial[i];
			var b = parallel[i];
			if ( !Close( a, b ) )
				Assert.Fail( $"Transform {i} differs: serial {Describe( a )}, parallel {Describe( b )}" );
		}

		for ( int i = 0; i < serial.Count && !moved; i++ )
			moved = serial[i].Position.Distance( nextFrame[i].Position ) > 0.001f;

		Assert.IsTrue( moved, "The crowd should be animating" );
	}

	static string Describe( Transform t ) =>
		$"pos {t.Position.x:R},{t.Position.y:R},{t.Position.z:R} " +
		$"rot {t.Rotation.x:R},{t.Rotation.y:R},{t.Rotation.z:R},{t.Rotation.w:R} " +
		$"scale {t.Scale.x:R},{t.Scale.y:R},{t.Scale.z:R}";

	/// <summary>
	/// One walking human's world bones after some frames on one thread, alone or updated after other humans of the same model
	/// in other poses.
	/// </summary>
	static Transform[] RunOne( bool afterOthers, int frames )
	{
		var previous = JobDispatcher.MaxDegreeOfParallelism;
		JobDispatcher.MaxDegreeOfParallelism = 1;

		var scene = new Scene();
		try
		{
			using var sceneScope = scene.Push();

			SkinnedModelRenderer Walker( float yaw, float speed, float duck )
			{
				var go = scene.CreateObject();
				go.WorldRotation = Rotation.FromYaw( yaw );
				var body = go.Components.Create<SkinnedModelRenderer>( false );
				SetHumanModel( body );
				body.Enabled = true;
				body.Set( "move_x", speed );
				body.Set( "wish_x", speed );
				body.Set( "move_groundspeed", speed );
				body.Set( "b_grounded", true );
				body.Set( "duck", duck );
				return body;
			}

			if ( afterOthers )
			{
				for ( int i = 0; i < 4; i++ )
					Walker( 90 * i + 40, 40 + 50 * i, i * 0.3f );
			}

			var walker = Walker( 10, 120, 0 );

			for ( int i = 0; i < frames; i++ )
				scene.GameTick( 1.0 / 30.0 );

			return walker.GetBoneTransforms( true );
		}
		finally
		{
			scene.Destroy();
			JobDispatcher.MaxDegreeOfParallelism = previous;
		}
	}

	/// <summary>
	/// A model's pose is its own: other instances of the same model updated before it, in other poses, change none of its
	/// bones. Bone constraints that carry state from one update to the next (tilt-twist) keep it per instance.
	/// </summary>
	[TestMethod]
	public void PoseDoesNotDependOnOtherInstances()
	{
		var alone = RunOne( false, 20 );
		var afterOthers = RunOne( true, 20 );

		Assert.AreEqual( alone.Length, afterOthers.Length );
		for ( int i = 0; i < alone.Length; i++ )
			Assert.IsTrue( Same( alone[i], afterOthers[i] ), $"Bone {i} ({HumanModel.Bones.AllBones[i].Name}) differs: alone {alone[i]}, after others {afterOthers[i]}" );
	}

	/// <summary>
	/// A bone merge writes the merged renderer's pose, so only the unit running the merge may animate that renderer. That has
	/// to hold for one moved out from under two skinned renderers sharing an object: if its old hierarchy still animates it,
	/// its own pose goes back over the merged one, and with more threads the two write the same pose at once.
	/// </summary>
	[TestMethod]
	public void MergedRendererIsAnimatedOnlyWithItsMergeTarget()
	{
		var previous = JobDispatcher.MaxDegreeOfParallelism;
		// One thread runs the units in turn, so what comes out doesn't depend on timing
		JobDispatcher.MaxDegreeOfParallelism = 1;

		var scene = new Scene();
		try
		{
			using var sceneScope = scene.Push();

			var hat = HumanAt( scene, Vector3.Zero );
			var coat = HumanAt( scene, Vector3.Zero );

			// A target on each side of the old hierarchy, so one merge runs before it whichever way the units go
			var targetBefore = HumanAt( scene, new Vector3( 500, 0, 0 ) );
			PassThroughReorderedParents( scene, hat, coat );
			var targetAfter = HumanAt( scene, new Vector3( -500, 0, 0 ) );

			hat.BoneMergeTarget = targetBefore;
			coat.BoneMergeTarget = targetAfter;

			AssertMerged( hat, targetBefore, "once assigned" );
			AssertMerged( coat, targetAfter, "once assigned" );

			scene.GameTick( 1.0 / 30.0 );

			AssertMerged( hat, targetBefore, "after a frame" );
			AssertMerged( coat, targetAfter, "after a frame" );
		}
		finally
		{
			scene.Destroy();
			JobDispatcher.MaxDegreeOfParallelism = previous;
		}
	}

	/// <summary>
	/// Nothing else updates an animation instance while it's bone merged. <see cref="MergeMeetsUpdate"/> holds the merge just
	/// before native's MergeFrom until the renderer's old hierarchy has either started updating the same instance or gone
	/// past it. In the first case MergeFrom, SetBonesFromWorldSpace included, runs start to finish inside that update.
	/// </summary>
	[TestMethod]
	public void BoneMergeNeverRunsInsideAnotherUpdateOfItsInstance()
	{
		// The pass runs on one thread fewer than there are cores
		if ( JobDispatcher.Workers.Count < 2 ) Assert.Inconclusive( "Needs two threads to animate on." );

		var previous = JobDispatcher.MaxDegreeOfParallelism;
		JobDispatcher.MaxDegreeOfParallelism = 2;

		var scene = new Scene();
		try
		{
			using var sceneScope = scene.Push();

			var hat = HumanAt( scene, Vector3.Zero );
			var target = HumanAt( scene, new Vector3( 500, 0, 0 ) );
			var (oldParent, oldSibling) = PassThroughReorderedParents( scene, hat );
			hat.BoneMergeTarget = target;

			var meeting = new MergeMeetsUpdate( hat.SceneModel, target.SceneModel, oldParent.SceneModel, oldSibling.SceneModel );
			scene.SceneWorld.Render = meeting;
			scene.GameTick( 1.0 / 30.0 );
			scene.SceneWorld.Render = null;

			Assert.IsFalse( meeting.TimedOut, "The merge and the old hierarchy should each have reached the point they're held at" );
			Assert.IsTrue( meeting.Merged, "The pass should have merged the renderer" );
			Assert.IsFalse( meeting.MergedInsideUpdate, "The bone merge ran while another thread was updating the same animation instance" );
			AssertMerged( hat, target, "after a frame" );
		}
		finally
		{
			scene.Destroy();
			JobDispatcher.MaxDegreeOfParallelism = previous;
		}
	}

	/// <summary>
	/// Orders the two units of the pass by what scene models tell their world's renderer from the thread posing them. Every
	/// wait ends on something the other unit does, whether or not they meet; the limit only stops a broken pass from hanging.
	/// </summary>
	sealed class MergeMeetsUpdate( SceneModel merged, SceneModel target, SceneModel oldParent, SceneModel oldSibling ) : Sandbox.Rendering.ISceneWorldRender
	{
		readonly object gate = new();
		Thread merging;
		bool updating, oldHierarchyPassed;

		public bool Merged, MergedInsideUpdate, TimedOut;

		public void Later( SceneObject sceneObject, Change change )
		{
			lock ( gate )
			{
				if ( sceneObject == merged && change == Change.Transform && merged.Transform == target.Transform )
				{
					// The merge moves the renderer onto its target right before it merges the bones
					merging = Thread.CurrentThread;
					Monitor.PulseAll( gate );
					WaitUntil( () => updating || oldHierarchyPassed );
				}

				if ( change != Change.Bones ) return;

				if ( sceneObject == oldParent )
				{
					// Its children are updated next
					WaitUntil( () => merging is not null );
				}
				else if ( sceneObject == oldSibling )
				{
					oldHierarchyPassed = true;
				}
				else if ( sceneObject == merged && merging == Thread.CurrentThread )
				{
					Merged = true;
					MergedInsideUpdate |= updating;
				}
				else if ( sceneObject == merged && merging is not null )
				{
					// Still inside SceneModel.Update, on another thread than the merge
					updating = true;
					Monitor.PulseAll( gate );
					WaitUntil( () => Merged );
					updating = false;
				}

				Monitor.PulseAll( gate );
			}
		}

		void WaitUntil( Func<bool> reached )
		{
			while ( !TimedOut && !reached() )
				TimedOut = !Monitor.Wait( gate, 10000 );
		}

		public Borealis.RenderWorld World { get; } = new();
		public bool OnDevice => false;
		public void Made( SceneObject sceneObject ) { }
		public void Deleted( SceneObject sceneObject ) { }
		public void Destroyed( SceneObject sceneObject ) { }
		public Borealis.GpuTexture Texture( Texture texture ) => null;
		public Borealis.GpuTexture TextureWhenRead( Texture texture, SceneObject waiting, Change change ) => null;
		public Borealis.GpuTexture ProbeCube( SceneCubemap cubemap ) => null;
		public void WriteMesh( SceneObject sceneObject, Borealis.MeshObject mesh, Change change ) { }
		public void WriteInstances( SceneObject sceneObject, Borealis.InstancedMeshObject instances, Change change ) { }
		public void WriteLighting( SceneObject sceneObject, Change change ) { }
		public void WriteAggregate( SceneObject sceneObject, Borealis.AggregateObject aggregate, Change change ) { }
		public Borealis.AggregateObject MakeAggregate( SceneObject sceneObject, out bool waiting )
		{
			waiting = false;
			return null;
		}
	}

	static SkinnedModelRenderer AddHuman( GameObject go )
	{
		var renderer = go.Components.Create<SkinnedModelRenderer>( false );
		SetHumanModel( renderer );
		renderer.Enabled = true;
		return renderer;
	}

	static SkinnedModelRenderer HumanAt( Scene scene, Vector3 position )
	{
		var go = scene.CreateObject();
		go.WorldPosition = position;
		return AddHuman( go );
	}

	/// <summary>
	/// Put renderers under an object with two skinned renderers, reorder those, and move the renderers back out. Returns the
	/// skinned renderer they were animated after and one still under it, animated later than they were.
	/// </summary>
	static (SkinnedModelRenderer Parent, SkinnedModelRenderer Sibling) PassThroughReorderedParents( Scene scene, params SkinnedModelRenderer[] renderers )
	{
		var body = scene.CreateObject();
		AddHuman( body );
		var second = AddHuman( body );

		var holder = scene.CreateObject();
		holder.SetParent( body );
		foreach ( var renderer in renderers ) renderer.GameObject.SetParent( holder );

		// The next renderer to look for its parent finds the other one first
		body.Components.Move( second, -1 );
		var sibling = HumanAt( scene, Vector3.Zero );
		sibling.GameObject.SetParent( holder );

		foreach ( var renderer in renderers ) renderer.GameObject.SetParent( null );
		return (second, sibling);
	}

	static void AssertMerged( SkinnedModelRenderer renderer, SkinnedModelRenderer target, string when )
	{
		var bones = renderer.GetBoneTransforms( true );
		var targetBones = target.GetBoneTransforms( true );

		Assert.AreEqual( targetBones.Length, bones.Length );
		for ( int i = 0; i < bones.Length; i++ )
			Assert.IsTrue( bones[i].Position.Distance( targetBones[i].Position ) < 0.1f, $"Bone {i} ({HumanModel.Bones.AllBones[i].Name}) should be on its merge target {when}: {bones[i].Position}, target {targetBones[i].Position}" );
	}
}
