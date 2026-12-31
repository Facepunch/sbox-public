using System;
using System.Collections.Generic;
using System.Linq;

namespace ResourceTests;

[TestClass]
public class ProceduralPhysicsTests
{
	[DataTestMethod]
	[DataRow( 63, true )]
	[DataRow( 64, true )]
	[DataRow( 65, false )]
	public void HullCreationHonorsTheFullEightBitIndexCapacity( int sides, bool accepted )
	{
		var points = new List<Vector3>();
		for ( var index = 0; index < sides; index++ )
		{
			var angle = 2 * MathF.PI * index / sides;
			points.Add( new Vector3( 16 * MathF.Cos( angle ), 16 * MathF.Sin( angle ), 0 ) );
		}
		points.Add( Vector3.Up * 16 );
		var scene = new Scene();
		try
		{
			using var scope = scene.Push();
			var collider = scene.CreateObject().AddComponent<HullCollider>( false );
			collider.Type = HullCollider.PrimitiveType.Points;
			collider.Points = points;
			collider.Enabled = true;
			var shape = collider.PhysicsBody.Shapes.Single();
			Assert.AreEqual( accepted ? PhysicsShapeType.SHAPE_HULL : PhysicsShapeType.SHAPE_SPHERE,
				shape.ShapeType, $"{sides * 4} half-edges produced the wrong shape type." );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void StandalonePhysicsPreservesBodyDampingAndInertia()
	{
		var body = new PhysicsBodyBuilder().SetMass( 1 ).SetDamping( 0.01f, 1.5f )
			.SetInertiaScale( 10 ).AddSphere( new Sphere( Vector3.Zero, 1 ) );
		var physics = PhysicsGroupDescription.Create( NewPath(), [body] );
		var part = physics.Parts.Single();
		Assert.AreEqual( 0.01f, part.LinearDamping );
		Assert.AreEqual( 1.5f, part.AngularDamping );
		Assert.AreEqual( 10f, part.InertiaScale );
	}

	[DataTestMethod]
	[DataRow( 0f, 0f, 0f )]
	[DataRow( -1f, 0f, 0f )]
	[DataRow( 1f, -1f, 0f )]
	[DataRow( 1f, 0f, -1f )]
	[DataRow( float.NaN, 0f, 0f )]
	[DataRow( 1f, float.NaN, 0f )]
	[DataRow( 1f, 0f, float.PositiveInfinity )]
	public void InvalidBodyDampingAndInertiaAreRejected( float scale, float linear, float angular )
	{
		var body = new PhysicsBodyBuilder().SetInertiaScale( scale ).SetDamping( linear, angular );
		Assert.ThrowsException<ArgumentOutOfRangeException>( () => PhysicsGroupDescription.Create( NewPath(), [body] ) );
	}

	static string NewPath() => $"procedural_physics_tests/{Guid.NewGuid():N}.vphys";

	sealed class TestSurface : Surface
	{
		public TestSurface()
		{
			RegisterWeakResourceId( $"surfaces/{System.Guid.NewGuid():N}.surface" );
			PostLoad();
		}
	}

	[TestMethod]
	public void StandalonePhysicsLoadsByName()
	{
		var path = NewPath();
		var physics = PhysicsGroupDescription.Create( path, [new PhysicsBodyBuilder().AddBox( new Vector3( 8 ) )] );
		var second = PhysicsGroupDescription.Create( NewPath(), [new PhysicsBodyBuilder().AddSphere( new Sphere( Vector3.Zero, 4 ) )] );

		Assert.IsTrue( physics.IsValid );
		Assert.AreEqual( path, physics.Name );
		Assert.AreEqual( path, physics.ResourcePath );
		Assert.AreEqual( 1, physics.Parts.Count );
		Assert.AreEqual( Transform.Zero, physics.Parts[0].Transform );
		Assert.AreSame( physics, PhysicsGroupDescription.Load( path ) );
		Assert.AreSame( physics, PhysicsGroupDescription.Load( path + "_c" ) );
		Assert.AreSame( physics, PhysicsGroupDescription.Load( path.ToUpperInvariant().Replace( '/', '\\' ) ) );
		Assert.AreSame( physics, PhysicsGroupDescription.Load( new ResourceId { Guid = Guid.NewGuid(), Path = path } ) );
		Assert.AreSame( physics, Json.Deserialize<PhysicsGroupDescription>( Json.Serialize( physics ) ) );
		Assert.AreSame( physics, Game.TypeLibrary.FromBytes<PhysicsGroupDescription>( Game.TypeLibrary.ToBytes( physics ) ) );
		Assert.AreSame( second, PhysicsGroupDescription.Load( second.ResourcePath ) );
	}

	[TestMethod]
	public void RecreatedPhysicsReplacesTheCachedReference()
	{
		var path = NewPath();
		var original = PhysicsGroupDescription.Create( path, [new PhysicsBodyBuilder().AddBox( new Vector3( 8 ) )] );
		var reference = Json.Serialize( original );
		var replacement = PhysicsGroupDescription.Create( path, [new PhysicsBodyBuilder().AddSphere( new Sphere( Vector3.Zero, 4 ) )] );

		Assert.AreNotSame( original, replacement );
		Game.Resources.Unregister( original );
		Assert.AreSame( replacement, PhysicsGroupDescription.Load( path ) );
		Assert.AreSame( replacement, Json.Deserialize<PhysicsGroupDescription>( reference ) );
	}

	[TestMethod]
	public void StandalonePhysicsCreatesColliderShapes()
	{
		var physics = PhysicsGroupDescription.Create( NewPath(), [new PhysicsBodyBuilder().AddBox( new Vector3( 8 ) )] );
		var scene = new Scene();
		try
		{
			using var scope = scene.Push();
			var collider = scene.CreateObject().AddComponent<PhysicsCollider>( false );
			collider.Static = true;
			collider.Physics = physics;
			collider.Enabled = true;

			var trace = scene.Trace.Ray( new Vector3( 0, 0, 32 ), new Vector3( 0, 0, -32 ) ).Run();
			Assert.IsTrue( trace.Hit );
			Assert.AreSame( collider, trace.Component );
			Assert.AreEqual( 8.0f, trace.EndPosition.z, 0.01f );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void StandaloneMeshPreservesItsSurfacePalette()
	{
		var first = new TestSurface();
		var second = new TestSurface();
		try
		{
			var body = new PhysicsBodyBuilder().AddMesh(
				[new Vector3( 0, 0, 0 ), new Vector3( 32, 0, 0 ), new Vector3( 32, 32, 0 ), new Vector3( 0, 32, 0 )],
				[0u, 1u, 2u, 0u, 2u, 3u], [0, 1] );
			var physics = PhysicsGroupDescription.Create( NewPath(), [body], [first, second] );
			var mesh = physics.Parts[0].Meshes.Single();

			CollectionAssert.AreEqual( new Surface[] { first, second }, mesh.GetTriangleSurfaces() );
			Assert.AreEqual( 4, mesh.GetVertices().Length );
			Assert.AreEqual( 6, mesh.GetIndices().Length );
			Assert.IsTrue( Sandbox.Resources.VPhysWriter.Write( [body], [first, second] ).Length > 0 );
		}
		finally
		{
			first.UnregisterSurface();
			second.UnregisterSurface();
			Game.Resources.Unregister( first );
			Game.Resources.Unregister( second );
		}
	}

	static PhysicsBodyBuilder BoxAndMesh() => new PhysicsBodyBuilder().AddBox( new Vector3( 8 ) ).AddMesh(
		[new Vector3( 0, 0, 0 ), new Vector3( 32, 0, 0 ), new Vector3( 32, 32, 0 ), new Vector3( 0, 32, 0 )],
		[0u, 1u, 2u, 0u, 2u, 3u], [] );

	/// <summary>
	/// Reloading a physics resource replaces its parts. One kept from before has no geometry, so it makes no hull shape.
	/// </summary>
	[TestMethod]
	public void PartsKeptPastAReloadCreateNoShapes()
	{
		var physics = PhysicsGroupDescription.Create( NewPath(), [BoxAndMesh()] );
		var hull = physics.Parts[0].Hulls.Single();
		var mesh = physics.Parts[0].Meshes.Single();

		var world = new PhysicsWorld();
		try
		{
			var body = new PhysicsBody( world );
			Assert.IsTrue( body.AddShape( hull, Transform.Zero ).IsHullShape );

			physics.NotifyReloaded();
			Assert.IsTrue( body.AddShape( physics.Parts[0].Hulls.Single(), Transform.Zero ).IsHullShape );

			// The hull goes first: native makes a placeholder sphere of a missing hull, but reads through a missing mesh
			Assert.IsNull( body.AddShape( hull, Transform.Zero ), "a hull part from before the reload made a shape" );
			Assert.IsNull( body.AddShape( mesh, Transform.Zero, true ), "a mesh part from before the reload made a hull" );
			Assert.AreEqual( 2, body.ShapeCount );
		}
		finally
		{
			world.Delete();
		}
	}

	/// <summary>
	/// A mesh part kept past its resource's reload has no mesh. It makes no shape and leaves the body as it was, while
	/// the part that replaced it still makes one. Native reads the mesh unchecked, so if the kept part ever reaches it
	/// this ends the test host with an access violation in CPhysicsBody::AddMeshShape, rather than failing an assert.
	/// </summary>
	[TestMethod]
	public void MeshPartKeptPastAReloadNeverReachesNative()
	{
		var physics = PhysicsGroupDescription.Create( NewPath(), [BoxAndMesh()] );
		var kept = physics.Parts[0].Meshes.Single();

		var world = new PhysicsWorld();
		try
		{
			var body = new PhysicsBody( world );
			Assert.IsTrue( body.AddShape( kept, Transform.Zero, false ).IsMeshShape );

			physics.NotifyReloaded();
			var replacement = physics.Parts[0].Meshes.Single();
			Assert.AreNotSame( kept, replacement );
			Assert.IsFalse( kept.mesh.IsValid, "the reload left the old part its mesh" );

			Assert.IsNull( body.AddShape( kept, Transform.Zero, false ), "a mesh part from before the reload made a shape" );
			Assert.AreEqual( 1, body.ShapeCount );

			Assert.IsTrue( body.AddShape( replacement, Transform.Zero, false ).IsMeshShape );
			Assert.AreEqual( 2, body.ShapeCount );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	public void StandalonePhysicsRejectsMissingNamesAndBodies()
	{
		Assert.ThrowsException<ArgumentNullException>( () => PhysicsGroupDescription.Create( NewPath(), null ) );
		Assert.ThrowsException<ArgumentException>( () => PhysicsGroupDescription.Create( NewPath(), [] ) );
		Assert.ThrowsException<ArgumentException>( () => PhysicsGroupDescription.Create( null, [new PhysicsBodyBuilder()] ) );
	}

	[TestMethod]
	public void ModelPhysicsKeepsItsEmbeddedName()
	{
		var model = Model.Load( "models/citizen_human/human.vmdl" );
		var physics = model.Physics;

		Assert.IsNotNull( physics );
		Assert.IsTrue( physics.IsValid );
		Assert.AreEqual( "embedded_physics.vphys", physics.Name );
		Assert.AreEqual( physics.Name, physics.ResourcePath );
		Assert.AreSame( physics, model.Physics );
	}

	[TestMethod]
	public void HeldMeshPartCreatesAShapeAfterItsDescriptionIsDropped()
	{
		var held = CreateHeldPart( body => body.Meshes.Single() );
		CollectDescriptions();

		// Checked before the part reaches native, which reads straight through a null mesh
		Assert.IsFalse( held.mesh.IsNull, "Collecting the description dropped the mesh of a part that is still held." );

		var world = new PhysicsWorld();
		try
		{
			var body = new PhysicsBody( world );
			var shape = body.AddShape( held, Transform.Zero, false );
			Assert.AreEqual( PhysicsShapeType.SHAPE_MESH, shape.ShapeType );
			Assert.AreEqual( 1, body.ShapeCount );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	public void HeldHullPartCreatesAShapeAfterItsDescriptionIsDropped()
	{
		var held = CreateHeldPart( body => body.Hulls.Single() );
		CollectDescriptions();

		Assert.IsFalse( held.hull.IsNull, "Collecting the description dropped the hull of a part that is still held." );

		var world = new PhysicsWorld();
		try
		{
			var body = new PhysicsBody( world );
			Assert.IsTrue( body.AddShape( held, Transform.Zero ).IsHullShape );
			Assert.AreEqual( 1, body.ShapeCount );
		}
		finally
		{
			world.Delete();
		}
	}

	static void CollectDescriptions()
	{
		// Skip the normal short retention window without waiting for the cache timer.
		NativeResourceCache.ClearCache();
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
	}

	[System.Runtime.CompilerServices.MethodImpl( System.Runtime.CompilerServices.MethodImplOptions.NoInlining )]
	static T CreateHeldPart<T>( Func<PhysicsGroupDescription.BodyPart, T> select ) where T : PhysicsGroupDescription.BodyPart.Part
	{
		var physics = PhysicsGroupDescription.Create( NewPath(), [BoxAndMesh()] );
		return select( physics.Parts[0] );
	}
}
