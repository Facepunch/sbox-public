using System;
using Sandbox.Movement;

namespace SceneTests.Components;

/// <summary>
/// Climbing out of water onto ledges above and below its surface.
/// </summary>
[TestClass]
public class MoveModeSwimExitTests
{
	/// <summary>
	/// A swimmer pushing against a ledge ends up standing on it, whether its top is dry or submerged.
	/// </summary>
	[TestMethod]
	[DataRow( 24f )]
	[DataRow( 0f )]
	[DataRow( -6f )]
	[DataRow( -16f )]
	[DataRow( -30f )]
	[DataRow( -46f )]
	[DataRow( -50f )]
	public void ClimbsOntoLedge( float ledgeHeight )
	{
		var (position, grounded, _) = Swim( ledgeHeight, Vector3.Forward );
		Assert.IsTrue( position.x > 40 && grounded && MathF.Abs( position.z - ledgeHeight ) < 4, $"Ledge at {ledgeHeight}: ended at {position}, grounded {grounded}" );
	}

	/// <summary>
	/// Stairs that start under water lead out of it.
	/// </summary>
	[TestMethod]
	public void ClimbsSubmergedStairs()
	{
		var (position, grounded, _) = Swim( 12, Vector3.Forward, steps: 16 );
		Assert.IsTrue( grounded && MathF.Abs( position.z - 12 ) < 4, $"Ended at {position}, grounded {grounded}" );
	}

	/// <summary>
	/// A ledge just too deep to stand on without swimming isn't climbed, or they'd be swimming again on top.
	/// </summary>
	[TestMethod]
	[DataRow( -50.5f )]
	[DataRow( -50.9f )]
	[DataRow( -51.3f )]
	public void DoesNotClimbLedgeTooDeepToStandOn( float ledgeHeight )
	{
		Assert.IsFalse( Swim( ledgeHeight, Vector3.Forward ).Exited );
	}

	/// <summary>
	/// A ledge too high to reach stays out of reach.
	/// </summary>
	[TestMethod]
	public void DoesNotClimbHighLedge()
	{
		var (position, _, exited) = Swim( 60, Vector3.Forward );
		Assert.IsFalse( exited );
		Assert.IsTrue( position.x < 40, $"Ended at {position}" );
	}

	/// <summary>
	/// Only a swimmer moving towards the ledge climbs it.
	/// </summary>
	[TestMethod]
	public void DoesNotClimbWithoutMovingTowardsLedge()
	{
		Assert.IsFalse( Swim( -16, Vector3.Zero ).Exited );
		Assert.IsFalse( Swim( -16, Vector3.Backward ).Exited );
	}

	/// <summary>
	/// Swim from just below the surface at z 0, next to a ledge that starts at x 40, or stairs up to it.
	/// </summary>
	static (Vector3 Position, bool Grounded, bool Exited) Swim( float ledgeHeight, Vector3 direction, int steps = 1 )
	{
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			var water = Box( scene, Vector3.Down * 200, new Vector3( 2000, 2000, 400 ) );
			water.IsTrigger = true;
			water.Tags.Add( "water" );

			for ( int i = 0; i < steps; i++ )
				Box( scene, new Vector3( 240 + i * 12, 0, ledgeHeight - (steps - 1 - i) * 8 - 200 ), 400 ).Static = true;

			var playerObject = scene.CreateObject();
			playerObject.WorldPosition = Vector3.Down * 60;
			var player = playerObject.Components.Create<PlayerController>();
			player.UseInputControls = false;
			player.UseCameraControls = false;
			player.EnableFootstepSounds = false;
			playerObject.Components.Create<MoveModeWalk>();
			var swim = playerObject.Components.Create<MoveModeSwim>();

			var exited = false;
			for ( int i = 0; i < 150; i++ )
			{
				// Swimming up as with Jump held, or they'd sink too deep to climb out
				player.WishVelocity = direction * 110 + Vector3.Up * 40;
				scene.GameTick( 1.0 / 50 );
				exited |= swim.IsExitingWater;

				// Far enough onto the ledge to have landed, without walking off the other end
				if ( player.WorldPosition.x > 80 + (steps - 1) * 12 ) direction = Vector3.Zero;
			}

			return (player.WorldPosition, player.IsOnGround, exited);
		}
		finally
		{
			scene.Destroy();
		}
	}

	static BoxCollider Box( Scene scene, Vector3 position, Vector3 size )
	{
		// In place before its collider is made, or it starts at the origin and pushes the swimmer away
		var box = scene.CreateObject( false );
		box.WorldPosition = position;
		var collider = box.Components.Create<BoxCollider>();
		collider.Scale = size;
		box.Enabled = true;
		return collider;
	}
}
