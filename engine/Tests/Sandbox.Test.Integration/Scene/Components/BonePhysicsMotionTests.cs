using System;
using System.Collections.Generic;
using System.Linq;

namespace SceneTests.Components;

[TestClass]
public class BonePhysicsMotionTests
{
	static IEnumerable<Sandbox.Physics.PhysicsJoint> GetJoints( SkinnedModelRenderer.BonePhysics physics )
	{
		var field = typeof( SkinnedModelRenderer.BonePhysics ).GetField( "_joints", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic );
		return (IEnumerable<Sandbox.Physics.PhysicsJoint>)field.GetValue( physics );
	}

	[TestMethod]
	public void UnboundPhysicsPartsKeepTheirJointIndices()
	{
		var scene = new Scene();
		try
		{
			using var scope = scene.Push();
			var body = scene.CreateObject().AddComponent<SkinnedModelRenderer>();
			body.Model = Model.Load( "models/citizen_human/human.vmdl" );

			var builder = Model.Builder.AddBone( "head", Vector3.Zero, Rotation.Identity );
			builder.AddBody( 1 ).AddSphere( new Sphere( Vector3.Zero, 1 ) );
			builder.AddBody( 1, boneName: "head" ).AddSphere( new Sphere( Vector3.Zero, 1 ) );
			builder.AddFixedJoint( 0, 1 );

			var child = new GameObject( body.GameObject, true ).AddComponent<SkinnedModelRenderer>();
			child.Model = builder.Create();
			Assert.IsNull( child.Model.Bones.GetBone( (StringToken)child.Model.Physics.Parts[0].BoneName ) );
			child.BoneMergeTarget = body;
			Assert.IsNotNull( child.Physics );
			var joint = GetJoints( child.Physics ).Single();
			Assert.AreEqual( PhysicsBodyType.Dynamic, joint.Point1.Body.BodyType );
			Assert.AreEqual( PhysicsBodyType.Keyframed, joint.Point2.Body.BodyType );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void RigidCosmeticWeldsKeepTheirAuthoredTargetPose()
	{
		var scene = new Scene();
		try
		{
			using var scope = scene.Push();
			var body = scene.CreateObject().AddComponent<SkinnedModelRenderer>();
			body.Model = Model.Load( "models/citizen_human/human.vmdl" );
			body.WorldTransform = new Transform( new Vector3( 400, -200, 100 ), Rotation.From( 15, 80, 25 ) );
			var hat = new GameObject( body.GameObject, true ).AddComponent<SkinnedModelRenderer>();
			hat.Model = Model.Load( "models/clothing/seasonal/2026/easter_bunny/easter_bunny_hat/easter_bunny_hat_male.vmdl" );
			hat.BoneMergeTarget = body;

			var joints = GetJoints( hat.Physics ).ToArray();
			Assert.AreEqual( hat.Model.Physics.Joints.Count, joints.Length );
			var point = new Transform( new Vector3( 3, 5, 7 ), Rotation.From( 20, 30, 40 ) );
			for ( int i = 0; i < joints.Length; ++i )
			{
				var authored = hat.Model.Physics.Joints[i];
				// Moving the anchor preserves the B-to-A pose mapping.
				var expected = authored.Frame1.ToWorld( authored.Frame2.ToLocal( point ) );
				var actual = joints[i].Point1.LocalTransform.ToWorld( joints[i].Point2.LocalTransform.ToLocal( point ) );
				Assert.IsTrue( expected.Position.Distance( actual.Position ) < 0.001f );
				Assert.IsTrue( expected.Rotation.Distance( actual.Rotation ) < 0.01f );
			}
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	[DataRow( 25, 1000, false )]
	[DataRow( 144, 2000, true )]
	public void BunnyHatSettlesAfterFastCircling( int fps, int speed, bool lowDetail )
		=> CheckBunnyHatSettlesAfterFastCircling( fps, speed, lowDetail );

	[TestMethod]
	[TestCategory( "Slow" )]
	[DataRow( 75, 1000, false )]
	[DataRow( 144, 1000, false )]
	[DataRow( 25, 2000, false )]
	[DataRow( 75, 2000, false )]
	[DataRow( 144, 2000, false )]
	[DataRow( 25, 2000, true )]
	[DataRow( 75, 2000, true )]
	public void BunnyHatSettlesAfterFastCirclingExtended( int fps, int speed, bool lowDetail )
		=> CheckBunnyHatSettlesAfterFastCircling( fps, speed, lowDetail );

	static void CheckBunnyHatSettlesAfterFastCircling( int fps, int speed, bool lowDetail )
	{
		var scene = new Scene();
		try
		{
			using var scope = scene.Push();
			var body = scene.CreateObject().AddComponent<SkinnedModelRenderer>();
			body.Model = Model.Load( "models/citizen_human/human.vmdl" );
			body.LowDetailAnimation = lowDetail;
			var hat = new GameObject( body.GameObject, true, "hat" ).AddComponent<SkinnedModelRenderer>();
			hat.Model = Model.Load( "models/clothing/seasonal/2026/easter_bunny/easter_bunny_hat/easter_bunny_hat_male.vmdl" );
			Assert.IsFalse( hat.Model.IsError );
			hat.BoneMergeTarget = body;
			Assert.IsNotNull( hat.Physics );

			var previous = new Dictionary<string, Vector3>();
			float peak = 0;
			for ( int frame = 0; frame < 12 * fps; ++frame )
			{
				// Circle tightly in noclip for 5s, then stop for 6s.
				float t = Math.Clamp( (float)frame / fps - 1, 0, 5 );
				float angle = t * speed / 64;
				body.WorldPosition = new Vector3( 64 * (MathF.Cos( angle ) - 1), 64 * MathF.Sin( angle ), 0 );
				body.WorldRotation = Rotation.FromYaw( angle * 180 / MathF.PI );
				scene.GameTick( 1.0 / fps );
				Assert.IsTrue( hat.TryGetBoneTransform( (StringToken)"head", out var head ) );
				foreach ( var name in new[] { "left_ear_04", "right_ear_04" } )
				{
					Assert.IsTrue( hat.TryGetBoneTransform( (StringToken)name, out var tip ) );
					var position = head.PointToLocal( tip.Position );
					if ( frame >= 11 * fps && previous.TryGetValue( name, out var last ) )
						peak = Math.Max( peak, position.Distance( last ) );
					previous[name] = position;
				}
			}

			Console.WriteLine( $"Peak settled ear-tip movement at {fps} FPS: {peak:F5} units" );
			Assert.IsTrue( peak < 0.05f, $"Ears keep flapping after stopping: {peak} units per frame" );
			Assert.IsTrue( hat.Physics.IsSleeping, "The simulation settles too, not just the rendered bones" );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void TipMotionAgreesAcrossFrameRates()
	{
		var reference = Replay( 100 ).Tips;
		foreach ( var fps in new[] { 25, 50, 75 } )
		{
			var tips = Replay( fps ).Tips;
			Assert.AreEqual( reference.Count, tips.Count );
			var meanSquareError = tips.Zip( reference, ( a, b ) => (a - b).LengthSquared ).Average();
			Assert.IsTrue( MathF.Sqrt( meanSquareError ) < 0.25f, $"Hair tip diverged at {fps} FPS" );
		}
	}

	[TestMethod]
	public void FastFallingHairStaysAttached()
	{
		var fall = Replay( 25, fallSpeed: 3500 );
		Assert.IsTrue( fall.RestLength > 0 );
		Assert.IsTrue( fall.MaxMovingLength < fall.RestLength * 2,
			$"Head to tip stretched from {fall.RestLength} to {fall.MaxMovingLength} units" );
	}

	[TestMethod]
	[DataRow( 1, false )]
	[DataRow( 128, false )]
	[DataRow( 12000, false )]
	[DataRow( 12000, true )]
	public void TeleportKeepsHairAttached( int distance, bool networkReset )
	{
		var reference = Replay( 100, sampleRate: 100 ).Tips;
		var teleported = Replay( 100, teleportDistance: distance, sampleRate: 100, networkReset: networkReset ).Tips;
		var peak = teleported.Zip( reference, ( a, b ) => a.Distance( b ) ).Max();
		Console.WriteLine( $"Peak wearer-relative tip error after teleport: {peak:F3} units" );
		Assert.IsTrue( peak < 2f, $"Teleport changed wearer-relative hair motion by {peak} units" );
	}

	[TestMethod]
	[DataRow( "hair_pigtails", "hair_pigtails" )]
	[DataRow( "hair_bobcut", "hair_bobcut" )]
	[DataRow( "hair_long_bangs", "hair_long_bangs" )]
	[DataRow( "hair_longbob", "hair_longbob" )]
	[DataRow( "hair_longcurly", "hair_longcurly" )]
	[DataRow( "hair_messy_bun", "messy_bun" )]
	[DataRow( "hair_tight_ponytail", "hair_tight_ponytail_brown" )]
	public void FastYawPreservesBoneLengths( string folder, string model )
	{
		var scene = new Scene();
		try
		{
			using var scope = scene.Push();
			var (body, hair) = CreateRig( scene.CreateObject(), folder, model );
			var physics = hair.Model.Physics;
			float peak = 0;
			// One second at rest, then eight full turns per second, followed by a stop.
			for ( int frame = 0; frame < 225; frame++ )
			{
				int turn = Math.Clamp( frame - 75, 0, 100 );
				body.WorldRotation = Rotation.FromYaw( turn * (8 * 360f / 75) );
				scene.GameTick( 1.0 / 75 );
				foreach ( var part in physics.Parts )
				{
					var bone = hair.Model.Bones.GetBone( (StringToken)part.BoneName );
					if ( bone.Parent is null || body.Model.Bones.HasBone( (StringToken)bone.Name ) ) continue;

					Assert.IsTrue( hair.TryGetBoneTransform( bone, out var child ) );
					Assert.IsTrue( hair.TryGetBoneTransform( bone.Parent, out var parent ) );
					var bindLength = bone.Parent.LocalTransform.PointToLocal( bone.LocalTransform.Position ).Length;
					var length = parent.PointToLocal( child.Position ).Length;
					peak = Math.Max( peak, Math.Abs( length - bindLength ) );
				}
			}

			Console.WriteLine( $"Peak rendered bone length error: {peak:F5} units" );
			Assert.IsTrue( peak < 0.01f, $"Bone length changed by {peak} units" );
		}
		finally
		{
			scene.Destroy();
		}
	}

	static (List<Vector3> Tips, float RestLength, float MaxMovingLength) Replay( int fps, float fallSpeed = 0, float teleportDistance = 0, int sampleRate = 25, bool networkReset = false )
	{
		var scene = new Scene();
		try
		{
			using var scope = scene.Push();
			var wearer = scene.CreateObject();
			var (body, hair) = CreateRig( wearer, "hair_longbob", "hair_longbob" );

			var tips = new List<Vector3>();
			float restLength = 0, maxMovingLength = 0;
			for ( int frame = 1; frame <= 5 * fps; frame++ )
			{
				// Rest, translate and turn, then stop. Compare the same presentation times at every frame rate.
				float t = Math.Clamp( (float)frame / fps - 1, 0, 3 );
				body.LocalPosition = new Vector3( 120 * t, 40 * MathF.Sin( 3 * t ), -fallSpeed * t );
				body.LocalRotation = Rotation.FromYaw( 60 * MathF.Sin( 3 * t ) );
				if ( teleportDistance > 0 && frame == 2 * fps + 1 )
				{
					var target = new Transform( new Vector3( 1, -0.5f, 0.25f ) * teleportDistance, Rotation.FromYaw( 90 ) );
					if ( networkReset )
						wearer.Transform.FromNetwork( target, true, Time.NowDouble );
					else
					{
						wearer.WorldTransform = target;
						wearer.Transform.ClearInterpolation();
					}
				}

				scene.GameTick( 1.0 / fps );

				if ( frame < fps || frame % (fps / sampleRate) != 0 ) continue;
				Assert.IsTrue( hair.TryGetBoneTransform( (StringToken)"left_03", out var tip ) );
				Assert.IsTrue( hair.TryGetBoneTransform( (StringToken)"head", out var head ) );
				var length = head.Position.Distance( tip.Position );
				if ( frame == fps ) restLength = length;
				else tips.Add( body.WorldTransform.PointToLocal( tip.Position ) );
				if ( t > 0.5f && t < 3 ) maxMovingLength = Math.Max( maxMovingLength, length );
			}

			return (tips, restLength, maxMovingLength);
		}
		finally
		{
			scene.Destroy();
		}
	}

	static (SkinnedModelRenderer Body, SkinnedModelRenderer Hair) CreateRig( GameObject wearer, string folder, string model )
	{
		var body = new GameObject( wearer, true, "body" ).AddComponent<SkinnedModelRenderer>( false );
		body.Model = Model.Load( "models/citizen_human/human.vmdl" );
		body.UseAnimGraph = false;
		body.PlaybackRate = 0;
		body.Enabled = true;
		var hairObject = new GameObject( body.GameObject, true, "hair" );
		var hair = hairObject.AddComponent<SkinnedModelRenderer>( false );
		hair.Model = Model.Load( $"models/citizen_clothes/hair/{folder}/models/{model}_m_human.vmdl" );
		hair.Enabled = true;
		hair.BoneMergeTarget = body;
		Assert.IsNotNull( hair.Physics );
		return (body, hair);
	}
}
