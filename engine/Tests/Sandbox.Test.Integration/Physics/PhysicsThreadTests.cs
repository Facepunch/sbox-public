using EngineTests;

namespace PhysicsTests;

// Box3D skips a destroy while its world steps, but the glue still frees the wrapper and the shape data the step keeps using
[TestClass]
public class PhysicsThreadTests
{
	[TestInitialize]
	public void Initialize() => ThreadSafe.MarkMainThread();

	[TestMethod]
	public void ChangingAWorldOffTheMainThreadThrows()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var world = scene.PhysicsWorld;
		var body = new PhysicsBody( world );
		var sphere = body.AddSphereShape( 0, 10 );
		var mesh = body.AddMeshShape( new[] { new Vector3( 0, 0, 0 ), new Vector3( 10, 0, 0 ), new Vector3( 0, 10, 0 ) }, new[] { 0, 1, 2 } );
		var other = new PhysicsBody( world );
		other.AddSphereShape( 0, 10 );
		var joint = Sandbox.Physics.PhysicsJoint.CreateFilter( body, other );
		var own = new PhysicsWorld();

		GpuWorkerThreadTests.ThrowsOffTheMainThread( "Step", () => world.Step( 0.01f ) );
		GpuWorkerThreadTests.ThrowsOffTheMainThread( "CreateBody", () => new PhysicsBody( world ) );
		GpuWorkerThreadTests.ThrowsOffTheMainThread( "AddSphereShape", () => body.AddSphereShape( 0, 5 ) );
		GpuWorkerThreadTests.ThrowsOffTheMainThread( "UpdateMesh", () => mesh.UpdateMesh( new[] { new Vector3( 0, 0, 0 ), new Vector3( 5, 0, 0 ), new Vector3( 0, 5, 0 ) }, new[] { 0, 1, 2 } ) );
		GpuWorkerThreadTests.ThrowsOffTheMainThread( "Shape Remove", sphere.Remove );
		GpuWorkerThreadTests.ThrowsOffTheMainThread( "ClearShapes", body.ClearShapes );
		GpuWorkerThreadTests.ThrowsOffTheMainThread( "Joint Remove", joint.Remove );
		GpuWorkerThreadTests.ThrowsOffTheMainThread( "Body Remove", body.Remove );
		GpuWorkerThreadTests.ThrowsOffTheMainThread( "World Delete", own.Delete );
		GpuWorkerThreadTests.ThrowsOffTheMainThread( "Position", () => other.Position = Vector3.Up );
		GpuWorkerThreadTests.ThrowsOffTheMainThread( "Rotation", () => other.Rotation = Rotation.FromYaw( 90 ) );
		GpuWorkerThreadTests.ThrowsOffTheMainThread( "Transform", () => other.Transform = new Transform( Vector3.Up ) );

		own.Delete();
	}

	[TestMethod]
	public void RemovingAGroupOffTheMainThreadThrows()
	{
		var world = new PhysicsWorld();
		try
		{
			var builder = Model.Builder;
			builder.AddBody( 1, boneName: "a" ).AddSphere( new Sphere( Vector3.Zero, 4 ) );
			builder.AddBody( 1, boneName: "b" ).AddSphere( new Sphere( Vector3.Up * 16, 4 ) );
			builder.AddBallJoint( 0, 1 );

			var group = world.SetupPhysicsFromModel( builder.Create(), PhysicsMotionType.Dynamic );

			GpuWorkerThreadTests.ThrowsOffTheMainThread( "Group Remove", group.Remove );
			Assert.AreEqual( 2, group.BodyCount );
		}
		finally
		{
			world.Delete();
		}
	}

	// Worker traces move hitbox bodies, so nothing may step the world they live in
	[TestMethod]
	public void HitboxWorldCannotBeStepped()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var world = scene.GetSystem<HitboxSystem>().PhysicsWorld;

		Assert.ThrowsException<System.Exception>( () => world.Step( 0.01f ) );
	}
}
