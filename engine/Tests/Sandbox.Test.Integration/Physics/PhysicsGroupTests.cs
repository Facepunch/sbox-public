using System.Linq;

namespace PhysicsTests;

[TestClass]
public class PhysicsGroupTests
{
	static PhysicsGroup Ragdoll( PhysicsWorld world )
	{
		var builder = Model.Builder;
		builder.AddBody( 1, boneName: "a" ).AddSphere( new Sphere( Vector3.Zero, 4 ) );
		builder.AddBody( 1, boneName: "b" ).AddSphere( new Sphere( Vector3.Up * 16, 4 ) );
		builder.AddBody( 1, boneName: "c" ).AddSphere( new Sphere( Vector3.Up * 32, 4 ) );
		builder.AddBallJoint( 0, 1 );
		builder.AddBallJoint( 1, 2 );

		var group = world.SetupPhysicsFromModel( builder.Create(), PhysicsMotionType.Dynamic );
		Assert.IsNotNull( group );
		Assert.AreEqual( 3, group.BodyCount );
		return group;
	}

	[TestMethod]
	public void BodyIndexOutsideTheGroupReturnsNull()
	{
		var world = new PhysicsWorld();
		try
		{
			var group = Ragdoll( world );

			Assert.IsNull( group.GetBody( -1 ) );
			Assert.IsNull( group.GetBody( int.MinValue ) );
			Assert.IsNull( group.GetBody( group.BodyCount ) );
			Assert.IsNotNull( group.GetBody( group.BodyCount - 1 ) );
			Assert.AreEqual( "", group.native.GetBodyName( -1 ) );
			Assert.AreEqual( group.native.GetBodyNameHash( int.MaxValue ), group.native.GetBodyNameHash( -1 ) );
			Assert.IsNull( group.native.GetJointHandle( -1 ) );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	public void RemovedBodyLeavesItsGroup()
	{
		var world = new PhysicsWorld();
		try
		{
			var group = Ragdoll( world );
			var bodyCount = group.BodyCount;
			var jointCount = group.Joints.Count( x => x.IsValid() );
			Assert.IsTrue( jointCount > 0 );

			var body = group.GetBody( 0 );
			body.Remove();

			Assert.AreEqual( bodyCount, group.BodyCount );
			Assert.IsNull( group.GetBody( 0 ) );
			Assert.AreEqual( bodyCount - 1, group.Bodies.Count() );
			Assert.IsTrue( group.Bodies.All( x => x.IsValid() && x != body ) );
			Assert.IsTrue( group.Joints.Count( x => x.IsValid() ) < jointCount );

			group.Remove();
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	public void RemovedBodyKeepsTheOthersAtTheirNames()
	{
		var world = new PhysicsWorld();
		try
		{
			var group = Ragdoll( world );
			var last = group.GetBody( "c" );
			Assert.IsNotNull( last );
			Assert.AreEqual( last, group.GetBody( 2 ) );

			group.GetBody( "b" ).Remove();

			Assert.IsNull( group.GetBody( "b" ) );
			Assert.AreEqual( last, group.GetBody( "c" ) );
			Assert.AreEqual( last, group.GetBody( 2 ) );
			Assert.IsNotNull( group.GetBody( "a" ) );

			group.Mass = 10;
			group.Velocity = Vector3.Up;
			group.Sleeping = true;
			group.Sleeping = false;
			_ = group.MassCenter;
			_ = group.Pos;

			group.Remove();
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	public void RemovedJointLeavesItsGroup()
	{
		var world = new PhysicsWorld();
		try
		{
			var group = Ragdoll( world );
			var jointCount = group.Joints.Count( x => x.IsValid() );
			Assert.IsTrue( jointCount > 0 );

			group.Joints.First( x => x.IsValid() ).Remove();

			Assert.AreEqual( jointCount - 1, group.Joints.Count() );
			Assert.IsFalse( group.Joints.Contains( null ) );

			group.Remove();
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	public void GroupDiesWithItsWorld()
	{
		var world = new PhysicsWorld();
		var group = Ragdoll( world );

		world.Delete();

		Assert.IsFalse( group.IsValid() );
	}
}
