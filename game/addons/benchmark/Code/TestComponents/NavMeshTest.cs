using Sandbox.Diagnostics;
using System;

public sealed class NavMeshTest : Component
{
	[RequireComponent]
	NavMeshAgent Agent { get; set; }

	[Property]
	public SkinnedModelRenderer Body { get; set; }

	TimeUntil timeUntilRenavigate;

	protected override void OnEnabled()
	{
		timeUntilRenavigate = Random.Shared.Float( 0, 4 );
		base.OnEnabled();

		Assert.NotNull( Agent );

		Agent.MoveTo( WorldPosition + Vector3.Random * 200 );
	}

	protected override void OnFixedUpdate()
	{
		if ( timeUntilRenavigate < 0 )
		{
			timeUntilRenavigate = Random.Shared.Float( 2, 10 );
			Agent.MoveTo( WorldPosition + Vector3.Random * 400 );
		}

		var dir = Agent.Velocity;
		var forward = WorldRotation.Forward.Dot( dir );
		var sideward = WorldRotation.Right.Dot( dir );

		var parameters = Body.Animation.Parameters;
		parameters.Set( "b_grounded", true );
		parameters.Set( "wish_groundspeed", Agent.WishVelocity.WithZ( 0 ).Length );
		parameters.Set( "move_y", sideward );
		parameters.Set( "move_x", forward );
		parameters.Set( "move_z", dir.z );
	}

	protected override void OnUpdate()
	{
		//Body.Transform.Rotation = Rotation.FromYaw( MathF.Atan2( Agent.Velocity.y, Agent.Velocity.x ) );
	}
}


public sealed class NavMeshTestText : Component
{
	[RequireComponent]
	TextRenderer TextRenderer { get; set; }

	protected override void OnFixedUpdate()
	{
		TextRenderer.Text = $"{Scene.GetAllComponents<NavMeshTest>().Count()} Agents";
	}
}
