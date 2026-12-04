using System;
using System.Collections.Generic;
using System.Linq;

namespace SceneTests.Components;

[TestClass]
public class BonePhysicsMotionTests
{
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
					var bone = hair.Model.Bones.GetBone( part.BoneName );
					if ( bone.Parent is null || body.Model.Bones.HasBone( bone.Name ) ) continue;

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
				Assert.IsTrue( hair.TryGetBoneTransform( "left_03", out var tip ) );
				Assert.IsTrue( hair.TryGetBoneTransform( "head", out var head ) );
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
