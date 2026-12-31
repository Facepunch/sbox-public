using System;
using System.Buffers;

namespace PhysicsTests;

/// <summary>
/// Pins heightfield input lengths and ownership at the managed/native boundary.
/// </summary>
[TestClass]
public class HeightfieldTest
{
	/// <summary>
	/// Supplying a buffer still requires an exact vertex count. Null materials remain optional,
	/// but empty, truncated and oversized arrays must not bypass validation.
	/// </summary>
	[TestMethod]
	public void HeightfieldRequiresExactArrayLengths()
	{
		const int resolution = 129;
		const int count = resolution * resolution;
		var world = new PhysicsWorld();
		try
		{
			var body = new PhysicsBody( world ) { BodyType = PhysicsBodyType.Static };
			var heights = new ushort[count];
			var materials = new byte[count];

			Assert.ThrowsException<ArgumentException>( () => body.AddHeightFieldShape( null, materials, resolution, resolution, 1, 1 ) );
			foreach ( var length in new[] { 0, count - 1, count + 1, 32768 } )
			{
				Assert.ThrowsException<ArgumentOutOfRangeException>( () =>
					body.AddHeightFieldShape( new ushort[length], materials, resolution, resolution, 1, 1 ) );
				Assert.ThrowsException<ArgumentOutOfRangeException>( () =>
					body.AddHeightFieldShape( heights, new byte[length], resolution, resolution, 1, 1 ) );
			}

			Assert.IsTrue( body.AddHeightFieldShape( heights, null, resolution, resolution, 1, 1 ).IsValid() );
		}
		finally
		{
			world.Delete();
		}
	}

	/// <summary>
	/// A slice is validated by its logical length and pinned at its start, and native collision
	/// retains its own copy after both source buffers have been overwritten.
	/// </summary>
	[TestMethod]
	public void HeightfieldCopiesOnlyTheSuppliedMaterialSpan()
	{
		const int resolution = 129;
		const int count = resolution * resolution;
		const int offset = 17;
		var materials = ArrayPool<byte>.Shared.Rent( count + offset );
		var world = new PhysicsWorld();
		try
		{
			var body = new PhysicsBody( world ) { BodyType = PhysicsBodyType.Static };
			var heights = new ushort[count];
			Array.Fill( heights, (ushort)100 );
			Array.Fill( materials, byte.MaxValue );
			materials.AsSpan( offset, count ).Clear();
			materials[offset + 5 * resolution + 7] = byte.MaxValue;

			Assert.ThrowsException<ArgumentOutOfRangeException>( () =>
				body.AddHeightFieldShape( heights, materials, resolution, resolution, 1, 1, 0 ) );
			body.AddHeightFieldShape( heights, materials.AsSpan( offset, count ), resolution, resolution, 1, 1, 0 );

			Array.Clear( heights );
			Array.Fill( materials, byte.MaxValue );

			PhysicsTraceResult Drop( int x, int z ) => world.Trace.Ray(
				new Vector3( x + 0.25f, 200, z + 0.25f ),
				new Vector3( x + 0.25f, -100, z + 0.25f ) ).Run();

			foreach ( var cell in new[] { 0, resolution - 2 } )
			{
				var hit = Drop( cell, cell );
				Assert.IsTrue( hit.Hit, "Neither the dirty prefix nor the tail becomes collision material" );
				Assert.AreEqual( 100f, hit.HitPosition.y, 0.1f );
			}

			Assert.IsFalse( Drop( 5, 7 ).Hit, "The intended material entry remains a hole after copying" );
		}
		finally
		{
			world.Delete();
			ArrayPool<byte>.Shared.Return( materials );
		}
	}

	/// <summary>
	/// Box3D refuses to make a heightfield body move and leaves the world locked, so it ignores removals
	/// until a velocity change unlocks it. Our side of the shape is freed anyway, so Box3D must not keep it.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void RemovedHullLeavesBox3DAfterChangingAHeightfieldBodyType( bool useMotionEnabled )
	{
		// Not deleted if an assert fails, that would free the shape Box3D kept a second time
		var world = new PhysicsWorld();

		var terrain = new PhysicsBody( world ) { BodyType = PhysicsBodyType.Static, Position = new Vector3( 0, 0, -1000 ) };
		terrain.AddHeightFieldShape( new ushort[4], null, 2, 2, 1, 1 );

		var body = new PhysicsBody( world ) { BodyType = PhysicsBodyType.Static };
		var hull = body.AddBoxShape( Vector3.Zero, Rotation.Identity, new Vector3( 10 ) );

		var mover = new PhysicsBody( world ) { BodyType = PhysicsBodyType.Dynamic, Position = new Vector3( 0, 1000, 0 ) };
		mover.AddBoxShape( Vector3.Zero, Rotation.Identity, new Vector3( 10 ) );

		bool Traced() => world.Trace.Ray( new Vector3( -100, 0, 0 ), new Vector3( 100, 0, 0 ) ).Run().Hit;

		// Reads the shapes Box3D has on the body without touching ours, and gives the body's position when there are none
		float ClosestX( PhysicsBody target ) => target.FindClosestPoint( target.Position + new Vector3( 100, 0, 0 ) ).x;

		Assert.IsTrue( Traced() );
		Assert.AreEqual( 10f, ClosestX( body ), 0.1f );

		if ( useMotionEnabled ) terrain.MotionEnabled = true;
		else terrain.BodyType = PhysicsBodyType.Keyframed;

		hull.Remove();
		mover.Velocity = Vector3.Up;

		// A locked world answers zero for every body, which would look like the hull is gone
		Assert.AreEqual( 10f, ClosestX( mover ), 0.1f, "The world is still locked" );
		Assert.AreEqual( 0f, ClosestX( body ), 0.1f, "Box3D kept the removed hull, so traces can still reach it" );

		// Safe now, a trace reaching the kept hull would have read its freed shape
		Assert.IsFalse( Traced() );
		Assert.AreEqual( PhysicsBodyType.Static, terrain.BodyType );

		world.Delete();
	}
}
