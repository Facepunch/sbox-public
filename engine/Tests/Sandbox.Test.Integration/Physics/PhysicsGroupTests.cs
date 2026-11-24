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
}
